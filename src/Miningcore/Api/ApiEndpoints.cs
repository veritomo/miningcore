using System.Data;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Miningcore.Api.Contracts;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Mapping;
using Miningcore.Notifications;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Postgres.Repositories;
using Npgsql;

namespace Miningcore.Api;

public static class ApiEndpoints
{
    private const int DefaultPageSize = 20;
    private const int MaxPageSize = 100;

    private static readonly BlockStatus[] DefaultBlockStates =
        [BlockStatus.Confirmed, BlockStatus.Pending, BlockStatus.Orphaned];

    public static IEndpointRouteBuilder MapMiningcoreApi(this IEndpointRouteBuilder endpoints, ClusterConfig clusterConfig)
    {
        var poolConfig = clusterConfig.Pool;
        var logger = endpoints.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Miningcore.Api");

        // Prometheus metrics (unversioned, rate-limit-exempt)
        endpoints.MapGet("/metrics", static (MetricsPublisher metrics) =>
                TypedResults.Text(metrics.RenderPrometheusText(), "text/plain; version=0.0.4; charset=utf-8"))
            .ExcludeFromDescription();

        var v1 = endpoints.MapGroup("/api/v1");

        // Pool
        var poolGroup = v1.MapGroup("/pool").WithTags("Pool");

        poolGroup.MapGet("/", async Task<Ok<PoolOverviewResponse>> (
            NpgsqlDataSource cf,
            StatsRepository statsRepo,
            BlockRepository blocksRepo,
            ShareRepository shareRepo,
            TimeProvider clock,
            BitcoinPool pool,
            CancellationToken ct,
            uint topLimit = 15,
            uint windowHours = 24) =>
        {
            var overview = await BuildPoolOverviewAsync(
                poolConfig,
                cf,
                statsRepo,
                blocksRepo,
                shareRepo,
                clock,
                pool,
                Math.Clamp((int) topLimit, 1, MaxPageSize),
                Math.Clamp(windowHours, 1u, 168u),
                ct);

            return TypedResults.Ok(overview);
        })
        .WithName("GetPoolOverview")
        .WithSummary("Get live pool, network, and configuration summary");

        poolGroup.MapGet("/hashrate", async Task<Results<Ok<PoolHashratePoint[]>, ProblemHttpResult>> (
            NpgsqlDataSource cf,
            StatsRepository statsRepo,
            TimeProvider clock,
            CancellationToken ct,
            SampleRange range = SampleRange.Day,
            SampleInterval interval = SampleInterval.Hour) =>
        {
            var end = clock.GetUtcNow().UtcDateTime;
            DateTime start;

            switch(range)
            {
                case SampleRange.Hour:
                    start = end.AddHours(-1);
                    break;
                case SampleRange.Day:
                    start = end.AddDays(-1);
                    break;
                case SampleRange.Month:
                    start = end.AddDays(-30);
                    break;
                default:
                    return TypedResults.Problem("Invalid sample range.", statusCode: StatusCodes.Status400BadRequest);
            }

            if(interval is not (SampleInterval.Hour or SampleInterval.Day))
                return TypedResults.Problem("Invalid sample interval.", statusCode: StatusCodes.Status400BadRequest);

            var stats = await cf.Run(con => statsRepo.GetPoolPerformanceBetweenAsync(con, interval, start, end, ct));
            return TypedResults.Ok(stats.Select(ModelMapper.ToPoolHashratePoint).ToArray());
        })
        .WithName("GetPoolHashrateHistory")
        .WithSummary("Get pool and network hashrate time-series samples");

        // Blocks & Payouts
        v1.MapGet("/blocks", async Task<Results<Ok<PagedResponse<BlockSummary>>, ProblemHttpResult>> (
            NpgsqlDataSource cf,
            BlockRepository blocksRepo,
            CancellationToken ct,
            int page = 0,
            int pageSize = DefaultPageSize,
            string[]? state = null) =>
        {
            if(!TryParseBlockStates(state, out var blockStates))
                return TypedResults.Problem("Invalid block state. Allowed values: pending, confirmed, orphaned.", statusCode: StatusCodes.Status400BadRequest);

            page = Math.Max(0, page);
            pageSize = Math.Clamp(pageSize, 1, MaxPageSize);

            var totalItems = await cf.Run(con => blocksRepo.GetPoolBlockCountAsync(con, blockStates, ct));
            var blocks = (await cf.Run(con => blocksRepo.PageBlocksAsync(con, blockStates, page, pageSize, ct)))
                .Select(ModelMapper.ToBlockSummary)
                .ToArray();

            return TypedResults.Ok(PagedResponse<BlockSummary>.Create(blocks, page, pageSize, totalItems));
        })
        .WithTags("Blocks")
        .WithName("GetBlocks")
        .WithSummary("Get paged blocks found by the pool");

        v1.MapGet("/payouts", async Task<Ok<PagedResponse<PayoutSummary>>> (
            NpgsqlDataSource cf,
            PaymentRepository paymentsRepo,
            CancellationToken ct,
            int page = 0,
            int pageSize = DefaultPageSize) =>
        {
            page = Math.Max(0, page);
            pageSize = Math.Clamp(pageSize, 1, MaxPageSize);

            var totalItems = await cf.Run(con => paymentsRepo.GetPaymentsCountAsync(con, null, ct));
            var payouts = (await cf.Run(con => paymentsRepo.PagePaymentsAsync(con, null, page, pageSize, ct)))
                .Select(ModelMapper.ToPayoutSummary)
                .ToArray();

            return TypedResults.Ok(PagedResponse<PayoutSummary>.Create(payouts, page, pageSize, totalItems));
        })
        .WithTags("Payouts")
        .WithName("GetPoolPayouts")
        .WithSummary("Get paged pool payouts");

        // Addresses & Workers
        var addrGroup = v1.MapGroup("/addresses").WithTags("Addresses");

        addrGroup.MapGet("/", async Task<Ok<AddressHashrateSummary[]>> (
            NpgsqlDataSource cf,
            StatsRepository statsRepo,
            TimeProvider clock,
            CancellationToken ct,
            int page = 0,
            int pageSize = DefaultPageSize,
            uint windowHours = 24) =>
        {
            page = Math.Max(0, page);
            pageSize = Math.Clamp(pageSize, 1, MaxPageSize);
            windowHours = Math.Clamp(windowHours, 1u, 168u);

            var start = clock.GetUtcNow().UtcDateTime.AddHours(-windowHours);
            var miners = (await cf.Run(con => statsRepo.PagePoolMinersByHashrateAsync(con, start, page, pageSize, ct)))
                .Select(ModelMapper.ToAddressHashrateSummary)
                .ToArray();

            return TypedResults.Ok(miners);
        })
        .WithName("GetTopAddresses")
        .WithSummary("Get active payout addresses ordered by hashrate");

        addrGroup.MapGet("/{address}", async Task<Results<Ok<AddressOverviewResponse>, ProblemHttpResult>> (
            string address,
            NpgsqlDataSource cf,
            StatsRepository statsRepo,
            TimeProvider clock,
            CancellationToken ct,
            SampleRange window = SampleRange.Day) =>
        {
            if(string.IsNullOrWhiteSpace(address))
                return TypedResults.Problem("Invalid or missing payout address.", statusCode: StatusCodes.Status400BadRequest);

            if(!IsSupportedSampleRange(window))
                return TypedResults.Problem("Invalid sample window. Allowed values: Hour, Day, Month.", statusCode: StatusCodes.Status400BadRequest);

            var statsResult = await cf.RunTx((con, tx) =>
                statsRepo.GetMinerStatsAsync(con, tx, address, ct), true, IsolationLevel.Serializable);

            if(statsResult == null)
                return TypedResults.Problem($"Address '{address}' has no recorded activity.", statusCode: StatusCodes.Status404NotFound);

            var samples = await GetAddressHashrateSamplesAsync(window, address, cf, statsRepo, clock, ct);
            return TypedResults.Ok(ModelMapper.ToAddressOverviewResponse(address, statsResult, samples));
        })
        .WithName("GetAddressOverview")
        .WithSummary("Get balances, payouts, active workers, and hashrate samples for an address");

        addrGroup.MapGet("/{address}/hashrate", async Task<Results<Ok<WorkerSnapshot[]>, ProblemHttpResult>> (
            string address,
            NpgsqlDataSource cf,
            StatsRepository statsRepo,
            TimeProvider clock,
            CancellationToken ct,
            SampleRange window = SampleRange.Day) =>
        {
            if(string.IsNullOrWhiteSpace(address))
                return TypedResults.Problem("Invalid or missing payout address.", statusCode: StatusCodes.Status400BadRequest);

            if(!IsSupportedSampleRange(window))
                return TypedResults.Problem("Invalid sample window. Allowed values: Hour, Day, Month.", statusCode: StatusCodes.Status400BadRequest);

            var samples = await GetAddressHashrateSamplesAsync(window, address, cf, statsRepo, clock, ct);
            return TypedResults.Ok(samples);
        })
        .WithName("GetAddressHashrateHistory")
        .WithSummary("Get worker hashrate samples for an address");

        addrGroup.MapGet("/{address}/payouts", async Task<Results<Ok<PagedResponse<PayoutSummary>>, ProblemHttpResult>> (
            string address,
            NpgsqlDataSource cf,
            PaymentRepository paymentsRepo,
            CancellationToken ct,
            int page = 0,
            int pageSize = DefaultPageSize) =>
        {
            if(string.IsNullOrWhiteSpace(address))
                return TypedResults.Problem("Invalid or missing payout address.", statusCode: StatusCodes.Status400BadRequest);

            page = Math.Max(0, page);
            pageSize = Math.Clamp(pageSize, 1, MaxPageSize);

            var totalItems = await cf.Run(con => paymentsRepo.GetPaymentsCountAsync(con, address, ct));
            var payouts = (await cf.Run(con => paymentsRepo.PagePaymentsAsync(con, address, page, pageSize, ct)))
                .Select(ModelMapper.ToPayoutSummary)
                .ToArray();

            return TypedResults.Ok(PagedResponse<PayoutSummary>.Create(payouts, page, pageSize, totalItems));
        })
        .WithName("GetAddressPayouts")
        .WithSummary("Get paged payouts sent to an address");

        addrGroup.MapGet("/{address}/earnings", async Task<Results<Ok<PagedResponse<DailyEarningsEntry>>, ProblemHttpResult>> (
            string address,
            NpgsqlDataSource cf,
            PaymentRepository paymentsRepo,
            CancellationToken ct,
            int page = 0,
            int pageSize = 30) =>
        {
            if(string.IsNullOrWhiteSpace(address))
                return TypedResults.Problem("Invalid or missing payout address.", statusCode: StatusCodes.Status400BadRequest);

            page = Math.Max(0, page);
            pageSize = Math.Clamp(pageSize, 1, MaxPageSize);

            var totalItems = await cf.Run(con => paymentsRepo.GetMinerPaymentsByDayCountAsync(con, address));
            var earnings = (await cf.Run(con => paymentsRepo.PageMinerPaymentsByDayAsync(con, address, page, pageSize, ct)))
                .Select(ModelMapper.ToDailyEarningsEntry)
                .ToArray();

            return TypedResults.Ok(PagedResponse<DailyEarningsEntry>.Create(earnings, page, pageSize, totalItems));
        })
        .WithName("GetAddressDailyEarnings")
        .WithSummary("Get paged daily earnings totals for an address");

        addrGroup.MapGet("/{address}/ledger", async Task<Results<Ok<PagedResponse<LedgerEntry>>, ProblemHttpResult>> (
            string address,
            NpgsqlDataSource cf,
            PaymentRepository paymentsRepo,
            CancellationToken ct,
            int page = 0,
            int pageSize = DefaultPageSize) =>
        {
            if(string.IsNullOrWhiteSpace(address))
                return TypedResults.Problem("Invalid or missing payout address.", statusCode: StatusCodes.Status400BadRequest);

            page = Math.Max(0, page);
            pageSize = Math.Clamp(pageSize, 1, MaxPageSize);

            var totalItems = await cf.Run(con => paymentsRepo.GetBalanceChangesCountAsync(con, address));
            var entries = (await cf.Run(con => paymentsRepo.PageBalanceChangesAsync(con, address, page, pageSize, ct)))
                .Select(ModelMapper.ToLedgerEntry)
                .ToArray();

            return TypedResults.Ok(PagedResponse<LedgerEntry>.Create(entries, page, pageSize, totalItems));
        })
        .WithName("GetAddressLedger")
        .WithSummary("Get paged balance change ledger for an address");

        addrGroup.MapGet("/{address}/settings", async Task<Results<Ok<AddressSettingsResponse>, ProblemHttpResult>> (
            string address,
            NpgsqlDataSource cf,
            MinerRepository minerRepo) =>
        {
            if(string.IsNullOrWhiteSpace(address))
                return TypedResults.Problem("Invalid or missing payout address.", statusCode: StatusCodes.Status400BadRequest);

            var settings = await cf.Run(con => minerRepo.GetSettingsAsync(con, null, address));
            if(settings == null)
                return TypedResults.Problem("No custom settings found for address.", statusCode: StatusCodes.Status404NotFound);

            return TypedResults.Ok(ModelMapper.ToAddressSettingsResponse(settings));
        })
        .WithName("GetAddressSettings")
        .WithSummary("Get custom payout settings for an address");

        addrGroup.MapPut("/{address}/settings", async Task<Results<Ok<AddressSettingsResponse>, ProblemHttpResult>> (
            string address,
            UpdateAddressSettingsRequest? request,
            NpgsqlDataSource cf,
            MinerRepository minerRepo,
            ShareRepository shareRepo,
            CancellationToken ct) =>
        {
            if(string.IsNullOrWhiteSpace(address))
                return TypedResults.Problem("Invalid or missing payout address.", statusCode: StatusCodes.Status400BadRequest);

            if(request == null || request.PaymentThresholdSats <= 0)
                return TypedResults.Problem("Invalid payment threshold (must be positive satoshis).", statusCode: StatusCodes.Status400BadRequest);

            if(!IPAddress.TryParse(request.IpAddress, out var requestIp))
                return TypedResults.Problem("Invalid IP address.", statusCode: StatusCodes.Status400BadRequest);

            var ips = await cf.Run(con => shareRepo.GetRecentyUsedIpAddressesAsync(con, null, address, ct));
            if(ips == null || ips.Length == 0)
                return TypedResults.Problem("Address not recently used for mining.", statusCode: StatusCodes.Status404NotFound);

            if(!ips.Any(x => IPAddress.TryParse(x, out var ipAddress) && ipAddress.IsEqual(requestIp)))
                return TypedResults.Problem("Request IP address does not match recent mining activity.", statusCode: StatusCodes.Status403Forbidden);

            var updated = await UpdateAddressSettingsAsync(poolConfig, address, request.PaymentThresholdSats, cf, minerRepo, logger);
            return TypedResults.Ok(updated);
        })
        .WithName("UpdateAddressSettings")
        .WithSummary("Update custom payout threshold verified by a recent mining IP");

        // Admin (IP-whitelisted via IPAccessWhitelistMiddleware)
        var adminGroup = v1.MapGroup("/admin").WithTags("Admin");

        adminGroup.MapPut("/addresses/{address}/settings", async Task<Results<Ok<AddressSettingsResponse>, ProblemHttpResult>> (
            string address,
            AdminUpdateAddressSettingsRequest? request,
            NpgsqlDataSource cf,
            MinerRepository minerRepo) =>
        {
            if(string.IsNullOrWhiteSpace(address))
                return TypedResults.Problem("Invalid or missing payout address.", statusCode: StatusCodes.Status400BadRequest);

            if(request == null || request.PaymentThresholdSats <= 0)
                return TypedResults.Problem("Invalid payment threshold (must be positive satoshis).", statusCode: StatusCodes.Status400BadRequest);

            var updated = await UpdateAddressSettingsAsync(poolConfig, address, request.PaymentThresholdSats, cf, minerRepo, logger);
            return TypedResults.Ok(updated);
        })
        .WithName("AdminUpdateAddressSettings")
        .WithSummary("Update payout threshold for an address without IP verification");

        return endpoints;
    }

    private static bool TryParseBlockStates(string[]? state, out BlockStatus[] parsed)
    {
        if(state is not { Length: > 0 })
        {
            parsed = DefaultBlockStates;
            return true;
        }

        parsed = new BlockStatus[state.Length];
        for(var i = 0; i < state.Length; i++)
        {
            if(!Enum.TryParse<BlockStatus>(state[i], ignoreCase: true, out parsed[i]))
                return false;
        }

        return true;
    }

    private static bool IsSupportedSampleRange(SampleRange range) =>
        range is SampleRange.Hour or SampleRange.Day or SampleRange.Month;

    private static async Task<PoolOverviewResponse> BuildPoolOverviewAsync(
        PoolConfig config,
        NpgsqlDataSource cf,
        StatsRepository statsRepo,
        BlockRepository blocksRepo,
        ShareRepository shareRepo,
        TimeProvider clock,
        BitcoinPool pool,
        int topLimit,
        uint windowHours,
        CancellationToken ct)
    {
        var lastStats = await cf.Run(con => statsRepo.GetLastPoolStatsAsync(con, ct));
        var poolStats = ModelMapper.ToMiningPoolStats(lastStats);
        var networkStats = pool.IsReady ? pool.NetworkStats : ModelMapper.ToBlockchainStats(lastStats);

        var totalPaid = await cf.Run(con => statsRepo.GetTotalPoolPaymentsAsync(con, ct));
        var totalBlocks = await cf.Run(con => blocksRepo.GetPoolBlockCountAsync(con, null, ct));
        var lastBlockTime = await cf.Run(con => blocksRepo.GetLastPoolBlockTimeAsync(con));

        double currentEffort = 0;
        if(lastBlockTime.HasValue)
        {
            var poolEffort = await cf.Run(con =>
                shareRepo.GetEffortBetweenCreatedAsync(con, pool.ShareMultiplier, lastBlockTime.Value, clock.GetUtcNow().UtcDateTime));
            currentEffort = poolEffort ?? 0;
        }

        var from = clock.GetUtcNow().UtcDateTime.AddHours(-windowHours);
        var topAddresses = (await cf.Run(con => statsRepo.PagePoolMinersByHashrateAsync(con, from, 0, topLimit, ct)))
            .Select(ModelMapper.ToAddressHashrateSummary)
            .ToArray();

        var ports = config.Ports.ToDictionary(
            static kvp => kvp.Key,
            static kvp => ModelMapper.ToStratumPortInfo(kvp.Value));

        var poolFeePercent = config.RewardRecipients?.Sum(x => x.Percentage) ?? 0m;

        return new PoolOverviewResponse(
            Network: networkStats.NetworkType,
            PoolAddress: config.Address,
            PoolFeePercent: poolFeePercent,
            PayoutScheme: config.PaymentProcessing?.PayoutScheme.ToString(),
            MinimumPayoutSats: config.PaymentProcessing?.MinimumPayment ?? 0L,
            Ports: ports,
            ConnectedMiners: poolStats.ConnectedMiners,
            PoolHashrate: poolStats.PoolHashrate,
            SharesPerSecond: poolStats.SharesPerSecond,
            NetworkStats: networkStats,
            TotalBlocks: (uint) totalBlocks,
            TotalPaidSats: totalPaid,
            LastBlockTime: lastBlockTime,
            CurrentEffort: currentEffort,
            TopAddresses: topAddresses);
    }

    private static async Task<AddressSettingsResponse> UpdateAddressSettingsAsync(
        PoolConfig pool,
        string address,
        long paymentThresholdSats,
        NpgsqlDataSource cf,
        MinerRepository minerRepo,
        ILogger logger)
    {
        var threshold = paymentThresholdSats;
        if(pool.PaymentProcessing != null)
            threshold = Math.Max(threshold, pool.PaymentProcessing.MinimumPayment);

        var model = new MinerSettings
        {
            Address = address,
            PaymentThreshold = threshold
        };

        var result = await cf.RunTx(async (con, tx) =>
        {
            await minerRepo.UpdateSettingsAsync(con, tx, model);
            return await minerRepo.GetSettingsAsync(con, tx, model.Address);
        });

        var sanitizedAddress = address.Replace("\r", string.Empty).Replace("\n", string.Empty);
        logger.LogInformation("Updated payout threshold for address {Address} to {ThresholdSats} sats", sanitizedAddress, threshold);

        return ModelMapper.ToAddressSettingsResponse(result!);
    }

    private static async Task<WorkerSnapshot[]> GetAddressHashrateSamplesAsync(
        SampleRange window,
        string address,
        NpgsqlDataSource cf,
        StatsRepository statsRepo,
        TimeProvider clock,
        CancellationToken ct)
    {
        Persistence.Model.Projections.WorkerPerformanceStatsContainer[] stats;
        var end = clock.GetUtcNow().UtcDateTime;
        DateTime start;

        switch(window)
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
                throw new ArgumentOutOfRangeException(nameof(window));
        }

        return stats.Select(static x => ModelMapper.ToWorkerSnapshot(x)!).ToArray();
    }
}
