using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Configuration;
using Miningcore.Notifications;
using Xunit;

namespace Miningcore.Tests.Api;

public class ApiEndpointsTests : TestBase
{
    private const string TestConnectionString = "Host=127.0.0.1;Port=5432;Database=miningcore_test;Username=test;Password=test";

    private static ClusterConfig CreateTestConfig(ApiRateLimitingConfig? rateLimiting = null) => new()
    {
        Api = new ApiConfig
        {
            Enabled = true,
            RateLimiting = rateLimiting ?? new ApiRateLimitingConfig { Enabled = false }
        },
        Pools =
        [
            new PoolConfig
            {
                Id = "btc1",
                Enabled = true
            }
        ]
    };

    private static async Task<WebApplication> StartTestServerAsync(ClusterConfig config)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));

        builder.Services.AddHttpClient();
        builder.Services.AddMemoryCache();
        builder.Services.AddMiningcoreServices(config, new ConcurrentDictionary<string, BitcoinPool>(), TestConnectionString);
        Program.ConfigureApiServices(builder.Services, config);

        var app = builder.Build();
        var logger = app.Services.GetRequiredService<ILogger<Program>>();
        Program.ConfigureApiPipeline(app, config, logger);

        await app.StartAsync();
        return app;
    }

    [Fact]
    public async Task MinimalApi_Endpoints_And_Json_Serialization_Work_EndToEnd()
    {
        var config = CreateTestConfig();
        await using var app = await StartTestServerAsync(config);

        try
        {
            var metrics = app.Services.GetRequiredService<MetricsPublisher>();
            metrics.RecordConnections("btc1", 7);

            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

            // Health check
            var healthResp = await client.GetAsync("/api/health-check");
            Assert.Equal(HttpStatusCode.OK, healthResp.StatusCode);
            Assert.Equal("👍", await healthResp.Content.ReadAsStringAsync());

            // Help route introspection via EndpointDataSource
            var helpResp = await client.GetAsync("/api/help");
            Assert.Equal(HttpStatusCode.OK, helpResp.StatusCode);
            var helpText = await helpResp.Content.ReadAsStringAsync();
            Assert.Contains("GET   -> api/pools", helpText);
            Assert.Contains("POST  -> api/admin/forcegc", helpText);

            // Prometheus metrics endpoint
            var metricsResp = await client.GetAsync("/metrics");
            Assert.Equal(HttpStatusCode.OK, metricsResp.StatusCode);
            Assert.Equal("text/plain", metricsResp.Content.Headers.ContentType?.MediaType);
            var metricsText = await metricsResp.Content.ReadAsStringAsync();
            Assert.Contains("miningcore_pool_connections{pool=\"btc1\"} 7\n", metricsText);

            // Admin GC stats (source-generated JSON via MiningcoreJsonContext)
            var gcResp = await client.GetAsync("/api/admin/stats/gc");
            Assert.Equal(HttpStatusCode.OK, gcResp.StatusCode);
            using var gcDoc = JsonDocument.Parse(await gcResp.Content.ReadAsStringAsync());
            Assert.True(gcDoc.RootElement.TryGetProperty("gcGen0", out _));
            Assert.True(gcDoc.RootElement.TryGetProperty("memAllocated", out _));

            // Admin force GC
            var forceGcResp = await client.PostAsync("/api/admin/forcegc", content: null);
            Assert.Equal(HttpStatusCode.OK, forceGcResp.StatusCode);
            Assert.Equal("Ok", await forceGcResp.Content.ReadAsStringAsync());

            // Exception handling middleware on unknown pool
            var unknownPoolResp = await client.GetAsync("/api/pools/unknown-pool");
            Assert.Equal(HttpStatusCode.NotFound, unknownPoolResp.StatusCode);
            Assert.Equal("Unknown pool unknown-pool", await unknownPoolResp.Content.ReadAsStringAsync());
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task MinimalApi_Enforces_FixedWindow_RateLimiting()
    {
        var config = CreateTestConfig(new ApiRateLimitingConfig
        {
            Enabled = true,
            PermitLimit = 2,
            WindowSeconds = 60
        });

        await using var app = await StartTestServerAsync(config);

        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/health-check")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/health-check")).StatusCode);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await client.GetAsync("/api/health-check")).StatusCode);
        }
        finally
        {
            await app.StopAsync();
        }
    }
}
