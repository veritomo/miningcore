using System.Globalization;
using Miningcore.Extensions;
using Miningcore.Payments.PaymentSchemes;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Model.Projections;
using Miningcore.Persistence.Postgres.Repositories;
using Npgsql;
using Xunit;

namespace Miningcore.Tests.Persistence;

[Collection(PostgresTestSuiteDefinition.Name)]
public class PostgresIntegrationTests(PostgresTestFixture fixture)
{
    [PostgresFact]
    public async Task Schema_CreatedbAndCleandb_SucceedOnPostgres19()
    {
        await fixture.ResetSchemaAsync();

        await fixture.DataSource.Run(async con =>
        {
            await using var versionCmd = new NpgsqlCommand("SHOW server_version_num", con);
            var versionNum = int.Parse((string) (await versionCmd.ExecuteScalarAsync())!, CultureInfo.InvariantCulture);
            Assert.True(versionNum >= 190000, $"Expected PostgreSQL >= 19, got {versionNum}");

            await using var partCmd = new NpgsqlCommand(
                "SELECT relkind::text FROM pg_class WHERE relname = 'shares'", con);
            Assert.Equal("p", (string?) await partCmd.ExecuteScalarAsync());

            await using var brinCmd = new NpgsqlCommand(
                @"SELECT am.amname
                  FROM pg_class idx
                  JOIN pg_am am ON am.oid = idx.relam
                  WHERE idx.relname = 'idx_shares_created_brin'", con);
            Assert.Equal("brin", (string?) await brinCmd.ExecuteScalarAsync());

            string[] expectedTables = ["miners", "workers", "shares", "blocks", "balances", "balance_changes", "pps_state", "pps_accruals", "pool_reserves"];
            await using var tblCmd = new NpgsqlCommand(
                "SELECT COUNT(*) FROM pg_class WHERE relname = ANY(@names) AND relkind IN ('r', 'p')", con);
            tblCmd.Parameters.AddWithValue("names", expectedTables);
            Assert.Equal(expectedTables.Length, Convert.ToInt64(await tblCmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture));
        });
    }

    [PostgresFact]
    public async Task ShareRepository_BatchInsert_NormalizesMinersWorkersAndComputesStats()
    {
        await fixture.ResetSchemaAsync();

        var shareRepo = new ShareRepository();
        var statsRepo = new StatsRepository(TimeProvider.System);
        var baseTime = new DateTime(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc);

        await fixture.DataSource.Run(con =>
            shareRepo.EnsurePartitionsForRangeAsync(
                con,
                new DateOnly(2026, 12, 12),
                new DateOnly(2026, 12, 14)));

        Share[] firstBatch =
        [
            new()
            {
                BlockHeight = 840_000,
                Miner = "bc1qminer1",
                Worker = "rig1",
                UserAgent = "cgminer/4.12",
                IpAddress = "203.0.113.10",
                Difficulty = 100.0,
                NetworkDifficulty = 1000.0,
                Created = baseTime
            },
            new()
            {
                BlockHeight = 840_000,
                Miner = "bc1qminer2",
                Worker = string.Empty,
                UserAgent = "bmminer/2.0",
                IpAddress = "203.0.113.20",
                Difficulty = 200.0,
                NetworkDifficulty = 1000.0,
                Created = baseTime.AddMinutes(1)
            }
        ];

        // Second batch hits warm miner/worker caches and updates rig1 IP on bc1qminer1
        Share[] secondBatch =
        [
            new()
            {
                BlockHeight = 840_001,
                Miner = "bc1qminer1",
                Worker = "rig1",
                UserAgent = "cgminer/4.12",
                IpAddress = "203.0.113.99",
                Difficulty = 150.0,
                NetworkDifficulty = 1000.0,
                Created = baseTime.AddMinutes(2)
            }
        ];

        await fixture.DataSource.RunTx((con, tx) => shareRepo.BatchInsertAsync(con, tx, firstBatch, CancellationToken.None));
        await fixture.DataSource.RunTx((con, tx) => shareRepo.BatchInsertAsync(con, tx, secondBatch, CancellationToken.None));

        await fixture.DataSource.Run(async con =>
        {
            await using var minerCountCmd = new NpgsqlCommand("SELECT COUNT(*) FROM miners", con);
            Assert.Equal(2L, Convert.ToInt64(await minerCountCmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture));

            await using var workerCountCmd = new NpgsqlCommand("SELECT COUNT(*) FROM workers", con);
            Assert.Equal(2L, Convert.ToInt64(await workerCountCmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture));

            var ips = await shareRepo.GetRecentlyUsedIpAddressesAsync(con, null, "bc1qminer1", CancellationToken.None);
            Assert.Single(ips);
            Assert.Equal("203.0.113.99", ips[0]);

            var acc = await shareRepo.GetHashAccumulationBetweenAsync(
                con, baseTime.AddSeconds(-1), baseTime.AddMinutes(5), CancellationToken.None);
            Assert.Equal(2, acc.Length);
            var m1 = Assert.Single(acc, x => x.Miner == "bc1qminer1");
            Assert.Equal("rig1", m1.Worker);
            Assert.Equal(250.0, m1.Sum);
            Assert.Equal(2L, m1.Count);

            var effort = await shareRepo.GetEffortBetweenCreatedAsync(
                con, shareConst: 1.0, baseTime.AddSeconds(-1), baseTime.AddMinutes(5), CancellationToken.None);
            Assert.Equal(0.45, effort!.Value, precision: 6);

            var effDiff = await shareRepo.GetEffectiveAccumulatedShareDifficultyBetweenAsync(
                con, baseTime.AddSeconds(-1), baseTime.AddMinutes(5), CancellationToken.None);
            Assert.Equal(0.45, effDiff!.Value, precision: 6);
        });

        var stats = await fixture.DataSource.RunTx((con, tx) =>
            statsRepo.GetMinerStatsAsync(con, tx, "bc1qminer1", CancellationToken.None));
        Assert.NotNull(stats);
        Assert.Equal(250.0, stats.PendingShares);
    }

    [PostgresFact]
    public async Task ShareRepository_StreamAndPrunePartitions_DetachesConcurrentlyAndDropsExpired()
    {
        await fixture.ResetSchemaAsync();

        var shareRepo = new ShareRepository();
        await fixture.DataSource.Run(con =>
            shareRepo.EnsurePartitionsForRangeAsync(
                con,
                new DateOnly(2026, 12, 12),
                new DateOnly(2026, 12, 14)));

        Share[] shares =
        [
            new()
            {
                BlockHeight = 840_000, Miner = "bc1qday1", Worker = "w1", IpAddress = "10.0.0.1",
                Difficulty = 10.0, NetworkDifficulty = 100.0,
                Created = new DateTime(2026, 12, 12, 12, 0, 0, DateTimeKind.Utc)
            },
            new()
            {
                BlockHeight = 840_001, Miner = "bc1qday2", Worker = "w1", IpAddress = "10.0.0.1",
                Difficulty = 20.0, NetworkDifficulty = 100.0,
                Created = new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc)
            },
            new()
            {
                BlockHeight = 840_002, Miner = "bc1qday3", Worker = "w1", IpAddress = "10.0.0.1",
                Difficulty = 30.0, NetworkDifficulty = 100.0,
                Created = new DateTime(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc)
            }
        ];

        await fixture.DataSource.RunTx((con, tx) => shareRepo.BatchInsertAsync(con, tx, shares, CancellationToken.None));

        // Verify descending backward stream and ascending range stream
        await fixture.DataSource.Run(async con =>
        {
            var descRows = new List<ShareWindowRow>();
            await foreach(var row in shareRepo.StreamSharesBeforeAsync(
                con, new DateTime(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc), inclusive: true))
            {
                descRows.Add(row);
            }

            Assert.Equal(["bc1qday3", "bc1qday2", "bc1qday1"], [.. descRows.Select(x => x.Miner)]);

            var ascRows = new List<ShareSettlementRow>();
            await foreach(var row in shareRepo.StreamSharesInRangeAsync(
                con,
                new DateTime(2026, 12, 12, 12, 0, 0, DateTimeKind.Utc),
                new DateTime(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc)))
            {
                ascRows.Add(row);
            }

            Assert.Equal(["bc1qday2", "bc1qday3"], [.. ascRows.Select(x => x.Miner)]);
        });

        // DETACH CONCURRENTLY + DROP TABLE outside any transaction
        var dropped = await fixture.DataSource.Run(con =>
            shareRepo.PrunePartitionsBeforeAsync(con, new DateTime(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc)));

        Assert.Equal(2, dropped);

        await fixture.DataSource.Run(async con =>
        {
            await using var partCountCmd = new NpgsqlCommand(
                "SELECT c.relname FROM pg_inherits i JOIN pg_class p ON p.oid = i.inhparent JOIN pg_class c ON c.oid = i.inhrelid WHERE p.relname = 'shares'",
                con);
            var remaining = (string?) await partCountCmd.ExecuteScalarAsync();
            Assert.Equal("shares_20261214", remaining);

            await using var countCmd = new NpgsqlCommand("SELECT COUNT(*) FROM shares", con);
            Assert.Equal(1L, Convert.ToInt64(await countCmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture));
        });
    }

    [PostgresFact]
    public async Task PplnsAndBlockBalanceRepositories_EndToEnd_CreditsSatoshisAndPersistsBlocks()
    {
        await fixture.ResetSchemaAsync();

        var shareRepo = new ShareRepository();
        var balanceRepo = new BalanceRepository();
        var blockRepo = new BlockRepository();
        var t0 = new DateTime(2026, 12, 14, 15, 0, 0, DateTimeKind.Utc);

        await fixture.DataSource.Run(con =>
            shareRepo.EnsurePartitionsAsync(con, [DateOnly.FromDateTime(t0)]));

        Share[] shares =
        [
            new()
            {
                BlockHeight = 840_100, Miner = "bc1qalice", Worker = "a1", IpAddress = "10.0.0.1",
                Difficulty = 100.0, NetworkDifficulty = 100.0, Created = t0
            },
            new()
            {
                BlockHeight = 840_100, Miner = "bc1qbob", Worker = "b1", IpAddress = "10.0.0.2",
                Difficulty = 100.0, NetworkDifficulty = 100.0, Created = t0.AddSeconds(-10)
            }
        ];

        await fixture.DataSource.RunTx((con, tx) => shareRepo.BatchInsertAsync(con, tx, shares, CancellationToken.None));

        const long rewardSats = 312_500_000L;
        var calc = await fixture.DataSource.Run(readCon =>
            PPLNSPaymentScheme.CalculateRewardsFromStreamAsync(
                shareRepo.StreamSharesBeforeAsync(readCon, t0, inclusive: true),
                static d => d,
                window: 2.0m,
                rewardSats,
                CancellationToken.None));

        await fixture.DataSource.RunTx(async (con, tx) =>
        {
            foreach(var (address, amount) in calc.Rewards)
                await balanceRepo.AddAmountAsync(con, tx, address, (long) Math.Floor(amount), "PPLNS test block reward");

            await blockRepo.InsertAsync(con, tx, new Block
            {
                BlockHeight = 840_100,
                NetworkDifficulty = 100.0,
                Status = BlockStatus.Pending,
                Type = "block",
                TransactionConfirmationData = "deadbeef",
                Miner = "bc1qalice",
                Reward = rewardSats,
                ConfirmationProgress = 0.5,
                Hash = "00000000000000000001",
                Created = t0
            });
        });

        await fixture.DataSource.Run(async con =>
        {
            Assert.Equal(rewardSats / 2, await balanceRepo.GetBalanceAsync(con, "bc1qalice"));
            Assert.Equal(rewardSats / 2, await balanceRepo.GetBalanceAsync(con, "bc1qbob"));

            var pending = await blockRepo.GetPendingBlocksForPoolAsync(con);
            Assert.Single(pending);
            Assert.Equal(rewardSats, pending[0].Reward);

            var over = await balanceRepo.GetPoolBalancesOverThresholdAsync(con, 100_000_000L);
            Assert.Equal(2, over.Length);
        });
    }

    [PostgresFact]
    public async Task PpsRepository_CarryoverAndReserveLedger_EndToEndOnPostgres19()
    {
        await fixture.ResetSchemaAsync();

        var shareRepo = new ShareRepository();
        var balanceRepo = new BalanceRepository();
        var ppsRepo = new PpsRepository();

        // At block height 840,000 (312,500,000 sats) and netDiff = 1,000,000,000:
        // diff = 2.0 => 2.0 / 1e9 * 312,500,000 = 0.625 satoshis per share (exact in IEEE-754 & decimal).
        var t1 = new DateTime(2026, 12, 14, 16, 0, 0, DateTimeKind.Utc);
        var t2 = t1.AddMinutes(5);

        await fixture.DataSource.Run(con =>
            shareRepo.EnsurePartitionsAsync(con, [DateOnly.FromDateTime(t1)]));

        Share[] window1Shares =
        [
            new()
            {
                BlockHeight = 840_000, Miner = "bc1qpps1", Worker = "r1", IpAddress = "10.0.0.1",
                Difficulty = 2.0, NetworkDifficulty = 1_000_000_000.0, Created = t1
            }
        ];

        Share[] window2Shares =
        [
            new()
            {
                BlockHeight = 840_000, Miner = "bc1qpps1", Worker = "r1", IpAddress = "10.0.0.1",
                Difficulty = 2.0, NetworkDifficulty = 1_000_000_000.0, Created = t2
            }
        ];

        // Cycle 1: settles 0 whole sats and stores 0.625 fractional carryover
        await fixture.DataSource.RunTx((con, tx) => shareRepo.BatchInsertAsync(con, tx, window1Shares, CancellationToken.None));
        await RunSettlementCycleAsync(fixture, shareRepo, balanceRepo, ppsRepo, DateTime.UnixEpoch, t1);

        // Cycle 2: carryover 0.625 + 0.625 = 1.25 => credits 1 whole sat and stores 0.25 fractional
        await fixture.DataSource.RunTx((con, tx) => shareRepo.BatchInsertAsync(con, tx, window2Shares, CancellationToken.None));
        await RunSettlementCycleAsync(fixture, shareRepo, balanceRepo, ppsRepo, t1, t2);

        // Credit confirmed block subsidy into pool_reserves
        const long blockSubsidySats = 312_500_000L;
        await fixture.DataSource.RunTx((con, tx) =>
            ppsRepo.RecordReserveEntryAsync(con, tx, "block_subsidy", blockSubsidySats, 840_000UL, "Test block", t2));

        await fixture.DataSource.Run(async con =>
        {
            Assert.Equal(1L, await balanceRepo.GetBalanceAsync(con, "bc1qpps1"));
            Assert.Equal(t2, await ppsRepo.GetLastSettledCreatedAsync(con, null));
            Assert.Equal(blockSubsidySats - 1L, await ppsRepo.GetReserveBalanceAsync(con));
        });

        await fixture.DataSource.RunTx(async (con, tx) =>
        {
            var accruals = await ppsRepo.GetFractionalAccrualsAsync(con, tx, ["bc1qpps1"]);
            Assert.Equal(0.25m, accruals["bc1qpps1"]);
        });
    }

    private static async Task RunSettlementCycleAsync(
        PostgresTestFixture testFixture,
        ShareRepository shareRepo,
        BalanceRepository balanceRepo,
        PpsRepository ppsRepo,
        DateTime afterExclusive,
        DateTime upToInclusive)
    {
        var prior = await testFixture.DataSource.RunTx((con, tx) =>
            ppsRepo.GetFractionalAccrualsAsync(con, tx, ["bc1qpps1"]));

        var calc = await testFixture.DataSource.Run(readCon =>
            PPSPlusPaymentScheme.CalculateBaseSubsidyCreditsAsync(
                shareRepo.StreamSharesInRangeAsync(readCon, afterExclusive, upToInclusive),
                static d => d,
                feeRate: 0m,
                prior,
                CancellationToken.None));

        await testFixture.DataSource.RunTx(async (con, tx) =>
        {
            foreach(var (address, wholeSats) in calc.WholeCredits)
            {
                if(wholeSats > 0)
                    await balanceRepo.AddAmountAsync(con, tx, address, wholeSats, "PPS+ base settlement", "pps-base");
            }

            await ppsRepo.UpsertFractionalAccrualsAsync(con, tx, calc.RemainingFractionalSats, upToInclusive);

            if(calc.TotalWholeSats > 0)
            {
                await ppsRepo.RecordReserveEntryAsync(
                    con, tx, "pps_settlement", -calc.TotalWholeSats, null, "Cycle settlement", upToInclusive);
            }

            await ppsRepo.UpsertLastSettledCreatedAsync(con, tx, upToInclusive, upToInclusive);
        });
    }
}
