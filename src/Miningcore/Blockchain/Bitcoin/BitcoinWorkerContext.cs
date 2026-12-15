using System.Diagnostics;
using Miningcore.Configuration;
using Miningcore.VarDiff;

namespace Miningcore.Blockchain.Bitcoin;

public class ShareStats
{
    public int ValidShares { get; set; }
    public int InvalidShares { get; set; }
}

public class BitcoinWorkerContext
{
    private double? pendingDifficulty;
    private long lastDifficultyChangeTimestamp;

    /// <summary>
    /// Usually a wallet address
    /// </summary>
    public string Miner { get; set; } = string.Empty;

    /// <summary>
    /// Arbitrary worker identifier for miners using multiple rigs
    /// </summary>
    public string Worker { get; set; } = string.Empty;

    /// <summary>
    /// Unique value assigned per worker
    /// </summary>
    public string ExtraNonce1 { get; set; } = string.Empty;

    /// <summary>
    /// Mask for version-rolling (Overt ASIC-Boost)
    /// </summary>
    public uint? VersionRollingMask { get; internal set; }

    public ShareStats Stats { get; set; } = new();
    public VarDiffContext? VarDiff { get; set; }
    public DateTime Created { get; set; }
    public DateTime LastActivity { get; set; }
    public bool IsAuthorized { get; set; }
    public bool IsSubscribed { get; set; }

    /// <summary>
    /// Difficulty assigned to this worker, either static or updated through VarDiffManager
    /// </summary>
    public double Difficulty { get; set; }

    /// <summary>
    /// Previous difficulty assigned to this worker
    /// </summary>
    public double? PreviousDifficulty { get; set; }

    internal long LastDifficultyChangeTimestamp => Volatile.Read(ref lastDifficultyChangeTimestamp);

    /// <summary>
    /// UserAgent reported by Stratum
    /// </summary>
    public string UserAgent { get; set; } = string.Empty;

    public void Init(double difficulty, VarDiffConfig? varDiffConfig, TimeProvider clock)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        Difficulty = difficulty;
        LastActivity = now;
        Created = now;
        Stats = new ShareStats();

        if(varDiffConfig != null)
        {
            VarDiff = new VarDiffContext
            {
                Created = Created,
                Config = varDiffConfig
            };
        }
    }

    public void EnqueueNewDifficulty(double difficulty)
    {
        pendingDifficulty = difficulty;
    }

    public bool HasPendingDifficulty => pendingDifficulty.HasValue;

    public bool ApplyPendingDifficulty()
    {
        if(pendingDifficulty.HasValue)
        {
            SetDifficulty(pendingDifficulty.Value);
            pendingDifficulty = null;

            return true;
        }

        return false;
    }

    public void SetDifficulty(double difficulty)
    {
        PreviousDifficulty = Difficulty;
        Difficulty = difficulty;
        Volatile.Write(ref lastDifficultyChangeTimestamp, Stopwatch.GetTimestamp());
    }
}
