using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Miningcore.Tests;

public abstract class TestBase
{
    protected TestBase()
    {
        ModuleInitializer.Initialize();

        serviceProvider = ModuleInitializer.ServiceProvider;
        jsonSerializerOptions = serviceProvider.GetRequiredService<JsonSerializerOptions>();
    }

    protected readonly IServiceProvider serviceProvider;
    protected readonly JsonSerializerOptions jsonSerializerOptions;
}
