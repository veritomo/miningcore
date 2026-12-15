namespace Miningcore.Persistence.Model;

public record Balance
{
    public string Address { get; init; } = string.Empty;

    /// <summary>
    /// Amount owed in satoshis
    /// </summary>
    public long Amount { get; init; }

    public DateTime Created { get; init; }
    public DateTime Updated { get; init; }
}
