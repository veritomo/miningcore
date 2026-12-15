using Miningcore.Persistence.Model;
using Npgsql;
using NpgsqlTypes;

namespace Miningcore.Persistence.Postgres.Repositories;

public class BlockRepository
{
    private const string BlockColumns =
        "id, blockheight, networkdifficulty, status, type, confirmationprogress, effort, transactionconfirmationdata, miner, reward, source, hash, created";

    private static DateTime AsUtc(DateTime dt) =>
        dt.Kind == DateTimeKind.Utc ? dt : DateTime.SpecifyKind(dt, DateTimeKind.Utc);

    private static Block ReadBlock(NpgsqlDataReader reader) => new()
    {
        Id = reader.GetInt64(0),
        BlockHeight = (ulong) reader.GetInt64(1),
        NetworkDifficulty = reader.GetDouble(2),
        Status = Enum.Parse<BlockStatus>(reader.GetString(3), ignoreCase: true),
        Type = reader.IsDBNull(4) ? null : reader.GetString(4),
        ConfirmationProgress = reader.GetDouble(5),
        Effort = reader.IsDBNull(6) ? null : reader.GetDouble(6),
        TransactionConfirmationData = reader.GetString(7),
        Miner = reader.IsDBNull(8) ? null : reader.GetString(8),
        Reward = reader.IsDBNull(9) ? 0L : reader.GetInt64(9),
        Source = reader.IsDBNull(10) ? null : reader.GetString(10),
        Hash = reader.IsDBNull(11) ? null : reader.GetString(11),
        Created = reader.GetDateTime(12)
    };

    public async Task InsertAsync(NpgsqlConnection con, NpgsqlTransaction tx, Block block)
    {
        const string query =
            @"INSERT INTO blocks(blockheight, networkdifficulty, status, type, transactionconfirmationdata,
                miner, reward, effort, confirmationprogress, source, hash, created)
            VALUES(@blockHeight, @networkDifficulty, @status, @type, @transactionConfirmationData,
                @miner, @reward, @effort, @confirmationProgress, @source, @hash, @created)";

        await using var cmd = new NpgsqlCommand(query, con, tx);
        cmd.Parameters.Add(new NpgsqlParameter("blockHeight", NpgsqlDbType.Bigint) { Value = (long) block.BlockHeight });
        cmd.Parameters.Add(new NpgsqlParameter("networkDifficulty", NpgsqlDbType.Double) { Value = block.NetworkDifficulty });
        cmd.Parameters.AddWithValue("status", block.Status.ToString().ToLowerInvariant());
        cmd.Parameters.AddWithValue("type", (object?) block.Type ?? DBNull.Value);
        cmd.Parameters.AddWithValue("transactionConfirmationData", block.TransactionConfirmationData);
        cmd.Parameters.AddWithValue("miner", (object?) block.Miner ?? DBNull.Value);
        cmd.Parameters.Add(new NpgsqlParameter("reward", NpgsqlDbType.Bigint) { Value = block.Reward });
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
        cmd.Parameters.Add(new NpgsqlParameter("reward", NpgsqlDbType.Bigint) { Value = block.Reward });
        cmd.Parameters.Add(new NpgsqlParameter("effort", NpgsqlDbType.Double) { Value = (object?) block.Effort ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("confirmationProgress", NpgsqlDbType.Double) { Value = block.ConfirmationProgress });
        cmd.Parameters.AddWithValue("hash", (object?) block.Hash ?? DBNull.Value);

        await cmd.ExecuteNonQueryAsync();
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

    public async Task<Block[]> GetPendingBlocksForPoolAsync(NpgsqlConnection con)
    {
        const string query = $@"SELECT {BlockColumns} FROM blocks WHERE status = @status";

        await using var cmd = new NpgsqlCommand(query, con);
        cmd.Parameters.AddWithValue("status", BlockStatus.Pending.ToString().ToLowerInvariant());

        var list = new List<Block>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while(await reader.ReadAsync())
            list.Add(ReadBlock(reader));

        return list.ToArray();
    }

    public async Task<Block?> GetBlockBeforeAsync(NpgsqlConnection con, BlockStatus[] status, DateTime before)
    {
        const string query = $@"SELECT {BlockColumns} FROM blocks WHERE status = ANY(@status) AND created < @before
            ORDER BY created DESC FETCH NEXT 1 ROWS ONLY";

        await using var cmd = new NpgsqlCommand(query, con);
        cmd.Parameters.Add(new NpgsqlParameter("before", NpgsqlDbType.TimestampTz) { Value = AsUtc(before) });
        cmd.Parameters.Add(new NpgsqlParameter("status", NpgsqlDbType.Array | NpgsqlDbType.Text)
        {
            Value = status.Select(x => x.ToString().ToLowerInvariant()).ToArray()
        });

        await using var reader = await cmd.ExecuteReaderAsync();
        return await reader.ReadAsync() ? ReadBlock(reader) : null;
    }

    public async Task<long> GetPoolBlockCountAsync(NpgsqlConnection con, BlockStatus[]? status, CancellationToken ct)
    {
        if(status is { Length: > 0 })
        {
            const string filteredQuery = @"SELECT COUNT(*) FROM blocks WHERE status = ANY(@status)";

            await using var filteredCmd = new NpgsqlCommand(filteredQuery, con);
            filteredCmd.Parameters.Add(new NpgsqlParameter("status", NpgsqlDbType.Array | NpgsqlDbType.Text)
            {
                Value = status.Select(x => x.ToString().ToLowerInvariant()).ToArray()
            });

            var filteredResult = await filteredCmd.ExecuteScalarAsync(ct);
            return Convert.ToInt64(filteredResult);
        }

        const string query = @"SELECT COUNT(*) FROM blocks";

        await using var cmd = new NpgsqlCommand(query, con);

        var result = await cmd.ExecuteScalarAsync(ct);
        return Convert.ToInt64(result);
    }

    public async Task<DateTime?> GetLastPoolBlockTimeAsync(NpgsqlConnection con)
    {
        const string query = @"SELECT created FROM blocks ORDER BY created DESC LIMIT 1";

        await using var cmd = new NpgsqlCommand(query, con);

        var result = await cmd.ExecuteScalarAsync();
        return result is null or DBNull ? null : (DateTime) result;
    }

    public async Task<Block?> GetBlockByHeightAsync(NpgsqlConnection con, long height)
    {
        const string query = $@"SELECT {BlockColumns} FROM blocks WHERE blockheight = @height";

        await using var cmd = new NpgsqlCommand(query, con);
        cmd.Parameters.AddWithValue("height", height);

        await using var reader = await cmd.ExecuteReaderAsync();
        return await reader.ReadAsync() ? ReadBlock(reader) : null;
    }
}
