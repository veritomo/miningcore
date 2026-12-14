using System.Globalization;
using System.Net;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IO;
using Miningcore.Banning;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.JsonRpc;
using Miningcore.Mapping;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Notifications.Messages;
using Miningcore.Persistence;
using Miningcore.Persistence.Repositories;
using Miningcore.Stratum;
using Miningcore.Time;
using Miningcore.Util;
using Miningcore.VarDiff;
using NLog;
using Contract = Miningcore.Contracts.Contract;
using static Miningcore.Util.ActionUtils;

// ReSharper disable InconsistentlySynchronizedField

namespace Miningcore.Blockchain.Bitcoin;

public class BitcoinPool : StratumServer
{
    public BitcoinPool(
        IServiceProvider serviceProvider,
        JsonSerializerOptions serializerOptions,
        IConnectionFactory cf,
        IStatsRepository statsRepo,
        IMasterClock clock,
        IMessageBus messageBus,
        RecyclableMemoryStreamManager rmsm) :
        base(serviceProvider, messageBus, rmsm, clock)
    {
        Contract.RequiresNonNull(serializerOptions);
        Contract.RequiresNonNull(cf);
        Contract.RequiresNonNull(statsRepo);

        this.serializerOptions = serializerOptions;
        this.cf = cf;
        this.statsRepo = statsRepo;
    }

    private readonly JsonSerializerOptions serializerOptions;
    private readonly IConnectionFactory cf;
    private readonly IStatsRepository statsRepo;
    private readonly CompositeDisposable disposables = new();

    private PoolStats poolStats = new();
    private BlockchainStats blockchainStats;
    private BitcoinJobManager manager;
    private object currentJobParams;

    private static readonly TimeSpan maxShareAge = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan loginFailureBanTimeout = TimeSpan.FromSeconds(10);
    private static readonly Regex regexStaticDiff = new(@";?d=(\d*(\.\d+)?)", RegexOptions.Compiled);
    private const string PasswordControlVarsSeparator = ";";

    private static double? GetStaticDiffFromPassparts(string[] parts)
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
        Observable.Timer(clock.Now.AddSeconds(10))
            .TakeUntil(connection.Terminated)
            .Where(_ => connection.IsAlive)
            .Subscribe(_ =>
            {
                try
                {
                    if(connection.LastReceive == null)
                    {
                        logger.Info(() => $"[{connection.ConnectionId}] Booting zombie-worker (post-connect silence)");

                        Disconnect(connection);
                    }
                }

                catch(Exception ex)
                {
                    logger.Error(ex);
                }
            }, ex =>
            {
                logger.Error(ex, nameof(EnsureNoZombieClient));
            });
    }

    private async Task UpdateVarDiffAsync(StratumConnection connection, bool idle, CancellationToken ct)
    {
        var context = connection.Context;

        if(context.VarDiff != null)
        {
            logger.Debug(() => $"[{connection.ConnectionId}] Updating VarDiff{(idle ? " [IDLE]" : "")}");

            var poolEndpoint = poolConfig.Ports[connection.LocalEndpoint.Port];

            var newDiff = !idle ?
                VarDiffManager.Update(context, poolEndpoint.VarDiff, clock) :
                VarDiffManager.IdleUpdate(context, poolEndpoint.VarDiff, clock);

            if(newDiff != null)
            {
                logger.Info(() => $"[{connection.ConnectionId}] VarDiff update to {Math.Round(newDiff.Value, 3)}{(idle ? " [IDLE]" : "")}");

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
                logger.Debug(() => "Vardiff Idle Update pass begins");

                await Guard(() => ForEachMinerAsync(async (connection, _ct) =>
                {
                    await Guard(() => UpdateVarDiffAsync(connection, true, _ct),
                        ex => logger.Error(() => $"[{connection.ConnectionId}] Error updating vardiff: {ex.Message}"));
                }, ct));

                logger.Debug(() => "Vardiff Idle Update pass ends");
            }
        }, ex =>
        {
            if(ex is not OperationCanceledException)
                logger.Error(ex);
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
                logger.Error(() => $"[{connection.ConnectionId}] {LogUtil.DotTerminate(ex.Message)} Closing connection ...");

                Disconnect(connection);
            }
        });
    }

    private void ZombieCheck(StratumConnection connection)
    {
        if(poolConfig.ClientConnectionTimeout > 0)
        {
            var lastActivityAgo = clock.Now - connection.Context.LastActivity;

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
            logger.Debug(() => "Loading pool stats");

            var stats = await cf.Run(con => statsRepo.GetLastPoolStatsAsync(con, poolConfig.Id, ct));

            if(stats != null)
            {
                poolStats = ModelMapper.ToMiningPoolStats(stats);
                blockchainStats = ModelMapper.ToBlockchainStats(stats);
            }
        }

        catch(Exception ex)
        {
            logger.Warn(ex, () => "Unable to load pool stats");
        }
    }

    private void ConsiderBan(StratumConnection connection, BitcoinWorkerContext context, PoolShareBasedBanningConfig config)
    {
        var totalShares = context.Stats.ValidShares + context.Stats.InvalidShares;

        if(totalShares > config.CheckThreshold)
        {
            var ratioBad = (double) context.Stats.InvalidShares / totalShares;

            if(ratioBad < config.InvalidPercent / 100.0)
            {
                // reset stats
                context.Stats.ValidShares = 0;
                context.Stats.InvalidShares = 0;
            }

            else
            {
                if(poolConfig.Banning?.Enabled == true &&
                   (clusterConfig.Banning?.BanOnInvalidShares.HasValue == false ||
                       clusterConfig.Banning?.BanOnInvalidShares == true))
                {
                    logger.Info(() => $"[{connection.ConnectionId}] Banning worker for {config.Time} sec: {Math.Floor(ratioBad * 100)}% of the last {totalShares} shares were invalid");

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
        logger.Info(() => "Pool Online");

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

        logger.Info(() => msg);
    }

    private async Task SetupJobManager(CancellationToken ct)
    {
        manager = ActivatorUtilities.CreateInstance<BitcoinJobManager>(serviceProvider,
            new BitcoinExtraNonceProvider(poolConfig.Id, clusterConfig.InstanceId));

        manager.Configure(poolConfig, clusterConfig);

        await manager.StartAsync(ct);

        disposables.Add(manager.Jobs
            .Select(job => Observable.FromAsync(() =>
                Guard(() => OnNewJobAsync(job),
                    ex => logger.Debug(() => $"{nameof(OnNewJobAsync)}: {ex.Message}"))))
            .Concat()
            .Subscribe(_ => { }, ex =>
            {
                logger.Debug(ex, nameof(OnNewJobAsync));
            }));

        // start with initial blocktemplate
        await manager.Jobs.Take(1).ToTask(ct);
    }

    private async Task OnSubscribeAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest)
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

        // setup worker context
        context.IsSubscribed = true;
        context.UserAgent = requestParams.FirstOrDefault()?.Trim();

        // send initial update
        await connection.NotifyAsync(BitcoinStratumMethods.SetDifficulty, new object[] { context.Difficulty });
        await connection.NotifyAsync(BitcoinStratumMethods.MiningNotify, currentJobParams);
    }

    private async Task OnAuthorizeAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        var request = tsRequest.Value;

        if(request.Id == null)
            throw new StratumException(StratumError.MinusOne, "missing request id");

        var context = connection.Context;
        var requestParams = request.ParamsAs<string[]>();
        var workerValue = requestParams?.Length > 0 ? requestParams[0] : null;
        var password = requestParams?.Length > 1 ? requestParams[1] : null;
        var passParts = password?.Split(PasswordControlVarsSeparator);

        // extract worker/miner
        var split = workerValue?.Split('.');
        var minerName = split?.FirstOrDefault()?.Trim();
        var workerName = split?.Skip(1).FirstOrDefault()?.Trim() ?? string.Empty;

        // assumes that minerName is an address
        context.IsAuthorized = await manager.ValidateAddressAsync(minerName, ct);
        context.Miner = minerName;
        context.Worker = workerName;

        if(context.IsAuthorized)
        {
            // respond
            await connection.RespondAsync(context.IsAuthorized, request.Id);

            // log association
            logger.Info(() => $"[{connection.ConnectionId}] Authorized worker {workerValue}");

            // extract control vars from password
            var staticDiff = GetStaticDiffFromPassparts(passParts);

            // Static diff
            if(staticDiff.HasValue &&
               (context.VarDiff != null && staticDiff.Value >= context.VarDiff.Config.MinDiff ||
                   context.VarDiff == null && staticDiff.Value > context.Difficulty))
            {
                context.VarDiff = null; // disable vardiff
                context.SetDifficulty(staticDiff.Value);

                logger.Info(() => $"[{connection.ConnectionId}] Setting static difficulty of {staticDiff.Value}");

                await connection.NotifyAsync(BitcoinStratumMethods.SetDifficulty, new object[] { context.Difficulty });
            }
        }

        else
        {
            await connection.RespondErrorAsync(StratumError.UnauthorizedWorker, "Authorization failed", request.Id, context.IsAuthorized);

            if(clusterConfig?.Banning?.BanOnLoginFailure is null or true)
            {
                // issue short-time ban if unauthorized to prevent DDos on daemon (validateaddress RPC)
                logger.Info(() => $"[{connection.ConnectionId}] Banning unauthorized worker {minerName} for {loginFailureBanTimeout.TotalSeconds} sec");

                banManager.Ban(connection.RemoteEndpoint.Address, loginFailureBanTimeout);

                Disconnect(connection);
            }
        }
    }

    private async Task OnSubmitAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
    {
        var request = tsRequest.Value;
        var context = connection.Context;

        try
        {
            if(request.Id == null)
                throw new StratumException(StratumError.MinusOne, "missing request id");

            // check age of submission (aged submissions are usually caused by high server load)
            var requestAge = clock.Now - tsRequest.Timestamp.UtcDateTime;

            if(requestAge > maxShareAge)
            {
                logger.Warn(() => $"[{connection.ConnectionId}] Dropping stale share submission request (server overloaded?)");
                return;
            }

            // check worker state
            context.LastActivity = clock.Now;

            // validate worker
            if(!context.IsAuthorized)
                throw new StratumException(StratumError.UnauthorizedWorker, "unauthorized worker");
            else if(!context.IsSubscribed)
                throw new StratumException(StratumError.NotSubscribed, "not subscribed");

            var requestParams = request.ParamsAs<string[]>();

            // submit
            var share = await manager.SubmitShareAsync(connection, requestParams, ct);
            await connection.RespondAsync(true, request.Id);

            // publish
            messageBus.SendMessage(new StratumShare(connection, share));

            // telemetry
            PublishTelemetry(TelemetryCategory.Share, clock.Now - tsRequest.Timestamp.UtcDateTime, true);

            logger.Info(() => $"[{connection.ConnectionId}] Share accepted: D={Math.Round(share.Difficulty * BitcoinConstants.ShareMultiplier, 3)}");

            // update pool stats
            if(share.IsBlockCandidate)
                poolStats.LastPoolBlockTime = clock.Now;

            // update client stats
            context.Stats.ValidShares++;

            await UpdateVarDiffAsync(connection, false, ct);
        }

        catch(StratumException ex)
        {
            // telemetry
            PublishTelemetry(TelemetryCategory.Share, clock.Now - tsRequest.Timestamp.UtcDateTime, false);

            // update client stats
            context.Stats.InvalidShares++;
            logger.Info(() => $"[{connection.ConnectionId}] Share rejected: {ex.Message} [{context.UserAgent}]");

            // banning
            ConsiderBan(connection, context, poolConfig.Banning);

            throw;
        }
    }

    private async Task OnSuggestDifficultyAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest)
    {
        var request = tsRequest.Value;
        var context = connection.Context;

        // acknowledge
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

            // client may suggest higher-than-base difficulty, but not a lower one
            var poolEndpoint = poolConfig.Ports[connection.LocalEndpoint.Port];

            if(requestedDiff > poolEndpoint.Difficulty)
            {
                context.SetDifficulty(requestedDiff);
                await connection.NotifyAsync(BitcoinStratumMethods.SetDifficulty, new object[] { context.Difficulty });

                logger.Info(() => $"[{connection.ConnectionId}] Difficulty set to {requestedDiff} as requested by miner");
            }
        }

        catch(Exception ex)
        {
            logger.Error(ex, () => $"Unable to convert suggested difficulty {request.Params}");
        }
    }

    private async Task OnConfigureMiningAsync(StratumConnection connection, Timestamped<JsonRpcRequest> tsRequest)
    {
        var request = tsRequest.Value;
        var context = connection.Context;

        var requestParams = request.ParamsAs<JsonElement[]>();
        var extensions = requestParams![0].Deserialize<string[]>(serializerOptions);
        var extensionParams = requestParams[1].Deserialize<Dictionary<string, JsonElement>>(serializerOptions);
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

        // Compute effective mask
        context.VersionRollingMask = BitcoinConstants.VersionRollingPoolMask & requestedMask;

        // enabled
        result[BitcoinStratumExtensions.VersionRolling] = true;
        result[BitcoinStratumExtensions.VersionRollingMask] = context.VersionRollingMask.Value.ToStringHex8();

        logger.Info(() => $"[{connection.ConnectionId}] Using version-rolling mask {result[BitcoinStratumExtensions.VersionRollingMask]}");
    }

    private void ConfigureMinimumDiff(StratumConnection connection, BitcoinWorkerContext context,
        IReadOnlyDictionary<string, JsonElement> extensionParams, Dictionary<string, object> result)
    {
        var requestedDiff = extensionParams[BitcoinStratumExtensions.MinimumDiffValue].GetDouble();

        // client may suggest higher-than-base difficulty, but not a lower one
        var poolEndpoint = poolConfig.Ports[connection.LocalEndpoint.Port];

        if(requestedDiff > poolEndpoint.Difficulty)
        {
            context.VarDiff = null; // disable vardiff
            context.SetDifficulty(requestedDiff);

            logger.Info(() => $"[{connection.ConnectionId}] Difficulty set to {requestedDiff} as requested by miner. VarDiff now disabled.");

            // enabled
            result[BitcoinStratumExtensions.MinimumDiff] = true;
        }
    }

    private async Task OnNewJobAsync(object jobParams)
    {
        currentJobParams = jobParams;

        logger.Info(() => $"Broadcasting job {((object[]) jobParams)[0]}");

        await Guard(() => ForEachMinerAsync(async (connection, ct) =>
        {
            var context = connection.Context;

            // varDiff: if the client has a pending difficulty change, apply it now
            if(context.ApplyPendingDifficulty())
                await connection.NotifyAsync(BitcoinStratumMethods.SetDifficulty, new object[] { context.Difficulty });

            // send job
            await connection.NotifyAsync(BitcoinStratumMethods.MiningNotify, currentJobParams);
        }));
    }

    protected override async Task OnRequestAsync(StratumConnection connection,
        Timestamped<JsonRpcRequest> tsRequest, CancellationToken ct)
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
                    // ignored
                    break;

                case BitcoinStratumMethods.MiningMultiVersion:
                    // ignored
                    break;

                default:
                    logger.Debug(() => $"[{connection.ConnectionId}] Unsupported RPC request: {JsonSerializer.Serialize(request, serializerOptions)}");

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

        logger = LogUtil.GetPoolScopedLogger(typeof(BitcoinPool), pc);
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

        logger.Info(() => "Starting Pool ...");

        try
        {
            SetupBanManagement();

            await SetupJobManager(ct);
            await LoadStatsAsync(ct);

            blockchainStats = manager.BlockchainStats;

            LogPoolInfo();

            messageBus.NotifyPoolStatus(this, PoolStatus.Online);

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
            logger.Error(ex);
            throw;
        }
    }

    #endregion // API-Surface
}
