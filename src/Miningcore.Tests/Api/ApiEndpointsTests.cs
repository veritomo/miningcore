using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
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
        Pool = new PoolConfig()
    };

    private static async Task<WebApplication> StartTestServerAsync(ClusterConfig config)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));

        builder.Services.AddMiningcoreServices(config, TestConnectionString);
        Program.ConfigureApiServices(builder.Services, config);

        var app = builder.Build();
        var logger = app.Services.GetRequiredService<ILogger<Program>>();
        Program.ConfigureApiPipeline(app, config, logger);

        await app.StartAsync();
        return app;
    }

    [Fact]
    public async Task MinimalApi_OpenApi_HealthProbes_And_ProblemDetails_Work_EndToEnd()
    {
        var config = CreateTestConfig();
        await using var app = await StartTestServerAsync(config);

        try
        {
            var metrics = app.Services.GetRequiredService<MetricsPublisher>();
            metrics.RecordConnections(7);

            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

            // Container liveness probe
            var liveResp = await client.GetAsync("/health/live");
            Assert.Equal(HttpStatusCode.OK, liveResp.StatusCode);
            Assert.Equal("Healthy", await liveResp.Content.ReadAsStringAsync());

            // Container readiness probe (Unhealthy -> 503 when pool/DB is not ready)
            var readyResp = await client.GetAsync("/health/ready");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, readyResp.StatusCode);

            // Native ASP.NET Core OpenAPI document
            var openApiResp = await client.GetAsync("/openapi/v1.json");
            Assert.Equal(HttpStatusCode.OK, openApiResp.StatusCode);
            using var openApiDoc = JsonDocument.Parse(await openApiResp.Content.ReadAsStringAsync());
            Assert.True(openApiDoc.RootElement.TryGetProperty("paths", out var paths));
            Assert.True(paths.TryGetProperty("/api/v1/pool", out _));
            Assert.True(paths.TryGetProperty("/api/v1/blocks", out _));
            Assert.True(paths.TryGetProperty("/api/v1/payouts", out _));
            Assert.True(paths.TryGetProperty("/api/v1/addresses/{address}", out _));

            // Prometheus metrics endpoint
            var metricsResp = await client.GetAsync("/metrics");
            Assert.Equal(HttpStatusCode.OK, metricsResp.StatusCode);
            Assert.Equal("text/plain", metricsResp.Content.Headers.ContentType?.MediaType);
            var metricsText = await metricsResp.Content.ReadAsStringAsync();
            Assert.Contains("miningcore_pool_connections 7\n", metricsText);

            // RFC 9457 ProblemDetails validation error on invalid IP address
            using var content = new StringContent("""{"ipAddress":"not-an-ip","paymentThresholdSats":100000}""", Encoding.UTF8, "application/json");
            var invalidSettingsResp = await client.PutAsync("/api/v1/addresses/bc1qexample/settings", content);
            Assert.Equal(HttpStatusCode.BadRequest, invalidSettingsResp.StatusCode);
            Assert.Equal("application/problem+json", invalidSettingsResp.Content.Headers.ContentType?.MediaType);
            using var problemDoc = JsonDocument.Parse(await invalidSettingsResp.Content.ReadAsStringAsync());
            Assert.Equal(400, problemDoc.RootElement.GetProperty("status").GetInt32());
            Assert.Equal("Invalid IP address.", problemDoc.RootElement.GetProperty("detail").GetString());
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task MinimalApi_Enforces_FixedWindow_RateLimiting_While_Exempting_Probes_And_Metrics()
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

            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/v1/blocks?state=bogus")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/v1/blocks?state=bogus")).StatusCode);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await client.GetAsync("/api/v1/blocks?state=bogus")).StatusCode);

            // Container health probes and /metrics remain exempt from API rate limiting
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/metrics")).StatusCode);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task IpWhitelist_Blocks_CaseBypass_Attempts_From_NonWhitelisted_Ip()
    {
        var config = new ClusterConfig
        {
            Api = new ApiConfig
            {
                Enabled = true,
                AdminIpWhitelist = ["198.51.100.10"],
                MetricsIpWhitelist = ["198.51.100.10"],
                RateLimiting = new ApiRateLimitingConfig { Enabled = false }
            },
            Pool = new PoolConfig()
        };

        var app = WebApplication.CreateSlimBuilder();
        app.Logging.ClearProviders();
        app.Services.AddMiningcoreServices(config, TestConnectionString);
        Program.ConfigureApiServices(app.Services, config);
        var built = app.Build();
        var logger = built.Services.GetRequiredService<ILogger<Program>>();
        Program.ConfigureApiPipeline(built, config, logger);

        // Invoke middleware directly with a non-loopback remote IP so loopback bypass does not apply
        var remoteIp = IPAddress.Parse("203.0.113.55");
        var ctx1 = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        ctx1.Connection.RemoteIpAddress = remoteIp;
        ctx1.Request.Method = "PUT";
        ctx1.Request.Path = "/API/v1/admin/addresses/bc1qexample/settings";

        var mw = new Miningcore.Api.Middlewares.IPAccessWhitelistMiddleware(
            _ => Task.CompletedTask,
            ["/api/v1/admin"],
            [IPAddress.Parse("198.51.100.10")],
            false,
            built.Services.GetRequiredService<ILogger<Miningcore.Api.Middlewares.IPAccessWhitelistMiddleware>>());

        await mw.Invoke(ctx1);
        Assert.Equal((int) HttpStatusCode.Forbidden, ctx1.Response.StatusCode);

        var ctx2 = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        ctx2.Connection.RemoteIpAddress = remoteIp;
        ctx2.Request.Method = "GET";
        ctx2.Request.Path = "/METRICS";

        var metricsMw = new Miningcore.Api.Middlewares.IPAccessWhitelistMiddleware(
            _ => Task.CompletedTask,
            ["/metrics"],
            [IPAddress.Parse("198.51.100.10")],
            false,
            built.Services.GetRequiredService<ILogger<Miningcore.Api.Middlewares.IPAccessWhitelistMiddleware>>());

        await metricsMw.Invoke(ctx2);
        Assert.Equal((int) HttpStatusCode.Forbidden, ctx2.Response.StatusCode);
    }

    [Fact]
    public async Task ApiMetrics_Record_RouteTemplate_Not_Raw_Path_Or_Query()
    {
        var config = CreateTestConfig();
        await using var app = await StartTestServerAsync(config);

        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
            await client.GetAsync("/api/v1/blocks?state=bogus");

            var metricsText = await (await client.GetAsync("/metrics")).Content.ReadAsStringAsync();
            Assert.Contains("miningcore_api_request_execution_time_count{request=\"/api/v1/blocks\"} 1\n", metricsText);
            Assert.DoesNotContain("bogus", metricsText);
        }
        finally
        {
            await app.StopAsync();
        }
    }
}
