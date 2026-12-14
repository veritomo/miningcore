using Miningcore.Persistence.Model;
using Npgsql;
using NpgsqlTypes;

namespace Miningcore.Persistence.Postgres.Repositories;

public class BlockRepository
{
    private const string BlockColumns =
        "id, poolid, blockheight, networkdifficulty, status, type, confirmationprogress, effort, transactionconfirmationdata, miner, reward, source, hash, created";

    private static DateTime AsUtc(DateTime dt) =>
        dt.Kind == DateTimeKind.Utc ? dt : DateTime.SpecifyKind(dt, DateTimeKind.Utc);

    private static Block ReadBlock(NpgsqlDataReader reader) => new()
    {
        Id = reader.GetInt64(0),
        PoolId = reader.GetString(1),
        BlockHeight = (ulong) reader.GetInt64(2),
        NetworkDifficulty = reader.GetDouble(3),
        Status = Enum.Parse<BlockStatus>(reader.GetString(4), ignoreCase: true),
        Type = reader.IsDBNull(5) ? null : reader.GetString(5),
        ConfirmationProgress = reader.GetDouble(6),
        Effort = reader.IsDBNull(7) ? null : reader.GetDouble(7),
        TransactionConfirmationData = reader.GetString(8),
        Miner = reader.IsDBNull(9) ? null : reader.GetString(9),
        Reward = reader.IsDBNull(10) ? 0m : reader.GetDecimal(10),
        Source = reader.IsDBNull(11) ? null : reader.GetString(11),
        Hash = reader.IsDBNull(12) ? null : reader.GetString(12),
        Created = reader.GetDateTime(13)
    };

    public async Task InsertAsync(NpgsqlConnection con, NpgsqlTransaction tx, Block block)
    {
        const string query =
            @"INSERT INTO blocks(poolid, blockheight, networkdifficulty, status, type, transactionconfirmationdata,
                miner, reward, effort, confirmationprogress, source, hash, created)
            VALUES(@poolId, @blockHeight, @networkDifficulty, @status, @type, @transactionConfirmationData,
                @miner, @reward, @effort, @confirmationProgress, @source, @hash, @created)";

        await using var cmd = new NpgsqlCommand(query, con, tx);
        cmd.Parameters.AddWithValue("poolId", block.PoolId);
        cmd.Parameters.Add(new NpgsqlParameter("blockHeight", NpgsqlDbType.Bigint) { Value = (long) block.BlockHeight });
        cmd.Parameters.Add(new NpgsqlParameter("networkDifficulty", NpgsqlDbType.Double) { Value = block.NetworkDifficulty });
        cmd.Parameters.AddWithValue("status", block.Status.ToString().ToLowerInvariant());
        cmd.Parameters.AddWithValue("type", (object?) block.Type ?? DBNull.Value);
        cmd.Parameters.AddWithValue("transactionConfirmationData", block.TransactionConfirmationData);
        cmd.Parameters.AddWithValue("miner", (object?) block.Miner ?? DBNull.Value);
        cmd.Parameters.Add(new NpgsqlParameter("reward", NpgsqlDbType.Numeric) { Value = block.Reward });
        cmd.Parameters.Add(new NpgsqlParameter("effort", NpgsqlDbType.Double) { Value = (object?) block.Effort ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("confirmationProgress", NpgsqlDbType.Double) { Value = block.ConfirmationProgress });
        cmd.Parameters.AddWithValue("source", (object?) block.Source ?? DBNull.Value);
        cmd.Parameters.AddWithValue("hash", (object?) block.Hash ?? DBNull.Value);
        cmd.Parameters.Add(new NpgsqlParameter("created", NpgsqlDbType.TimestampTz) { Value = AsUtc(block.Created) });

        await cmd.ExecuteNonQueryAsync();
    }

    public async Task DeleteBlockAsync(NpgsqlConnection con, NpgsqlTransaction tx, Block block)
    {
        const string query = "DELETE FROM blocks WHERE id = @id";

        await using var cmd = new NpgsqlCommand(query, con, tx);
        cmd.Parameters.AddWithValue("id", block.Id);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task UpdateBlockAsync(NpgsqlConnection con, NpgsqlTransaction tx, Block block)
    {
        const string query = @"UPDATE blocks SET blockheight = @blockHeight, status = @status, type = @type,
            reward = @reward, effort = @effort, confirmationprogress = @confirmationProgress, hash = @hash WHERE id = @id";

        await using var cmd = new NpgsqlCommand(query, con, tx);
        cmd.Parameters.AddWithValue("id", block.Id);
        cmd.Parameters.Add(new NpgsqlParameter("blockHeight", NpgsqlDbType.Bigint) { Value = (long) block.BlockHeight });
        cmd.Parameters.AddWithValue("status", block.Status.ToString().ToLowerInvariant());
        cmd.Parameters.AddWithValue("type", (object?) block.Type ?? DBNull.Value);
        cmd.Parameters.Add(new NpgsqlParameter("reward", NpgsqlDbType.Numeric) { Value = block.Reward });
        cmd.Parameters.Add(new NpgsqlParameter("effort", NpgsqlDbType.Double) { Value = (object?) block.Effort ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("confirmationProgress", NpgsqlDbType.Double) { Value = block.ConfirmationProgress });
        cmd.Parameters.AddWithValue("hash", (object?) block.Hash ?? DBNull.Value);

        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<Block[]> PageBlocksAsync(NpgsqlConnection con, string poolId, BlockStatus[] status,
        int page, int pageSize, CancellationToken ct)
    {
        const string query = $@"SELECT {BlockColumns} FROM blocks WHERE poolid = @poolId AND status = ANY(@status)
            ORDER BY created DESC OFFSET @offset FETCH NEXT @pageSize ROWS ONLY";

        await using var cmd = new NpgsqlCommand(query, con);
        cmd.Parameters.AddWithValue("poolId", poolId);
        cmd.Parameters.Add(new NpgsqlParameter("status", NpgsqlDbType.Array | NpgsqlDbType.Text)
        {
            Value = status.Select(x => x.ToString().ToLowerInvariant()).ToArray()
        });
        cmd.Parameters.AddWithValue("offset", page * pageSize);
        cmd.Parameters.AddWithValue("pageSize", pageSize);

        var list = new List<Block>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while(await reader.ReadAsync(ct))
            list.Add(ReadBlock(reader));

        return list.ToArray();
    }

    public async Task<Block[]> PageBlocksAsync(NpgsqlConnection con, BlockStatus[] status, int page, int pageSize, CancellationToken ct)
    {
        const string query = $@"SELECT {BlockColumns} FROM blocks WHERE status = ANY(@status)
            ORDER BY created DESC OFFSET @offset FETCH NEXT @pageSize ROWS ONLY";

        await using var cmd = new NpgsqlCommand(query, con);
        cmd.Parameters.Add(new NpgsqlParameter("status", NpgsqlDbType.Array | NpgsqlDbType.Text)
        {
            Value = status.Select(x => x.ToString().ToLowerInvariant()).ToArray()
        });
        cmd.Parameters.AddWithValue("offset", page * pageSize);
        cmd.Parameters.AddWithValue("pageSize", pageSize);

        var list = new List<Block>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while(await reader.ReadAsync(ct))
            list.Add(ReadBlock(reader));

        return list.ToArray();
    }

    public async Task<Block[]> GetPendingBlocksForPoolAsync(NpgsqlConnection con, string poolId)
    {
        const string query = $@"SELECT {BlockColumns} FROM blocks WHERE poolid = @poolId AND status = @status";

        await using var cmd = new NpgsqlCommand(query, con);
        cmd.Parameters.AddWithValue("poolId", poolId);
        cmd.Parameters.AddWithValue("status", BlockStatus.Pending.ToString().ToLowerInvariant());

        var list = new List<Block>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while(await reader.ReadAsync())
            list.Add(ReadBlock(reader));

        return list.ToArray();
    }

    public async Task<Block?> GetBlockBeforeAsync(NpgsqlConnection con, string poolId, BlockStatus[] status, DateTime before)
    {
        const string query = $@"SELECT {BlockColumns} FROM blocks WHERE poolid = @poolId AND status = ANY(@status) AND created < @before
            ORDER BY created DESC FETCH NEXT 1 ROWS ONLY";

        await using var cmd = new NpgsqlCommand(query, con);
        cmd.Parameters.AddWithValue("poolId", poolId);
        cmd.Parameters.Add(new NpgsqlParameter("before", NpgsqlDbType.TimestampTz) { Value = AsUtc(before) });
        cmd.Parameters.Add(new NpgsqlParameter("status", NpgsqlDbType.Array | NpgsqlDbType.Text)
        {
            Value = status.Select(x => x.ToString().ToLowerInvariant()).ToArray()
        });

        await using var reader = await cmd.ExecuteReaderAsync();
        return await reader.ReadAsync() ? ReadBlock(reader) : null;
    }

    public async Task<uint> GetPoolBlockCountAsync(NpgsqlConnection con, string poolId, CancellationToken ct)
    {
        const string query = @"SELECT COUNT(*) FROM blocks WHERE poolid = @poolId";

        await using var cmd = new NpgsqlCommand(query, con);
        cmd.Parameters.AddWithValue("poolId", poolId);

        var result = await cmd.ExecuteScalarAsync(ct);
        return Convert.ToUInt32(result);
    }

    public async Task<DateTime?> GetLastPoolBlockTimeAsync(NpgsqlConnection con, string poolId)
    {
        const string query = @"SELECT created FROM blocks WHERE poolid = @poolId ORDER BY created DESC LIMIT 1";

        await using var cmd = new NpgsqlCommand(query, con);
        cmd.Parameters.AddWithValue("poolId", poolId);

        var result = await cmd.ExecuteScalarAsync();
        return result is null or DBNull ? null : (DateTime) result;
    }

    public async Task<Block?> GetBlockByHeightAsync(NpgsqlConnection con, string poolId, long height)
    {
        const string query = $@"SELECT {BlockColumns} FROM blocks WHERE poolid = @poolId AND blockheight = @height";

        await using var cmd = new NpgsqlCommand(query, con);
        cmd.Parameters.AddWithValue("poolId", poolId);
        cmd.Parameters.AddWithValue("height", height);

        await using var reader = await cmd.ExecuteReaderAsync();
        return await reader.ReadAsync() ? ReadBlock(reader) : null;
    }
}
