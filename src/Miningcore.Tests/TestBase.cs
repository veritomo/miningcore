using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;

namespace Miningcore.Tests;

public abstract class TestBase
{
    protected TestBase()
    {
        ModuleInitializer.Initialize();

        serviceProvider = ModuleInitializer.ServiceProvider;
        jsonSerializerSettings = serviceProvider.GetRequiredService<JsonSerializerSettings>();
    }

    protected readonly IServiceProvider serviceProvider;
    protected readonly JsonSerializerSettings jsonSerializerSettings;
}
