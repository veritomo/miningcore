using Miningcore.Blockchain;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Messaging;
using Miningcore.Persistence.Model;
using Miningcore.Notifications.Messages;
using Miningcore.Mining;

namespace Miningcore.Extensions;

public static class MessageBusExtensions
{
    public static void NotifyBlockFound(this IMessageBus messageBus, string poolId, Block block)
    {
        var minerExplorerLink = !string.IsNullOrEmpty(block.Miner)
            ? string.Format(BitcoinConstants.ExplorerAccountLink, block.Miner)
            : null;

        messageBus.SendMessage(new BlockFoundNotification
        {
            PoolId = poolId,
            BlockHeight = block.BlockHeight,
            Symbol = BitcoinConstants.CoinSymbol,
            Name = BitcoinConstants.CoinName,
            Miner = block.Miner,
            MinerExplorerLink = minerExplorerLink,
            Source = block.Source,
        });
    }

    public static void NotifyBlockConfirmationProgress(this IMessageBus messageBus, string poolId, Block block)
    {
        messageBus.SendMessage(new BlockConfirmationProgressNotification
        {
            PoolId = poolId,
            BlockHeight = block.BlockHeight,
            Symbol = BitcoinConstants.CoinSymbol,
            Name = BitcoinConstants.CoinName,
            Effort = block.Effort,
            Progress = block.ConfirmationProgress,
        });
    }

    public static void NotifyBlockUnlocked(this IMessageBus messageBus, string poolId, Block block)
    {
        string blockExplorerLink = null;
        string minerExplorerLink = null;

        if(block.Status != BlockStatus.Orphaned)
        {
            if(!string.IsNullOrEmpty(block.Hash))
                blockExplorerLink = string.Format(BitcoinConstants.ExplorerBlockLink, block.Hash);

            if(!string.IsNullOrEmpty(block.Miner))
                minerExplorerLink = string.Format(BitcoinConstants.ExplorerAccountLink, block.Miner);
        }

        messageBus.SendMessage(new BlockUnlockedNotification
        {
            PoolId = poolId,
            BlockHeight = block.BlockHeight,
            BlockType = block.Type,
            Symbol = BitcoinConstants.CoinSymbol,
            Name = BitcoinConstants.CoinName,
            Reward = block.Reward,
            Status = block.Status,
            Effort = block.Effort,
            BlockHash = block.Hash,
            ExplorerLink = blockExplorerLink,
            Miner = block.Miner,
            MinerExplorerLink = minerExplorerLink,
        });
    }

    public static void NotifyChainHeight(this IMessageBus messageBus, string poolId, ulong height)
    {
        messageBus.SendMessage(new NewChainHeightNotification
        {
            PoolId = poolId,
            BlockHeight = height,
            Symbol = BitcoinConstants.CoinSymbol,
            Name = BitcoinConstants.CoinName,
        });
    }

    public static void NotifyHashrateUpdated(this IMessageBus messageBus, string poolId, double hashrate, string miner = null, string worker = null)
    {
        messageBus.SendMessage(new HashrateNotification
        {
            PoolId = poolId,
            Hashrate = hashrate,
            Miner = miner,
            Worker = worker,
        });
    }

    public static void NotifyPoolStatus(this IMessageBus messageBus, BitcoinPool pool, PoolStatus status)
    {
        messageBus.SendMessage(new PoolStatusNotification
        {
            Pool = pool,
            Status = status
        });
    }

    public static void SendTelemetry(this IMessageBus messageBus, string groupId, TelemetryCategory cat, TimeSpan elapsed,
        bool? success = null, string error = null, int? total = null)
    {
        messageBus.SendMessage(new TelemetryEvent(groupId, cat, elapsed, success, error)
        {
            Total = total ?? 0,
        });
    }

    public static void SendTelemetry(this IMessageBus messageBus, string groupId, TelemetryCategory cat, string info, TimeSpan elapsed,
        bool? success = null, string error = null, int? total = null)
    {
        messageBus.SendMessage(new TelemetryEvent(groupId, cat, info, elapsed, success, error)
        {
            Total = total ?? 0,
        });
    }
}
