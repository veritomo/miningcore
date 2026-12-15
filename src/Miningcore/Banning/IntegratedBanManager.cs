using System.Net;
using Microsoft.Extensions.Caching.Memory;
using Contract = Miningcore.Contracts.Contract;

namespace Miningcore.Banning;

public sealed class IntegratedBanManager : IDisposable
{
    private readonly MemoryCache cache = new(new MemoryCacheOptions
    {
        ExpirationScanFrequency = TimeSpan.FromSeconds(10),
        SizeLimit = 250_000
    });

    public bool IsBanned(IPAddress address)
    {
        var normalized = Normalize(address);
        return cache.TryGetValue(normalized, out _);
    }

    public void Ban(IPAddress address, TimeSpan duration)
    {
        Contract.RequiresNonNull(address);
        Contract.Requires<ArgumentException>(duration.TotalMilliseconds > 0);

        var normalized = Normalize(address);

        // don't ban loopback
        if(IPAddress.IsLoopback(normalized))
            return;

        cache.Set(normalized, string.Empty, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = duration,
            Size = 1
        });
    }

    private static IPAddress Normalize(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    public void Dispose()
    {
        cache.Dispose();
    }
}
