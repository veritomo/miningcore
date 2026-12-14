using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IO;
using Miningcore.Api.Controllers;
using Miningcore.Api.Middlewares;
using Miningcore.Api.Responses;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Mining;
using Miningcore.Util;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using NLog;
using NLog.Conditions;
using NLog.Config;
using NLog.Extensions.Hosting;
using NLog.Extensions.Logging;
using NLog.Layouts;
using NLog.Targets;
using Prometheus;
using ILogger = NLog.ILogger;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;
using static Miningcore.Util.ActionUtils;

// ReSharper disable AssignNullToNotNullAttribute
// ReSharper disable PossibleNullReferenceException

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

            ConfigureLogging();
            LogRuntimeInfo();
            ValidateRuntimeEnvironment();

            var postgresConnectionString = BuildPostgresConnectionString();

            var hostBuilder = new HostBuilder();

            hostBuilder
                .UseNLog()
                .ConfigureLogging(logging =>
                {
                    logging.ClearProviders();
                    logging.AddNLog();
                    logging.SetMinimumLevel(LogLevel.Trace);
                })
                .ConfigureServices((_, services) =>
                {
                    services.AddHttpClient();
                    services.AddMemoryCache();

                    services.AddMiningcoreServices(clusterConfig, pools, gcStats, postgresConnectionString);

                    if(clusterConfig.PaymentProcessing?.Enabled != true ||
                       !clusterConfig.Pools.Any(x => x.PaymentProcessing?.Enabled == true))
                        logger.Info("Payment processing is not enabled");

                    // MUST BE THE LAST REGISTERED HOSTED SERVICE!
                    services.AddHostedService<Program>();
                });

            if(clusterConfig.Api == null || clusterConfig.Api.Enabled)
            {
                var address = clusterConfig.Api?.ListenAddress != null
                    ? (clusterConfig.Api.ListenAddress != "*" ? IPAddress.Parse(clusterConfig.Api.ListenAddress) : IPAddress.Any)
                    : IPAddress.Parse("127.0.0.1");

                var port = clusterConfig.Api?.Port ?? 4000;
                var apiTlsEnable = clusterConfig.Api?.Tls?.Enabled == true || !string.IsNullOrEmpty(clusterConfig.Api?.Tls?.TlsPfxFile);

                if(apiTlsEnable)
                {
                    if(!File.Exists(clusterConfig.Api.Tls.TlsPfxFile))
                        throw new PoolStartupException($"Certificate file {clusterConfig.Api.Tls.TlsPfxFile} does not exist!");
                }

                hostBuilder.ConfigureWebHost(builder =>
                {
                    builder.ConfigureServices(services =>
                    {
                        // Controllers
                        services.AddSingleton<PoolApiController>();
                        services.AddSingleton<AdminApiController>();
                        services.AddSingleton<ClusterApiController>();

                        // MVC
                        services.AddSingleton<IHttpContextAccessor, HttpContextAccessor>();

                        services.AddMvc(options =>
                        {
                            options.EnableEndpointRouting = false;
                        })
                        .AddControllersAsServices()
                        .AddJsonOptions(options =>
                        {
                            options.JsonSerializerOptions.WriteIndented = true;

                            if(clusterConfig.Api?.LegacyNullValueHandling != true)
                                options.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
                        });

                        services.AddResponseCompression();
                        services.AddCors();
                    })
                    .UseKestrel(options =>
                    {
                        options.Listen(address, port, listenOptions =>
                        {
                            if(apiTlsEnable)
                                listenOptions.UseHttps(clusterConfig.Api.Tls.TlsPfxFile, clusterConfig.Api.Tls.TlsPfxPassword);
                        });
                    })
                    .Configure(app =>
                    {
                        app.UseMiddleware<ApiExceptionHandlingMiddleware>();

                        UseIpWhiteList(app, true, new[]
                        {
                            "/api/admin"
                        }, clusterConfig.Api?.AdminIpWhitelist);
                        UseIpWhiteList(app, true, new[]
                        {
                            "/metrics"
                        }, clusterConfig.Api?.MetricsIpWhitelist);

                        app.UseResponseCompression();
                        app.UseCors(corsPolicyBuilder => corsPolicyBuilder.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader());
                        app.UseMetricServer();

                        app.UseMiddleware<ApiRequestMetricsMiddleware>();

                        app.UseMvc();
                    });

                    logger.Info(() => $"Prometheus Metrics API listening on http{(apiTlsEnable ? "s" : "")}://{address}:{port}/metrics");
                });
            }

            host = hostBuilder.UseConsoleLifetime().Build();

            await PreFlightChecks(host.Services);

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

    private static IHost host;
    private readonly IServiceProvider serviceProvider;
    private readonly IHostApplicationLifetime hal;
    private static ILogger logger;
    private static string? shareRecoveryFile;
    private static bool isShareRecoveryMode;
    private static ClusterConfig clusterConfig;
    private static readonly ConcurrentDictionary<string, IMiningPool> pools = new();
    private static readonly AdminGcStats gcStats = new();

    public Program(IServiceProvider serviceProvider, IHostApplicationLifetime hal)
    {
        this.serviceProvider = serviceProvider;
        this.hal = hal;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if(isShareRecoveryMode)
        {
            await RecoverSharesAsync(shareRecoveryFile!);
            return;
        }

        if(clusterConfig.InstanceId.HasValue)
            logger.Info($"This is cluster node {clusterConfig.InstanceId.Value}{(!string.IsNullOrEmpty(clusterConfig.ClusterName) ? $" [{clusterConfig.ClusterName}]" : string.Empty)}");

        var coinTemplates = LoadCoinTemplates();
        logger.Info($"{coinTemplates.Keys.Count} coins loaded from '{string.Join(", ", clusterConfig.CoinTemplates)}'");

        var tasks = clusterConfig.Pools
            .Where(config => config.Enabled)
            .Select(config => RunPool(config, coinTemplates, ct));

        await Guard(() => Task.WhenAll(tasks), ex =>
        {
            switch(ex)
            {
                case PoolStartupException pse:
                {
                    var _logger = pse.PoolId != null ? LogUtil.GetPoolScopedLogger(GetType(), pse.PoolId) : logger;
                    _logger.Error(() => $"{pse.Message}");

                    logger.Error(() => "Cluster cannot start. Good Bye!");

                    hal.StopApplication();
                    break;
                }

                default:
                    throw ex;
            }
        });
    }

    private async Task RunPool(PoolConfig poolConfig, Dictionary<string, CoinTemplate> coinTemplates, CancellationToken ct)
    {
        // Lookup coin
        if(!coinTemplates.TryGetValue(poolConfig.Coin, out var template))
            throw new PoolStartupException($"Pool {poolConfig.Id} references undefined coin '{poolConfig.Coin}'", poolConfig.Id);

        poolConfig.Template = template;

        // configure
        var pool = serviceProvider.GetRequiredService<IMiningPool>();
        pool.Configure(poolConfig, clusterConfig);
        pools[poolConfig.Id] = pool;

        // go
        await pool.RunAsync(ct);
    }

    private Task RecoverSharesAsync(string recoveryFilename)
    {
        var shareRecorder = serviceProvider.GetRequiredService<ShareRecorder>();
        return shareRecorder.RecoverSharesAsync(recoveryFilename);
    }

    private static void LogRuntimeInfo()
    {
        logger.Info(() => $"Version {GetVersion()}");

        logger.Info(() => $"Runtime {RuntimeInformation.FrameworkDescription.Trim()} on {RuntimeInformation.OSDescription.Trim()} [{RuntimeInformation.ProcessArchitecture}]");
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
        if(!clusterConfig.Pools.Any(x => x.Enabled))
            throw new PoolStartupException("No pools are enabled.");

        try
        {
            clusterConfig.Validate();

            if(string.IsNullOrEmpty(clusterConfig.Logging?.LogFile))
            {
                // emit a newline before regular logging output starts
                Console.WriteLine();
            }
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

        Console.WriteLine(JsonConvert.SerializeObject(config, new JsonSerializerSettings
        {
            ContractResolver = new CamelCasePropertyNamesContractResolver(),
            Formatting = Formatting.Indented
        }));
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

            var serializer = JsonSerializer.Create(new JsonSerializerSettings
            {
                ContractResolver = new CamelCasePropertyNamesContractResolver()
            });

            using(var reader = new StreamReader(file, Encoding.UTF8))
            {
                using(var jsonReader = new JsonTextReader(reader))
                {
                    return serializer.Deserialize<ClusterConfig>(jsonReader);
                }
            }
        }

        catch(JsonSerializationException ex)
        {
            throw new PoolStartupException($"Configuration file error: {ex.Message}");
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

    private static void ValidateRuntimeEnvironment()
    {
        // root check
        if(Environment.UserName == "root")
            logger.Warn(() => "Running as root is discouraged!");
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

    private static void ConfigureLogging()
    {
        var config = clusterConfig.Logging;
        var loggingConfig = new LoggingConfiguration();

        if(config != null)
        {
            // parse level
            var level = !string.IsNullOrEmpty(config.Level)
            ? NLog.LogLevel.FromString(config.Level)
            : NLog.LogLevel.Info;

            var layout = "[${longdate}] [${level:format=FirstCharacter:uppercase=true}] [${logger:shortName=true}] ${message} ${exception:format=ToString,StackTrace}";

            var nullTarget = new NullTarget("null");

            loggingConfig.AddTarget(nullTarget);

            // Suppress some log spam
            loggingConfig.AddRule(level, NLog.LogLevel.Info, nullTarget, "Microsoft.AspNetCore.Mvc.Internal.*", true);
            loggingConfig.AddRule(level, NLog.LogLevel.Info, nullTarget, "Microsoft.AspNetCore.Mvc.Infrastructure.*", true);
            loggingConfig.AddRule(level, NLog.LogLevel.Warn, nullTarget, "System.Net.Http.HttpClient.*", true);
            loggingConfig.AddRule(level, NLog.LogLevel.Fatal, nullTarget, "Microsoft.Extensions.Hosting.Internal.*", true);

            // Api Log
            if(!string.IsNullOrEmpty(config.ApiLogFile) && !isShareRecoveryMode)
            {
                var target = new FileTarget("file")
                {
                    FileName = GetLogPath(config, config.ApiLogFile),
                    FileNameKind = FilePathKind.Unknown,
                    Layout = layout
                };

                loggingConfig.AddTarget(target);
                loggingConfig.AddRule(level, NLog.LogLevel.Fatal, target, "Microsoft.AspNetCore.*", true);
            }

            if(config.EnableConsoleLog || isShareRecoveryMode)
            {
                if(config.EnableConsoleColors)
                {
                    var target = new ColoredConsoleTarget("console")
                    {
                        Layout = layout
                    };

                    target.RowHighlightingRules.Add(new ConsoleRowHighlightingRule(
                    ConditionParser.ParseExpression("level == LogLevel.Trace"),
                    ConsoleOutputColor.DarkMagenta, ConsoleOutputColor.NoChange));

                    target.RowHighlightingRules.Add(new ConsoleRowHighlightingRule(
                    ConditionParser.ParseExpression("level == LogLevel.Debug"),
                    ConsoleOutputColor.Gray, ConsoleOutputColor.NoChange));

                    target.RowHighlightingRules.Add(new ConsoleRowHighlightingRule(
                    ConditionParser.ParseExpression("level == LogLevel.Info"),
                    ConsoleOutputColor.White, ConsoleOutputColor.NoChange));

                    target.RowHighlightingRules.Add(new ConsoleRowHighlightingRule(
                    ConditionParser.ParseExpression("level == LogLevel.Warn"),
                    ConsoleOutputColor.Yellow, ConsoleOutputColor.NoChange));

                    target.RowHighlightingRules.Add(new ConsoleRowHighlightingRule(
                    ConditionParser.ParseExpression("level == LogLevel.Error"),
                    ConsoleOutputColor.Red, ConsoleOutputColor.NoChange));

                    target.RowHighlightingRules.Add(new ConsoleRowHighlightingRule(
                    ConditionParser.ParseExpression("level == LogLevel.Fatal"),
                    ConsoleOutputColor.DarkRed, ConsoleOutputColor.White));

                    loggingConfig.AddTarget(target);
                    loggingConfig.AddRule(level, NLog.LogLevel.Fatal, target);
                }

                else
                {
                    var target = new ConsoleTarget("console")
                    {
                        Layout = layout
                    };

                    loggingConfig.AddTarget(target);
                    loggingConfig.AddRule(level, NLog.LogLevel.Fatal, target);
                }
            }

            if(!string.IsNullOrEmpty(config.LogFile) && !isShareRecoveryMode)
            {
                var target = new FileTarget("file")
                {
                    FileName = GetLogPath(config, config.LogFile),
                    FileNameKind = FilePathKind.Unknown,
                    Layout = layout
                };

                loggingConfig.AddTarget(target);
                loggingConfig.AddRule(level, NLog.LogLevel.Fatal, target);
            }

            if(config.PerPoolLogFile && !isShareRecoveryMode)
            {
                foreach(var poolConfig in clusterConfig.Pools)
                {
                    var target = new FileTarget(poolConfig.Id)
                    {
                        FileName = GetLogPath(config, poolConfig.Id + ".log"),
                        FileNameKind = FilePathKind.Unknown,
                        Layout = layout
                    };

                    loggingConfig.AddTarget(target);
                    loggingConfig.AddRule(level, NLog.LogLevel.Fatal, target, poolConfig.Id);
                }
            }
        }

        LogManager.Configuration = loggingConfig;

        logger = LogManager.GetLogger("Core");
    }

    private static Layout GetLogPath(ClusterLoggingConfig config, string name)
    {
        if(string.IsNullOrEmpty(config.LogBaseDirectory))
            return name;

        return Path.Combine(config.LogBaseDirectory, name);
    }

    private static Task PreFlightChecks(IServiceProvider services)
    {
        var rmsm = services.GetRequiredService<RecyclableMemoryStreamManager>();

        // Configure RecyclableMemoryStream
        rmsm.MaximumFreeSmallPoolBytes = clusterConfig.Memory?.RmsmMaximumFreeSmallPoolBytes ?? 0x100000;   // 1 MB
        rmsm.MaximumFreeLargePoolBytes = clusterConfig.Memory?.RmsmMaximumFreeLargePoolBytes ?? 0x800000;   // 8 MB

        return Task.CompletedTask;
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

        logger.Debug(() => $"Using postgres connection string: {connectionString}");

        return connectionString.ToString();
    }

    private static Dictionary<string, CoinTemplate> LoadCoinTemplates()
    {
        var defaultTemplates = Path.Combine(AppContext.BaseDirectory, "coins.json");

        // make sure default templates are loaded first
        clusterConfig.CoinTemplates = new[]
        {
            defaultTemplates
        }
        .Concat(clusterConfig.CoinTemplates != null ? clusterConfig.CoinTemplates.Where(x => x != defaultTemplates) : Array.Empty<string>())
        .ToArray();

        return CoinTemplateLoader.Load(clusterConfig.CoinTemplates);
    }

    private static void UseIpWhiteList(IApplicationBuilder app, bool defaultToLoopback, string[] locations, string[] whitelist)
    {
        var ipList = whitelist?.Select(IPAddress.Parse).ToList();
        if(defaultToLoopback && (ipList == null || ipList.Count == 0))
            ipList = new List<IPAddress>(new[]
            {
                IPAddress.Loopback, IPAddress.IPv6Loopback, IPUtils.IPv4LoopBackOnIPv6
            });

        if(ipList.Count > 0)
        {
            // always allow access by localhost
            if(!ipList.Any(x => x.Equals(IPAddress.Loopback)))
                ipList.Add(IPAddress.Loopback);
            if(!ipList.Any(x => x.Equals(IPAddress.IPv6Loopback)))
                ipList.Add(IPAddress.IPv6Loopback);
            if(!ipList.Any(x => x.Equals(IPUtils.IPv4LoopBackOnIPv6)))
                ipList.Add(IPUtils.IPv4LoopBackOnIPv6);

            logger.Info(() => $"API Access to {string.Join(",", locations)} restricted to {string.Join(",", ipList.Select(x => x.ToString()))}");

            app.UseMiddleware<IPAccessWhitelistMiddleware>(locations, ipList.ToArray(), clusterConfig.Logging.GPDRCompliant);
        }
    }

    private static void OnAppDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if(logger != null)
        {
            logger.Error(e.ExceptionObject);
            LogManager.Flush(TimeSpan.Zero);
        }

        Console.Error.WriteLine("** AppDomain unhandled exception: {0}", e.ExceptionObject);
    }
}
