namespace Miningcore.Api.Responses;

public class Payment
{
    public string Address { get; set; } = string.Empty;
    public string? AddressInfoLink { get; set; }
    public long Amount { get; set; }
    public string? TransactionConfirmationData { get; set; }
    public string? TransactionInfoLink { get; set; }
    public DateTime Created { get; set; }
}
