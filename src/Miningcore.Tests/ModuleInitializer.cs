using Microsoft.Extensions.DependencyInjection;
using Microsoft.IO;
using Miningcore.Banning;
using Miningcore.Notifications;
using Miningcore.Serialization;
using Miningcore.Tests.Util;

namespace Miningcore.Tests;

public static class ModuleInitializer
{
    private static readonly object initLock = new();

    private static bool isInitialized;
    private static IServiceProvider serviceProvider = null!;

    public static IServiceProvider ServiceProvider => serviceProvider;

    /// <summary>
    /// Initializes the module.
    /// </summary>
    public static void Initialize()
    {
        lock(initLock)
        {
            if(isInitialized)
                return;

            var services = new ServiceCollection();

            services.AddSingleton(MiningcoreJson.Options);
            services.AddSingleton<MetricsPublisher>();
            services.AddSingleton(new RecyclableMemoryStreamManager
            {
                ThrowExceptionOnToArray = true
            });
            services.AddSingleton<TimeProvider, MockMasterClock>();

            services.AddSingleton<IntegratedBanManager>();

            serviceProvider = services.BuildServiceProvider();
            isInitialized = true;
        }
    }
}
