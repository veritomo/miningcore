using System.Data;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Persistence.Model;

namespace Miningcore.Payments;

public interface IPayoutScheme
{
    Task UpdateBalancesAsync(IDbConnection con, IDbTransaction tx, BitcoinPool pool, BitcoinPayoutHandler payoutHandler, Block block, decimal blockReward, CancellationToken ct);
}
