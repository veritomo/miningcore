using System.Security.Cryptography;
using Miningcore.Contracts;

namespace Miningcore.Crypto.Hashing.Algorithms;

/// <summary>
/// Sha-256 double round
/// </summary>
public static class Sha256D
{
    public static void Digest(ReadOnlySpan<byte> data, Span<byte> result)
    {
        Contract.Requires<ArgumentException>(result.Length >= 32);

        SHA256.HashData(data, result);
        SHA256.HashData(result[..32], result);
    }

    public static void DigestReversed(ReadOnlySpan<byte> data, Span<byte> result)
    {
        Digest(data, result);
        result[..32].Reverse();
    }
}
