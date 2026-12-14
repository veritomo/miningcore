using System.Data;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Miningcore.Api.Extensions;
using Miningcore.Api.Requests;
using Miningcore.Api.Responses;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Mapping;
using Miningcore.Notifications;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Model.Projections;
using Miningcore.Persistence.Postgres.Repositories;
using Miningcore.Util;
using Npgsql;

namespace Miningcore.Api;

public static class ApiEndpoints
{
    private static readonly BlockStatus[] DefaultBlockStates =
        [BlockStatus.Confirmed, BlockStatus.Pending, BlockStatus.Orphaned];

    public static IEndpointRouteBuilder MapMiningcoreApi(this IEndpointRouteBuilder endpoints, ClusterConfig clusterConfig)
    {
        var poolConfig = clusterConfig.Pool;
        var logger = endpoints.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Miningcore.Api");

        // Metrics
        endpoints.MapGet("/metrics", (MetricsPublisher metrics) =>
            Results.Text(metrics.RenderPrometheusText(), "text/plain; version=0.0.4; charset=utf-8"));

        // Utility endpoints
        endpoints.MapGet("/api/health-check", () => Results.Text("👍", "text/plain; charset=utf-8"));

        endpoints.MapGet("/api/help", (EndpointDataSource endpointDataSource) =>
        {
            var lines = endpointDataSource.Endpoints
                .OfType<RouteEndpoint>()
                .Where(x => x.RoutePattern.RawText?.StartsWith("/api", StringComparison.Ordinal) == true)
                .Select(x =>
                {
                    var method = x.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.FirstOrDefault() ?? "GET";
                    var template = (x.RoutePattern.RawText ?? string.Empty).TrimStart('/');
                    return $"{method,-5} -> {template}";
                });

            var result = string.Join("\n", lines).Replace("{", "<").Replace("}", ">") + "\n";
            return Results.Text(result, "text/plain; charset=utf-8");
        });

        // Pool endpoints
        endpoints.MapGet("/api/pool", async (
            NpgsqlDataSource cf,
            StatsRepository statsRepo,
            BlockRepository blocksRepo,
            ShareRepository shareRepo,
            TimeProvider clock,
            BitcoinPool pool,
            CancellationToken ct,
            uint topMinersRange = 24) =>
        {
            return new GetPoolResponse
            {
                Pool = await BuildPoolInfoAsync(poolConfig, cf, statsRepo, blocksRepo, shareRepo, clock, pool, topMinersRange, ct)
            };
        });

        endpoints.MapGet("/api/pool/performance", async (
            NpgsqlDataSource cf,
            StatsRepository statsRepo,
            TimeProvider clock,
            CancellationToken ct,
            SampleRange r = SampleRange.Day,
            SampleInterval i = SampleInterval.Hour) =>
        {
            var end = clock.GetUtcNow().UtcDateTime;
            var start = r switch
            {
                SampleRange.Day => end.AddDays(-1),
                SampleRange.Month => end.AddDays(-30),
                _ => throw new ApiException("invalid interval")
            };

            var stats = await cf.Run(con => statsRepo.GetPoolPerformanceBetweenAsync(con, i, start, end, ct));

            return new GetPoolStatsResponse
            {
                Stats = stats.Select(ModelMapper.ToApiAggregatedPoolStats).ToArray()
            };
        });

        endpoints.MapGet("/api/miners", async (
            NpgsqlDataSource cf,
            StatsRepository statsRepo,
            TimeProvider clock,
            CancellationToken ct,
            int page = 0,
            int pageSize = 15,
            uint topMinersRange = 24) =>
        {
            var start = clock.GetUtcNow().UtcDateTime.AddHours(-topMinersRange);

            return (await cf.Run(con => statsRepo.PagePoolMinersByHashrateAsync(con, start, page, pageSize, ct)))
                .Select(ModelMapper.ToApiMinerPerformanceStats)
                .ToArray();
        });

        endpoints.MapGet("/api/blocks", async (
            NpgsqlDataSource cf,
            BlockRepository blocksRepo,
            CancellationToken ct,
            int page = 0,
            int pageSize = 15,
            string[]? state = null) =>
        {
            var blockStates = ParseBlockStates(state);

            var blocks = (await cf.Run(con => blocksRepo.PageBlocksAsync(con, blockStates, page, pageSize, ct)))
                .Select(ModelMapper.ToApiBlock)
                .ToArray();

            return EnrichBlocks(blocks);
        });

        endpoints.MapGet("/api/v2/blocks", async (
            NpgsqlDataSource cf,
            BlockRepository blocksRepo,
            CancellationToken ct,
            int page = 0,
            int pageSize = 15,
            string[]? state = null) =>
        {
            var blockStates = ParseBlockStates(state);

            uint pageCount = (uint) Math.Floor((await cf.Run(con => blocksRepo.GetPoolBlockCountAsync(con, ct))) / (double) pageSize);
            var blocks = (await cf.Run(con => blocksRepo.PageBlocksAsync(con, blockStates, page, pageSize, ct)))
                .Select(ModelMapper.ToApiBlock)
                .ToArray();

            return new PagedResultResponse<Responses.Block[]>(EnrichBlocks(blocks), pageCount);
        });

        endpoints.MapGet("/api/payments", async (
            NpgsqlDataSource cf,
            PaymentRepository paymentsRepo,
            CancellationToken ct,
            int page = 0,
            int pageSize = 15) =>
        {
            var payments = (await cf.Run(con => paymentsRepo.PagePaymentsAsync(con, null, page, pageSize, ct)))
                .Select(ModelMapper.ToApiPayment)
                .ToArray();

            return EnrichPayments(payments);
        });

        endpoints.MapGet("/api/v2/payments", async (
            NpgsqlDataSource cf,
            PaymentRepository paymentsRepo,
            CancellationToken ct,
            int page = 0,
            int pageSize = 15) =>
        {
            uint pageCount = (uint) Math.Floor((await cf.Run(con => paymentsRepo.GetPaymentsCountAsync(con, null, ct))) / (double) pageSize);
            var payments = (await cf.Run(con => paymentsRepo.PagePaymentsAsync(con, null, page, pageSize, ct)))
                .Select(ModelMapper.ToApiPayment)
                .ToArray();

            return new PagedResultResponse<Responses.Payment[]>(EnrichPayments(payments), pageCount);
        });

        endpoints.MapGet("/api/miners/{address}", async (
            string address,
            NpgsqlDataSource cf,
            StatsRepository statsRepo,
            TimeProvider clock,
            CancellationToken ct,
            SampleRange perfMode = SampleRange.Day) =>
        {
            ValidateMinerAddress(address);

            var statsResult = await cf.RunTx((con, tx) =>
                statsRepo.GetMinerStatsAsync(con, tx, address, ct), true, IsolationLevel.Serializable);

            if(statsResult == null)
                return null;

            var stats = ModelMapper.ToApiMinerStats(statsResult);

            if(statsResult.LastPayment != null)
            {
                stats.LastPayment = statsResult.LastPayment.Created;
                stats.LastPaymentLink = string.Format(BitcoinConstants.ExplorerTxLink, statsResult.LastPayment.TransactionConfirmationData);
            }

            stats.PerformanceSamples = await GetMinerPerformanceAsync(perfMode, address, cf, statsRepo, clock, ct);
            return stats;
        });

        endpoints.MapGet("/api/miners/{address}/payments", async (
            string address,
            NpgsqlDataSource cf,
            PaymentRepository paymentsRepo,
            CancellationToken ct,
            int page = 0,
            int pageSize = 15) =>
        {
            ValidateMinerAddress(address);

            var payments = (await cf.Run(con => paymentsRepo.PagePaymentsAsync(con, address, page, pageSize, ct)))
                .Select(ModelMapper.ToApiPayment)
                .ToArray();

            return EnrichPayments(payments);
        });

        endpoints.MapGet("/api/v2/miners/{address}/payments", async (
            string address,
            NpgsqlDataSource cf,
            PaymentRepository paymentsRepo,
            CancellationToken ct,
            int page = 0,
            int pageSize = 15) =>
        {
            ValidateMinerAddress(address);

            uint pageCount = (uint) Math.Floor((await cf.Run(con => paymentsRepo.GetPaymentsCountAsync(con, address, ct))) / (double) pageSize);
            var payments = (await cf.Run(con => paymentsRepo.PagePaymentsAsync(con, address, page, pageSize, ct)))
                .Select(ModelMapper.ToApiPayment)
                .ToArray();

            return new PagedResultResponse<Responses.Payment[]>(EnrichPayments(payments), pageCount);
        });

        endpoints.MapGet("/api/miners/{address}/balancechanges", async (
            string address,
            NpgsqlDataSource cf,
            PaymentRepository paymentsRepo,
            CancellationToken ct,
            int page = 0,
            int pageSize = 15) =>
        {
            ValidateMinerAddress(address);

            return (await cf.Run(con => paymentsRepo.PageBalanceChangesAsync(con, address, page, pageSize, ct)))
                .Select(ModelMapper.ToApiBalanceChange)
                .ToArray();
        });

        endpoints.MapGet("/api/v2/miners/{address}/balancechanges", async (
            string address,
            NpgsqlDataSource cf,
            PaymentRepository paymentsRepo,
            CancellationToken ct,
            int page = 0,
            int pageSize = 15) =>
        {
            ValidateMinerAddress(address);

            uint pageCount = (uint) Math.Floor((await cf.Run(con => paymentsRepo.GetBalanceChangesCountAsync(con, address))) / (double) pageSize);
            var balanceChanges = (await cf.Run(con => paymentsRepo.PageBalanceChangesAsync(con, address, page, pageSize, ct)))
                .Select(ModelMapper.ToApiBalanceChange)
                .ToArray();

            return new PagedResultResponse<Responses.BalanceChange[]>(balanceChanges, pageCount);
        });

        endpoints.MapGet("/api/miners/{address}/earnings/daily", async (
            string address,
            NpgsqlDataSource cf,
            PaymentRepository paymentsRepo,
            CancellationToken ct,
            int page = 0,
            int pageSize = 15) =>
        {
            ValidateMinerAddress(address);

            return (await cf.Run(con => paymentsRepo.PageMinerPaymentsByDayAsync(con, address, page, pageSize, ct)))
                .ToArray();
        });

        endpoints.MapGet("/api/v2/miners/{address}/earnings/daily", async (
            string address,
            NpgsqlDataSource cf,
            PaymentRepository paymentsRepo,
            CancellationToken ct,
            int page = 0,
            int pageSize = 15) =>
        {
            ValidateMinerAddress(address);

            uint pageCount = (uint) Math.Floor((await cf.Run(con => paymentsRepo.GetMinerPaymentsByDayCountAsync(con, address))) / (double) pageSize);
            var earnings = (await cf.Run(con => paymentsRepo.PageMinerPaymentsByDayAsync(con, address, page, pageSize, ct)))
                .ToArray();

            return new PagedResultResponse<AmountByDate[]>(earnings, pageCount);
        });

        endpoints.MapGet("/api/miners/{address}/performance", async (
            string address,
            NpgsqlDataSource cf,
            StatsRepository statsRepo,
            TimeProvider clock,
            CancellationToken ct,
            SampleRange mode = SampleRange.Day) =>
        {
            ValidateMinerAddress(address);

            return await GetMinerPerformanceAsync(mode, address, cf, statsRepo, clock, ct);
        });

        endpoints.MapGet("/api/miners/{address}/settings", async (
            string address,
            NpgsqlDataSource cf,
            MinerRepository minerRepo) =>
        {
            ValidateMinerAddress(address);

            var result = await cf.Run(con => minerRepo.GetSettingsAsync(con, null, address));
            if(result == null)
                throw new ApiException("No settings found", HttpStatusCode.NotFound);

            return ModelMapper.ToApiMinerSettings(result);
        });

        endpoints.MapPost("/api/miners/{address}/settings", async (
            string address,
            UpdateMinerSettingsRequest? request,
            NpgsqlDataSource cf,
            MinerRepository minerRepo,
            ShareRepository shareRepo,
            CancellationToken ct) =>
        {
            ValidateMinerAddress(address);

            if(request?.Settings == null)
                throw new ApiException("Invalid or missing settings", HttpStatusCode.BadRequest);

            if(!IPAddress.TryParse(request.IpAddress, out var requestIp))
                throw new ApiException("Invalid IP address", HttpStatusCode.BadRequest);

            var ips = await cf.Run(con => shareRepo.GetRecentyUsedIpAddressesAsync(con, null, address, ct));
            if(ips == null || ips.Length == 0)
                throw new ApiException("Address not recently used for mining", HttpStatusCode.NotFound);

            if(!ips.Any(x => IPAddress.TryParse(x, out var ipAddress) && ipAddress.IsEqual(requestIp)))
                throw new ApiException("None of the recently used IP addresses matches the request", HttpStatusCode.Forbidden);

            return await UpdateMinerSettingsAsync(poolConfig, address, request.Settings, cf, minerRepo, logger);
        });

        // Admin endpoints
        endpoints.MapGet("/api/admin/stats/gc", () => new AdminGcStats
        {
            GcGen0 = GC.CollectionCount(0),
            GcGen1 = GC.CollectionCount(1),
            GcGen2 = GC.CollectionCount(2),
            MemAllocated = FormatUtil.FormatCapacity(GC.GetTotalMemory(false))
        });

        endpoints.MapPost("/api/admin/forcegc", () =>
        {
            GC.Collect(2, GCCollectionMode.Forced);
            return "Ok";
        });

        endpoints.MapGet("/api/admin/miners/{address}/getbalance", async (
            string address,
            NpgsqlDataSource cf,
            BalanceRepository balanceRepo) =>
        {
            return await cf.Run(con => balanceRepo.GetBalanceAsync(con, address));
        });

        endpoints.MapGet("/api/admin/miners/{address}/settings", async (
            string address,
            NpgsqlDataSource cf,
            MinerRepository minerRepo) =>
        {
            ValidateMinerAddress(address);

            var result = await cf.Run(con => minerRepo.GetSettingsAsync(con, null, address));
            if(result == null)
                throw new ApiException("No settings found", HttpStatusCode.NotFound);

            return ModelMapper.ToApiMinerSettings(result);
        });

        endpoints.MapPost("/api/admin/miners/{address}/settings", async (
            string address,
            Responses.MinerSettings? settings,
            NpgsqlDataSource cf,
            MinerRepository minerRepo) =>
        {
            ValidateMinerAddress(address);

            if(settings == null)
                throw new ApiException("Invalid or missing settings", HttpStatusCode.BadRequest);

            return await UpdateMinerSettingsAsync(poolConfig, address, settings, cf, minerRepo, logger);
        });

        return endpoints;
    }

    private static void ValidateMinerAddress(string address)
    {
        if(string.IsNullOrEmpty(address))
            throw new ApiException("Invalid or missing miner address", HttpStatusCode.NotFound);
    }

    private static BlockStatus[] ParseBlockStates(string[]? state)
    {
        if(state is not { Length: > 0 })
            return DefaultBlockStates;

        var parsed = new BlockStatus[state.Length];
        for(var i = 0; i < state.Length; i++)
        {
            if(!Enum.TryParse<BlockStatus>(state[i], ignoreCase: true, out parsed[i]))
                throw new ApiException("Invalid block state");
        }

        return parsed;
    }

    private static async Task<PoolInfo> BuildPoolInfoAsync(
        PoolConfig config,
        NpgsqlDataSource cf,
        StatsRepository statsRepo,
        BlockRepository blocksRepo,
        ShareRepository shareRepo,
        TimeProvider clock,
        BitcoinPool pool,
        uint topMinersRange,
        CancellationToken ct)
    {
        var stats = await cf.Run(con => statsRepo.GetLastPoolStatsAsync(con, ct));

        var result = config.ToPoolInfo(stats, pool);
        result.TotalPaid = await cf.Run(con => statsRepo.GetTotalPoolPaymentsAsync(con, ct));
        result.TotalBlocks = await cf.Run(con => blocksRepo.GetPoolBlockCountAsync(con, ct));
        var lastBlockTime = await cf.Run(con => blocksRepo.GetLastPoolBlockTimeAsync(con));
        result.LastPoolBlockTime = lastBlockTime;

        if(lastBlockTime.HasValue)
        {
            var poolEffort = await cf.Run(con =>
                shareRepo.GetEffortBetweenCreatedAsync(con, pool.ShareMultiplier, lastBlockTime.Value, clock.GetUtcNow().UtcDateTime));
            result.PoolEffort = poolEffort ?? 0;
        }

        var from = clock.GetUtcNow().UtcDateTime.AddHours(-topMinersRange);
        var minersByHashrate = await cf.Run(con => statsRepo.PagePoolMinersByHashrateAsync(con, from, 0, 15, ct));
        result.TopMiners = minersByHashrate.Select(ModelMapper.ToApiMinerPerformanceStats).ToArray();

        return result;
    }

    private static async Task<Responses.MinerSettings> UpdateMinerSettingsAsync(
        PoolConfig pool,
        string address,
        Responses.MinerSettings settings,
        NpgsqlDataSource cf,
        MinerRepository minerRepo,
        ILogger logger)
    {
        var mapped = ModelMapper.ToModel(settings);

        if(pool.PaymentProcessing != null)
            mapped.PaymentThreshold = Math.Max(mapped.PaymentThreshold, pool.PaymentProcessing.MinimumPayment);

        mapped.Address = address;

        var result = await cf.RunTx(async (con, tx) =>
        {
            await minerRepo.UpdateSettingsAsync(con, tx, mapped);
            return await minerRepo.GetSettingsAsync(con, tx, mapped.Address);
        });

        var sanitizedAddress = address.Replace("\r", string.Empty).Replace("\n", string.Empty);
        logger.LogInformation("Updated settings for miner {Address}", sanitizedAddress);

        return ModelMapper.ToApiMinerSettings(result!);
    }

    private static async Task<Responses.WorkerPerformanceStatsContainer[]> GetMinerPerformanceAsync(
        SampleRange mode,
        string address,
        NpgsqlDataSource cf,
        StatsRepository statsRepo,
        TimeProvider clock,
        CancellationToken ct)
    {
        Persistence.Model.Projections.WorkerPerformanceStatsContainer[] stats;
        var end = clock.GetUtcNow().UtcDateTime;
        DateTime start;

        switch(mode)
        {
            case SampleRange.Hour:
                end = end.AddSeconds(-end.Second);
                start = end.AddHours(-1);
                stats = await cf.Run(con => statsRepo.GetMinerPerformanceBetweenThreeMinutelyAsync(con, address, start, end, ct));
                break;

            case SampleRange.Day:
                if(end.Minute < 30)
                    end = end.AddHours(-1);

                end = end.AddMinutes(-end.Minute);
                end = end.AddSeconds(-end.Second);
                start = end.AddDays(-1);
                stats = await cf.Run(con => statsRepo.GetMinerPerformanceBetweenHourlyAsync(con, address, start, end, ct));
                break;

            case SampleRange.Month:
                if(end.Hour < 12)
                    end = end.AddDays(-1);

                end = end.Date;
                start = end.AddMonths(-1);
                stats = await cf.Run(con => statsRepo.GetMinerPerformanceBetweenDailyAsync(con, address, start, end, ct));
                break;

            default:
                throw new ApiException("invalid interval");
        }

        return stats.Select(static x => ModelMapper.ToApiWorkerPerformanceStatsContainer(x)!).ToArray();
    }

    private static Responses.Block[] EnrichBlocks(Responses.Block[] blocks)
    {
        foreach(var block in blocks)
        {
            if(!string.IsNullOrEmpty(block.Hash))
                block.InfoLink = string.Format(BitcoinConstants.ExplorerBlockLink, block.Hash);
        }

        return blocks;
    }

    private static Responses.Payment[] EnrichPayments(Responses.Payment[] payments)
    {
        foreach(var payment in payments)
        {
            payment.TransactionInfoLink = string.Format(BitcoinConstants.ExplorerTxLink, payment.TransactionConfirmationData);
            payment.AddressInfoLink = string.Format(BitcoinConstants.ExplorerAccountLink, payment.Address);
        }

        return payments;
    }
}
