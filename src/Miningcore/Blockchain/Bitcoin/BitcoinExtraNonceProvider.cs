using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Miningcore.Contracts;
using Miningcore.Mining;

namespace Miningcore.Blockchain.Bitcoin;

public class BitcoinExtraNonceProvider
{
    public BitcoinExtraNonceProvider(string poolId, byte? clusterInstanceId, ILogger logger)
    {
        Contract.RequiresNonNull(logger);
        this.logger = logger;

        var idShift = (ByteSize * 8) - IdBits;
        nonceMax = (1UL << idShift) - 1;
        var idMax = (1U << IdBits) - 1;
        this.idShift = idShift;

        var mask = (1L << IdBits) - 1;

        if(clusterInstanceId.HasValue)
        {
            id = clusterInstanceId.Value;

            if(id > idMax)
                throw new PoolStartupException($"Provided instance id too large to fit into {IdBits} bits (limit {idMax})", poolId);
        }
        else
        {
            Span<byte> bytes = stackalloc byte[1];
            byte candidate;
            do
            {
                RandomNumberGenerator.Fill(bytes);
                candidate = (byte) (bytes[0] & mask);
            } while(candidate == 0);

            id = candidate;
        }

        id = (byte) (id & mask);
        counter = 0;

        logger.LogInformation("ExtraNonceProvider using {IdBits} bits for instance id, {ValueBits} bits for {NonceMax} values, instance id = 0x{Id:X}",
            IdBits, ByteSize * 8 - IdBits, nonceMax, id);
    }

    public const int ByteSize = 4;
    private const int IdBits = 4;
    private readonly ILogger logger;
    private readonly object counterLock = new();
    private readonly int idShift;
    private readonly ulong nonceMax;
    private readonly byte id;
    private ulong counter;

    public string Next()
    {
        ulong value;

        lock(counterLock)
        {
            counter++;

            if(counter > nonceMax)
            {
                logger.LogWarning("ExtraNonceProvider range exhausted! Rolling over to 0.");
                counter = 0;
            }

            value = ((ulong) id << idShift) | counter;
        }

        return value.ToString("x8");
    }
}
