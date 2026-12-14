using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IO;
using Miningcore.Api.Responses;
using Miningcore.Banning;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Configuration;
using Miningcore.Mining;
using Miningcore.Notifications;
using Miningcore.Payments;
using Miningcore.Payments.PaymentSchemes;
using Miningcore.Persistence.Postgres.Repositories;
using Miningcore.Serialization;
using Npgsql;

namespace Miningcore;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddMiningcoreServices(
        this IServiceCollection services,
        ClusterConfig clusterConfig,
        ConcurrentDictionary<string, BitcoinPool> pools,
        AdminGcStats gcStats,
        string postgresConnectionString)
    {
        services.AddSingleton(clusterConfig);
        services.AddSingleton(pools);
        services.AddSingleton(gcStats);

        services.AddSingleton(MiningcoreJson.Options);
        services.AddSingleton<MetricsPublisher>();
        services.AddSingleton(new RecyclableMemoryStreamManager
        {
            ThrowExceptionOnToArray = true
        });
        services.AddSingleton(TimeProvider.System);

        services.AddSingleton<IntegratedBanManager>();

        // Persistence
        services.AddPostgresPersistence(postgresConnectionString);

        // Pool & Payouts
        services.AddTransient<BitcoinPool>();
        services.AddTransient<BitcoinPayoutHandler>();
        services.AddKeyedSingleton<IPayoutScheme, PPLNSPaymentScheme>(PayoutScheme.PPLNS);

        // Background services (resolved directly in share recovery mode or hosted)
        services.AddSingleton<ShareRecorder>();
        services.AddSingleton<StatsRecorder>();
        services.AddSingleton<PayoutManager>();

        services.AddHostedService(sp => sp.GetRequiredService<ShareRecorder>());
        services.AddHostedService(sp => sp.GetRequiredService<StatsRecorder>());

        if(clusterConfig.PaymentProcessing?.Enabled == true &&
           clusterConfig.Pools.Any(x => x.PaymentProcessing?.Enabled == true))
            services.AddHostedService(sp => sp.GetRequiredService<PayoutManager>());

        return services;
    }

    public static IServiceCollection AddPostgresPersistence(this IServiceCollection services, string connectionString)
    {
        services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
        services.AddSingleton<ShareRepository>();
        services.AddSingleton<BlockRepository>();
        services.AddSingleton<BalanceRepository>();
        services.AddSingleton<PaymentRepository>();
        services.AddSingleton<MinerRepository>();
        services.AddSingleton<StatsRepository>();

        return services;
    }
}
