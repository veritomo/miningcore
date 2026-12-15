namespace Miningcore.Persistence.Model.Projections;

public readonly record struct ShareSettlementRow(
    ulong BlockHeight,
    double Difficulty,
    double NetworkDifficulty,
    string Miner,
    DateTime Created);
