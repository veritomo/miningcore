using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Miningcore.Configuration;
using Miningcore.Contracts;
using Miningcore.Extensions;
using Miningcore.Mapping;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Postgres.Repositories;
using Miningcore.Serialization;
using Miningcore.Util;
using Npgsql;
using Share = Miningcore.Blockchain.Share;

namespace Miningcore.Mining;

/// <summary>
/// Asynchronously persist shares produced by the pool
/// </summary>
public class ShareRecorder : BackgroundService
{
    public ShareRecorder(
        NpgsqlDataSource cf,
        ShareRepository shareRepo,
        BlockRepository blockRepo,
        ClusterConfig clusterConfig,
        TimeProvider clock,
        ILogger<ShareRecorder> logger)
    {
        Contract.RequiresNonNull(cf);
        Contract.RequiresNonNull(shareRepo);
        Contract.RequiresNonNull(blockRepo);
        Contract.RequiresNonNull(clock);
        Contract.RequiresNonNull(logger);

        this.cf = cf;
        this.clock = clock;
        this.logger = logger;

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

    private readonly ILogger<ShareRecorder> logger;
    private readonly ShareRepository shareRepo;
    private readonly BlockRepository blockRepo;
    private readonly NpgsqlDataSource cf;
    private readonly TimeProvider clock;
    private readonly Channel<Share> channel;
    private readonly string recoveryFilename;
    private readonly SemaphoreSlim recoveryFileLock = new(1, 1);

    private bool hasLoggedPolicyFallbackFailure;
    private int consecutiveFailures;
    private DateTimeOffset circuitOpenUntil = DateTimeOffset.MinValue;

    private const int ChannelCapacity = 262_144;
    private const int BatchSize = 4_096;
    private static readonly TimeSpan BatchInterval = TimeSpan.FromSeconds(1);
    private const int RetryCount = 3;
    private const int CircuitBreakerFailureThreshold = 2;
    private static readonly TimeSpan CircuitBreakerDuration = TimeSpan.FromMinutes(1);

    public ValueTask RecordShareAsync(Share share, CancellationToken ct = default)
    {
        Contract.RequiresNonNull(share);

        if(channel.Writer.TryWrite(share))
            return ValueTask.CompletedTask;

        return new ValueTask(WriteSharesToRecoveryFileAsync([share]));
    }

    public override void Dispose()
    {
        recoveryFileLock.Dispose();
        base.Dispose();
        GC.SuppressFinalize(this);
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
        catch(Exception ex) when(RetryHelper.IsTransientDbException(ex))
        {
            consecutiveFailures++;
            if(consecutiveFailures >= CircuitBreakerFailureThreshold)
            {
                circuitOpenUntil = clock.GetUtcNow() + CircuitBreakerDuration;
                consecutiveFailures = 0;
            }

            logger.LogWarning(ex, "Fallback due to {Source}: {ExceptionType} ({Message})", ex.Source, ex.GetType().Name, ex.Message);
            await WriteSharesToRecoveryFileAsync(shares);
        }
        catch(Exception ex)
        {
            logger.LogError(ex, "Unexpected error persisting shares");
        }
    }

    private async Task PersistSharesCoreAsync(IList<Share> shares)
    {
        var utcDates = ExtractUtcDates(shares);
        if(!shareRepo.AreAllPartitionsEnsured(utcDates))
            await cf.Run(con => shareRepo.EnsurePartitionsAsync(con, utcDates));

        try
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
        catch
        {
            shareRepo.InvalidateIdentityCache();
            throw;
        }
    }

    private static List<DateOnly> ExtractUtcDates(IList<Share> shares)
    {
        var dates = new List<DateOnly>(1);
        foreach(var share in shares)
        {
            var utc = share.Created.Kind == DateTimeKind.Utc
                ? share.Created
                : DateTime.SpecifyKind(share.Created, DateTimeKind.Utc);
            var date = DateOnly.FromDateTime(utc);
            if(!dates.Contains(date))
                dates.Add(date);
        }

        return dates;
    }

    private void OnPolicyRetry(Exception ex, TimeSpan timeSpan, int retry)
    {
        logger.LogWarning(ex, "Retry {Retry} in {Delay} due to {Source}: {ExceptionType} ({Message})",
            retry, timeSpan, ex.Source, ex.GetType().Name, ex.Message);
    }

    private async Task WriteSharesToRecoveryFileAsync(IList<Share> shares)
    {
        await recoveryFileLock.WaitAsync();
        try
        {
            await using var stream = new FileStream(recoveryFilename, FileMode.Append, FileAccess.Write);
            await using var writer = new StreamWriter(stream, new UTF8Encoding(false));

            if(stream.Length == 0)
                WriteRecoveryFileheader(writer);

            foreach(var share in shares)
            {
                var json = JsonSerializer.Serialize(share, MiningcoreJsonContext.Default.Share);
                await writer.WriteLineAsync(json);
            }
        }
        catch(Exception ex)
        {
            if(!hasLoggedPolicyFallbackFailure)
            {
                logger.LogCritical(ex, "Fatal error during policy fallback execution. Share(s) will be lost!");
                hasLoggedPolicyFallbackFailure = true;
            }
        }
        finally
        {
            recoveryFileLock.Release();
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
        logger.LogInformation("Recovering shares using {Filename} ...", filename);

        try
        {
            var successCount = 0;
            var failCount = 0;
            const int bufferSize = 1000;

            await using var stream = new FileStream(filename, FileMode.Open, FileAccess.Read);
            using var reader = new StreamReader(stream, new UTF8Encoding(false));

            var shares = new List<Share>(bufferSize);
            var lastProgressUpdate = clock.GetUtcNow().UtcDateTime;

            while(await reader.ReadLineAsync() is { } line)
            {
                if(string.IsNullOrEmpty(line))
                    continue;

                line = line.Trim();

                if(line.Length == 0 || line.StartsWith('#'))
                    continue;

                try
                {
                    var share = JsonSerializer.Deserialize(line, MiningcoreJsonContext.Default.Share);
                    if(share != null)
                        shares.Add(share);
                }
                catch(JsonException ex)
                {
                    logger.LogError(ex, "Unable to parse share record: {Line}", line);
                    failCount++;
                }

                if(shares.Count >= bufferSize)
                {
                    try
                    {
                        await PersistSharesCoreAsync(shares);
                        successCount += shares.Count;
                    }
                    catch(Exception ex)
                    {
                        logger.LogError(ex, "Unable to import shares");
                        failCount += shares.Count;
                    }
                    finally
                    {
                        shares.Clear();
                    }
                }

                var now = clock.GetUtcNow().UtcDateTime;

                if(now - lastProgressUpdate > TimeSpan.FromSeconds(10))
                {
                    logger.LogInformation("{SuccessCount} shares imported", successCount);
                    lastProgressUpdate = now;
                }
            }

            if(shares.Count > 0)
            {
                try
                {
                    await PersistSharesCoreAsync(shares);
                    successCount += shares.Count;
                }
                catch(Exception ex)
                {
                    logger.LogError(ex, "Unable to import shares");
                    failCount += shares.Count;
                }
                finally
                {
                    shares.Clear();
                }
            }

            if(failCount == 0)
                logger.LogInformation("Successfully imported {SuccessCount} shares", successCount);
            else
                logger.LogWarning("Successfully imported {SuccessCount} shares with {FailCount} failures", successCount, failCount);
        }
        catch(FileNotFoundException)
        {
            logger.LogError("Recovery file {Filename} was not found", filename);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Online");

        var todayUtc = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        try
        {
            await cf.Run(con => shareRepo.EnsurePartitionsForRangeAsync(
                con, todayUtc.AddDays(-1), todayUtc.AddDays(7), stoppingToken), stoppingToken);
        }
        catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested)
        {
            logger.LogInformation("Offline");
            return;
        }
        catch(Exception ex)
        {
            logger.LogWarning(ex, "Failed to pre-create share partitions on startup; will retry on batch insert");
        }

        var batch = new List<Share>(BatchSize);

        try
        {
            while(!stoppingToken.IsCancellationRequested)
            {
                if(!await channel.Reader.WaitToReadAsync(stoppingToken))
                    break;

                while(batch.Count < BatchSize && channel.Reader.TryRead(out var share))
                    batch.Add(share);

                if(batch.Count < BatchSize)
                {
                    using var batchCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    batchCts.CancelAfter(BatchInterval);

                    try
                    {
                        while(batch.Count < BatchSize && await channel.Reader.WaitToReadAsync(batchCts.Token))
                        {
                            while(batch.Count < BatchSize && channel.Reader.TryRead(out var share))
                                batch.Add(share);
                        }
                    }
                    catch(OperationCanceledException) when(!stoppingToken.IsCancellationRequested)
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
            logger.LogCritical(ex, "Terminated due to error");
            throw;
        }
        finally
        {
            while(channel.Reader.TryRead(out var share))
            {
                batch.Add(share);
                if(batch.Count >= BatchSize)
                {
                    await PersistSharesAsync(batch);
                    batch.Clear();
                }
            }

            if(batch.Count > 0)
            {
                await PersistSharesAsync(batch);
                batch.Clear();
            }

            logger.LogInformation("Offline");
        }
    }
}
