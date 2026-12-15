namespace Miningcore.Persistence.Model;

public record BalanceChange
{
    public long Id { get; init; }
    public string Address { get; init; } = string.Empty;

    /// <summary>
    /// Amount in satoshis
    /// </summary>
    public long Amount { get; init; }

    public string? Usage { get; init; }

    public DateTime Created { get; init; }
}
