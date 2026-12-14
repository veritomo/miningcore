using System.Collections.Concurrent;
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
using Miningcore.Blockchain;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Mapping;
using Miningcore.Mining;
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
        var enabledPools = new HashSet<string>(clusterConfig.Pools.Where(x => x.Enabled).Select(x => x.Id));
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

        // Cluster endpoints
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
                .Where(x => enabledPools.Contains(x.PoolId))
                .ToArray();

            return EnrichBlocks(blocks);
        });

        // Pool endpoints
        endpoints.MapGet("/api/pools", async (
            NpgsqlDataSource cf,
            StatsRepository statsRepo,
            BlockRepository blocksRepo,
            ShareRepository shareRepo,
            TimeProvider clock,
            ConcurrentDictionary<string, BitcoinPool> pools,
            CancellationToken ct,
            uint topMinersRange = 24) =>
        {
            return new GetPoolsResponse
            {
                Pools = await Task.WhenAll(clusterConfig.Pools.Where(x => x.Enabled).Select(config =>
                    BuildPoolInfoAsync(config, cf, statsRepo, blocksRepo, shareRepo, clock, pools, topMinersRange, ct)))
            };
        });

        endpoints.MapGet("/api/pools/{poolId}", async (
            string poolId,
            NpgsqlDataSource cf,
            StatsRepository statsRepo,
            BlockRepository blocksRepo,
            ShareRepository shareRepo,
            TimeProvider clock,
            ConcurrentDictionary<string, BitcoinPool> pools,
            CancellationToken ct,
            uint topMinersRange = 24) =>
        {
            var pool = GetPool(clusterConfig, poolId);
            return new GetPoolResponse
            {
                Pool = await BuildPoolInfoAsync(pool, cf, statsRepo, blocksRepo, shareRepo, clock, pools, topMinersRange, ct)
            };
        });

        endpoints.MapGet("/api/pools/{poolId}/performance", async (
            string poolId,
            NpgsqlDataSource cf,
            StatsRepository statsRepo,
            TimeProvider clock,
            CancellationToken ct,
            SampleRange r = SampleRange.Day,
            SampleInterval i = SampleInterval.Hour) =>
        {
            var pool = GetPool(clusterConfig, poolId);
            var end = clock.GetUtcNow().UtcDateTime;
            var start = r switch
            {
                SampleRange.Day => end.AddDays(-1),
                SampleRange.Month => end.AddDays(-30),
                _ => throw new ApiException("invalid interval")
            };

            var stats = await cf.Run(con => statsRepo.GetPoolPerformanceBetweenAsync(con, pool.Id, i, start, end, ct));

            return new GetPoolStatsResponse
            {
                Stats = stats.Select(ModelMapper.ToApiAggregatedPoolStats).ToArray()
            };
        });

        endpoints.MapGet("/api/pools/{poolId}/miners", async (
            string poolId,
            NpgsqlDataSource cf,
            StatsRepository statsRepo,
            TimeProvider clock,
            CancellationToken ct,
            int page = 0,
            int pageSize = 15,
            uint topMinersRange = 24) =>
        {
            var pool = GetPool(clusterConfig, poolId);
            var start = clock.GetUtcNow().UtcDateTime.AddHours(-topMinersRange);

            return (await cf.Run(con => statsRepo.PagePoolMinersByHashrateAsync(con, pool.Id, start, page, pageSize, ct)))
                .Select(ModelMapper.ToApiMinerPerformanceStats)
                .ToArray();
        });

        endpoints.MapGet("/api/pools/{poolId}/blocks", async (
            string poolId,
            NpgsqlDataSource cf,
            BlockRepository blocksRepo,
            CancellationToken ct,
            int page = 0,
            int pageSize = 15,
            string[]? state = null) =>
        {
            var pool = GetPool(clusterConfig, poolId);
            var blockStates = ParseBlockStates(state);

            var blocks = (await cf.Run(con => blocksRepo.PageBlocksAsync(con, pool.Id, blockStates, page, pageSize, ct)))
                .Select(ModelMapper.ToApiBlock)
                .ToArray();

            return EnrichBlocks(blocks);
        });

        endpoints.MapGet("/api/v2/pools/{poolId}/blocks", async (
            string poolId,
            NpgsqlDataSource cf,
            BlockRepository blocksRepo,
            CancellationToken ct,
            int page = 0,
            int pageSize = 15,
            string[]? state = null) =>
        {
            var pool = GetPool(clusterConfig, poolId);
            var blockStates = ParseBlockStates(state);

            uint pageCount = (uint) Math.Floor((await cf.Run(con => blocksRepo.GetPoolBlockCountAsync(con, poolId, ct))) / (double) pageSize);
            var blocks = (await cf.Run(con => blocksRepo.PageBlocksAsync(con, pool.Id, blockStates, page, pageSize, ct)))
                .Select(ModelMapper.ToApiBlock)
                .ToArray();

            return new PagedResultResponse<Responses.Block[]>(EnrichBlocks(blocks), pageCount);
        });

        endpoints.MapGet("/api/pools/{poolId}/payments", async (
            string poolId,
            NpgsqlDataSource cf,
            PaymentRepository paymentsRepo,
            CancellationToken ct,
            int page = 0,
            int pageSize = 15) =>
        {
            var pool = GetPool(clusterConfig, poolId);

            var payments = (await cf.Run(con => paymentsRepo.PagePaymentsAsync(con, pool.Id, null, page, pageSize, ct)))
                .Select(ModelMapper.ToApiPayment)
                .ToArray();

            return EnrichPayments(payments);
        });

        endpoints.MapGet("/api/v2/pools/{poolId}/payments", async (
            string poolId,
            NpgsqlDataSource cf,
            PaymentRepository paymentsRepo,
            CancellationToken ct,
            int page = 0,
            int pageSize = 15) =>
        {
            var pool = GetPool(clusterConfig, poolId);

            uint pageCount = (uint) Math.Floor((await cf.Run(con => paymentsRepo.GetPaymentsCountAsync(con, poolId, null, ct))) / (double) pageSize);
            var payments = (await cf.Run(con => paymentsRepo.PagePaymentsAsync(con, pool.Id, null, page, pageSize, ct)))
                .Select(ModelMapper.ToApiPayment)
                .ToArray();

            return new PagedResultResponse<Responses.Payment[]>(EnrichPayments(payments), pageCount);
        });

        endpoints.MapGet("/api/pools/{poolId}/miners/{address}", async (
            string poolId,
            string address,
            NpgsqlDataSource cf,
            StatsRepository statsRepo,
            TimeProvider clock,
            CancellationToken ct,
            SampleRange perfMode = SampleRange.Day) =>
        {
            var pool = GetPool(clusterConfig, poolId);
            ValidateMinerAddress(address);

            var statsResult = await cf.RunTx((con, tx) =>
                statsRepo.GetMinerStatsAsync(con, tx, pool.Id, address, ct), true, IsolationLevel.Serializable);

            if(statsResult == null)
                return null;

            var stats = ModelMapper.ToApiMinerStats(statsResult);

            if(statsResult.LastPayment != null)
            {
                stats.LastPayment = statsResult.LastPayment.Created;
                stats.LastPaymentLink = string.Format(BitcoinConstants.ExplorerTxLink, statsResult.LastPayment.TransactionConfirmationData);
            }

            stats.PerformanceSamples = await GetMinerPerformanceAsync(perfMode, pool, address, cf, statsRepo, clock, ct);
            return stats;
        });

        endpoints.MapGet("/api/pools/{poolId}/miners/{address}/payments", async (
            string poolId,
            string address,
            NpgsqlDataSource cf,
            PaymentRepository paymentsRepo,
            CancellationToken ct,
            int page = 0,
            int pageSize = 15) =>
        {
            var pool = GetPool(clusterConfig, poolId);
            ValidateMinerAddress(address);

            var payments = (await cf.Run(con => paymentsRepo.PagePaymentsAsync(con, pool.Id, address, page, pageSize, ct)))
                .Select(ModelMapper.ToApiPayment)
                .ToArray();

            return EnrichPayments(payments);
        });

        endpoints.MapGet("/api/v2/pools/{poolId}/miners/{address}/payments", async (
            string poolId,
            string address,
            NpgsqlDataSource cf,
            PaymentRepository paymentsRepo,
            CancellationToken ct,
            int page = 0,
            int pageSize = 15) =>
        {
            var pool = GetPool(clusterConfig, poolId);
            ValidateMinerAddress(address);

            uint pageCount = (uint) Math.Floor((await cf.Run(con => paymentsRepo.GetPaymentsCountAsync(con, poolId, address, ct))) / (double) pageSize);
            var payments = (await cf.Run(con => paymentsRepo.PagePaymentsAsync(con, pool.Id, address, page, pageSize, ct)))
                .Select(ModelMapper.ToApiPayment)
                .ToArray();

            return new PagedResultResponse<Responses.Payment[]>(EnrichPayments(payments), pageCount);
        });

        endpoints.MapGet("/api/pools/{poolId}/miners/{address}/balancechanges", async (
            string poolId,
            string address,
            NpgsqlDataSource cf,
            PaymentRepository paymentsRepo,
            CancellationToken ct,
            int page = 0,
            int pageSize = 15) =>
        {
            var pool = GetPool(clusterConfig, poolId);
            ValidateMinerAddress(address);

            return (await cf.Run(con => paymentsRepo.PageBalanceChangesAsync(con, pool.Id, address, page, pageSize, ct)))
                .Select(ModelMapper.ToApiBalanceChange)
                .ToArray();
        });

        endpoints.MapGet("/api/v2/pools/{poolId}/miners/{address}/balancechanges", async (
            string poolId,
            string address,
            NpgsqlDataSource cf,
            PaymentRepository paymentsRepo,
            CancellationToken ct,
            int page = 0,
            int pageSize = 15) =>
        {
            var pool = GetPool(clusterConfig, poolId);
            ValidateMinerAddress(address);

            uint pageCount = (uint) Math.Floor((await cf.Run(con => paymentsRepo.GetBalanceChangesCountAsync(con, poolId, address))) / (double) pageSize);
            var balanceChanges = (await cf.Run(con => paymentsRepo.PageBalanceChangesAsync(con, pool.Id, address, page, pageSize, ct)))
                .Select(ModelMapper.ToApiBalanceChange)
                .ToArray();

            return new PagedResultResponse<Responses.BalanceChange[]>(balanceChanges, pageCount);
        });

        endpoints.MapGet("/api/pools/{poolId}/miners/{address}/earnings/daily", async (
            string poolId,
            string address,
            NpgsqlDataSource cf,
            PaymentRepository paymentsRepo,
            CancellationToken ct,
            int page = 0,
            int pageSize = 15) =>
        {
            var pool = GetPool(clusterConfig, poolId);
            ValidateMinerAddress(address);

            return (await cf.Run(con => paymentsRepo.PageMinerPaymentsByDayAsync(con, pool.Id, address, page, pageSize, ct)))
                .ToArray();
        });

        endpoints.MapGet("/api/v2/pools/{poolId}/miners/{address}/earnings/daily", async (
            string poolId,
            string address,
            NpgsqlDataSource cf,
            PaymentRepository paymentsRepo,
            CancellationToken ct,
            int page = 0,
            int pageSize = 15) =>
        {
            var pool = GetPool(clusterConfig, poolId);
            ValidateMinerAddress(address);

            uint pageCount = (uint) Math.Floor((await cf.Run(con => paymentsRepo.GetMinerPaymentsByDayCountAsync(con, poolId, address))) / (double) pageSize);
            var earnings = (await cf.Run(con => paymentsRepo.PageMinerPaymentsByDayAsync(con, pool.Id, address, page, pageSize, ct)))
                .ToArray();

            return new PagedResultResponse<AmountByDate[]>(earnings, pageCount);
        });

        endpoints.MapGet("/api/pools/{poolId}/miners/{address}/performance", async (
            string poolId,
            string address,
            NpgsqlDataSource cf,
            StatsRepository statsRepo,
            TimeProvider clock,
            CancellationToken ct,
            SampleRange mode = SampleRange.Day) =>
        {
            var pool = GetPool(clusterConfig, poolId);
            ValidateMinerAddress(address);

            return await GetMinerPerformanceAsync(mode, pool, address, cf, statsRepo, clock, ct);
        });

        endpoints.MapGet("/api/pools/{poolId}/miners/{address}/settings", async (
            string poolId,
            string address,
            NpgsqlDataSource cf,
            MinerRepository minerRepo) =>
        {
            var pool = GetPool(clusterConfig, poolId);
            ValidateMinerAddress(address);

            var result = await cf.Run(con => minerRepo.GetSettingsAsync(con, null, pool.Id, address));
            if(result == null)
                throw new ApiException("No settings found", HttpStatusCode.NotFound);

            return ModelMapper.ToApiMinerSettings(result);
        });

        endpoints.MapPost("/api/pools/{poolId}/miners/{address}/settings", async (
            string poolId,
            string address,
            UpdateMinerSettingsRequest? request,
            NpgsqlDataSource cf,
            MinerRepository minerRepo,
            ShareRepository shareRepo,
            CancellationToken ct) =>
        {
            var pool = GetPool(clusterConfig, poolId);
            ValidateMinerAddress(address);

            if(request?.Settings == null)
                throw new ApiException("Invalid or missing settings", HttpStatusCode.BadRequest);

            if(!IPAddress.TryParse(request.IpAddress, out var requestIp))
                throw new ApiException("Invalid IP address", HttpStatusCode.BadRequest);

            var ips = await cf.Run(con => shareRepo.GetRecentyUsedIpAddressesAsync(con, null, poolId, address, ct));
            if(ips == null || ips.Length == 0)
                throw new ApiException("Address not recently used for mining", HttpStatusCode.NotFound);

            if(!ips.Any(x => IPAddress.TryParse(x, out var ipAddress) && ipAddress.IsEqual(requestIp)))
                throw new ApiException("None of the recently used IP addresses matches the request", HttpStatusCode.Forbidden);

            return await UpdateMinerSettingsAsync(pool, address, request.Settings, cf, minerRepo, logger);
        });

        // Admin endpoints
        endpoints.MapGet("/api/admin/stats/gc", (AdminGcStats gcStats) =>
        {
            gcStats.GcGen0 = GC.CollectionCount(0);
            gcStats.GcGen1 = GC.CollectionCount(1);
            gcStats.GcGen2 = GC.CollectionCount(2);
            gcStats.MemAllocated = FormatUtil.FormatCapacity(GC.GetTotalMemory(false));
            return gcStats;
        });

        endpoints.MapPost("/api/admin/forcegc", () =>
        {
            GC.Collect(2, GCCollectionMode.Forced);
            return "Ok";
        });

        endpoints.MapGet("/api/admin/pools/{poolId}/miners/{address}/getbalance", async (
            string poolId,
            string address,
            NpgsqlDataSource cf,
            BalanceRepository balanceRepo) =>
        {
            return await cf.Run(con => balanceRepo.GetBalanceAsync(con, poolId, address));
        });

        endpoints.MapGet("/api/admin/pools/{poolId}/miners/{address}/settings", async (
            string poolId,
            string address,
            NpgsqlDataSource cf,
            MinerRepository minerRepo) =>
        {
            var pool = GetPool(clusterConfig, poolId);
            ValidateMinerAddress(address);

            var result = await cf.Run(con => minerRepo.GetSettingsAsync(con, null, pool.Id, address));
            if(result == null)
                throw new ApiException("No settings found", HttpStatusCode.NotFound);

            return ModelMapper.ToApiMinerSettings(result);
        });

        endpoints.MapPost("/api/admin/pools/{poolId}/miners/{address}/settings", async (
            string poolId,
            string address,
            Responses.MinerSettings? settings,
            NpgsqlDataSource cf,
            MinerRepository minerRepo) =>
        {
            var pool = GetPool(clusterConfig, poolId);
            ValidateMinerAddress(address);

            if(settings == null)
                throw new ApiException("Invalid or missing settings", HttpStatusCode.BadRequest);

            return await UpdateMinerSettingsAsync(pool, address, settings, cf, minerRepo, logger);
        });

        return endpoints;
    }

    private static PoolConfig GetPool(ClusterConfig clusterConfig, string poolId)
    {
        if(string.IsNullOrEmpty(poolId))
            throw new ApiException("Invalid pool id", HttpStatusCode.NotFound);

        var pool = clusterConfig.Pools.FirstOrDefault(x => x.Id == poolId && x.Enabled);
        if(pool == null)
            throw new ApiException($"Unknown pool {poolId}", HttpStatusCode.NotFound);

        return pool;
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
        ConcurrentDictionary<string, BitcoinPool> pools,
        uint topMinersRange,
        CancellationToken ct)
    {
        var stats = await cf.Run(con => statsRepo.GetLastPoolStatsAsync(con, config.Id, ct));
        pools.TryGetValue(config.Id, out var pool);

        var result = config.ToPoolInfo(stats, pool);
        result.TotalPaid = await cf.Run(con => statsRepo.GetTotalPoolPaymentsAsync(con, config.Id, ct));
        result.TotalBlocks = await cf.Run(con => blocksRepo.GetPoolBlockCountAsync(con, config.Id, ct));
        var lastBlockTime = await cf.Run(con => blocksRepo.GetLastPoolBlockTimeAsync(con, config.Id));
        result.LastPoolBlockTime = lastBlockTime;

        if(lastBlockTime.HasValue && pool != null)
        {
            var poolEffort = await cf.Run(con =>
                shareRepo.GetEffortBetweenCreatedAsync(con, config.Id, pool.ShareMultiplier, lastBlockTime.Value, clock.GetUtcNow().UtcDateTime));
            result.PoolEffort = poolEffort ?? 0;
        }

        var from = clock.GetUtcNow().UtcDateTime.AddHours(-topMinersRange);
        var minersByHashrate = await cf.Run(con => statsRepo.PagePoolMinersByHashrateAsync(con, config.Id, from, 0, 15, ct));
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

        mapped.PoolId = pool.Id;
        mapped.Address = address;

        var result = await cf.RunTx(async (con, tx) =>
        {
            await minerRepo.UpdateSettingsAsync(con, tx, mapped);
            return await minerRepo.GetSettingsAsync(con, tx, mapped.PoolId, mapped.Address);
        });

        var sanitizedAddress = address.Replace("\r", string.Empty).Replace("\n", string.Empty);
        logger.LogInformation("Updated settings for pool {PoolId}, miner {Address}", pool.Id, sanitizedAddress);

        return ModelMapper.ToApiMinerSettings(result);
    }

    private static async Task<Responses.WorkerPerformanceStatsContainer[]> GetMinerPerformanceAsync(
        SampleRange mode,
        PoolConfig pool,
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
                stats = await cf.Run(con => statsRepo.GetMinerPerformanceBetweenThreeMinutelyAsync(con, pool.Id, address, start, end, ct));
                break;

            case SampleRange.Day:
                if(end.Minute < 30)
                    end = end.AddHours(-1);

                end = end.AddMinutes(-end.Minute);
                end = end.AddSeconds(-end.Second);
                start = end.AddDays(-1);
                stats = await cf.Run(con => statsRepo.GetMinerPerformanceBetweenHourlyAsync(con, pool.Id, address, start, end, ct));
                break;

            case SampleRange.Month:
                if(end.Hour < 12)
                    end = end.AddDays(-1);

                end = end.Date;
                start = end.AddMonths(-1);
                stats = await cf.Run(con => statsRepo.GetMinerPerformanceBetweenDailyAsync(con, pool.Id, address, start, end, ct));
                break;

            default:
                throw new ApiException("invalid interval");
        }

        return stats.Select(ModelMapper.ToApiWorkerPerformanceStatsContainer).ToArray();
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
