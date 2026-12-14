using Miningcore.Blockchain.Bitcoin;

namespace Miningcore.Notifications.Messages;

public enum PoolStatus
{
    Online,
    Offline
}

public record PoolStatusNotification
{
    public BitcoinPool Pool { get; set; }
    public PoolStatus Status { get; set; }
}
