using System.Text;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Model.Projections;
using Npgsql;
using NpgsqlTypes;

namespace Miningcore.Persistence.Postgres.Repositories;

public class PaymentRepository
{
    private const string PaymentColumns = "id, poolid, coin, address, amount, transactionconfirmationdata, created";

    private static DateTime AsUtc(DateTime dt) =>
        dt.Kind == DateTimeKind.Utc ? dt : DateTime.SpecifyKind(dt, DateTimeKind.Utc);

    internal static Payment ReadPayment(NpgsqlDataReader reader) => new()
    {
        Id = reader.GetInt64(0),
        PoolId = reader.GetString(1),
        Coin = reader.GetString(2),
        Address = reader.GetString(3),
        Amount = reader.GetDecimal(4),
        TransactionConfirmationData = reader.GetString(5),
        Created = reader.GetDateTime(6)
    };

    public async Task InsertAsync(NpgsqlConnection con, NpgsqlTransaction tx, Payment payment)
    {
        const string query = @"INSERT INTO payments(poolid, coin, address, amount, transactionconfirmationdata, created)
            VALUES(@poolId, @coin, @address, @amount, @transactionConfirmationData, @created)";

        await using var cmd = new NpgsqlCommand(query, con, tx);
        cmd.Parameters.AddWithValue("poolId", payment.PoolId);
        cmd.Parameters.AddWithValue("coin", payment.Coin);
        cmd.Parameters.AddWithValue("address", payment.Address);
        cmd.Parameters.Add(new NpgsqlParameter("amount", NpgsqlDbType.Numeric) { Value = payment.Amount });
        cmd.Parameters.AddWithValue("transactionConfirmationData", (object?) payment.TransactionConfirmationData ?? DBNull.Value);
        cmd.Parameters.Add(new NpgsqlParameter("created", NpgsqlDbType.TimestampTz) { Value = AsUtc(payment.Created) });

        await cmd.ExecuteNonQueryAsync();
    }

    public async Task BatchInsertAsync(NpgsqlConnection con, NpgsqlTransaction? tx, IEnumerable<Payment> payments)
    {
        const string query = @"COPY payments (poolid, coin, address, amount, transactionconfirmationdata, created) FROM STDIN (FORMAT BINARY)";

        await using var writer = await con.BeginBinaryImportAsync(query);
        foreach(var payment in payments)
        {
            await writer.StartRowAsync();

            await writer.WriteAsync(payment.PoolId);
            await writer.WriteAsync(payment.Coin);
            await writer.WriteAsync(payment.Address);
            await writer.WriteAsync(payment.Amount, NpgsqlDbType.Numeric);
            await writer.WriteAsync(payment.TransactionConfirmationData);
            await writer.WriteAsync(AsUtc(payment.Created), NpgsqlDbType.TimestampTz);
        }

        await writer.CompleteAsync();
    }

    public async Task<Payment[]> PagePaymentsAsync(NpgsqlConnection con, string poolId, string? address, int page, int pageSize, CancellationToken ct)
    {
        var query = new StringBuilder($"SELECT {PaymentColumns} FROM payments WHERE poolid = @poolId ");

        if(!string.IsNullOrEmpty(address))
            query.Append("AND address = @address ");

        query.Append("ORDER BY created DESC OFFSET @offset FETCH NEXT @pageSize ROWS ONLY");

        await using var cmd = new NpgsqlCommand(query.ToString(), con);
        cmd.Parameters.AddWithValue("poolId", poolId);
        if(!string.IsNullOrEmpty(address))
            cmd.Parameters.AddWithValue("address", address);
        cmd.Parameters.AddWithValue("offset", page * pageSize);
        cmd.Parameters.AddWithValue("pageSize", pageSize);

        var list = new List<Payment>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while(await reader.ReadAsync(ct))
            list.Add(ReadPayment(reader));

        return list.ToArray();
    }

    public async Task<BalanceChange[]> PageBalanceChangesAsync(NpgsqlConnection con, string poolId, string address, int page, int pageSize, CancellationToken ct)
    {
        const string query = @"SELECT id, poolid, address, amount, usage, created FROM balance_changes WHERE poolid = @poolId
            AND address = @address
            ORDER BY created DESC OFFSET @offset FETCH NEXT @pageSize ROWS ONLY";

        await using var cmd = new NpgsqlCommand(query, con);
        cmd.Parameters.AddWithValue("poolId", poolId);
        cmd.Parameters.AddWithValue("address", address);
        cmd.Parameters.AddWithValue("offset", page * pageSize);
        cmd.Parameters.AddWithValue("pageSize", pageSize);

        var list = new List<BalanceChange>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while(await reader.ReadAsync(ct))
        {
            list.Add(new BalanceChange
            {
                Id = reader.GetInt64(0),
                PoolId = reader.GetString(1),
                Address = reader.GetString(2),
                Amount = reader.GetDecimal(3),
                Usage = reader.IsDBNull(4) ? null : reader.GetString(4),
                Created = reader.GetDateTime(5)
            });
        }

        return list.ToArray();
    }

    public async Task<AmountByDate[]> PageMinerPaymentsByDayAsync(NpgsqlConnection con, string poolId, string address, int page, int pageSize, CancellationToken ct)
    {
        const string query = @"SELECT SUM(amount) AS amount, date_trunc('day', created) AS date FROM payments WHERE poolid = @poolId
            AND address = @address
            GROUP BY date
            ORDER BY date DESC OFFSET @offset FETCH NEXT @pageSize ROWS ONLY";

        await using var cmd = new NpgsqlCommand(query, con);
        cmd.Parameters.AddWithValue("poolId", poolId);
        cmd.Parameters.AddWithValue("address", address);
        cmd.Parameters.AddWithValue("offset", page * pageSize);
        cmd.Parameters.AddWithValue("pageSize", pageSize);

        var list = new List<AmountByDate>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while(await reader.ReadAsync(ct))
        {
            list.Add(new AmountByDate
            {
                Amount = reader.GetDecimal(0),
                Date = reader.GetDateTime(1)
            });
        }

        return list.ToArray();
    }

    public async Task<uint> GetPaymentsCountAsync(NpgsqlConnection con, string poolId, string? address, CancellationToken ct)
    {
        var query = new StringBuilder("SELECT COUNT(*) FROM payments WHERE poolid = @poolId");

        if(!string.IsNullOrEmpty(address))
            query.Append(" AND address = @address");

        await using var cmd = new NpgsqlCommand(query.ToString(), con);
        cmd.Parameters.AddWithValue("poolId", poolId);
        if(!string.IsNullOrEmpty(address))
            cmd.Parameters.AddWithValue("address", address);

        var result = await cmd.ExecuteScalarAsync(ct);
        return Convert.ToUInt32(result);
    }

    public async Task<uint> GetMinerPaymentsByDayCountAsync(NpgsqlConnection con, string poolId, string address)
    {
        const string query =
            @"SELECT COUNT(*) FROM (SELECT SUM(amount) AS amount, date_trunc('day', created) AS date FROM payments WHERE poolid = @poolId
            AND address = @address
            GROUP BY date
            ORDER BY date DESC) s";

        await using var cmd = new NpgsqlCommand(query, con);
        cmd.Parameters.AddWithValue("poolId", poolId);
        cmd.Parameters.AddWithValue("address", address);

        var result = await cmd.ExecuteScalarAsync();
        return Convert.ToUInt32(result);
    }

    public async Task<uint> GetBalanceChangesCountAsync(NpgsqlConnection con, string poolId, string? address = null)
    {
        var query = new StringBuilder("SELECT COUNT(*) FROM balance_changes WHERE poolid = @poolId");

        if(!string.IsNullOrEmpty(address))
            query.Append(" AND address = @address");

        await using var cmd = new NpgsqlCommand(query.ToString(), con);
        cmd.Parameters.AddWithValue("poolId", poolId);
        if(!string.IsNullOrEmpty(address))
            cmd.Parameters.AddWithValue("address", address);

        var result = await cmd.ExecuteScalarAsync();
        return Convert.ToUInt32(result);
    }
}
