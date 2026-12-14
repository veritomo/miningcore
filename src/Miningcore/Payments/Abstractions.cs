using Miningcore.Blockchain.Bitcoin;
using Miningcore.Persistence.Model;
using Npgsql;

namespace Miningcore.Payments;

public interface IPayoutScheme
{
    Task UpdateBalancesAsync(NpgsqlConnection con, NpgsqlTransaction tx, BitcoinPool pool, BitcoinPayoutHandler payoutHandler, Block block, decimal blockReward, CancellationToken ct);
}
