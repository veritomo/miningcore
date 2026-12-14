using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Miningcore.Extensions;
using Miningcore.Serialization;
using Xunit;

namespace Miningcore.Tests.Extensions;

public class SerializationExtensionsTests : TestBase
{
    class Foo
    {
        public int Bar { get; set; }

        [JsonExtensionData]
        public IDictionary<string, object> Extra { get; set; }
    }

    class Empty
    {
    }

    [Fact]
    public void SafeExtensionData_Empty()
    {
        var result = JsonSerializer.Deserialize<Foo>("{ \"bar\": 1, \"foo\": {} }", MiningcoreJson.Options);

        var extra = result!.Extra.SafeExtensionDataAs<Empty>();
        Assert.NotNull(extra);
    }

    class Simple
    {
        public int Baz { get; set; }
    }

    [Fact]
    public void SafeExtensionData_Embedded()
    {
        var result = JsonSerializer.Deserialize<Foo>("{ \"bar\": 1, \"baz\": 42 }", MiningcoreJson.Options);

        var extra = result!.Extra.SafeExtensionDataAs<Simple>();
        Assert.NotNull(extra);
        Assert.Equal(42, extra.Baz);
    }

    class Wrapped
    {
        public int Baz { get; set; }
    }

    [Fact]
    public void SafeExtensionData_Wrapped()
    {
        var result = JsonSerializer.Deserialize<Foo>("{ \"bar\": 1, \"foo\": { \"baz\": 42 } }", MiningcoreJson.Options);

        var extra = result!.Extra.SafeExtensionDataAs<Wrapped>("foo");
        Assert.NotNull(extra);
        Assert.Equal(42, extra.Baz);
    }

    [Fact]
    public void SafeExtensionData_Double_Wrapped()
    {
        var result = JsonSerializer.Deserialize<Foo>("{ \"bar\": 1, \"foo\": { \"qux\": { \"baz\": 42 } } }", MiningcoreJson.Options);

        var extra = result!.Extra.SafeExtensionDataAs<Wrapped>("foo", "qux");
        Assert.NotNull(extra);
        Assert.Equal(42, extra.Baz);
    }

    [Fact]
    public void SafeExtensionData_Triple_Wrapped()
    {
        var result = JsonSerializer.Deserialize<Foo>("{ \"bar\": 1, \"foo\": { \"qux\": { \"thud\": { \"baz\": 42 } } } }", MiningcoreJson.Options);

        var extra = result!.Extra.SafeExtensionDataAs<Wrapped>("foo", "qux", "thud");
        Assert.NotNull(extra);
        Assert.Equal(42, extra.Baz);
    }
}
