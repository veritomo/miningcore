using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Miningcore.Blockchain.Bitcoin.DaemonResponses;
using Miningcore.Configuration;
using Miningcore.Contracts;
using Miningcore.Extensions;
using Miningcore.JsonRpc;
using Miningcore.Mining;
using Miningcore.Notifications;
using Miningcore.Rpc;
using Miningcore.Serialization;
using Miningcore.Stratum;
using Contract = Miningcore.Contracts.Contract;
using static Miningcore.Util.ActionUtils;

namespace Miningcore.Blockchain.Bitcoin;

public class BitcoinJobManager
{
    public BitcoinJobManager(
        JsonSerializerOptions serializerOptions,
        TimeProvider clock,
        MetricsPublisher metrics,
        ILoggerFactory loggerFactory,
        BitcoinExtraNonceProvider extraNonceProvider)
    {
        Contract.RequiresNonNull(serializerOptions);
        Contract.RequiresNonNull(clock);
        Contract.RequiresNonNull(metrics);
        Contract.RequiresNonNull(loggerFactory);
        Contract.RequiresNonNull(extraNonceProvider);

        this.serializerOptions = serializerOptions;
        this.clock = clock;
        this.metrics = metrics;
        this.loggerFactory = loggerFactory;
        this.extraNonceProvider = extraNonceProvider;
    }

    private readonly JsonSerializerOptions serializerOptions;
    private readonly TimeProvider clock;
    private readonly MetricsPublisher metrics;
    private readonly ILoggerFactory loggerFactory;
    private readonly BitcoinExtraNonceProvider extraNonceProvider;
    private readonly List<BitcoinJob> validJobs = new();
    private readonly object jobLock = new();

    private readonly Channel<object> jobChannel = Channel.CreateBounded<object>(new BoundedChannelOptions(16)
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
    private RpcClient rpc = null!;
    private BitcoinJob currentJob = null!;
    private int jobId;
    private int maxActiveJobs = 4;
    private bool hasInitialBlockTemplate;
    private DateTime? lastJobRebroadcast;
    private bool hasSubmitBlockMethod;
    private bool coinbaseValidated;
    private TimeSpan jobRebroadcastTimeout;
    private BitcoinNetwork network;
    private byte[] poolScriptPubKey = null!;

    protected record SubmitResult(bool Accepted, string? CoinbaseTx);
    public sealed record GbtRulesRequest(string[] Rules);
    public sealed record GbtSubmitRequest(string Mode, string Data);

    private static object[] GetBlockTemplateParams()
    {
        return
        [
            new GbtRulesRequest(["segwit"])
        ];
    }

    private string NextJobId()
    {
        Interlocked.Increment(ref jobId);
        var value = Interlocked.CompareExchange(ref jobId, 0, int.MinValue);

        return value.ToStringHex8();
    }

    private void OnBlockFound()
    {
        blockFoundSignal.Writer.TryWrite(true);
    }

    private Task<RpcResponse<BlockTemplate>> GetBlockTemplateAsync(CancellationToken ct)
    {
        return rpc.ExecuteAsync<BlockTemplate>(logger,
            BitcoinCommands.GetBlockTemplate, ct, poolConfig.GBTArgs ?? (object) GetBlockTemplateParams());
    }

    private RpcResponse<BlockTemplate> GetBlockTemplateFromJson(string json)
    {
        var result = JsonSerializer.Deserialize(json, MiningcoreJsonContext.Default.JsonRpcResponse);

        return new RpcResponse<BlockTemplate>(result!.ResultAs<BlockTemplate>()!);
    }

    private async Task<(bool IsNew, bool Force)> UpdateJob(CancellationToken ct, bool forceUpdate, string? via = null, string? json = null)
    {
        try
        {
            if(forceUpdate)
                lastJobRebroadcast = clock.GetUtcNow().UtcDateTime;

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

            var job = currentJob;

            var isNew = job == null ||
                job.BlockTemplate?.PreviousBlockhash != blockTemplate.PreviousBlockhash ||
                blockTemplate.Height > job.BlockTemplate?.Height;

            if(isNew || forceUpdate)
            {
                job = new BitcoinJob();

                job.Init(blockTemplate, NextJobId(),
                    poolConfig, clusterConfig, clock, poolScriptPubKey);

                if(!coinbaseValidated && string.IsNullOrEmpty(json))
                {
                    var sampleCoinbaseHex = job.BuildSampleCoinbaseHex();
                    var decodeResponse = await rpc.ExecuteAsync<JsonElement?>(logger,
                        BitcoinCommands.DecodeRawTransaction, ct, new[] { sampleCoinbaseHex });

                    if(decodeResponse.Error != null)
                    {
                        logger.LogCritical("Startup coinbase failed decoderawtransaction self-check: {Message} (Code {Code})",
                            decodeResponse.Error.Message, decodeResponse.Error.Code);
                        throw new PoolStartupException(
                            $"Coinbase failed decoderawtransaction self-check: {decodeResponse.Error.Message}", poolConfig.Id);
                    }

                    coinbaseValidated = true;
                    logger.LogInformation("Startup coinbase transaction verified via decoderawtransaction");
                }

                lock(jobLock)
                {
                    validJobs.Insert(0, job);

                    while(validJobs.Count > maxActiveJobs)
                        validJobs.RemoveAt(validJobs.Count - 1);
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

                else
                {
                    if(via != null)
                        logger.LogDebug("Template update {Height} [{Via}]", blockTemplate?.Height, via);
                    else
                        logger.LogDebug("Template update {Height}", blockTemplate?.Height);
                }

                currentJob = job;
            }

            return (isNew, forceUpdate);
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

    private object? GetJobParamsForStratum(bool isNew)
    {
        return currentJob?.GetJobParams(isNew);
    }

    private async Task PublishInitialJobAsync(CancellationToken ct)
    {
        while(!hasInitialBlockTemplate && !ct.IsCancellationRequested)
        {
            var (isNew, force) = await UpdateJob(ct, false, JobRefreshBy.Initial);

            if(isNew || force)
            {
                if(isNew)
                    hasInitialBlockTemplate = true;

                var jobParams = GetJobParamsForStratum(isNew);
                if(jobParams != null)
                    await jobChannel.Writer.WriteAsync(jobParams, ct);
            }

            if(!hasInitialBlockTemplate)
                await Task.Delay(TimeSpan.FromMilliseconds(1000), ct);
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
                    catch(OperationCanceledException) when (!ct.IsCancellationRequested)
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

                var (isNew, force) = await UpdateJob(ct, forceUpdate, via);
                if(isNew || force)
                {
                    if(isNew)
                        hasInitialBlockTemplate = true;

                    var jobParams = GetJobParamsForStratum(isNew);
                    if(jobParams != null)
                        await jobChannel.Writer.WriteAsync(jobParams, ct);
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
        var info = await rpc.ExecuteAsync<BlockchainInfo>(logger, BitcoinCommands.GetBlockchainInfo, ct);

        if(info.Response is { } blockchainInfo)
        {
            var blockCount = blockchainInfo.Blocks;
            var peerInfo = await rpc.ExecuteAsync<PeerInfo[]>(logger, BitcoinCommands.GetPeerInfo, ct);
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
            var results = await rpc.ExecuteBatchAsync(logger, ct,
                new RpcRequest(BitcoinCommands.GetMiningInfo),
                new RpcRequest(BitcoinCommands.GetNetworkInfo)
            );

            if(results.Any(x => x.Error != null))
            {
                var errors = results.Where(x => x.Error != null).ToArray();

                if(errors.Any())
                    logger.LogWarning("Error(s) refreshing network stats: {Errors}", string.Join(", ", errors.Select(y => y.Error!.Message)));
            }

            var miningInfoResponse = results[0].Response!.Value.Deserialize(MiningcoreJsonContext.Default.MiningInfo)!;
            var networkInfoResponse = results[1].Response!.Value.Deserialize(MiningcoreJsonContext.Default.NetworkInfo)!;

            BlockchainStats.NetworkHashrate = miningInfoResponse.NetworkHashps;
            BlockchainStats.ConnectedPeers = networkInfoResponse.Connections;
        }

        catch(Exception e)
        {
            logger.LogError(e, "Failed to update network stats");
        }
    }

    private async Task<SubmitResult> SubmitBlockAsync(Share share, string blockHex, CancellationToken ct)
    {
        var submitBlockRequest = hasSubmitBlockMethod
            ? new RpcRequest(BitcoinCommands.SubmitBlock, new[] { blockHex })
            : new RpcRequest(BitcoinCommands.GetBlockTemplate, new GbtSubmitRequest("submit", blockHex));

        var batch = new[]
        {
            submitBlockRequest,
            new RpcRequest(BitcoinCommands.PreciousBlock, new[] { share.BlockHash }),
            new RpcRequest(BitcoinCommands.GetBlock, new[] { share.BlockHash })
        };

        var results = await rpc.ExecuteBatchAsync(logger, ct, batch);

        var blockHash = share.BlockHash ?? string.Empty;
        var submitResult = results[0];
        if(submitResult.Error != null)
        {
            logger.LogWarning("Block {BlockHeight} [{BlockHash}] submission RPC error: {Message} (Code {Code})",
                share.BlockHeight, blockHash, submitResult.Error.Message, submitResult.Error.Code);
            await SaveUnsubmittedBlockAsync(share.BlockHeight, blockHash, blockHex);
            return new SubmitResult(false, null);
        }

        var submitMessage = submitResult.Response is { ValueKind: JsonValueKind.String }
            ? submitResult.Response.Value.GetString()
            : null;

        if(!string.IsNullOrEmpty(submitMessage) && !submitMessage.Equals("duplicate", StringComparison.OrdinalIgnoreCase))
        {
            logger.LogWarning("Block {BlockHeight} [{BlockHash}] submission rejected: {Reason}",
                share.BlockHeight, share.BlockHash, submitMessage);
            return new SubmitResult(false, null);
        }

        var acceptResult = results[2];
        var block = acceptResult.Response?.Deserialize(MiningcoreJsonContext.Default.DaemonBlock);
        var accepted = acceptResult.Error == null && block?.Hash == share.BlockHash;

        if(!accepted)
        {
            logger.LogWarning("Block {BlockHeight} [{BlockHash}] submission failed for pool {PoolId} because block was not found after submission",
                share.BlockHeight, share.BlockHash, poolConfig.Id);

            if(acceptResult.Error != null)
                await SaveUnsubmittedBlockAsync(share.BlockHeight, blockHash, blockHex);
        }

        return new SubmitResult(accepted, block?.Transactions.FirstOrDefault());
    }

    private async Task SaveUnsubmittedBlockAsync(long blockHeight, string blockHash, string blockHex)
    {
        try
        {
            var dir = Path.GetDirectoryName(clusterConfig.ShareRecoveryFile);
            if(string.IsNullOrWhiteSpace(dir))
                dir = ".";

            var path = Path.Combine(dir, $"block-{blockHeight}-{blockHash}.hex");
            await File.WriteAllTextAsync(path, blockHex + Environment.NewLine);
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
        var response = await rpc.ExecuteAsync<BlockchainInfo>(logger, BitcoinCommands.GetBlockchainInfo, ct);

        return response.Error == null;
    }

    private async Task<bool> AreDaemonsConnectedAsync(CancellationToken ct)
    {
        var response = await rpc.ExecuteAsync<NetworkInfo>(logger, BitcoinCommands.GetNetworkInfo, ct);

        return response.Error == null && response.Response?.Connections > 0;
    }

    private async Task EnsureDaemonsSynchedAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));

        var syncPendingNotificationShown = false;

        do
        {
            var response = await rpc.ExecuteAsync<BlockTemplate>(logger,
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

        var responses = await rpc.ExecuteBatchAsync(logger, ct, requests);

        if(responses.Any(x => x.Error != null))
        {
            var errors = responses
                .Where((x, i) => x.Error != null &&
                    requests[i].Method != BitcoinCommands.SubmitBlock &&
                    requests[i].Method != BitcoinCommands.GetAddressInfo)
                .ToArray();

            if(errors.Any())
                throw new PoolStartupException($"Init RPC failed: {string.Join(", ", errors.Select(y => y.Error!.Message))}", poolConfig.Id);
        }

        var validateAddressResponse = responses[0].Error == null ? responses[0].Response?.Deserialize(MiningcoreJsonContext.Default.ValidateAddressResponse) : null;
        var submitBlockResponse = responses[1];
        var blockchainInfoResponse = responses[2].Response?.Deserialize(MiningcoreJsonContext.Default.BlockchainInfo);
        var addressInfoResponse = responses[3].Error == null ? responses[3].Response?.Deserialize(MiningcoreJsonContext.Default.AddressInfo) : null;

        network = BitcoinUtils.ParseNetwork(blockchainInfoResponse!.Chain);

        if(validateAddressResponse is not { IsValid: true })
            throw new PoolStartupException($"Daemon reports pool-address '{poolConfig.Address}' as invalid", poolConfig.Id);

        poolScriptPubKey = BitcoinUtils.AddressToScriptPubKey(poolConfig.Address, network);

        if(clusterConfig.PaymentProcessing?.Enabled == true && poolConfig.PaymentProcessing?.Enabled == true)
        {
            if(validateAddressResponse is { IsMine: false } && addressInfoResponse is { IsMine: false })
                logger.LogWarning("Daemon does not own pool-address '{Address}'", poolConfig.Address);
        }

        BlockchainStats.NetworkType = network.ToString();

        if(submitBlockResponse.Error?.Message?.ToLower() == "method not found")
            hasSubmitBlockMethod = false;
        else if(submitBlockResponse.Error?.Code == -1)
            hasSubmitBlockMethod = true;
        else
            throw new PoolStartupException("Unable detect block submission RPC method", poolConfig.Id);

        await UpdateNetworkStatsAsync(ct);

        jobRebroadcastTimeout = TimeSpan.FromSeconds(Math.Max(1, poolConfig.JobRebroadcastTimeout));

        await PublishInitialJobAsync(ct);

        _ = RunNetworkStatsLoopAsync(ct);
        _ = RunJobUpdatesAsync(ct);
    }

    #region API-Surface

    public BitcoinNetwork Network => network;
    public ChannelReader<object> Jobs => jobChannel.Reader;
    public BlockchainStats BlockchainStats { get; } = new();
    public double ShareMultiplier => BitcoinConstants.ShareMultiplier;

    public void Configure(PoolConfig pc, ClusterConfig cc)
    {
        Contract.RequiresNonNull(pc);
        Contract.RequiresNonNull(cc);

        logger = loggerFactory.CreateLogger(pc.Id);
        poolConfig = pc;
        clusterConfig = cc;

        if(pc.MaxActiveJobs.HasValue)
            maxActiveJobs = pc.MaxActiveJobs.Value;

        rpc = new RpcClient(pc.Daemons.First(), serializerOptions, metrics, pc.Id);
    }

    public async Task StartAsync(CancellationToken ct)
    {
        Contract.RequiresNonNull(poolConfig);

        logger.LogInformation("Starting Job Manager ...");

        await StartDaemonAsync(ct);
        await EnsureDaemonsSynchedAsync(ct);
        await PostStartInitAsync(ct);

        logger.LogInformation("Job Manager Online");
    }

    public object[] GetSubscriberData(StratumConnection worker)
    {
        Contract.RequiresNonNull(worker);

        var context = worker.Context;

        context.ExtraNonce1 = extraNonceProvider.Next();

        return new object[]
        {
            context.ExtraNonce1,
            BitcoinConstants.ExtranoncePlaceHolderLength - BitcoinExtraNonceProvider.ByteSize,
        };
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

        BitcoinJob? job;

        lock(jobLock)
        {
            job = validJobs.FirstOrDefault(x => x.JobId == jobId);
        }

        if(job == null)
            throw new StratumException(StratumError.JobNotFound, "job not found");

        var (share, blockHex) = job.ProcessShare(worker, extraNonce2 ?? string.Empty, nTime ?? string.Empty, nonce ?? string.Empty, versionBits);

        share.PoolId = poolConfig.Id;
        share.IpAddress = worker.RemoteEndpoint.Address.ToString();
        share.Miner = context.Miner;
        share.Worker = context.Worker;
        share.UserAgent = context.UserAgent;
        share.Source = clusterConfig.ClusterName;
        share.Created = clock.GetUtcNow().UtcDateTime;

        if(share.IsBlockCandidate)
        {
            logger.LogInformation("Submitting block {BlockHeight} [{BlockHash}]", share.BlockHeight, share.BlockHash);

            var acceptResponse = await SubmitBlockAsync(share, blockHex!, ct);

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

    public async Task<bool> ValidateAddressAsync(string address, CancellationToken ct)
    {
        if(string.IsNullOrEmpty(address))
            return false;

        var result = await rpc.ExecuteAsync<ValidateAddressResponse>(logger, BitcoinCommands.ValidateAddress, ct, new[] { address });

        return result.Response is { IsValid: true };
    }

    #endregion // API-Surface
}
