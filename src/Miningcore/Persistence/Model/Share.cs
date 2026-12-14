namespace Miningcore.Persistence.Model;

public record Share
{
    public string PoolId { get; init; } = string.Empty;
    public ulong BlockHeight { get; init; }
    public string Miner { get; init; } = string.Empty;
    public string Worker { get; init; } = string.Empty;
    public string UserAgent { get; init; } = string.Empty;
    public double Difficulty { get; init; }
    public double NetworkDifficulty { get; init; }
    public string IpAddress { get; init; } = string.Empty;
    public string Source { get; init; } = string.Empty;
    public DateTime Created { get; init; }
}
