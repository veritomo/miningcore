namespace Miningcore.Persistence.Model;

public class MinerWorkerPerformanceStats
{
    public string PoolId { get; set; } = string.Empty;
    public string Miner { get; set; } = string.Empty;
    public string Worker { get; set; } = string.Empty;
    public double Hashrate { get; set; }
    public double SharesPerSecond { get; set; }
    public DateTime Created { get; set; }
}
