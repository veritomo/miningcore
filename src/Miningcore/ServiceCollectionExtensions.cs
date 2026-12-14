using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IO;
using Miningcore.Api.Responses;
using Miningcore.Banning;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Configuration;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Notifications;
using Miningcore.Payments;
using Miningcore.Payments.PaymentSchemes;
using Miningcore.Persistence;
using Miningcore.Persistence.Postgres;
using Miningcore.Persistence.Postgres.Repositories;
using Miningcore.Persistence.Repositories;
using Miningcore.Time;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;

namespace Miningcore;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddMiningcoreServices(
        this IServiceCollection services,
        ClusterConfig clusterConfig,
        ConcurrentDictionary<string, IMiningPool> pools,
        AdminGcStats gcStats,
        string postgresConnectionString)
    {
        services.AddSingleton(clusterConfig);
        services.AddSingleton(pools);
        services.AddSingleton(gcStats);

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
        services.AddSingleton<IMasterClock, StandardClock>();

        services.AddSingleton<IntegratedBanManager>();
        services.AddSingleton<IBanManager>(sp => sp.GetRequiredService<IntegratedBanManager>());
        services.AddKeyedSingleton<IBanManager>(BanManagerKind.Integrated, (sp, _) => sp.GetRequiredService<IntegratedBanManager>());

        // Persistence
        services.AddPostgresPersistence(postgresConnectionString);

        // Pool & Payouts
        services.AddTransient<IMiningPool, BitcoinPool>();
        services.AddTransient<IPayoutHandler, BitcoinPayoutHandler>();
        services.AddKeyedSingleton<IPayoutScheme, PPLNSPaymentScheme>(PayoutScheme.PPLNS);

        // Background services (resolved directly in share recovery mode or hosted)
        services.AddSingleton<ShareRecorder>();
        services.AddSingleton<StatsRecorder>();
        services.AddSingleton<MetricsPublisher>();
        services.AddSingleton<PayoutManager>();

        services.AddHostedService(sp => sp.GetRequiredService<ShareRecorder>());
        services.AddHostedService(sp => sp.GetRequiredService<StatsRecorder>());

        if(clusterConfig.Api == null || clusterConfig.Api.Enabled)
            services.AddHostedService(sp => sp.GetRequiredService<MetricsPublisher>());

        if(clusterConfig.PaymentProcessing?.Enabled == true &&
           clusterConfig.Pools.Any(x => x.PaymentProcessing?.Enabled == true))
            services.AddHostedService(sp => sp.GetRequiredService<PayoutManager>());

        return services;
    }

    public static IServiceCollection AddPostgresPersistence(this IServiceCollection services, string connectionString)
    {
        services.AddSingleton<IConnectionFactory>(new PgConnectionFactory(connectionString));
        services.AddSingleton<IShareRepository, ShareRepository>();
        services.AddSingleton<IBlockRepository, BlockRepository>();
        services.AddSingleton<IBalanceRepository, BalanceRepository>();
        services.AddSingleton<IPaymentRepository, PaymentRepository>();
        services.AddSingleton<IMinerRepository, MinerRepository>();
        services.AddSingleton<IStatsRepository, StatsRepository>();

        return services;
    }
}
