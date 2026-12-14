using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Miningcore.Configuration;
using Miningcore.Contracts;
using Miningcore.Extensions;
using Miningcore.Mapping;
using Miningcore.Persistence;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Repositories;
using Miningcore.Util;
using NLog;
using Share = Miningcore.Blockchain.Share;

namespace Miningcore.Mining;

/// <summary>
/// Asynchronously persist shares produced by all pools
/// </summary>
public class ShareRecorder : BackgroundService
{
    public ShareRecorder(
        IConnectionFactory cf,
        JsonSerializerOptions jsonSerializerOptions,
        IShareRepository shareRepo,
        IBlockRepository blockRepo,
        ClusterConfig clusterConfig,
        TimeProvider clock)
    {
        Contract.RequiresNonNull(cf);
        Contract.RequiresNonNull(shareRepo);
        Contract.RequiresNonNull(blockRepo);
        Contract.RequiresNonNull(jsonSerializerOptions);
        Contract.RequiresNonNull(clock);

        this.cf = cf;
        this.jsonSerializerOptions = jsonSerializerOptions;
        this.clusterConfig = clusterConfig;
        this.clock = clock;

        this.shareRepo = shareRepo;
        this.blockRepo = blockRepo;

        channel = Channel.CreateBounded<Share>(new BoundedChannelOptions(ChannelCapacity)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait
        });

        recoveryFilename = !string.IsNullOrEmpty(clusterConfig.ShareRecoveryFile)
            ? clusterConfig.ShareRecoveryFile
            : "recovered-shares.txt";
    }

    private static readonly ILogger logger = LogManager.GetCurrentClassLogger();
    private readonly IShareRepository shareRepo;
    private readonly IBlockRepository blockRepo;
    private readonly IConnectionFactory cf;
    private readonly JsonSerializerOptions jsonSerializerOptions;
    private readonly ClusterConfig clusterConfig;
    private readonly TimeProvider clock;
    private readonly Channel<Share> channel;
    private readonly string recoveryFilename;

    private bool hasLoggedPolicyFallbackFailure;
    private int consecutiveFailures;
    private DateTimeOffset circuitOpenUntil = DateTimeOffset.MinValue;

    private const int ChannelCapacity = 10_000;
    private const int BatchSize = 250;
    private static readonly TimeSpan BatchInterval = TimeSpan.FromSeconds(5);
    private const int RetryCount = 3;
    private const int CircuitBreakerFailureThreshold = 2;
    private static readonly TimeSpan CircuitBreakerDuration = TimeSpan.FromMinutes(1);

    public ValueTask RecordShareAsync(Share share, CancellationToken ct = default)
    {
        Contract.RequiresNonNull(share);

        return channel.Writer.WriteAsync(share, ct);
    }

    private async Task PersistSharesAsync(IList<Share> shares)
    {
        if(clock.GetUtcNow() < circuitOpenUntil)
        {
            await WriteSharesToRecoveryFileAsync(shares);
            return;
        }

        try
        {
            await RetryHelper.ExecuteWithRetryAsync(
                () => PersistSharesCoreAsync(shares),
                RetryCount,
                attempt => TimeSpan.FromSeconds(Math.Pow(2, attempt)),
                RetryHelper.IsTransientDbException,
                OnPolicyRetry);

            consecutiveFailures = 0;
        }
        catch(Exception ex) when (RetryHelper.IsTransientDbException(ex))
        {
            consecutiveFailures++;
            if(consecutiveFailures >= CircuitBreakerFailureThreshold)
            {
                circuitOpenUntil = clock.GetUtcNow() + CircuitBreakerDuration;
                consecutiveFailures = 0;
            }

            logger.Warn(() => $"Fallback due to {ex.Source}: {ex.GetType().Name} ({ex.Message})");
            await WriteSharesToRecoveryFileAsync(shares);
        }
        catch(Exception ex)
        {
            logger.Error(ex);
        }
    }

    private async Task PersistSharesCoreAsync(IList<Share> shares)
    {
        await cf.RunTx(async (con, tx) =>
        {
            var mapped = shares.Select(ModelMapper.ToPersistenceShare).ToArray();
            await shareRepo.BatchInsertAsync(con, tx, mapped, CancellationToken.None);

            foreach(var share in shares)
            {
                if(!share.IsBlockCandidate)
                    continue;

                var blockEntity = ModelMapper.ToPersistenceBlock(share);
                blockEntity.Status = BlockStatus.Pending;
                await blockRepo.InsertAsync(con, tx, blockEntity);
            }
        });
    }

    private static void OnPolicyRetry(Exception ex, TimeSpan timeSpan, int retry)
    {
        logger.Warn(() => $"Retry {retry} in {timeSpan} due to {ex.Source}: {ex.GetType().Name} ({ex.Message})");
    }

    private async Task WriteSharesToRecoveryFileAsync(IList<Share> shares)
    {
        try
        {
            await using var stream = new FileStream(recoveryFilename, FileMode.Append, FileAccess.Write);
            await using var writer = new StreamWriter(stream, new UTF8Encoding(false));

            if(stream.Length == 0)
                WriteRecoveryFileheader(writer);

            foreach(var share in shares)
            {
                var json = JsonSerializer.Serialize(share, jsonSerializerOptions);
                await writer.WriteLineAsync(json);
            }
        }
        catch(Exception ex)
        {
            if(!hasLoggedPolicyFallbackFailure)
            {
                logger.Fatal(ex, "Fatal error during policy fallback execution. Share(s) will be lost!");
                hasLoggedPolicyFallbackFailure = true;
            }
        }
    }

    private static void WriteRecoveryFileheader(TextWriter writer)
    {
        writer.WriteLine("# The existence of this file means shares could not be committed to the database.");
        writer.WriteLine("# You should stop the pool cluster and run the following command:");
        writer.WriteLine("# miningcore -c <path-to-config> -rs <path-to-this-file>\n");
    }

    public async Task RecoverSharesAsync(string filename)
    {
        logger.Info(() => $"Recovering shares using {filename} ...");

        try
        {
            var successCount = 0;
            var failCount = 0;
            const int bufferSize = 100;

            await using var stream = new FileStream(filename, FileMode.Open, FileAccess.Read);
            using var reader = new StreamReader(stream, new UTF8Encoding(false));

            var shares = new List<Share>();
            var lastProgressUpdate = DateTime.UtcNow;

            while(!reader.EndOfStream)
            {
                var line = await reader.ReadLineAsync();

                if(string.IsNullOrEmpty(line))
                    continue;

                line = line.Trim();

                if(line.Length == 0 || line.StartsWith("#"))
                    continue;

                try
                {
                    var share = JsonSerializer.Deserialize<Share>(line, jsonSerializerOptions);
                    shares.Add(share);
                }
                catch(JsonException ex)
                {
                    logger.Error(ex, () => $"Unable to parse share record: {line}");
                    failCount++;
                }

                try
                {
                    if(shares.Count == bufferSize)
                    {
                        await PersistSharesCoreAsync(shares);

                        successCount += shares.Count;
                        shares.Clear();
                    }
                }
                catch(Exception ex)
                {
                    logger.Error(ex, () => "Unable to import shares");
                    failCount++;
                }

                var now = DateTime.UtcNow;

                if(now - lastProgressUpdate > TimeSpan.FromSeconds(10))
                {
                    logger.Info($"{successCount} shares imported");
                    lastProgressUpdate = now;
                }
            }

            try
            {
                if(shares.Count > 0)
                {
                    await PersistSharesCoreAsync(shares);

                    successCount += shares.Count;
                }
            }
            catch(Exception ex)
            {
                logger.Error(ex, () => "Unable to import shares");
                failCount++;
            }

            if(failCount == 0)
                logger.Info(() => $"Successfully imported {successCount} shares");
            else
                logger.Warn(() => $"Successfully imported {successCount} shares with {failCount} failures");
        }
        catch(FileNotFoundException)
        {
            logger.Error(() => $"Recovery file {filename} was not found");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        logger.Info(() => "Online");

        var batch = new List<Share>(BatchSize);

        try
        {
            while(!ct.IsCancellationRequested)
            {
                if(!await channel.Reader.WaitToReadAsync(ct))
                    break;

                while(batch.Count < BatchSize && channel.Reader.TryRead(out var share))
                    batch.Add(share);

                if(batch.Count < BatchSize)
                {
                    using var batchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    batchCts.CancelAfter(BatchInterval);

                    try
                    {
                        while(batch.Count < BatchSize && await channel.Reader.WaitToReadAsync(batchCts.Token))
                        {
                            while(batch.Count < BatchSize && channel.Reader.TryRead(out var share))
                                batch.Add(share);
                        }
                    }
                    catch(OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        // Flush interval elapsed
                    }
                }

                if(batch.Count > 0)
                {
                    await PersistSharesAsync(batch);
                    batch.Clear();
                }
            }
        }
        catch(OperationCanceledException)
        {
            // Shutting down cleanly; flush any buffered shares below
        }
        catch(Exception ex)
        {
            logger.Fatal(() => $"Terminated due to error {ex}");
            throw;
        }
        finally
        {
            while(channel.Reader.TryRead(out var share))
                batch.Add(share);

            if(batch.Count > 0)
                await PersistSharesAsync(batch);

            logger.Info(() => "Offline");
        }
    }
}
