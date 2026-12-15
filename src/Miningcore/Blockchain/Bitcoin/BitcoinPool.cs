using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Miningcore.Banning;
using Miningcore.Configuration;
using Miningcore.Extensions;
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

namespace Miningcore.Blockchain.Bitcoin;

public partial class BitcoinPool : StratumServer
{
    public BitcoinPool(
        IServiceProvider serviceProvider,
        NpgsqlDataSource cf,
        StatsRepository statsRepo,
        TimeProvider clock,
        MetricsPublisher metrics,
        ShareRecorder shareRecorder,
        ClusterConfig clusterConfig,
        ILoggerFactory loggerFactory) :
        base(serviceProvider, metrics, clock)
    {
        Contract.RequiresNonNull(cf);
        Contract.RequiresNonNull(statsRepo);
        Contract.RequiresNonNull(shareRecorder);
        Contract.RequiresNonNull(clusterConfig);
        Contract.RequiresNonNull(clusterConfig.Pool);
        Contract.RequiresNonNull(loggerFactory);

        this.cf = cf;
        this.statsRepo = statsRepo;
        this.shareRecorder = shareRecorder;
        this.clusterConfig = clusterConfig;
        poolConfig = clusterConfig.Pool;
        logger = loggerFactory.CreateLogger<BitcoinPool>();
    }

    private readonly NpgsqlDataSource cf;
    private readonly StatsRepository statsRepo;
    private readonly ShareRecorder shareRecorder;

    private PoolStats poolStats = new();
    private BlockchainStats blockchainStats = new();
    private BitcoinJobManager manager = null!;
    private BitcoinJobManager.JobBroadcast? currentJob;

    private static readonly TimeSpan maxShareAge = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan loginFailureBanTimeout = TimeSpan.FromSeconds(10);
    private const string PasswordControlVarsSeparator = ";";

    [GeneratedRegex(@";?d=(\d*(\.\d+)?)", RegexOptions.CultureInvariant)]
    private static partial Regex StaticDiffRegex();

    private static double? GetStaticDiffFromPassparts(string[]? parts)
    {
        if(parts == null || parts.Length == 0)
            return null;

        foreach(var part in parts)
        {
            var m = StaticDiffRegex().Match(part);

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

    protected override void OnConnect(StratumConnection connection, IPEndPoint portItem1)
    {
        var context = new BitcoinWorkerContext();
        var poolEndpoint = poolConfig.Ports[portItem1.Port];
        var varDiff = poolEndpoint.VarDiff;

        context.Init(poolEndpoint.Difficulty, varDiff, clock);
        connection.SetContext(context);
    }

    private async Task UpdateVarDiffAsync(StratumConnection connection, bool idle, CancellationToken ct)
    {
        var context = connection.Context;

        if(context.VarDiff != null)
        {
            if(logger.IsEnabled(LogLevel.Debug))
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
                    await connection.SendSetDifficultyAsync(context.Difficulty);

                    var job = Volatile.Read(ref currentJob);
                    if(job != null)
                        connection.TrySendPreEncoded(job.NotifyBytes);
                }
            }
        }
    }

    private async Task RunConnectionMaintenanceAsync(bool varDiffEnabled, TimeSpan varDiffSweepInterval, CancellationToken ct)
    {
        var sweepInterval = TimeSpan.FromSeconds(5);
        var lastVarDiffSweep = clock.GetUtcNow().UtcDateTime;
        var sendTimeoutTicks = (long) (StratumConnection.SendTimeout.TotalSeconds * Stopwatch.Frequency);

        await Guard(async () =>
        {
            using var timer = new PeriodicTimer(sweepInterval);

            while(await timer.WaitForNextTickAsync(ct))
            {
                var nowUtc = clock.GetUtcNow().UtcDateTime;
                var nowTs = Stopwatch.GetTimestamp();
                var runVarDiff = varDiffEnabled && (nowUtc - lastVarDiffSweep) >= varDiffSweepInterval;
                if(runVarDiff)
                    lastVarDiffSweep = nowUtc;

                SweepConnections(conn =>
                {
                    if(conn.IsSendStalled(nowTs, sendTimeoutTicks))
                    {
                        logger.LogWarning("[{ConnectionId}] Disconnecting stalled outbound connection", conn.ConnectionId);
                        return true;
                    }

                    if(!conn.LastReceive.HasValue && (nowUtc - conn.Context.Created).TotalSeconds > 10)
                    {
                        logger.LogInformation("[{ConnectionId}] Booting zombie-worker (post-connect silence)", conn.ConnectionId);
                        return true;
                    }

                    if(!conn.Context.IsAuthorized)
                        return false;

                    if(poolConfig.ClientConnectionTimeout > 0 &&
                       (nowUtc - conn.Context.LastActivity).TotalSeconds > poolConfig.ClientConnectionTimeout)
                    {
                        logger.LogInformation("[{ConnectionId}] Booting zombie-worker (idle-timeout exceeded)", conn.ConnectionId);
                        return true;
                    }

                    if(runVarDiff && conn.Context.VarDiff != null &&
                       poolConfig.Ports.TryGetValue(conn.LocalEndpoint.Port, out var pep) &&
                       pep.VarDiff != null)
                    {
                        var newDiff = VarDiffManager.IdleUpdate(conn.Context, pep.VarDiff, clock);
                        if(newDiff != null)
                        {
                            logger.LogInformation("[{ConnectionId}] VarDiff update to {Difficulty} [IDLE]",
                                conn.ConnectionId, Math.Round(newDiff.Value, 3));
                            conn.Context.EnqueueNewDifficulty(newDiff.Value);
                        }
                    }

                    return false;
                });
            }
        }, ex =>
        {
            if(ex is not OperationCanceledException)
                logger.LogError(ex, "Unhandled error in connection maintenance sweep");
        });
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

            var stats = await cf.Run(con => statsRepo.GetLastPoolStatsAsync(con, ct), ct);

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
                if(banManager != null &&
                   poolConfig.Banning?.Enabled == true &&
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
        var varDiffSweepInterval = TimeSpan.FromSeconds(Math.Max(1, poolConfig.VardiffIdleSweepInterval ?? 30));

        await Task.WhenAll(
            base.RunAsync(ct, ipEndpoints),
            RunConnectionMaintenanceAsync(varDiffEnabled, varDiffSweepInterval, ct));
    }

    private static StratumEndpoint PoolEndpoint2IPEndpoint(int port, PoolEndpoint pep)
    {
        var listenAddress = IPAddress.Parse("127.0.0.1");
        if(!string.IsNullOrEmpty(pep.ListenAddress))
            listenAddress = pep.ListenAddress != "*" ? IPAddress.Parse(pep.ListenAddress) : IPAddress.Any;

        var trustedProxies = pep.TcpProxyProtocol?.ProxyAddresses is { Length: > 0 } configured
            ? [.. configured.Select(IPAddress.Parse)]
            : null as IPAddress[];

        return new StratumEndpoint(new IPEndPoint(listenAddress, port), pep, trustedProxies);
    }

    private void LogPoolInfo()
    {
        logger.LogInformation("Pool Online");

        var msg = $@"

Coin Type:              {BitcoinConstants.CoinSymbol}
Network Connected:      {blockchainStats.NetworkType}
Current Block Height:   {blockchainStats.BlockHeight}
Current Connect Peers:  {blockchainStats.ConnectedPeers}
Network Difficulty:     {(blockchainStats.NetworkDifficulty > 1000 ? FormatUtil.FormatQuantity(blockchainStats.NetworkDifficulty) : blockchainStats.NetworkDifficulty)}
Network Hash Rate:      {FormatUtil.FormatHashrate(blockchainStats.NetworkHashrate)}
Stratum Port(s):        {(poolConfig.Ports?.Count > 0 ? string.Join(", ", poolConfig.Ports.Keys) : string.Empty)}
Pool Fee:               {(poolConfig.RewardRecipients?.Length > 0 ? poolConfig.RewardRecipients.Where(x => x.Type != "dev").Sum(x => x.Percentage) : 0)}%
";

        logger.LogInformation("{PoolInfo}", msg);
    }

    private async Task SetupJobManager(CancellationToken ct)
    {
        manager = ActivatorUtilities.CreateInstance<BitcoinJobManager>(serviceProvider,
            new BitcoinExtraNonceProvider(clusterConfig.InstanceId, logger));

        manager.Configure(poolConfig, clusterConfig);

        await manager.StartAsync(ct);

        var initialJob = await manager.Jobs.ReadAsync(ct);
        Volatile.Write(ref currentJob, initialJob);

        _ = Task.Run(async () =>
        {
            try
            {
                await foreach(var job in manager.Jobs.ReadAllAsync(ct))
                {
                    Guard(() => OnNewJob(job),
                        ex => logger.LogDebug("{Method}: {Message}", nameof(OnNewJob), ex.Message));
                }
            }
            catch(OperationCanceledException)
            {
                // Pool shutting down
            }
            catch(Exception ex)
            {
                logger.LogDebug(ex, nameof(OnNewJob));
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

        await connection.SendSetDifficultyAsync(context.Difficulty);

        var job = Volatile.Read(ref currentJob);
        if(job != null && !connection.TrySendPreEncoded(job.NotifyBytes))
            throw new IOException("Sendqueue stalled");
    }

    private async Task OnAuthorizeAsync(StratumConnection connection, TimestampedRequest tsRequest)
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

        context.IsAuthorized = !string.IsNullOrEmpty(minerName) && manager.ValidateAddress(minerName);
        context.Miner = minerName ?? string.Empty;
        context.Worker = workerName;

        if(context.IsAuthorized)
        {
            await connection.RespondTrueAsync(request.Id);

            logger.LogInformation("[{ConnectionId}] Authorized worker {Worker}", connection.ConnectionId, workerValue);

            var staticDiff = GetStaticDiffFromPassparts(passParts);

            if(staticDiff.HasValue &&
               (context.VarDiff != null && staticDiff.Value >= context.VarDiff.Config.MinDiff ||
                   context.VarDiff == null && staticDiff.Value > context.Difficulty))
            {
                context.VarDiff = null;
                context.SetDifficulty(staticDiff.Value);

                logger.LogInformation("[{ConnectionId}] Setting static difficulty of {Difficulty}", connection.ConnectionId, staticDiff.Value);

                await connection.SendSetDifficultyAsync(context.Difficulty);
            }
        }

        else
        {
            await connection.RespondErrorAsync(StratumError.UnauthorizedWorker, "Authorization failed", request.Id, context.IsAuthorized);

            if(banManager != null && clusterConfig?.Banning?.BanOnLoginFailure is null or true)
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
            await connection.RespondTrueAsync(request.Id);

            await shareRecorder.RecordShareAsync(share, ct);

            metrics.RecordShare(true);

            if(logger.IsEnabled(LogLevel.Information))
                PoolLog.ShareAccepted(logger, connection.ConnectionId, Math.Round(share.Difficulty * BitcoinConstants.ShareMultiplier, 3));

            if(share.IsBlockCandidate)
                poolStats.LastPoolBlockTime = now.UtcDateTime;

            context.Stats.ValidShares++;

            await UpdateVarDiffAsync(connection, false, ct);
        }

        catch(StratumException ex)
        {
            metrics.RecordShare(false);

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

        await connection.RespondTrueAsync(request.Id);

        try
        {
            double requestedDiff;
            if(request.Params is JsonElement je)
            {
                if(je.ValueKind == JsonValueKind.Array)
                {
                    if(je.GetArrayLength() == 0 || !je[0].TryGetDouble(out requestedDiff))
                        return;
                }
                else if(!je.TryGetDouble(out requestedDiff))
                {
                    return;
                }
            }
            else if(request.Params != null)
            {
                requestedDiff = Convert.ToDouble(request.Params, CultureInfo.InvariantCulture);
            }
            else
            {
                return;
            }

            if(double.IsNaN(requestedDiff) || double.IsInfinity(requestedDiff))
                return;

            var poolEndpoint = poolConfig.Ports[connection.LocalEndpoint.Port];

            if(requestedDiff > poolEndpoint.Difficulty)
            {
                context.SetDifficulty(requestedDiff);
                await connection.SendSetDifficultyAsync(context.Difficulty);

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
        if(requestParams is not { Length: >= 2 } || requestParams[0].ValueKind != JsonValueKind.Array)
            throw new StratumException(StratumError.Other, "invalid mining.configure params");

        var extensions = requestParams[0].Deserialize(MiningcoreJsonContext.Default.StringArray);
        var extensionParams = requestParams[1].ValueKind == JsonValueKind.Object
            ? requestParams[1].Deserialize(MiningcoreJsonContext.Default.DictionaryStringJsonElement)
            : null;
        var result = new Dictionary<string, object>();

        if(extensions != null)
        {
            foreach(var extension in extensions)
            {
                switch(extension)
                {
                    case BitcoinStratumExtensions.VersionRolling:
                        ConfigureVersionRolling(connection, context, extensionParams, result);
                        break;

                    case BitcoinStratumExtensions.MinimumDiff:
                        ConfigureMinimumDiff(connection, context, extensionParams, result);
                        break;
                }
            }
        }

        await connection.RespondAsync(result, request.Id);
    }

    private void ConfigureVersionRolling(StratumConnection connection, BitcoinWorkerContext context,
        Dictionary<string, JsonElement>? extensionParams, Dictionary<string, object> result)
    {
        var requestedMask = BitcoinConstants.VersionRollingPoolMask;

        if(extensionParams != null &&
           extensionParams.TryGetValue(BitcoinStratumExtensions.VersionRollingMask, out var requestedMaskValue))
        {
            if(requestedMaskValue.ValueKind != JsonValueKind.String ||
               !uint.TryParse(requestedMaskValue.GetString(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out requestedMask))
            {
                throw new StratumException(StratumError.Other, "invalid version-rolling.mask");
            }
        }

        context.VersionRollingMask = BitcoinConstants.VersionRollingPoolMask & requestedMask;

        result[BitcoinStratumExtensions.VersionRolling] = true;
        result[BitcoinStratumExtensions.VersionRollingMask] = context.VersionRollingMask.Value.ToStringHex8();

        logger.LogInformation("[{ConnectionId}] Using version-rolling mask {Mask}",
            connection.ConnectionId, result[BitcoinStratumExtensions.VersionRollingMask]);
    }

    private void ConfigureMinimumDiff(StratumConnection connection, BitcoinWorkerContext context,
        Dictionary<string, JsonElement>? extensionParams, Dictionary<string, object> result)
    {
        if(extensionParams == null ||
           !extensionParams.TryGetValue(BitcoinStratumExtensions.MinimumDiffValue, out var valueElement) ||
           !valueElement.TryGetDouble(out var requestedDiff) ||
           double.IsNaN(requestedDiff) ||
           double.IsInfinity(requestedDiff))
        {
            throw new StratumException(StratumError.Other, "invalid minimum-difficulty.value");
        }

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

    private void OnNewJob(BitcoinJobManager.JobBroadcast job)
    {
        Volatile.Write(ref currentJob, job);

        var startTs = Stopwatch.GetTimestamp();
        PoolLog.BroadcastingJob(logger, job.JobId);

        BroadcastPreEncoded(job.NotifyBytes, static conn =>
        {
            var context = conn.Context;
            if(context.ApplyPendingDifficulty())
                conn.TrySendSetDifficulty(context.Difficulty);
        });

        var elapsed = Stopwatch.GetElapsedTime(startTs);
        metrics.RecordJobBroadcast(elapsed);
        PoolLog.JobBroadcastCompleted(logger, job.JobId, ConnectionCount, elapsed.TotalMilliseconds);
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
                    await OnAuthorizeAsync(connection, tsRequest);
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
                    await connection.RespondTrueAsync(request.Id);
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
    public bool IsReady => Volatile.Read(ref currentJob) != null;
    internal BitcoinNetwork Network => manager?.Network ?? BitcoinNetwork.Main;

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
