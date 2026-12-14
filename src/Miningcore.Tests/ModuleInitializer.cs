using Microsoft.Extensions.DependencyInjection;
using Microsoft.IO;
using Miningcore.Banning;
using Miningcore.Messaging;
using Miningcore.Serialization;
using Miningcore.Tests.Util;
using Miningcore.Time;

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
            services.AddSingleton<IMessageBus, MessageBus>();
            services.AddSingleton(new RecyclableMemoryStreamManager
            {
                ThrowExceptionOnToArray = true
            });
            services.AddSingleton<IMasterClock, MockMasterClock>();

            services.AddSingleton<IntegratedBanManager>();

            serviceProvider = services.BuildServiceProvider();
            isInitialized = true;
        }
    }
}
