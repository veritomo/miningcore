using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using Miningcore.Api;
using Miningcore.Api.Middlewares;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Mining;
using Miningcore.Serialization;
using Miningcore.Util;
using static Miningcore.Util.ActionUtils;

[assembly: InternalsVisibleToAttribute("Miningcore.Tests")]

namespace Miningcore;

public class Program : BackgroundService
{
    private sealed record CliOptions(
        bool ShowVersion,
        bool ShowHelp,
        bool DumpConfig,
        string? ConfigFile,
        string? ShareRecoveryFile);

    public static async Task Main(string[] args)
    {
        try
        {
            AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;

            var cli = ParseCommandLine(args);

            if(cli.ShowVersion)
            {
                Console.WriteLine($"Miningcore {GetVersion()}");
                return;
            }

            if(cli.ShowHelp || string.IsNullOrEmpty(cli.ConfigFile))
            {
                PrintHelp();
                return;
            }

            if(cli.DumpConfig)
            {
                clusterConfig = ReadConfig(cli.ConfigFile);
                DumpParsedConfig(clusterConfig);
                return;
            }

            Logo();

            shareRecoveryFile = cli.ShareRecoveryFile;
            isShareRecoveryMode = !string.IsNullOrEmpty(shareRecoveryFile);
            clusterConfig = ReadConfig(cli.ConfigFile);

            ValidateConfig();

            var postgresConnectionString = BuildPostgresConnectionString();

            if(clusterConfig.Api == null || clusterConfig.Api.Enabled)
            {
                var address = clusterConfig.Api?.ListenAddress != null
                    ? (clusterConfig.Api.ListenAddress != "*" ? IPAddress.Parse(clusterConfig.Api.ListenAddress) : IPAddress.Any)
                    : IPAddress.Parse("127.0.0.1");

                var port = clusterConfig.Api?.Port ?? 4000;
                var apiTlsEnable = clusterConfig.Api?.Tls?.Enabled == true || !string.IsNullOrEmpty(clusterConfig.Api?.Tls?.TlsPfxFile);

                if(apiTlsEnable && (string.IsNullOrEmpty(clusterConfig.Api?.Tls?.TlsPfxFile) || !File.Exists(clusterConfig.Api.Tls.TlsPfxFile)))
                    throw new PoolStartupException($"Certificate file {clusterConfig.Api?.Tls?.TlsPfxFile} does not exist!");

                var builder = WebApplication.CreateSlimBuilder();
                ConfigureLogging(builder.Logging);

                builder.WebHost.ConfigureKestrel(options =>
                {
                    options.Listen(address, port, listenOptions =>
                    {
                        if(apiTlsEnable)
                            listenOptions.UseHttps(clusterConfig.Api!.Tls!.TlsPfxFile!, clusterConfig.Api.Tls.TlsPfxPassword);
                    });
                });

                builder.Services.AddHttpClient();
                builder.Services.AddMemoryCache();
                builder.Services.AddMiningcoreServices(clusterConfig, postgresConnectionString);
                ConfigureApiServices(builder.Services, clusterConfig);

                // MUST BE THE LAST REGISTERED HOSTED SERVICE!
                builder.Services.AddHostedService<Program>();

                var app = builder.Build();
                var apiLogger = app.Services.GetRequiredService<ILogger<Program>>();
                ConfigureApiPipeline(app, clusterConfig, apiLogger);

                apiLogger.LogInformation("HTTP API listening on http{Scheme}://{Address}:{Port} (OpenAPI: /openapi/v1.json, Health: /health/live, /health/ready, Metrics: /metrics)",
                    apiTlsEnable ? "s" : "", address, port);

                host = app;
            }
            else
            {
                host = new HostBuilder()
                    .ConfigureLogging(ConfigureLogging)
                    .ConfigureServices((_, services) =>
                    {
                        services.AddHttpClient();
                        services.AddMemoryCache();
                        services.AddMiningcoreServices(clusterConfig, postgresConnectionString);

                        // MUST BE THE LAST REGISTERED HOSTED SERVICE!
                        services.AddHostedService<Program>();
                    })
                    .UseConsoleLifetime()
                    .Build();
            }

            var startupLogger = host.Services.GetRequiredService<ILogger<Program>>();
            LogRuntimeInfo(startupLogger);
            ValidateRuntimeEnvironment(startupLogger);

            if(clusterConfig.PaymentProcessing?.Enabled != true ||
               clusterConfig.Pool.PaymentProcessing?.Enabled != true)
                startupLogger.LogInformation("Payment processing is not enabled");

            await host.RunAsync();
        }

        catch(PoolStartupException ex)
        {
            if(!string.IsNullOrEmpty(ex.Message))
                await Console.Error.WriteLineAsync(ex.Message);

            await Console.Error.WriteLineAsync("\nCluster cannot start. Good Bye!");
        }

        catch(JsonException)
        {
            // ignored
        }

        catch(IOException)
        {
            // ignored
        }

        catch(AggregateException ex)
        {
            if(ex.InnerExceptions.First() is not PoolStartupException)
                Console.Error.WriteLine(ex);

            await Console.Error.WriteLineAsync("Cluster cannot start. Good Bye!");
        }

        catch(OperationCanceledException)
        {
            // Ctrl+C
        }

        catch(Exception ex)
        {
            Console.Error.WriteLine(ex);

            await Console.Error.WriteLineAsync("Cluster cannot start. Good Bye!");
        }
    }

    private static IHost? host;
    private readonly IServiceProvider serviceProvider;
    private readonly IHostApplicationLifetime hal;
    private readonly ILogger<Program> logger;
    private static string? shareRecoveryFile;
    private static bool isShareRecoveryMode;
    private static ClusterConfig clusterConfig = null!;

    internal static void ConfigureApiServices(IServiceCollection services, ClusterConfig config)
    {
        services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            options.SerializerOptions.PropertyNameCaseInsensitive = true;
            options.SerializerOptions.WriteIndented = true;
            options.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
            options.SerializerOptions.TypeInfoResolverChain.Insert(0, MiningcoreJsonContext.Default);
        });

        services.AddProblemDetails();
        services.AddOpenApi();
        services.AddHealthChecks()
            .AddCheck("self", static () => HealthCheckResult.Healthy(), tags: ["live"])
            .AddCheck<PostgresHealthCheck>("postgres", tags: ["ready"])
            .AddCheck<PoolReadinessHealthCheck>("pool", tags: ["ready"]);

        services.AddResponseCompression();
        services.AddCors();

        var rateLimitConfig = config.Api?.RateLimiting;
        if(rateLimitConfig == null || rateLimitConfig.Enabled)
        {
            var permitLimit = Math.Max(1, rateLimitConfig?.PermitLimit ?? 120);
            var windowSeconds = Math.Max(1, rateLimitConfig?.WindowSeconds ?? 60);

            services.AddRateLimiter(options =>
            {
                options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
                options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
                {
                    var path = context.Request.Path;
                    if(path.StartsWithSegments("/health", StringComparison.OrdinalIgnoreCase) ||
                       path.StartsWithSegments("/metrics", StringComparison.OrdinalIgnoreCase))
                        return RateLimitPartition.GetNoLimiter("infra");

                    return RateLimitPartition.GetFixedWindowLimiter(
                        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                        _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = permitLimit,
                            Window = TimeSpan.FromSeconds(windowSeconds),
                            AutoReplenishment = true,
                            QueueLimit = 0
                        });
                });
            });
        }
    }

    internal static void ConfigureApiPipeline(WebApplication app, ClusterConfig config, ILogger logger)
    {
        app.UseExceptionHandler();
        app.UseStatusCodePages();

        UseIpWhiteList(app, logger, config, true, ["/api/v1/admin"], config.Api?.AdminIpWhitelist);
        UseIpWhiteList(app, logger, config, true, ["/metrics"], config.Api?.MetricsIpWhitelist);

        app.UseResponseCompression();
        app.UseCors(corsPolicyBuilder => corsPolicyBuilder.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader());

        if(config.Api?.RateLimiting == null || config.Api.RateLimiting.Enabled)
            app.UseRateLimiter();

        app.UseMiddleware<ApiRequestMetricsMiddleware>();

        app.MapOpenApi();

        app.MapHealthChecks("/health/live", new HealthCheckOptions
        {
            Predicate = static check => check.Tags.Contains("live")
        });

        app.MapHealthChecks("/health/ready", new HealthCheckOptions
        {
            Predicate = static check => check.Tags.Contains("ready")
        });

        app.MapMiningcoreApi(config);
    }

    public Program(IServiceProvider serviceProvider, IHostApplicationLifetime hal, ILogger<Program> logger)
    {
        this.serviceProvider = serviceProvider;
        this.hal = hal;
        this.logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if(isShareRecoveryMode)
        {
            await RecoverSharesAsync(shareRecoveryFile!);
            return;
        }

        if(clusterConfig.InstanceId.HasValue)
            logger.LogInformation("This is cluster node {InstanceId}{ClusterName}",
                clusterConfig.InstanceId.Value,
                !string.IsNullOrEmpty(clusterConfig.ClusterName) ? $" [{clusterConfig.ClusterName}]" : string.Empty);

        await Guard(() => RunPool(ct), ex =>
        {
            switch(ex)
            {
                case PoolStartupException pse:
                {
                    logger.LogError("{Message}", pse.Message);

                    logger.LogError("Cluster cannot start. Good Bye!");

                    hal.StopApplication();
                    break;
                }

                default:
                    throw ex;
            }
        });
    }

    private Task RunPool(CancellationToken ct)
    {
        return serviceProvider.GetRequiredService<BitcoinPool>().RunAsync(ct);
    }

    private Task RecoverSharesAsync(string recoveryFilename)
    {
        var shareRecorder = serviceProvider.GetRequiredService<ShareRecorder>();
        return shareRecorder.RecoverSharesAsync(recoveryFilename);
    }

    private static void LogRuntimeInfo(ILogger logger)
    {
        logger.LogInformation("Version {Version}", GetVersion());

        logger.LogInformation("Runtime {Framework} on {OS} [{Architecture}]",
            RuntimeInformation.FrameworkDescription.Trim(),
            RuntimeInformation.OSDescription.Trim(),
            RuntimeInformation.ProcessArchitecture);
    }

    private static string GetVersion()
    {
        var assembly = Assembly.GetEntryAssembly();
        var infoVersion = assembly?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        return !string.IsNullOrEmpty(infoVersion)
            ? infoVersion
            : assembly?.GetName().Version?.ToString() ?? "unknown";
    }

    private static void ValidateConfig()
    {
        try
        {
            clusterConfig.Validate();

            // emit a newline before regular logging output starts
            Console.WriteLine();
        }

        catch(ConfigValidationException ex)
        {
            Console.Error.WriteLine($"Configuration is not valid:\n\n{string.Join("\n", ex.Errors.Select(x => "=> " + x))}");
            throw new PoolStartupException(string.Empty);
        }
    }

    private static void DumpParsedConfig(ClusterConfig config)
    {
        Console.WriteLine("\nCurrent configuration as parsed from config file:");

        Console.WriteLine(JsonSerializer.Serialize(config, MiningcoreIndentedJsonContext.Default.ClusterConfig));
    }

    private static CliOptions ParseCommandLine(string[] args)
    {
        bool showVersion = false;
        bool showHelp = false;
        bool dumpConfig = false;
        string? configFile = null;
        string? recoveryFile = null;

        for(var i = 0; i < args.Length; i++)
        {
            switch(args[i])
            {
                case "-v":
                case "--version":
                    showVersion = true;
                    break;

                case "-?":
                case "-h":
                case "--help":
                    showHelp = true;
                    break;

                case "-dc":
                case "--dumpconfig":
                    dumpConfig = true;
                    break;

                case "-c":
                case "--config":
                    if(i + 1 >= args.Length)
                        throw new PoolStartupException($"Missing value for {args[i]}");
                    configFile = args[++i];
                    break;

                case "-rs":
                    if(i + 1 >= args.Length)
                        throw new PoolStartupException($"Missing value for {args[i]}");
                    recoveryFile = args[++i];
                    break;

                default:
                    throw new PoolStartupException($"Unrecognized option '{args[i]}'");
            }
        }

        return new CliOptions(showVersion, showHelp, dumpConfig, configFile, recoveryFile);
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
            Usage: Miningcore [options]

            Options:
              -v | --version              Show version information
              -c | --config <configfile>  Configuration file
              -dc | --dumpconfig          Dump the parsed configuration
              -rs <recoveryfile>          Import lost shares using existing recovery file
              -? | -h | --help            Show help information
            """);
    }

    private static ClusterConfig ReadConfig(string file)
    {
        try
        {
            Console.WriteLine($"Using configuration file '{file}'");

            using var stream = File.OpenRead(file);
            return JsonSerializer.Deserialize(stream, MiningcoreJsonContext.Default.ClusterConfig)!;
        }

        catch(JsonException ex)
        {
            throw new PoolStartupException($"Configuration file error: {ex.Message}");
        }

        catch(IOException ex)
        {
            throw new PoolStartupException($"Configuration file error: {ex.Message}");
        }
    }

    private static void ValidateRuntimeEnvironment(ILogger logger)
    {
        // root check
        if(Environment.UserName == "root")
            logger.LogWarning("Running as root is discouraged!");
    }

    private static void Logo()
    {
        Console.WriteLine(@"
 ███╗   ███╗██╗███╗   ██╗██╗███╗   ██╗ ██████╗  ██████╗ ██████╗ ██████╗ ███████╗
 ████╗ ████║██║████╗  ██║██║████╗  ██║██╔════╝ ██╔════╝██╔═══██╗██╔══██╗██╔════╝
 ██╔████╔██║██║██╔██╗ ██║██║██╔██╗ ██║██║  ███╗██║     ██║   ██║██████╔╝█████╗
 ██║╚██╔╝██║██║██║╚██╗██║██║██║╚██╗██║██║   ██║██║     ██║   ██║██╔══██╗██╔══╝
 ██║ ╚═╝ ██║██║██║ ╚████║██║██║ ╚████║╚██████╔╝╚██████╗╚██████╔╝██║  ██║███████╗
");
        Console.WriteLine(" https://github.com/veritomo/miningcore\n");
    }

    private static void ConfigureLogging(ILoggingBuilder logging)
    {
        var config = clusterConfig.Logging;
        var level = LogUtil.ParseLogLevel(config?.Level);

        logging.ClearProviders();
        logging.SetMinimumLevel(level);
        logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
        logging.AddFilter("Microsoft.Extensions.Hosting.Internal", LogLevel.Critical);

        if(config == null || config.EnableConsoleLog || isShareRecoveryMode)
        {
            logging.AddSimpleConsole(options =>
            {
                options.SingleLine = true;
                options.TimestampFormat = "[yyyy-MM-dd HH:mm:ss.fff] ";
                options.ColorBehavior = config?.EnableConsoleColors == true
                    ? LoggerColorBehavior.Enabled
                    : LoggerColorBehavior.Disabled;
            });
        }
    }

    private static string BuildPostgresConnectionString()
    {
        if(clusterConfig.Persistence?.Postgres == null)
            throw new PoolStartupException("Postgres persistence is not configured!");

        var pgConfig = clusterConfig.Persistence.Postgres;

        if(string.IsNullOrEmpty(pgConfig.Host))
            throw new PoolStartupException("Postgres configuration: invalid or missing 'host'");

        if(pgConfig.Port == 0)
            throw new PoolStartupException("Postgres configuration: invalid or missing 'port'");

        if(string.IsNullOrEmpty(pgConfig.Database))
            throw new PoolStartupException("Postgres configuration: invalid or missing 'database'");

        if(string.IsNullOrEmpty(pgConfig.User))
            throw new PoolStartupException("Postgres configuration: invalid or missing 'user'");

        var connectionString = new StringBuilder($"Server={pgConfig.Host};Port={pgConfig.Port};Database={pgConfig.Database};User Id={pgConfig.User};Password={pgConfig.Password};");

        if(pgConfig.Tls)
        {
            connectionString.Append("SSL Mode=Require;");

            if(pgConfig.TlsNoValidate)
                connectionString.Append("Trust Server Certificate=true;");

            if(!string.IsNullOrEmpty(pgConfig.TlsCert?.Trim()))
                connectionString.Append($"SSL Certificate={pgConfig.TlsCert.Trim()};");

            if(!string.IsNullOrEmpty(pgConfig.TlsKey?.Trim()))
                connectionString.Append($"SSL Key={pgConfig.TlsKey.Trim()};");

            if(!string.IsNullOrEmpty(pgConfig.TlsPassword))
                connectionString.Append($"SSL Password={pgConfig.TlsPassword};");
        }

        connectionString.Append($"CommandTimeout={pgConfig.CommandTimeout ?? 300};");

        return connectionString.ToString();
    }

    private static void UseIpWhiteList(IApplicationBuilder app, ILogger logger, ClusterConfig config, bool defaultToLoopback, string[] locations, string[]? whitelist)
    {
        var ipList = whitelist?.Select(IPAddress.Parse).ToList();
        if(defaultToLoopback && (ipList == null || ipList.Count == 0))
            ipList = new List<IPAddress>(new[]
            {
                IPAddress.Loopback, IPAddress.IPv6Loopback, IPUtils.IPv4LoopBackOnIPv6
            });

        if(ipList is { Count: > 0 })
        {
            // always allow access by localhost
            if(!ipList.Any(x => x.Equals(IPAddress.Loopback)))
                ipList.Add(IPAddress.Loopback);
            if(!ipList.Any(x => x.Equals(IPAddress.IPv6Loopback)))
                ipList.Add(IPAddress.IPv6Loopback);
            if(!ipList.Any(x => x.Equals(IPUtils.IPv4LoopBackOnIPv6)))
                ipList.Add(IPUtils.IPv4LoopBackOnIPv6);

            logger.LogInformation("API Access to {Locations} restricted to {Whitelist}",
                string.Join(",", locations), string.Join(",", ipList.Select(x => x.ToString())));

            app.UseMiddleware<IPAccessWhitelistMiddleware>(locations, ipList.ToArray(), config.Logging?.GPDRCompliant ?? false);
        }
    }

    private static void OnAppDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        Console.Error.WriteLine("** AppDomain unhandled exception: {0}", e.ExceptionObject);
    }
}
