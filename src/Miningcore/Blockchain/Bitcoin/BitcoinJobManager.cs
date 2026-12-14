using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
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
using Miningcore.Util;
using NBitcoin;
using NLog;
using Contract = Miningcore.Contracts.Contract;
using static Miningcore.Util.ActionUtils;

namespace Miningcore.Blockchain.Bitcoin;

public class BitcoinJobManager
{
    public BitcoinJobManager(
        JsonSerializerOptions serializerOptions,
        TimeProvider clock,
        MetricsPublisher metrics,
        BitcoinExtraNonceProvider extraNonceProvider)
    {
        Contract.RequiresNonNull(serializerOptions);
        Contract.RequiresNonNull(clock);
        Contract.RequiresNonNull(metrics);
        Contract.RequiresNonNull(extraNonceProvider);

        this.serializerOptions = serializerOptions;
        this.clock = clock;
        this.metrics = metrics;
        this.extraNonceProvider = extraNonceProvider;
    }

    private readonly JsonSerializerOptions serializerOptions;
    private readonly TimeProvider clock;
    private readonly MetricsPublisher metrics;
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

    private ClusterConfig clusterConfig;
    private PoolConfig poolConfig;
    private ILogger logger;
    private RpcClient rpc;
    private BitcoinJob currentJob;
    private int jobId;
    private int maxActiveJobs = 4;
    private bool hasInitialBlockTemplate;
    private DateTime? lastJobRebroadcast;
    private bool hasSubmitBlockMethod;
    private TimeSpan jobRebroadcastTimeout;
    private Network network;
    private IDestination poolAddressDestination;

    protected record SubmitResult(bool Accepted, string CoinbaseTx);

    private static object[] GetBlockTemplateParams()
    {
        return new object[]
        {
            new
            {
                rules = new[] { "segwit" },
            }
        };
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
        var result = JsonSerializer.Deserialize<JsonRpcResponse>(json, serializerOptions);

        return new RpcResponse<BlockTemplate>(result!.ResultAs<BlockTemplate>()!);
    }

    private async Task<(bool IsNew, bool Force)> UpdateJob(CancellationToken ct, bool forceUpdate, string via = null, string json = null)
    {
        try
        {
            if(forceUpdate)
                lastJobRebroadcast = clock.GetUtcNow().UtcDateTime;

            var response = string.IsNullOrEmpty(json) ?
                await GetBlockTemplateAsync(ct) :
                GetBlockTemplateFromJson(json);

            // may happen if daemon is currently not connected to peers
            if(response.Error != null)
            {
                logger.Warn(() => $"Unable to update job. Daemon responded with: {response.Error.Message} Code {response.Error.Code}");
                return (false, forceUpdate);
            }

            var blockTemplate = response.Response;
            var job = currentJob;

            var isNew = job == null ||
                (blockTemplate != null &&
                    (job.BlockTemplate?.PreviousBlockhash != blockTemplate.PreviousBlockhash ||
                        blockTemplate.Height > job.BlockTemplate?.Height));

            if(isNew || forceUpdate)
            {
                job = new BitcoinJob();

                job.Init(blockTemplate, NextJobId(),
                    poolConfig, clusterConfig, clock, poolAddressDestination, network);

                lock(jobLock)
                {
                    validJobs.Insert(0, job);

                    // trim active jobs
                    while(validJobs.Count > maxActiveJobs)
                        validJobs.RemoveAt(validJobs.Count - 1);
                }

                if(isNew)
                {
                    if(via != null)
                        logger.Info(() => $"Detected new block {blockTemplate.Height} [{via}]");
                    else
                        logger.Info(() => $"Detected new block {blockTemplate.Height}");

                    // update stats
                    BlockchainStats.LastNetworkBlockTime = clock.GetUtcNow().UtcDateTime;
                    BlockchainStats.BlockHeight = blockTemplate.Height;
                    BlockchainStats.NetworkDifficulty = job.Difficulty;
                    BlockchainStats.NextNetworkTarget = blockTemplate.Target;
                    BlockchainStats.NextNetworkBits = blockTemplate.Bits;
                }

                else
                {
                    if(via != null)
                        logger.Debug(() => $"Template update {blockTemplate?.Height} [{via}]");
                    else
                        logger.Debug(() => $"Template update {blockTemplate?.Height}");
                }

                currentJob = job;
            }

            return (isNew, forceUpdate);
        }

        catch(OperationCanceledException)
        {
            // ignored
        }

        catch(Exception ex)
        {
            logger.Error(ex, () => $"Error during {nameof(UpdateJob)}");
        }

        return (false, forceUpdate);
    }

    private object GetJobParamsForStratum(bool isNew)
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
                    ex => logger.Error(ex));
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

        if(info != null)
        {
            var blockCount = info.Response?.Blocks;

            if(blockCount.HasValue)
            {
                // get list of peers and their highest block height to compare to ours
                var peerInfo = await rpc.ExecuteAsync<PeerInfo[]>(logger, BitcoinCommands.GetPeerInfo, ct);
                var peers = peerInfo.Response;

                var totalBlocks = Math.Max(info.Response.Headers, peers.Any() ? peers.Max(y => y.StartingHeight) : 0);

                var percent = totalBlocks > 0 ? (double) blockCount / totalBlocks * 100 : 0;
                logger.Info(() => $"Daemon has downloaded {percent:0.00}% of blockchain from {peers.Length} peers");
            }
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
                    logger.Warn(() => $"Error(s) refreshing network stats: {string.Join(", ", errors.Select(y => y.Error.Message))}");
            }

            var miningInfoResponse = results[0].Response!.Value.Deserialize<MiningInfo>(serializerOptions)!;
            var networkInfoResponse = results[1].Response!.Value.Deserialize<NetworkInfo>(serializerOptions)!;

            BlockchainStats.NetworkHashrate = miningInfoResponse.NetworkHashps;
            BlockchainStats.ConnectedPeers = networkInfoResponse.Connections;
        }

        catch(Exception e)
        {
            logger.Error(e);
        }
    }

    private async Task<SubmitResult> SubmitBlockAsync(Share share, string blockHex, CancellationToken ct)
    {
        var submitBlockRequest = hasSubmitBlockMethod
            ? new RpcRequest(BitcoinCommands.SubmitBlock, new[] { blockHex })
            : new RpcRequest(BitcoinCommands.GetBlockTemplate, new { mode = "submit", data = blockHex });

        var batch = new[]
        {
            submitBlockRequest,
            new RpcRequest(BitcoinCommands.GetBlock, new[] { share.BlockHash })
        };

        var results = await rpc.ExecuteBatchAsync(logger, ct, batch);

        // did submission succeed?
        var submitResult = results[0];
        var submitError = submitResult.Error?.Message ??
            submitResult.Error?.Code.ToString(CultureInfo.InvariantCulture) ??
            submitResult.Response?.ToString();

        if(!string.IsNullOrEmpty(submitError))
        {
            logger.Warn(() => $"Block {share.BlockHeight} submission failed with: {submitError}");
            return new SubmitResult(false, null);
        }

        // was it accepted?
        var acceptResult = results[1];
        var block = acceptResult.Response?.Deserialize<DaemonResponses.Block>(serializerOptions);
        var accepted = acceptResult.Error == null && block?.Hash == share.BlockHash;

        if(!accepted)
        {
            logger.Warn(() => $"Block {share.BlockHeight} submission failed for pool {poolConfig.Id} because block was not found after submission");
        }

        return new SubmitResult(accepted, block?.Transactions.FirstOrDefault());
    }

    private async Task StartDaemonAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));

        while(!await AreDaemonsHealthyAsync(ct))
        {
            logger.Info(() => "Waiting for daemons to come online ...");

            await timer.WaitForNextTickAsync(ct);
        }

        logger.Info(() => "All daemons online");

        while(!await AreDaemonsConnectedAsync(ct))
        {
            logger.Info(() => "Waiting for daemon to connect to peers ...");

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
                logger.Info(() => "All daemons synched with blockchain");
                break;
            }

            if(!syncPendingNotificationShown)
            {
                logger.Info(() => "Daemon is still syncing with network. Manager will be started once synced.");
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
            // filter out optional RPCs
            var errors = responses
                .Where((x, i) => x.Error != null &&
                    requests[i].Method != BitcoinCommands.SubmitBlock &&
                    requests[i].Method != BitcoinCommands.GetAddressInfo)
                .ToArray();

            if(errors.Any())
                throw new PoolStartupException($"Init RPC failed: {string.Join(", ", errors.Select(y => y.Error.Message))}", poolConfig.Id);
        }

        // extract results
        var validateAddressResponse = responses[0].Error == null ? responses[0].Response?.Deserialize<ValidateAddressResponse>(serializerOptions) : null;
        var submitBlockResponse = responses[1];
        var blockchainInfoResponse = responses[2].Response?.Deserialize<BlockchainInfo>(serializerOptions);
        var addressInfoResponse = responses[3].Error == null ? responses[3].Response?.Deserialize<AddressInfo>(serializerOptions) : null;

        // chain detection
        network = Network.GetNetwork(blockchainInfoResponse!.Chain.ToLower());

        // ensure pool owns wallet
        if(validateAddressResponse is not { IsValid: true })
            throw new PoolStartupException($"Daemon reports pool-address '{poolConfig.Address}' as invalid", poolConfig.Id);

        // Create pool address script from response
        if(poolConfig.AddressType != BitcoinAddressType.Legacy)
            logger.Info(() => $"Interpreting pool address {poolConfig.Address} as type {poolConfig.AddressType}");

        poolAddressDestination = AddressToDestination(poolConfig.Address, poolConfig.AddressType);

        // Payment-processing setup
        if(clusterConfig.PaymentProcessing?.Enabled == true && poolConfig.PaymentProcessing?.Enabled == true)
        {
            // ensure pool owns wallet
            if(validateAddressResponse is { IsMine: false } && addressInfoResponse is { IsMine: false })
                logger.Warn(() => $"Daemon does not own pool-address '{poolConfig.Address}'");
        }

        // update stats
        BlockchainStats.NetworkType = network.Name;

        // block submission RPC method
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

    private IDestination AddressToDestination(string address, BitcoinAddressType addressType)
    {
        return addressType switch
        {
            BitcoinAddressType.BechSegwit => BitcoinUtils.BechSegwitAddressToDestination(address, network),
            _ => BitcoinUtils.AddressToDestination(address, network)
        };
    }

    #region API-Surface

    public Network Network => network;
    public ChannelReader<object> Jobs => jobChannel.Reader;
    public BlockchainStats BlockchainStats { get; } = new();
    public double ShareMultiplier => BitcoinConstants.ShareMultiplier;

    public void Configure(PoolConfig pc, ClusterConfig cc)
    {
        Contract.RequiresNonNull(pc);
        Contract.RequiresNonNull(cc);

        logger = LogUtil.GetPoolScopedLogger(typeof(BitcoinJobManager), pc);
        poolConfig = pc;
        clusterConfig = cc;

        if(pc.MaxActiveJobs.HasValue)
            maxActiveJobs = pc.MaxActiveJobs.Value;

        rpc = new RpcClient(pc.Daemons.First(), serializerOptions, metrics, pc.Id);
    }

    public async Task StartAsync(CancellationToken ct)
    {
        Contract.RequiresNonNull(poolConfig);

        logger.Info(() => "Starting Job Manager ...");

        await StartDaemonAsync(ct);
        await EnsureDaemonsSynchedAsync(ct);
        await PostStartInitAsync(ct);

        logger.Info(() => "Job Manager Online");
    }

    public object[] GetSubscriberData(StratumConnection worker)
    {
        Contract.RequiresNonNull(worker);

        var context = worker.Context;

        // assign unique ExtraNonce1 to worker (miner)
        context.ExtraNonce1 = extraNonceProvider.Next();

        // setup response data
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

        if(submission is not object[] submitParams)
            throw new StratumException(StratumError.Other, "invalid params");

        var context = worker.Context;

        // extract params
        var workerValue = (submitParams[0] as string)?.Trim();
        var jobId = submitParams[1] as string;
        var extraNonce2 = submitParams[2] as string;
        var nTime = submitParams[3] as string;
        var nonce = submitParams[4] as string;
        var versionBits = context.VersionRollingMask.HasValue ? submitParams[5] as string : null;

        if(string.IsNullOrEmpty(workerValue))
            throw new StratumException(StratumError.Other, "missing or invalid workername");

        BitcoinJob job;

        lock(jobLock)
        {
            job = validJobs.FirstOrDefault(x => x.JobId == jobId);
        }

        if(job == null)
            throw new StratumException(StratumError.JobNotFound, "job not found");

        // validate & process
        var (share, blockHex) = job.ProcessShare(worker, extraNonce2, nTime, nonce, versionBits);

        // enrich share with common data
        share.PoolId = poolConfig.Id;
        share.IpAddress = worker.RemoteEndpoint.Address.ToString();
        share.Miner = context.Miner;
        share.Worker = context.Worker;
        share.UserAgent = context.UserAgent;
        share.Source = clusterConfig.ClusterName;
        share.Created = clock.GetUtcNow().UtcDateTime;

        // if block candidate, submit & check if accepted by network
        if(share.IsBlockCandidate)
        {
            logger.Info(() => $"Submitting block {share.BlockHeight} [{share.BlockHash}]");

            var acceptResponse = await SubmitBlockAsync(share, blockHex, ct);

            // is it still a block candidate?
            share.IsBlockCandidate = acceptResponse.Accepted;

            if(share.IsBlockCandidate)
            {
                logger.Info(() => $"Daemon accepted block {share.BlockHeight} [{share.BlockHash}] submitted by {context.Miner}");

                OnBlockFound();

                // persist the coinbase transaction-hash to allow the payment processor
                // to verify later on that the pool has received the reward for the block
                share.TransactionConfirmationData = acceptResponse.CoinbaseTx;
            }

            else
            {
                // clear fields that no longer apply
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
