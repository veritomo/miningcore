namespace Miningcore.Persistence.Model.Projections;

public record MinerWorkerHashes
{
    public double Sum { get; init; }
    public long Count { get; init; }
    public string Miner { get; init; } = string.Empty;
    public string Worker { get; init; } = string.Empty;
    public DateTime FirstShare { get; init; }
    public DateTime LastShare { get; init; }
}

public record MinerWorkerHashrate
{
    public string Miner { get; init; } = string.Empty;
    public string Worker { get; init; } = string.Empty;
    public double Hashrate { get; init; }
}
