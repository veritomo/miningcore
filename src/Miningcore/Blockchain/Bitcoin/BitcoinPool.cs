using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Miningcore.Banning;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.JsonRpc;
using Miningcore.Mapping;
using Miningcore.Mining;
using Miningcore.Notifications;
using Miningcore.Persistence.Postgres.Repositories;
using Miningcore.Serialization;
using Miningcore.Stratum;
using Miningcore.Util;
using Miningcore.VarDiff;
using Npgsql;
using Contract = Miningcore.Contracts.Contract;
using static Miningcore.Util.ActionUtils;

// ReSharper disable InconsistentlySynchronizedField

namespace Miningcore.Blockchain.Bitcoin;

public class BitcoinPool : StratumServer
{
    public BitcoinPool(
        IServiceProvider serviceProvider,
        JsonSerializerOptions serializerOptions,
        NpgsqlDataSource cf,
        StatsRepository statsRepo,
        TimeProvider clock,
        MetricsPublisher metrics,
        ShareRecorder shareRecorder,
        ILoggerFactory loggerFactory) :
        base(serviceProvider, metrics, clock)
    {
        Contract.RequiresNonNull(serializerOptions);
        Contract.RequiresNonNull(cf);
        Contract.RequiresNonNull(statsRepo);
        Contract.RequiresNonNull(shareRecorder);
        Contract.RequiresNonNull(loggerFactory);

        this.serializerOptions = serializerOptions;
        this.cf = cf;
        this.statsRepo = statsRepo;
        this.shareRecorder = shareRecorder;
        this.loggerFactory = loggerFactory;
    }

    private readonly JsonSerializerOptions serializerOptions;
    private readonly NpgsqlDataSource cf;
    private readonly StatsRepository statsRepo;
    private readonly ShareRecorder shareRecorder;
    private readonly ILoggerFactory loggerFactory;

    private PoolStats poolStats = new();
    private BlockchainStats blockchainStats = null!;
    private BitcoinJobManager manager = null!;
    private object currentJobParams = null!;

    private static readonly TimeSpan maxShareAge = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan loginFailureBanTimeout = TimeSpan.FromSeconds(10);
    private static readonly Regex regexStaticDiff = new(@";?d=(\d*(\.\d+)?)", RegexOptions.Compiled);
    private const string PasswordControlVarsSeparator = ";";

    private static double? GetStaticDiffFromPassparts(string[]? parts)
    {
        if(parts == null || parts.Length == 0)
            return null;

        foreach(var part in parts)
        {
            var m = regexStaticDiff.Match(part);

            if(m.Success)
            {
                var str = m.Groups[1].Value.Trim();
                if(double.TryParse(str, NumberStyles.Float, CultureInfo.InvariantCulture, out var diff) &&
                   !double.IsNaN(diff) && !double.IsInfinity(diff))
                    return diff;
            }
        }

        return null;
    }

    protected override void OnConnect(StratumConnection connection, IPEndPoint ipEndPoint)
    {
        var context = new BitcoinWorkerContext();
        var poolEndpoint = poolConfig.Ports[ipEndPoint.Port];
        var varDiff = poolEndpoint.VarDiff;

        context.Init(poolEndpoint.Difficulty, varDiff, clock);
        connection.SetContext(context);

        EnsureNoZombieClient(connection);
    }

    private void EnsureNoZombieClient(StratumConnection connection)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), connection.ConnectionAborted);

                if(connection.IsAlive && connection.LastReceive == null)
                {
                    logger.LogInformation("[{ConnectionId}] Booting zombie-worker (post-connect silence)", connection.ConnectionId);

                    Disconnect(connection);
                }
            }
            catch(OperationCanceledException)
            {
                // Connection closed before zombie check timeout
            }
            catch(Exception ex)
            {
                logger.LogError(ex, nameof(EnsureNoZombieClient));
            }
        });
    }

    private async Task UpdateVarDiffAsync(StratumConnection connection, bool idle, CancellationToken ct)
    {
        var context = connection.Context;

        if(context.VarDiff != null)
        {
            logger.LogDebug("[{ConnectionId}] Updating VarDiff{Mode}", connection.ConnectionId, idle ? " [IDLE]" : "");

            var poolEndpoint = poolConfig.Ports[connection.LocalEndpoint.Port];
            if(poolEndpoint.VarDiff == null)
                return;

            var newDiff = !idle ?
                VarDiffManager.Update(context, poolEndpoint.VarDiff, clock) :
                VarDiffManager.IdleUpdate(context, poolEndpoint.VarDiff, clock);

            if(newDiff != null)
            {
                logger.LogInformation("[{ConnectionId}] VarDiff update to {Difficulty}{Mode}",
                    connection.ConnectionId, Math.Round(newDiff.Value, 3), idle ? " [IDLE]" : "");

                context.EnqueueNewDifficulty(newDiff.Value);

                if(!idle && context.ApplyPendingDifficulty())
                {
                    await connection.NotifyAsync(BitcoinStratumMethods.SetDifficulty, new object[] { context.Difficulty });
                    await connection.NotifyAsync(BitcoinStratumMethods.MiningNotify, currentJobParams);
                }
            }
        }
    }

    private async Task RunVardiffIdleUpdaterAsync(int interval, CancellationToken ct)
    {
        await Guard(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(interval));

            while(await timer.WaitForNextTickAsync(ct))
            {
                logger.LogDebug("Vardiff Idle Update pass begins");

                await Guard(() => ForEachMinerAsync(async (connection, _ct) =>
                {
                    await Guard(() => UpdateVarDiffAsync(connection, true, _ct),
                        ex => logger.LogError("[{ConnectionId}] Error updating vardiff: {Message}", connection.ConnectionId, ex.Message));
                }, ct));

                logger.LogDebug("Vardiff Idle Update pass ends");
            }
        }, ex =>
        {
            if(ex is not OperationCanceledException)
                logger.LogError(ex, "Unhandled error in VarDiff idle updater");
        });
    }

    private Task ForEachMinerAsync(Func<StratumConnection, CancellationToken, Task> func)
    {
        return ForEachMinerAsync(func, CancellationToken.None);
    }

    private async Task ForEachMinerAsync(Func<StratumConnection, CancellationToken, Task> func, CancellationToken ct)
    {
        await Parallel.ForEachAsync(connections, ct, async (kvp, _ct) =>
        {
            var connection = kvp.Value;

            try
            {
                if(!_ct.IsCancellationRequested && connection.IsAlive && connection.Context.IsAuthorized)
                {
                    ZombieCheck(connection);

                    await func(connection, _ct);
                }
            }

            catch(Exception ex)
            {
                logger.LogError("[{ConnectionId}] {Message} Closing connection ...", connection.ConnectionId, LogUtil.DotTerminate(ex.Message));

                Disconnect(connection);
            }
        });
    }

    private void ZombieCheck(StratumConnection connection)
    {
        if(poolConfig.ClientConnectionTimeout > 0)
        {
            var lastActivityAgo = clock.GetUtcNow().UtcDateTime - connection.Context.LastActivity;

            if(lastActivityAgo.TotalSeconds > poolConfig.ClientConnectionTimeout)
                throw new Exception("Detected zombie-worker (idle-timeout exceeded)");
        }
    }

    private void SetupBanManagement()
    {
        if(poolConfig.Banning?.Enabled == true)
            banManager = serviceProvider.GetRequiredService<IntegratedBanManager>();
    }

    private async Task LoadStatsAsync(CancellationToken ct)
    {
        try
        {
            logger.LogDebug("Loading pool stats");

            var stats = await cf.Run(con => statsRepo.GetLastPoolStatsAsync(con, poolConfig.Id, ct));

            if(stats != null)
            {
                poolStats = ModelMapper.ToMiningPoolStats(stats);
                blockchainStats = ModelMapper.ToBlockchainStats(stats);
            }
        }

        catch(Exception ex)
        {
            logger.LogWarning(ex, "Unable to load pool stats");
        }
    }

    private void ConsiderBan(StratumConnection connection, BitcoinWorkerContext context, PoolShareBasedBanningConfig? config)
    {
        if(config == null)
            return;

        var totalShares = context.Stats.ValidShares + context.Stats.InvalidShares;

        if(totalShares > config.CheckThreshold)
        {
            var ratioBad = (double) context.Stats.InvalidShares / totalShares;

            if(ratioBad < config.InvalidPercent / 100.0)
            {
                context.Stats.ValidShares = 0;
                context.Stats.InvalidShares = 0;
            }

            else
            {
                if(poolConfig.Banning?.Enabled == true &&
                   (clusterConfig.Banning?.BanOnInvalidShares.HasValue == false ||
                       clusterConfig.Banning?.BanOnInvalidShares == true))
                {
                    logger.LogInformation("[{ConnectionId}] Banning worker for {Duration} sec: {Percent}% of the last {TotalShares} shares were invalid",
                        connection.ConnectionId, config.Time, Math.Floor(ratioBad * 100), totalShares);

                    banManager.Ban(connection.RemoteEndpoint.Address, TimeSpan.FromSeconds(config.Time));

                    Disconnect(connection);
                }
            }
        }
    }

    private async Task RunStratum(CancellationToken ct)
    {
        var ipEndpoints = poolConfig.Ports.Keys
            .Select(port => PoolEndpoint2IPEndpoint(port, poolConfig.Ports[port]))
            .ToArray();

        var varDiffEnabled = ipEndpoints.Any(x => x.PoolEndpoint.VarDiff != null);

        var tasks = new List<Task>
        {
            base.RunAsync(ct, ipEndpoints)
        };

        if(varDiffEnabled)
            tasks.Add(RunVardiffIdleUpdaterAsync(poolConfig.VardiffIdleSweepInterval ?? 30, ct));

        await Task.WhenAll(tasks);
    }

    private static StratumEndpoint PoolEndpoint2IPEndpoint(int port, PoolEndpoint pep)
    {
        var listenAddress = IPAddress.Parse("127.0.0.1");
        if(!string.IsNullOrEmpty(pep.ListenAddress))
            listenAddress = pep.ListenAddress != "*" ? IPAddress.Parse(pep.ListenAddress) : IPAddress.Any;

        return new StratumEndpoint(new IPEndPoint(listenAddress, port), pep);
    }

    private void LogPoolInfo()
    {
        logger.LogInformation("Pool Online");

        var msg = $@"

Mining Pool:            {poolConfig.Id}
Coin Type:              {BitcoinConstants.CoinSymbol}
Network Connected:      {blockchainStats.NetworkType}
Current Block Height:   {blockchainStats.BlockHeight}
Current Connect Peers:  {blockchainStats.ConnectedPeers}
Network Difficulty:     {(blockchainStats.NetworkDifficulty > 1000 ? FormatUtil.FormatQuantity(blockchainStats.NetworkDifficulty) : blockchainStats.NetworkDifficulty)}
Network Hash Rate:      {FormatUtil.FormatHashrate(blockchainStats.NetworkHashrate)}
Stratum Port(s):        {(poolConfig.Ports?.Any() == true ? string.Join(", ", poolConfig.Ports.Keys) : string.Empty)}
Pool Fee:               {(poolConfig.RewardRecipients?.Any() == true ? poolConfig.RewardRecipients.Where(x => x.Type != "dev").Sum(x => x.Percentage) : 0)}%
";

        logger.LogInformation("{PoolInfo}", msg);
    }

    private async Task SetupJobManager(CancellationToken ct)
    {
        manager = ActivatorUtilities.CreateInstance<BitcoinJobManager>(serviceProvider,
            new BitcoinExtraNonceProvider(poolConfig.Id, clusterConfig.InstanceId, logger));

        manager.Configure(poolConfig, clusterConfig);

        await manager.StartAsync(ct);

        currentJobParams = await manager.Jobs.ReadAsync(ct);

        _ = Task.Run(async () =>
        {
            try
            {
                await foreach(var job in manager.Jobs.ReadAllAsync(ct))
                {
                    await Guard(() => OnNewJobAsync(job),
                        ex => logger.LogDebug("{Method}: {Message}", nameof(OnNewJobAsync), ex.Message));
                }
            }
            catch(OperationCanceledException)
            {
                // Pool shutting down
            }
            catch(Exception ex)
            {
                logger.LogDebug(ex, nameof(OnNewJobAsync));
            }
        }, ct);
    }

    private async Task OnSubscribeAsync(StratumConnection connection, TimestampedRequest tsRequest)
    {
        var request = tsRequest.Value;

        if(request.Id == null)
            throw new StratumException(StratumError.MinusOne, "missing request id");

        var context = connection.Context;
        var requestParams = request.ParamsAs<string[]>();

        var data = new object[]
        {
            new object[]
            {
                new object[] { BitcoinStratumMethods.SetDifficulty, connection.ConnectionId },
                new object[] { BitcoinStratumMethods.MiningNotify, connection.ConnectionId }
            }
        }
        .Concat(manager.GetSubscriberData(connection))
        .ToArray();

        await connection.RespondAsync(data, request.Id);

        context.IsSubscribed = true;
        context.UserAgent = requestParams?.FirstOrDefault()?.Trim() ?? string.Empty;

        await connection.NotifyAsync(BitcoinStratumMethods.SetDifficulty, new object[] { context.Difficulty });
        await connection.NotifyAsync(BitcoinStratumMethods.MiningNotify, currentJobParams);
    }

    private async Task OnAuthorizeAsync(StratumConnection connection, TimestampedRequest tsRequest, CancellationToken ct)
    {
        var request = tsRequest.Value;

        if(request.Id == null)
            throw new StratumException(StratumError.MinusOne, "missing request id");

        var context = connection.Context;
        var requestParams = request.ParamsAs<string[]>();
        var workerValue = requestParams?.Length > 0 ? requestParams[0] : null;
        var password = requestParams?.Length > 1 ? requestParams[1] : null;
        var passParts = password?.Split(PasswordControlVarsSeparator);

        var split = workerValue?.Split('.');
        var minerName = split?.FirstOrDefault()?.Trim();
        var workerName = split?.Skip(1).FirstOrDefault()?.Trim() ?? string.Empty;

        context.IsAuthorized = !string.IsNullOrEmpty(minerName) && await manager.ValidateAddressAsync(minerName, ct);
        context.Miner = minerName ?? string.Empty;
        context.Worker = workerName;

        if(context.IsAuthorized)
        {
            await connection.RespondAsync(context.IsAuthorized, request.Id);

            logger.LogInformation("[{ConnectionId}] Authorized worker {Worker}", connection.ConnectionId, workerValue);

            var staticDiff = GetStaticDiffFromPassparts(passParts);

            if(staticDiff.HasValue &&
               (context.VarDiff != null && staticDiff.Value >= context.VarDiff.Config.MinDiff ||
                   context.VarDiff == null && staticDiff.Value > context.Difficulty))
            {
                context.VarDiff = null;
                context.SetDifficulty(staticDiff.Value);

                logger.LogInformation("[{ConnectionId}] Setting static difficulty of {Difficulty}", connection.ConnectionId, staticDiff.Value);

                await connection.NotifyAsync(BitcoinStratumMethods.SetDifficulty, new object[] { context.Difficulty });
            }
        }

        else
        {
            await connection.RespondErrorAsync(StratumError.UnauthorizedWorker, "Authorization failed", request.Id, context.IsAuthorized);

            if(clusterConfig?.Banning?.BanOnLoginFailure is null or true)
            {
                logger.LogInformation("[{ConnectionId}] Banning unauthorized worker {Miner} for {Duration} sec",
                    connection.ConnectionId, minerName, loginFailureBanTimeout.TotalSeconds);

                banManager.Ban(connection.RemoteEndpoint.Address, loginFailureBanTimeout);

                Disconnect(connection);
            }
        }
    }

    private async Task OnSubmitAsync(StratumConnection connection, TimestampedRequest tsRequest, CancellationToken ct)
    {
        var request = tsRequest.Value;
        var context = connection.Context;

        try
        {
            if(request.Id == null)
                throw new StratumException(StratumError.MinusOne, "missing request id");

            var now = clock.GetUtcNow();
            var requestAge = now - tsRequest.Timestamp;

            if(requestAge > maxShareAge)
            {
                logger.LogWarning("[{ConnectionId}] Dropping stale share submission request (server overloaded?)", connection.ConnectionId);
                return;
            }

            context.LastActivity = now.UtcDateTime;

            if(!context.IsAuthorized)
                throw new StratumException(StratumError.UnauthorizedWorker, "unauthorized worker");
            else if(!context.IsSubscribed)
                throw new StratumException(StratumError.NotSubscribed, "not subscribed");

            var requestParams = request.ParamsAs<string[]>() ??
                throw new StratumException(StratumError.Other, "missing params");

            var share = await manager.SubmitShareAsync(connection, requestParams, ct);
            await connection.RespondAsync(true, request.Id);

            await shareRecorder.RecordShareAsync(share, ct);

            metrics.RecordShare(poolConfig.Id, true);

            PoolLog.ShareAccepted(logger, connection.ConnectionId, Math.Round(share.Difficulty * BitcoinConstants.ShareMultiplier, 3));

            if(share.IsBlockCandidate)
                poolStats.LastPoolBlockTime = now.UtcDateTime;

            context.Stats.ValidShares++;

            await UpdateVarDiffAsync(connection, false, ct);
        }

        catch(StratumException ex)
        {
            metrics.RecordShare(poolConfig.Id, false);

            context.Stats.InvalidShares++;
            PoolLog.ShareRejected(logger, connection.ConnectionId, ex.Message, context.UserAgent);

            ConsiderBan(connection, context, poolConfig.Banning);

            throw;
        }
    }

    private async Task OnSuggestDifficultyAsync(StratumConnection connection, TimestampedRequest tsRequest)
    {
        var request = tsRequest.Value;
        var context = connection.Context;

        await connection.RespondAsync(true, request.Id);

        try
        {
            double requestedDiff;
            if(request.Params is JsonElement je)
            {
                requestedDiff = je.ValueKind == JsonValueKind.Array
                    ? je[0].GetDouble()
                    : je.GetDouble();
            }
            else
            {
                requestedDiff = (double) Convert.ChangeType(request.Params, TypeCode.Double)!;
            }

            var poolEndpoint = poolConfig.Ports[connection.LocalEndpoint.Port];

            if(requestedDiff > poolEndpoint.Difficulty)
            {
                context.SetDifficulty(requestedDiff);
                await connection.NotifyAsync(BitcoinStratumMethods.SetDifficulty, new object[] { context.Difficulty });

                logger.LogInformation("[{ConnectionId}] Difficulty set to {Difficulty} as requested by miner", connection.ConnectionId, requestedDiff);
            }
        }

        catch(Exception ex)
        {
            logger.LogError(ex, "Unable to convert suggested difficulty {Params}", request.Params);
        }
    }

    private async Task OnConfigureMiningAsync(StratumConnection connection, TimestampedRequest tsRequest)
    {
        var request = tsRequest.Value;
        var context = connection.Context;

        var requestParams = request.ParamsAs<JsonElement[]>();
        var extensions = requestParams![0].Deserialize(MiningcoreJsonContext.Default.StringArray);
        var extensionParams = requestParams[1].Deserialize(MiningcoreJsonContext.Default.DictionaryStringJsonElement);
        var result = new Dictionary<string, object>();

        if(extensions != null)
        {
            foreach(var extension in extensions)
            {
                switch(extension)
                {
                    case BitcoinStratumExtensions.VersionRolling:
                        ConfigureVersionRolling(connection, context, extensionParams!, result);
                        break;

                    case BitcoinStratumExtensions.MinimumDiff:
                        ConfigureMinimumDiff(connection, context, extensionParams!, result);
                        break;
                }
            }
        }

        await connection.RespondAsync(result, request.Id);
    }

    private void ConfigureVersionRolling(StratumConnection connection, BitcoinWorkerContext context,
        IReadOnlyDictionary<string, JsonElement> extensionParams, Dictionary<string, object> result)
    {
        var requestedMask = BitcoinConstants.VersionRollingPoolMask;

        if(extensionParams.TryGetValue(BitcoinStratumExtensions.VersionRollingMask, out var requestedMaskValue))
            requestedMask = uint.Parse(requestedMaskValue.GetString()!, NumberStyles.HexNumber);

        context.VersionRollingMask = BitcoinConstants.VersionRollingPoolMask & requestedMask;

        result[BitcoinStratumExtensions.VersionRolling] = true;
        result[BitcoinStratumExtensions.VersionRollingMask] = context.VersionRollingMask.Value.ToStringHex8();

        logger.LogInformation("[{ConnectionId}] Using version-rolling mask {Mask}",
            connection.ConnectionId, result[BitcoinStratumExtensions.VersionRollingMask]);
    }

    private void ConfigureMinimumDiff(StratumConnection connection, BitcoinWorkerContext context,
        IReadOnlyDictionary<string, JsonElement> extensionParams, Dictionary<string, object> result)
    {
        var requestedDiff = extensionParams[BitcoinStratumExtensions.MinimumDiffValue].GetDouble();

        var poolEndpoint = poolConfig.Ports[connection.LocalEndpoint.Port];

        if(requestedDiff > poolEndpoint.Difficulty)
        {
            context.VarDiff = null;
            context.SetDifficulty(requestedDiff);

            logger.LogInformation("[{ConnectionId}] Difficulty set to {Difficulty} as requested by miner. VarDiff now disabled.",
                connection.ConnectionId, requestedDiff);

            result[BitcoinStratumExtensions.MinimumDiff] = true;
        }
    }

    private async Task OnNewJobAsync(object jobParams)
    {
        currentJobParams = jobParams;

        PoolLog.BroadcastingJob(logger, ((object[]) jobParams)[0]);

        await Guard(() => ForEachMinerAsync(async (connection, ct) =>
        {
            var context = connection.Context;

            if(context.ApplyPendingDifficulty())
                await connection.NotifyAsync(BitcoinStratumMethods.SetDifficulty, new object[] { context.Difficulty });

            await connection.NotifyAsync(BitcoinStratumMethods.MiningNotify, currentJobParams);
        }));
    }

    protected override async Task OnRequestAsync(StratumConnection connection,
        TimestampedRequest tsRequest, CancellationToken ct)
    {
        var request = tsRequest.Value;

        try
        {
            switch(request.Method)
            {
                case BitcoinStratumMethods.Subscribe:
                    await OnSubscribeAsync(connection, tsRequest);
                    break;

                case BitcoinStratumMethods.Authorize:
                    await OnAuthorizeAsync(connection, tsRequest, ct);
                    break;

                case BitcoinStratumMethods.SubmitShare:
                    await OnSubmitAsync(connection, tsRequest, ct);
                    break;

                case BitcoinStratumMethods.SuggestDifficulty:
                    await OnSuggestDifficultyAsync(connection, tsRequest);
                    break;

                case BitcoinStratumMethods.MiningConfigure:
                    await OnConfigureMiningAsync(connection, tsRequest);
                    break;

                case BitcoinStratumMethods.ExtraNonceSubscribe:
                    await connection.RespondAsync(true, request.Id);
                    break;

                case BitcoinStratumMethods.GetTransactions:
                    break;

                case BitcoinStratumMethods.MiningMultiVersion:
                    break;

                default:
                    if(logger.IsEnabled(LogLevel.Debug))
                        logger.LogDebug("[{ConnectionId}] Unsupported RPC request: {Request}",
                            connection.ConnectionId, JsonSerializer.Serialize(request, MiningcoreJsonContext.Default.JsonRpcRequest));

                    await connection.RespondErrorAsync(StratumError.Other, $"Unsupported request {request.Method}", request.Id);
                    break;
            }
        }

        catch(StratumException ex)
        {
            await connection.RespondErrorAsync(ex.Code, ex.Message, request.Id, false);
        }
    }

    #region API-Surface

    public PoolConfig Config => poolConfig;
    public PoolStats PoolStats => poolStats;
    public BlockchainStats NetworkStats => blockchainStats;
    public double ShareMultiplier => BitcoinConstants.ShareMultiplier;

    public void Configure(PoolConfig pc, ClusterConfig cc)
    {
        Contract.RequiresNonNull(pc);
        Contract.RequiresNonNull(cc);

        logger = loggerFactory.CreateLogger(pc.Id);
        poolConfig = pc;
        clusterConfig = cc;
    }

    public double HashrateFromShares(double shares, double interval)
    {
        return shares * BitcoinConstants.Pow2x32 / interval;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        Contract.RequiresNonNull(poolConfig);

        logger.LogInformation("Starting Pool ...");

        try
        {
            SetupBanManagement();

            await SetupJobManager(ct);
            await LoadStatsAsync(ct);

            blockchainStats = manager.BlockchainStats;

            LogPoolInfo();

            await RunStratum(ct);
        }

        catch(PoolStartupException)
        {
            throw;
        }

        catch(TaskCanceledException)
        {
            throw;
        }

        catch(Exception ex)
        {
            logger.LogError(ex, "Pool execution failed");
            throw;
        }
    }

    #endregion // API-Surface
}
