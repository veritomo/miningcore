using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Miningcore.Blockchain.Bitcoin.DaemonResponses;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Mining;
using Miningcore.Notifications;
using Miningcore.Rpc;
using Miningcore.Serialization;
using Miningcore.Stratum;
using Miningcore.Util;
using Contract = Miningcore.Contracts.Contract;
using static Miningcore.Util.ActionUtils;

namespace Miningcore.Blockchain.Bitcoin;

public class BitcoinJobManager
{
    public BitcoinJobManager(
        TimeProvider clock,
        MetricsPublisher metrics,
        ILoggerFactory loggerFactory,
        BitcoinExtraNonceProvider extraNonceProvider)
    {
        Contract.RequiresNonNull(clock);
        Contract.RequiresNonNull(metrics);
        Contract.RequiresNonNull(loggerFactory);
        Contract.RequiresNonNull(extraNonceProvider);

        this.clock = clock;
        this.metrics = metrics;
        this.loggerFactory = loggerFactory;
        this.extraNonceProvider = extraNonceProvider;
    }

    private readonly TimeProvider clock;
    private readonly MetricsPublisher metrics;
    private readonly ILoggerFactory loggerFactory;
    private readonly BitcoinExtraNonceProvider extraNonceProvider;
    private readonly Lock jobWriteLock = new();
    private BitcoinJob[] activeJobs = [];

    private readonly Channel<JobBroadcast> jobChannel = Channel.CreateBounded<JobBroadcast>(new BoundedChannelOptions(16)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true
    });

    private readonly Channel<bool> blockFoundSignal = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropOldest
    });

    private ClusterConfig clusterConfig = null!;
    private PoolConfig poolConfig = null!;
    private ILogger logger = null!;
    private RpcClient[] rpcClients = [];
    private RpcClient PrimaryRpc => rpcClients[0];
    private BitcoinJob? currentJob;
    private int jobId;
    private int maxActiveJobs = 16;
    private bool hasInitialBlockTemplate;
    private bool hasSubmitBlockMethod;
    private bool coinbaseValidated;
    private TimeSpan jobRebroadcastTimeout;
    private BitcoinNetwork network;
    private byte[] poolScriptPubKey = null!;

    protected record SubmitResult(bool Accepted, string? CoinbaseTx);
    public sealed record GbtRulesRequest(string[] Rules);
    public sealed record GbtLongPollRequest(string[] Rules, [property: JsonPropertyName("longpollid")] string LongPollId);
    public sealed record GbtSubmitRequest(string Mode, string Data);
    public sealed record JobBroadcast(string JobId, bool IsNewBlock, ReadOnlyMemory<byte> NotifyBytes, object[] JobParams);

    private static object[] GetBlockTemplateParams()
    {
        return
        [
            new GbtRulesRequest(["segwit"])
        ];
    }

    private string NextJobId()
    {
        var value = Interlocked.Increment(ref jobId) & 0x7fffffff;
        return value.ToStringHex8();
    }

    private void OnBlockFound()
    {
        blockFoundSignal.Writer.TryWrite(true);
    }

    private async Task<RpcResponse<BlockTemplate>> GetBlockTemplateAsync(CancellationToken ct)
    {
        var args = poolConfig.GBTArgs ?? (object) GetBlockTemplateParams();
        RpcResponse<BlockTemplate> lastResponse = default!;

        foreach(var client in rpcClients)
        {
            lastResponse = await client.ExecuteAsync<BlockTemplate>(logger,
                BitcoinCommands.GetBlockTemplate, ct, args);

            if(lastResponse.Error == null && lastResponse.Response != null)
                return lastResponse;
        }

        return lastResponse;
    }

    private static RpcResponse<BlockTemplate> GetBlockTemplateFromJson(string json)
    {
        var result = JsonSerializer.Deserialize(json, MiningcoreJsonContext.Default.JsonRpcResponse);

        return new RpcResponse<BlockTemplate>(result!.ResultAs<BlockTemplate>()!);
    }

    private async Task<(bool IsNew, bool Force)> UpdateJob(bool forceUpdate, string? via = null, string? json = null, CancellationToken ct = default)
    {
        try
        {
            var response = string.IsNullOrEmpty(json) ?
                await GetBlockTemplateAsync(ct) :
                GetBlockTemplateFromJson(json);

            if(response.Error != null)
            {
                logger.LogWarning("Unable to update job. Daemon responded with: {Message} Code {Code}",
                    response.Error.Message, response.Error.Code);
                return (false, forceUpdate);
            }

            var blockTemplate = response.Response;
            if(blockTemplate == null)
                return (false, forceUpdate);

            return await ProcessBlockTemplateAsync(blockTemplate, forceUpdate, via, validateSampleCoinbase: string.IsNullOrEmpty(json), ct);
        }

        catch(OperationCanceledException)
        {
            // ignored
        }

        catch(PoolStartupException)
        {
            throw;
        }

        catch(Exception ex)
        {
            logger.LogError(ex, "Error during {Method}", nameof(UpdateJob));
        }

        return (false, forceUpdate);
    }

    private async Task<(bool IsNew, bool Force)> ProcessBlockTemplateAsync(
        BlockTemplate blockTemplate,
        bool forceUpdate,
        string? via,
        bool validateSampleCoinbase,
        CancellationToken ct)
    {
        var prev = Volatile.Read(ref currentJob);
        if(prev != null && blockTemplate.Height < prev.BlockTemplate.Height)
            return (false, forceUpdate);

        var candidateIsNew = prev == null ||
            prev.BlockTemplate.PreviousBlockhash != blockTemplate.PreviousBlockhash ||
            blockTemplate.Height > prev.BlockTemplate.Height;

        if(!candidateIsNew && !forceUpdate)
            return (false, forceUpdate);

        var job = new BitcoinJob();
        job.Init(blockTemplate, NextJobId(), poolConfig, clusterConfig, clock, poolScriptPubKey);

        if(validateSampleCoinbase && !Volatile.Read(ref coinbaseValidated))
        {
            var sampleCoinbaseHex = job.BuildSampleCoinbaseHex();
            var decodeResponse = await PrimaryRpc.ExecuteAsync<JsonElement?>(logger,
                BitcoinCommands.DecodeRawTransaction, ct, new[] { sampleCoinbaseHex });

            if(decodeResponse.Error != null)
            {
                logger.LogCritical("Startup coinbase failed decoderawtransaction self-check: {Message} (Code {Code})",
                    decodeResponse.Error.Message, decodeResponse.Error.Code);
                throw new PoolStartupException(
                    $"Coinbase failed decoderawtransaction self-check: {decodeResponse.Error.Message}");
            }

            Volatile.Write(ref coinbaseValidated, true);
            logger.LogInformation("Startup coinbase transaction verified via decoderawtransaction");
        }

        bool isNew;
        lock(jobWriteLock)
        {
            var cur = currentJob;
            if(cur != null && blockTemplate.Height < cur.BlockTemplate.Height)
                return (false, forceUpdate);

            isNew = cur == null ||
                cur.BlockTemplate.PreviousBlockhash != blockTemplate.PreviousBlockhash ||
                blockTemplate.Height > cur.BlockTemplate.Height;

            if(!isNew && !forceUpdate)
                return (false, forceUpdate);

            var currentArray = activeJobs;
            var keepCount = Math.Min(currentArray.Length, maxActiveJobs - 1);
            var nextArray = new BitcoinJob[keepCount + 1];
            nextArray[0] = job;
            if(keepCount > 0)
                Array.Copy(currentArray, 0, nextArray, 1, keepCount);

            Volatile.Write(ref activeJobs, nextArray);
            Volatile.Write(ref currentJob, job);
        }

        if(isNew)
        {
            if(via != null)
                logger.LogInformation("Detected new block {Height} [{Via}]", blockTemplate.Height, via);
            else
                logger.LogInformation("Detected new block {Height}", blockTemplate.Height);

            BlockchainStats.LastNetworkBlockTime = clock.GetUtcNow().UtcDateTime;
            BlockchainStats.BlockHeight = blockTemplate.Height;
            BlockchainStats.NetworkDifficulty = job.Difficulty;
            BlockchainStats.NextNetworkTarget = blockTemplate.Target;
            BlockchainStats.NextNetworkBits = blockTemplate.Bits;
        }
        else if(logger.IsEnabled(LogLevel.Debug))
        {
            if(via != null)
                logger.LogDebug("Template update {Height} [{Via}]", blockTemplate.Height, via);
            else
                logger.LogDebug("Template update {Height}", blockTemplate.Height);
        }

        return (isNew, forceUpdate);
    }

    private ValueTask PublishJobAsync(BitcoinJob job, bool isNew, CancellationToken ct)
    {
        var notifyBytes = isNew ? job.NotifyCleanBytes : job.NotifyUpdateBytes;
        var jobParams = (object[]) job.GetJobParams(isNew);
        var broadcast = new JobBroadcast(job.JobId, isNew, notifyBytes, jobParams);
        return jobChannel.Writer.WriteAsync(broadcast, ct);
    }

    private async Task PublishInitialJobAsync(CancellationToken ct)
    {
        while(!hasInitialBlockTemplate && !ct.IsCancellationRequested)
        {
            var (isNew, force) = await UpdateJob(false, JobRefreshBy.Initial, ct: ct);

            if(isNew || force)
            {
                if(isNew)
                    hasInitialBlockTemplate = true;

                var job = Volatile.Read(ref currentJob);
                if(job != null)
                    await PublishJobAsync(job, isNew, ct);
            }

            if(!hasInitialBlockTemplate)
                await Task.Delay(TimeSpan.FromMilliseconds(1000), ct);
        }
    }

    private async Task RunLongPollLoopAsync(RpcClient client, int daemonIndex, CancellationToken ct)
    {
        try
        {
            while(!ct.IsCancellationRequested)
            {
                var longPollId = Volatile.Read(ref currentJob)?.BlockTemplate.LongPollId;
                if(string.IsNullOrEmpty(longPollId))
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
                    continue;
                }

                var response = await client.ExecuteLongPollAsync<BlockTemplate>(
                    logger,
                    BitcoinCommands.GetBlockTemplate,
                    ct,
                    new object[] { new GbtLongPollRequest(["segwit"], longPollId) });

                if(ct.IsCancellationRequested)
                    break;

                if(response.Error != null || response.Response == null)
                {
                    if(response.Error != null && logger.IsEnabled(LogLevel.Debug))
                        logger.LogDebug("Long-poll daemon #{DaemonIndex} error: {Message} (Code {Code})",
                            daemonIndex, response.Error.Message, response.Error.Code);

                    await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
                    continue;
                }

                var (isNew, _) = await ProcessBlockTemplateAsync(
                    response.Response,
                    forceUpdate: false,
                    via: JobRefreshBy.LongPoll,
                    validateSampleCoinbase: false,
                    ct: ct);

                if(isNew)
                {
                    var job = Volatile.Read(ref currentJob);
                    if(job != null)
                        await PublishJobAsync(job, isNew: true, ct);
                }
            }
        }
        catch(OperationCanceledException)
        {
            // Shutting down
        }
        catch(Exception ex)
        {
            logger.LogError(ex, "Long-poll loop failed on daemon #{DaemonIndex}", daemonIndex);
        }
    }

    private async Task RunJobUpdatesAsync(CancellationToken ct)
    {
        var hasPolling = poolConfig.BlockRefreshInterval > 0;
        var pollInterval = hasPolling ? TimeSpan.FromMilliseconds(poolConfig.BlockRefreshInterval) : Timeout.InfiniteTimeSpan;
        var hasRebroadcast = poolConfig.JobRebroadcastTimeout > 0;

        var now = clock.GetUtcNow();
        var nextPoll = hasPolling ? now + pollInterval : DateTimeOffset.MaxValue;
        var nextRebroadcast = hasRebroadcast ? now + jobRebroadcastTimeout : DateTimeOffset.MaxValue;

        try
        {
            while(!ct.IsCancellationRequested)
            {
                now = clock.GetUtcNow();
                var nextTick = nextPoll < nextRebroadcast ? nextPoll : nextRebroadcast;
                var waitDelay = nextTick == DateTimeOffset.MaxValue
                    ? Timeout.InfiniteTimeSpan
                    : nextTick > now ? nextTick - now : TimeSpan.Zero;

                var triggeredByBlock = false;
                if(waitDelay > TimeSpan.Zero || waitDelay == Timeout.InfiniteTimeSpan)
                {
                    using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    if(waitDelay != Timeout.InfiniteTimeSpan)
                        waitCts.CancelAfter(waitDelay);

                    try
                    {
                        if(await blockFoundSignal.Reader.WaitToReadAsync(waitCts.Token))
                        {
                            while(blockFoundSignal.Reader.TryRead(out _)) { }
                            triggeredByBlock = true;
                        }
                    }
                    catch(OperationCanceledException) when(!ct.IsCancellationRequested)
                    {
                        // Timer deadline elapsed
                    }
                }
                else if(blockFoundSignal.Reader.TryRead(out _))
                {
                    while(blockFoundSignal.Reader.TryRead(out _)) { }
                    triggeredByBlock = true;
                }

                if(ct.IsCancellationRequested)
                    break;

                bool forceUpdate;
                string via;

                if(triggeredByBlock)
                {
                    forceUpdate = false;
                    via = JobRefreshBy.BlockFound;
                    now = clock.GetUtcNow();
                    if(hasPolling)
                        nextPoll = now + pollInterval;
                    if(hasRebroadcast)
                        nextRebroadcast = now + jobRebroadcastTimeout;
                }
                else if(nextPoll <= nextRebroadcast)
                {
                    forceUpdate = false;
                    via = JobRefreshBy.Poll;
                    nextPoll = clock.GetUtcNow() + pollInterval;
                }
                else
                {
                    forceUpdate = true;
                    via = JobRefreshBy.PollRefresh;
                    nextRebroadcast = clock.GetUtcNow() + jobRebroadcastTimeout;
                }

                var (isNew, force) = await UpdateJob(forceUpdate, via, ct: ct);
                if(isNew || force)
                {
                    if(isNew)
                        hasInitialBlockTemplate = true;

                    var job = Volatile.Read(ref currentJob);
                    if(job != null)
                        await PublishJobAsync(job, isNew, ct);
                }
            }
        }
        catch(OperationCanceledException)
        {
            // Shutting down
        }
        finally
        {
            jobChannel.Writer.TryComplete();
        }
    }

    private async Task RunNetworkStatsLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(10));

        try
        {
            while(await timer.WaitForNextTickAsync(ct))
            {
                await Guard(() => UpdateNetworkStatsAsync(ct),
                    ex => logger.LogError(ex, "Error refreshing network stats"));
            }
        }
        catch(OperationCanceledException)
        {
            // Shutting down
        }
    }

    private async Task ShowDaemonSyncProgressAsync(CancellationToken ct)
    {
        var info = await PrimaryRpc.ExecuteAsync<BlockchainInfo>(logger, BitcoinCommands.GetBlockchainInfo, ct);

        if(info.Response is { } blockchainInfo)
        {
            var blockCount = blockchainInfo.Blocks;
            var peerInfo = await PrimaryRpc.ExecuteAsync<PeerInfo[]>(logger, BitcoinCommands.GetPeerInfo, ct);
            var peers = peerInfo.Response ?? [];

            var totalBlocks = Math.Max(blockchainInfo.Headers, peers.Length > 0 ? peers.Max(y => y.StartingHeight) : 0);

            var percent = totalBlocks > 0 ? (double) blockCount / totalBlocks * 100 : 0;
            logger.LogInformation("Daemon has downloaded {Percent:0.00}% of blockchain from {PeerCount} peers", percent, peers.Length);
        }
    }

    private async Task UpdateNetworkStatsAsync(CancellationToken ct)
    {
        try
        {
            var results = await PrimaryRpc.ExecuteBatchAsync(logger, ct,
                new RpcRequest(BitcoinCommands.GetMiningInfo),
                new RpcRequest(BitcoinCommands.GetNetworkInfo)
            );

            if(results.Length < 2 || results.Any(x => x.Error != null) || !results[0].Response.HasValue || !results[1].Response.HasValue)
            {
                var errors = results.Where(x => x.Error != null).ToArray();
                if(errors.Length > 0)
                    logger.LogWarning("Error(s) refreshing network stats: {Errors}", string.Join(", ", errors.Select(y => y.Error!.Message)));
                return;
            }

            var miningInfoResponse = results[0].Response!.Value.Deserialize(MiningcoreJsonContext.Default.MiningInfo);
            var networkInfoResponse = results[1].Response!.Value.Deserialize(MiningcoreJsonContext.Default.NetworkInfo);

            if(miningInfoResponse != null)
                BlockchainStats.NetworkHashrate = miningInfoResponse.NetworkHashps;

            if(networkInfoResponse != null)
                BlockchainStats.ConnectedPeers = networkInfoResponse.Connections;
        }

        catch(Exception e)
        {
            logger.LogError(e, "Failed to update network stats");
        }
    }

    private async Task<SubmitResult> SubmitBlockAsync(
        Share share,
        byte[] submitJsonUtf8,
        int blockHexOffset,
        int blockHexLength,
        string coinbaseTxId,
        CancellationToken ct)
    {
        var startTs = Stopwatch.GetTimestamp();
        var blockHash = share.BlockHash ?? string.Empty;
        var methodName = hasSubmitBlockMethod ? BitcoinCommands.SubmitBlock : BitcoinCommands.GetBlockTemplate;

        var pending = new List<Task<RpcResponse<JsonElement?>>>(rpcClients.Length);
        foreach(var client in rpcClients)
            pending.Add(client.SendRawJsonAsync(logger, submitJsonUtf8, methodName, ct));

        var anyRpcFailure = false;
        var explicitlyRejected = false;

        while(pending.Count > 0)
        {
            var completed = await Task.WhenAny(pending);
            pending.Remove(completed);

            var submitResult = await completed;
            if(submitResult.Error != null)
            {
                anyRpcFailure = true;
                logger.LogWarning("Block {BlockHeight} [{BlockHash}] submission RPC error: {Message} (Code {Code})",
                    share.BlockHeight, blockHash, submitResult.Error.Message, submitResult.Error.Code);
                continue;
            }

            var submitMessage = submitResult.Response is { ValueKind: JsonValueKind.String }
                ? submitResult.Response.Value.GetString()
                : null;

            if(string.IsNullOrEmpty(submitMessage) ||
               submitMessage.Equals("duplicate", StringComparison.OrdinalIgnoreCase))
            {
                var elapsed = Stopwatch.GetElapsedTime(startTs);
                metrics.RecordBlockSubmit(elapsed);
                PoolLog.BlockSubmitted(logger, share.BlockHeight, blockHash, elapsed.TotalMilliseconds, accepted: true);

                _ = MarkBlockPreciousAsync(blockHash, ct);
                return new SubmitResult(true, coinbaseTxId);
            }

            explicitlyRejected = true;
            logger.LogWarning("Block {BlockHeight} [{BlockHash}] submission rejected: {Reason}",
                share.BlockHeight, blockHash, submitMessage);
        }

        var failedElapsed = Stopwatch.GetElapsedTime(startTs);
        metrics.RecordBlockSubmit(failedElapsed);
        PoolLog.BlockSubmitted(logger, share.BlockHeight, blockHash, failedElapsed.TotalMilliseconds, accepted: false);

        if(anyRpcFailure && !explicitlyRejected)
            await SaveUnsubmittedBlockAsync(share.BlockHeight, blockHash, submitJsonUtf8.AsMemory(blockHexOffset, blockHexLength));

        return new SubmitResult(false, null);
    }

    private async Task MarkBlockPreciousAsync(string blockHash, CancellationToken ct)
    {
        if(string.IsNullOrEmpty(blockHash))
            return;

        try
        {
            var payload = new[] { blockHash };
            var tasks = rpcClients.Select(c => c.ExecuteAsync<JsonElement?>(logger, BitcoinCommands.PreciousBlock, ct, payload));
            await Task.WhenAll(tasks);
        }
        catch
        {
            // Best-effort hint to nodes after block acceptance
        }
    }

    private async Task SaveUnsubmittedBlockAsync(long blockHeight, string blockHash, ReadOnlyMemory<byte> blockHexUtf8)
    {
        try
        {
            var dir = Path.GetDirectoryName(clusterConfig.ShareRecoveryFile);
            if(string.IsNullOrWhiteSpace(dir))
                dir = ".";

            var path = Path.Combine(dir, $"block-{blockHeight}-{blockHash}.hex");
            await using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);
            await fs.WriteAsync(blockHexUtf8);
            await fs.WriteAsync("\n"u8.ToArray());

            logger.LogCritical("Saved unsubmitted block {BlockHeight} [{BlockHash}] to {Path} for manual submission",
                blockHeight, blockHash, path);
        }
        catch(Exception ex)
        {
            logger.LogCritical(ex, "Failed to persist unsubmitted block {BlockHeight} [{BlockHash}] to disk",
                blockHeight, blockHash);
        }
    }

    private async Task StartDaemonAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));

        while(!await AreDaemonsHealthyAsync(ct))
        {
            logger.LogInformation("Waiting for daemons to come online ...");

            await timer.WaitForNextTickAsync(ct);
        }

        logger.LogInformation("All daemons online");

        while(!await AreDaemonsConnectedAsync(ct))
        {
            logger.LogInformation("Waiting for daemon to connect to peers ...");

            await timer.WaitForNextTickAsync(ct);
        }
    }

    private async Task<bool> AreDaemonsHealthyAsync(CancellationToken ct)
    {
        var response = await PrimaryRpc.ExecuteAsync<BlockchainInfo>(logger, BitcoinCommands.GetBlockchainInfo, ct);

        return response.Error == null;
    }

    private async Task<bool> AreDaemonsConnectedAsync(CancellationToken ct)
    {
        var response = await PrimaryRpc.ExecuteAsync<NetworkInfo>(logger, BitcoinCommands.GetNetworkInfo, ct);

        return response.Error == null && response.Response?.Connections > 0;
    }

    private async Task EnsureDaemonsSynchedAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));

        var syncPendingNotificationShown = false;

        do
        {
            var response = await PrimaryRpc.ExecuteAsync<BlockTemplate>(logger,
                BitcoinCommands.GetBlockTemplate, ct, GetBlockTemplateParams());

            var isSynched = response.Error == null;

            if(isSynched)
            {
                logger.LogInformation("All daemons synched with blockchain");
                break;
            }

            if(!syncPendingNotificationShown)
            {
                logger.LogInformation("Daemon is still syncing with network. Manager will be started once synced.");
                syncPendingNotificationShown = true;
            }

            await ShowDaemonSyncProgressAsync(ct);
        } while(await timer.WaitForNextTickAsync(ct));
    }

    private async Task PostStartInitAsync(CancellationToken ct)
    {
        var requests = new[]
        {
            new RpcRequest(BitcoinCommands.ValidateAddress, new[] { poolConfig.Address }),
            new RpcRequest(BitcoinCommands.SubmitBlock),
            new RpcRequest(BitcoinCommands.GetBlockchainInfo),
            new RpcRequest(BitcoinCommands.GetAddressInfo, new[] { poolConfig.Address }),
        };

        var responses = await PrimaryRpc.ExecuteBatchAsync(logger, ct, requests);

        if(responses.Any(x => x.Error != null))
        {
            var errors = responses
                .Where((x, i) => x.Error != null &&
                    requests[i].Method != BitcoinCommands.SubmitBlock &&
                    requests[i].Method != BitcoinCommands.GetAddressInfo)
                .ToArray();

            if(errors.Length > 0)
                throw new PoolStartupException($"Init RPC failed: {string.Join(", ", errors.Select(y => y.Error!.Message))}");
        }

        var validateAddressResponse = responses[0].Error == null ? responses[0].Response?.Deserialize(MiningcoreJsonContext.Default.ValidateAddressResponse) : null;
        var submitBlockResponse = responses[1];
        var blockchainInfoResponse = responses[2].Response?.Deserialize(MiningcoreJsonContext.Default.BlockchainInfo);
        var addressInfoResponse = responses[3].Error == null ? responses[3].Response?.Deserialize(MiningcoreJsonContext.Default.AddressInfo) : null;

        network = BitcoinUtils.ParseNetwork(blockchainInfoResponse!.Chain);

        if(validateAddressResponse is not { IsValid: true })
            throw new PoolStartupException($"Daemon reports pool-address '{poolConfig.Address}' as invalid");

        poolScriptPubKey = BitcoinUtils.AddressToScriptPubKey(poolConfig.Address, network);

        if(clusterConfig.PaymentProcessing?.Enabled == true && poolConfig.PaymentProcessing?.Enabled == true)
        {
            if(validateAddressResponse is { IsMine: false } && addressInfoResponse is { IsMine: false })
                logger.LogWarning("Daemon does not own pool-address '{Address}'", poolConfig.Address);
        }

        BlockchainStats.NetworkType = network.ToString();

        if(submitBlockResponse.Error?.Message?.ToLowerInvariant() == "method not found")
            hasSubmitBlockMethod = false;
        else if(submitBlockResponse.Error?.Code == -1)
            hasSubmitBlockMethod = true;
        else
            throw new PoolStartupException("Unable detect block submission RPC method");

        await UpdateNetworkStatsAsync(ct);

        jobRebroadcastTimeout = TimeSpan.FromSeconds(Math.Max(1, poolConfig.JobRebroadcastTimeout));

        await PublishInitialJobAsync(ct);

        _ = RunNetworkStatsLoopAsync(ct);
        _ = RunJobUpdatesAsync(ct);

        for(var i = 0; i < rpcClients.Length; i++)
            _ = RunLongPollLoopAsync(rpcClients[i], i, ct);
    }

    #region API-Surface

    public BitcoinNetwork Network => network;
    public ChannelReader<JobBroadcast> Jobs => jobChannel.Reader;
    public BlockchainStats BlockchainStats { get; } = new();
    public double ShareMultiplier => BitcoinConstants.ShareMultiplier;

    public void Configure(PoolConfig pc, ClusterConfig cc)
    {
        Contract.RequiresNonNull(pc);
        Contract.RequiresNonNull(cc);

        logger = loggerFactory.CreateLogger<BitcoinJobManager>();
        poolConfig = pc;
        clusterConfig = cc;

        if(pc.MaxActiveJobs.HasValue)
            maxActiveJobs = Math.Max(4, pc.MaxActiveJobs.Value);

        rpcClients = [.. pc.Daemons.Select(d => new RpcClient(d, metrics))];
    }

    public async Task StartAsync(CancellationToken ct)
    {
        Contract.RequiresNonNull(poolConfig);

        logger.LogInformation("Starting Job Manager ...");

        await StartDaemonAsync(ct);
        await EnsureDaemonsSynchedAsync(ct);
        await PostStartInitAsync(ct);

        logger.LogInformation("Job Manager Online ({DaemonCount} daemon endpoint(s))", rpcClients.Length);
    }

    public object[] GetSubscriberData(StratumConnection worker)
    {
        Contract.RequiresNonNull(worker);

        var context = worker.Context;

        context.ExtraNonce1 = extraNonceProvider.Next();

        return
        [
            context.ExtraNonce1,
            BitcoinConstants.ExtranoncePlaceHolderLength - BitcoinExtraNonceProvider.ByteSize,
        ];
    }

    public async ValueTask<Share> SubmitShareAsync(StratumConnection worker, object submission, CancellationToken ct)
    {
        Contract.RequiresNonNull(worker);
        Contract.RequiresNonNull(submission);

        if(submission is not object[] submitParams || submitParams.Length < 5)
            throw new StratumException(StratumError.Other, "invalid params");

        var context = worker.Context;

        var workerValue = (submitParams[0] as string)?.Trim();
        var jobId = submitParams[1] as string;
        var extraNonce2 = submitParams[2] as string;
        var nTime = submitParams[3] as string;
        var nonce = submitParams[4] as string;
        var versionBits = context.VersionRollingMask.HasValue && submitParams.Length > 5 ? submitParams[5] as string : null;

        if(string.IsNullOrEmpty(workerValue))
            throw new StratumException(StratumError.Other, "missing or invalid workername");

        BitcoinJob? job = null;
        var jobs = Volatile.Read(ref activeJobs);
        for(var i = 0; i < jobs.Length; i++)
        {
            if(jobs[i].JobId == jobId)
            {
                job = jobs[i];
                break;
            }
        }

        if(job == null)
            throw new StratumException(StratumError.JobNotFound, "job not found");

        var submissionResult = job.ProcessShareForSubmission(
            worker,
            extraNonce2 ?? string.Empty,
            nTime ?? string.Empty,
            nonce ?? string.Empty,
            versionBits,
            hasSubmitBlockMethod);

        var share = submissionResult.Share;
        share.IpAddress = worker.RemoteEndpoint.Address.ToString();
        share.Miner = context.Miner;
        share.Worker = context.Worker;
        share.UserAgent = context.UserAgent;
        share.Created = clock.GetUtcNow().UtcDateTime;

        if(share.IsBlockCandidate)
        {
            logger.LogInformation("Submitting block {BlockHeight} [{BlockHash}]", share.BlockHeight, share.BlockHash);

            var acceptResponse = await SubmitBlockAsync(
                share,
                submissionResult.SubmitJsonUtf8!,
                submissionResult.BlockHexOffset,
                submissionResult.BlockHexLength,
                submissionResult.CoinbaseTxId!,
                ct);

            share.IsBlockCandidate = acceptResponse.Accepted;

            if(share.IsBlockCandidate)
            {
                logger.LogInformation("Daemon accepted block {BlockHeight} [{BlockHash}] submitted by {Miner}",
                    share.BlockHeight, share.BlockHash, context.Miner);

                OnBlockFound();

                share.TransactionConfirmationData = acceptResponse.CoinbaseTx;
            }
            else
            {
                share.TransactionConfirmationData = null;
            }
        }

        return share;
    }

    public bool ValidateAddress(string? address)
    {
        return BitcoinUtils.TryAddressToScriptPubKey(address, network, out _);
    }

    #endregion // API-Surface
}
