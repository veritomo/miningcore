namespace Miningcore.Persistence.Model;

public record Payment
{
    public long Id { get; init; }
    public string Address { get; init; } = string.Empty;
    public decimal Amount { get; init; }
    public string? TransactionConfirmationData { get; init; }
    public DateTime Created { get; init; }
}
