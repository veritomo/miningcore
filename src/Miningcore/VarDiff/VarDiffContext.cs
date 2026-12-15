using Miningcore.Configuration;

namespace Miningcore.VarDiff;

public class VarDiffContext
{
    internal Lock SyncRoot { get; } = new();
    public double? LastTs { get; set; }
    public double LastRetarget { get; set; }
    public DoubleRingBuffer? TimeBuffer { get; set; }
    public DateTime Created { get; set; }
    public DateTime? LastUpdate { get; set; }
    public VarDiffConfig Config { get; set; } = default!;
}
