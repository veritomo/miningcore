using Microsoft.Extensions.DependencyInjection;
using Microsoft.IO;
using Miningcore.Banning;
using Miningcore.Configuration;
using Miningcore.Messaging;
using Miningcore.Tests.Util;
using Miningcore.Time;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;

namespace Miningcore.Tests;

public static class ModuleInitializer
{
    private static readonly object initLock = new();

    private static bool isInitialized;
    private static IServiceProvider serviceProvider = null!;
    private static Dictionary<string, CoinTemplate> coinTemplates = null!;

    public static IServiceProvider ServiceProvider => serviceProvider;
    public static Dictionary<string, CoinTemplate> CoinTemplates => coinTemplates;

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

            services.AddSingleton(new JsonSerializerSettings
            {
                ContractResolver = new DefaultContractResolver
                {
                    NamingStrategy = new CamelCaseNamingStrategy
                    {
                        ProcessDictionaryKeys = false
                    }
                }
            });

            services.AddSingleton<IMessageBus, MessageBus>();
            services.AddSingleton(new RecyclableMemoryStreamManager
            {
                ThrowExceptionOnToArray = true
            });
            services.AddSingleton<IMasterClock, MockMasterClock>();

            services.AddSingleton<IntegratedBanManager>();
            services.AddSingleton<IBanManager>(sp => sp.GetRequiredService<IntegratedBanManager>());
            services.AddKeyedSingleton<IBanManager>(BanManagerKind.Integrated, (sp, _) => sp.GetRequiredService<IntegratedBanManager>());

            serviceProvider = services.BuildServiceProvider();
            isInitialized = true;

            // Load coin templates
            var defaultDefinitions = Path.Combine(AppContext.BaseDirectory, "coins.json");
            coinTemplates = CoinTemplateLoader.Load(new[] { defaultDefinitions });
        }
    }
}
