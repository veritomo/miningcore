namespace Miningcore.Persistence.Model;

public class MinerSettings
{
    public string PoolId { get; set; } = string.Empty;
    public string Address { get; set; } = string.Empty;
    public decimal PaymentThreshold { get; set; }
    public DateTime Created { get; set; }
    public DateTime Updated { get; set; }
}
