namespace Miningcore.Api.Responses;

public class BalanceChange
{
    public string PoolId { get; set; } = string.Empty;
    public string Address { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string? Usage { get; set; }
    public DateTime Created { get; set; }
}
