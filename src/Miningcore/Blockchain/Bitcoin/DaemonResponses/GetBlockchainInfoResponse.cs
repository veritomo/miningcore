namespace Miningcore.Blockchain.Bitcoin.DaemonResponses;

public class BlockchainInfo
{
    public string Chain { get; set; } = string.Empty;
    public int Blocks { get; set; }
    public int Headers { get; set; }
    public string BestBlockHash { get; set; } = string.Empty;
    public double Difficulty { get; set; }
    public long MedianTime { get; set; }
    public double VerificationProgress { get; set; }
    public bool Pruned { get; set; }
}
