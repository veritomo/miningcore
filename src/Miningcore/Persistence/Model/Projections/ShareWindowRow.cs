namespace Miningcore.Persistence.Model.Projections;

public readonly record struct ShareWindowRow(
    double Difficulty,
    double NetworkDifficulty,
    string Miner,
    DateTime Created);
