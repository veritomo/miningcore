using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Miningcore.Banning;
using Xunit;

namespace Miningcore.Tests.Banning;

public class IntegratedBanManagerTests : TestBase
{
    private static readonly IPAddress address = IPAddress.Parse("192.168.1.1");

    [Fact]
    public void Ban_Valid_Address()
    {
        var manager = ModuleInitializer.ServiceProvider.GetRequiredService<IntegratedBanManager>();

        Assert.False(manager.IsBanned(address));
        manager.Ban(address, TimeSpan.FromSeconds(1));
        Assert.True(manager.IsBanned(address));

        // let it expire
        Thread.Sleep(TimeSpan.FromSeconds(2));
        Assert.False(manager.IsBanned(address));
    }

    [Fact]
    public void Throw_Invalid_Duration()
    {
        var manager = ModuleInitializer.ServiceProvider.GetRequiredService<IntegratedBanManager>();

        Assert.ThrowsAny<ArgumentException>(() => manager.Ban(address, TimeSpan.Zero));
    }

    [Fact]
    public void Dont_Ban_Loopback()
    {
        var manager = ModuleInitializer.ServiceProvider.GetRequiredService<IntegratedBanManager>();

        manager.Ban(IPAddress.Loopback, TimeSpan.FromSeconds(1));
        Assert.False(manager.IsBanned(IPAddress.Loopback));

        manager.Ban(IPAddress.IPv6Loopback, TimeSpan.FromSeconds(1));
        Assert.False(manager.IsBanned(IPAddress.IPv6Loopback));

        var ipv4MappedLoopback = IPAddress.Loopback.MapToIPv6();
        manager.Ban(ipv4MappedLoopback, TimeSpan.FromSeconds(1));
        Assert.False(manager.IsBanned(ipv4MappedLoopback));
    }

    [Fact]
    public void Ban_Normalizes_IPv4Mapped_IPv6_Addresses()
    {
        using var manager = new IntegratedBanManager();
        var v4 = IPAddress.Parse("192.0.2.42");
        var v4Mapped = v4.MapToIPv6();

        manager.Ban(v4Mapped, TimeSpan.FromSeconds(30));

        Assert.True(manager.IsBanned(v4));
        Assert.True(manager.IsBanned(v4Mapped));
    }
}
