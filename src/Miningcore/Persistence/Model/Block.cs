namespace Miningcore.Persistence.Model;

public class Block
{
    public long Id { get; set; }
    public string PoolId { get; set; } = string.Empty;
    public ulong BlockHeight { get; set; }
    public double NetworkDifficulty { get; set; }
    public BlockStatus Status { get; set; }
    public string? Type { get; set; }
    public double ConfirmationProgress { get; set; }
    public double? Effort { get; set; }
    public string TransactionConfirmationData { get; set; } = string.Empty;
    public string? Miner { get; set; }
    public decimal Reward { get; set; }
    public string? Source { get; set; }
    public string? Hash { get; set; }
    public DateTime Created { get; set; }
}
