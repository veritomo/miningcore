using Miningcore.Blockchain.Bitcoin;
using Miningcore.Persistence.Model;
using Npgsql;

namespace Miningcore.Payments;

public interface IPayoutScheme
{
    Task SettleSharesAsync(BitcoinPool pool, BitcoinPayoutHandler payoutHandler, CancellationToken ct) =>
        Task.CompletedTask;

    Task<DateTime?> UpdateBalancesAsync(NpgsqlConnection con, NpgsqlTransaction tx, BitcoinPool pool, BitcoinPayoutHandler payoutHandler, Block block, long blockReward, CancellationToken ct);
}
