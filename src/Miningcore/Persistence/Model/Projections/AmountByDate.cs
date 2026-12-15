namespace Miningcore.Persistence.Model.Projections;

public record AmountByDate
{
    public long Amount { get; init; }
    public DateTime Date { get; init; }
}
