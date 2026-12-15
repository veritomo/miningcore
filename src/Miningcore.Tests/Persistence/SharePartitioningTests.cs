using Miningcore.Persistence.Postgres.Repositories;
using Xunit;

namespace Miningcore.Tests.Persistence;

public class SharePartitioningTests : TestBase
{
    [Fact]
    public void GetPartitionName_FormatsExpectedUtcDayName()
    {
        var date = new DateOnly(2026, 12, 14);
        Assert.Equal("shares_20261214", ShareRepository.GetPartitionName(date));
    }

    [Theory]
    [InlineData("shares_20261214", true, 2026, 12, 14)]
    [InlineData("shares_20250101", true, 2025, 1, 1)]
    [InlineData("shares", false, 1, 1, 1)]
    [InlineData("shares_202612", false, 1, 1, 1)]
    [InlineData("shares_20261301", false, 1, 1, 1)]
    [InlineData("shares_20261214; DROP TABLE shares;--", false, 1, 1, 1)]
    [InlineData("other_20261214", false, 1, 1, 1)]
    public void TryParsePartitionDate_ValidatesStrictly(
        string tableName, bool expectedOk, int year, int month, int day)
    {
        var ok = ShareRepository.TryParsePartitionDate(tableName, out var parsed);

        Assert.Equal(expectedOk, ok);
        if(expectedOk)
            Assert.Equal(new DateOnly(year, month, day), parsed);
    }

    [Fact]
    public void IsPartitionEligibleForPruning_RespectsUtcDayBoundaries()
    {
        var partDate = new DateOnly(2026, 12, 14);

        // Cutoff mid-day Dec 14: partition still contains rows >= cutoff -> keep
        Assert.False(ShareRepository.IsPartitionEligibleForPruning(
            partDate, new DateTime(2026, 12, 14, 23, 59, 59, DateTimeKind.Utc)));

        // Cutoff exact midnight Dec 15: all rows in Dec 14 partition are < cutoff -> drop
        Assert.True(ShareRepository.IsPartitionEligibleForPruning(
            partDate, new DateTime(2026, 12, 15, 0, 0, 0, DateTimeKind.Utc)));

        // Cutoff days later -> drop
        Assert.True(ShareRepository.IsPartitionEligibleForPruning(
            partDate, new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc)));
    }

    [Fact]
    public void BuildCreatePartitionSql_GeneratesValidRangePartitionDdl()
    {
        var ddl = ShareRepository.BuildCreatePartitionSql(new DateOnly(2026, 12, 31));

        Assert.Equal(
            "CREATE TABLE IF NOT EXISTS shares_20261231 PARTITION OF shares FOR VALUES FROM ('2026-12-31 00:00:00+00') TO ('2027-01-01 00:00:00+00')",
            ddl);
    }
}
