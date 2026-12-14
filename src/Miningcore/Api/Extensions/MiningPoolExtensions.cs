using Miningcore.Api.Responses;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Configuration;
using Miningcore.Mapping;
using Miningcore.Mining;

namespace Miningcore.Api.Extensions;

public static class MiningPoolExtensions
{
    public static PoolInfo ToPoolInfo(this PoolConfig poolConfig, Persistence.Model.PoolStats? stats, BitcoinPool? pool)
    {
        var poolInfo = ModelMapper.ToApiPoolInfo(poolConfig);

        poolInfo.PoolStats = ModelMapper.ToMiningPoolStats(stats);
        poolInfo.NetworkStats = pool?.NetworkStats ?? ModelMapper.ToBlockchainStats(stats);

        // pool wallet link
        if(!string.IsNullOrEmpty(poolInfo.Address))
            poolInfo.AddressInfoLink = string.Format(BitcoinConstants.ExplorerAccountLink, poolInfo.Address);

        // pool fees
        poolInfo.PoolFeePercent = poolConfig.RewardRecipients != null ? (float) poolConfig.RewardRecipients.Sum(x => x.Percentage) : 0;

        if(poolInfo.Ports != null)
        {
            foreach(var port in poolInfo.Ports.Keys)
            {
                var portInfo = poolInfo.Ports[port];

                portInfo.TlsPfxFile = null;
                portInfo.TlsPfxPassword = null;
            }
        }
        return poolInfo;
    }
}
