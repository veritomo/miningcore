using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.IO;
using Miningcore.Banning;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.JsonRpc;
using Miningcore.Notifications;
using Miningcore.Util;
using Contract = Miningcore.Contracts.Contract;
using static Miningcore.Util.ActionUtils;

namespace Miningcore.Stratum;

public readonly record struct TimestampedRequest(JsonRpcRequest Value, DateTimeOffset Timestamp);

public abstract class StratumServer
{
    protected StratumServer(
        IServiceProvider serviceProvider,
        MetricsPublisher metrics,
        RecyclableMemoryStreamManager rmsm,
        TimeProvider clock)
    {
        Contract.RequiresNonNull(serviceProvider);
        Contract.RequiresNonNull(metrics);
        Contract.RequiresNonNull(rmsm);
        Contract.RequiresNonNull(clock);

        this.serviceProvider = serviceProvider;
        this.metrics = metrics;
        this.rmsm = rmsm;
        this.clock = clock;
    }

    static StratumServer()
    {
        if(RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            ignoredSocketErrors = new HashSet<int>
            {
                (int) SocketError.ConnectionReset,
                (int) SocketError.ConnectionAborted,
                (int) SocketError.OperationAborted
            };
        }

        else if(RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            // see: http://www.virtsync.com/c-error-codes-include-errno
            ignoredSocketErrors = new HashSet<int>
            {
                104, // ECONNRESET
                125, // ECANCELED
                103, // ECONNABORTED
                110, // ETIMEDOUT
                32,  // EPIPE
            };
        }
    }

    protected readonly ConcurrentDictionary<string, StratumConnection> connections = new();
    protected static readonly ConcurrentDictionary<string, X509Certificate2> certs = new();
    protected static readonly HashSet<int> ignoredSocketErrors;

    protected static readonly MethodBase streamWriterCtor = typeof(StreamWriter).GetConstructor(
        new[] { typeof(Stream), typeof(Encoding), typeof(int), typeof(bool) });

    protected readonly IServiceProvider serviceProvider;
    protected readonly MetricsPublisher metrics;
    private readonly RecyclableMemoryStreamManager rmsm;
    protected readonly TimeProvider clock;
    protected ClusterConfig clusterConfig;
    protected PoolConfig poolConfig;
    protected IntegratedBanManager banManager;
    protected ILogger logger;

    protected Task RunAsync(CancellationToken ct, params StratumEndpoint[] endpoints)
    {
        Contract.RequiresNonNull(endpoints);

        logger.LogInformation("Stratum ports {Endpoints} online", string.Join(", ", endpoints.Select(x => $"{x.IPEndPoint.Address}:{x.IPEndPoint.Port}")));

        var tasks = endpoints.Select(port =>
        {
            var server = new Socket(SocketType.Stream, ProtocolType.Tcp);
            server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            server.Bind(port.IPEndPoint);
            server.Listen();

            return Listen(server, port, ct);
        }).ToArray();

        return Task.WhenAll(tasks);
    }

    private async Task Listen(Socket server, StratumEndpoint port, CancellationToken ct)
    {
        var cert = GetTlsCert(port);

        while(!ct.IsCancellationRequested)
        {
            try
            {
                var socket = await server.AcceptAsync(ct);

                AcceptConnection(socket, port, cert, ct);
            }

            catch(OperationCanceledException)
            {
                break;
            }

            catch(ObjectDisposedException)
            {
                break;
            }

            catch(Exception ex)
            {
                logger.LogError(ex, "Error accepting Stratum socket connection");
            }
        }
    }

    private void AcceptConnection(Socket socket, StratumEndpoint port, X509Certificate2 cert, CancellationToken ct)
    {
        Task.Run(() => Guard(() =>
        {
            var remoteEndpoint = (IPEndPoint) socket.RemoteEndPoint;

            if(remoteEndpoint == null)
            {
                socket.Close();
                return;
            }

            if(DisconnectIfBanned(socket, remoteEndpoint))
                return;

            var connection = new StratumConnection(logger, rmsm, clock, CorrelationIdGenerator.GetNextId(), clusterConfig.Logging.GPDRCompliant);

            logger.LogInformation("[{ConnectionId}] Accepting connection from {RemoteAddress}:{RemotePort} ...",
                connection.ConnectionId, remoteEndpoint.Address.CensorOrReturn(clusterConfig.Logging.GPDRCompliant), remoteEndpoint.Port);

            RegisterConnection(connection);
            OnConnect(connection, port.IPEndPoint);

            connection.DispatchAsync(socket, ct, port, remoteEndpoint, cert, OnRequestAsync, OnConnectionComplete, OnConnectionError);
        }, ex => logger.LogError(ex, "Error dispatching Stratum connection")), ct);
    }

    protected void RegisterConnection(StratumConnection connection)
    {
        var result = connections.TryAdd(connection.ConnectionId, connection);
        Debug.Assert(result);

        metrics.RecordConnections(poolConfig.Id, connections.Count);
    }

    protected void UnregisterConnection(StratumConnection connection)
    {
        var result = connections.TryRemove(connection.ConnectionId, out _);
        Debug.Assert(result);

        metrics.RecordConnections(poolConfig.Id, connections.Count);
    }

    protected abstract void OnConnect(StratumConnection connection, IPEndPoint portItem1);

    protected async Task OnRequestAsync(StratumConnection connection, JsonRpcRequest request, CancellationToken ct)
    {
        if(banManager?.IsBanned(connection.RemoteEndpoint.Address) == true)
        {
            logger.LogInformation("[{ConnectionId}] Disconnecting banned client @ {RemoteAddress}", connection.ConnectionId, connection.RemoteEndpoint.Address);
            Disconnect(connection);
            return;
        }

        logger.LogDebug("[{ConnectionId}] Dispatching request '{Method}' [{RequestId}]", connection.ConnectionId, request.Method, request.Id);

        var tsRequest = new TimestampedRequest(request, clock.GetUtcNow());

        await OnRequestAsync(connection, tsRequest, ct);

        metrics.RecordStratumRequest(poolConfig.Id, request.Method, clock.GetUtcNow() - tsRequest.Timestamp);
    }

    protected void OnConnectionError(StratumConnection connection, Exception ex)
    {
        if(ex is AggregateException)
            ex = ex.InnerException;

        if(ex is IOException && ex.InnerException != null)
            ex = ex.InnerException;

        switch(ex)
        {
            case SocketException sockEx:
                if(!ignoredSocketErrors.Contains(sockEx.ErrorCode))
                    logger.LogError(ex, "[{ConnectionId}] Connection error", connection.ConnectionId);
                break;

            case InvalidDataException:
                logger.LogError(ex, "[{ConnectionId}] Connection error", connection.ConnectionId);
                break;

            case JsonException jsonEx:
                logger.LogError("[{ConnectionId}] Connection json error: {Message}", connection.ConnectionId, jsonEx.Message);

                if(clusterConfig.Banning?.BanOnJunkReceive.HasValue == false || clusterConfig.Banning?.BanOnJunkReceive == true)
                {
                    logger.LogInformation("[{ConnectionId}] Banning client for sending junk", connection.ConnectionId);
                    banManager?.Ban(connection.RemoteEndpoint.Address, TimeSpan.FromMinutes(3));
                }
                break;

            case AuthenticationException authEx:
                logger.LogError("[{ConnectionId}] Connection json error: {Message}", connection.ConnectionId, authEx.Message);

                if(clusterConfig.Banning?.BanOnJunkReceive.HasValue == false || clusterConfig.Banning?.BanOnJunkReceive == true)
                {
                    logger.LogInformation("[{ConnectionId}] Banning client for failing SSL handshake", connection.ConnectionId);
                    banManager?.Ban(connection.RemoteEndpoint.Address, TimeSpan.FromMinutes(3));
                }
                break;

            case IOException ioEx:
                logger.LogError("[{ConnectionId}] Connection json error: {Message}", connection.ConnectionId, ioEx.Message);

                if(ioEx.Source == "System.Net.Security")
                {
                    if(clusterConfig.Banning?.BanOnJunkReceive.HasValue == false || clusterConfig.Banning?.BanOnJunkReceive == true)
                    {
                        logger.LogInformation("[{ConnectionId}] Banning client for failing SSL handshake", connection.ConnectionId);
                        banManager?.Ban(connection.RemoteEndpoint.Address, TimeSpan.FromMinutes(3));
                    }
                }
                break;

            case ObjectDisposedException:
                break;

            case ArgumentException argEx:
                if(argEx.TargetSite != streamWriterCtor || argEx.ParamName != "stream")
                    logger.LogError(ex, "[{ConnectionId}] Connection error", connection.ConnectionId);
                break;

            case InvalidOperationException:
                break;

            default:
                logger.LogError(ex, "[{ConnectionId}] Connection error", connection.ConnectionId);
                break;
        }

        UnregisterConnection(connection);
    }

    protected void OnConnectionComplete(StratumConnection connection)
    {
        logger.LogDebug("[{ConnectionId}] Received EOF", connection.ConnectionId);

        UnregisterConnection(connection);
    }

    protected void Disconnect(StratumConnection connection)
    {
        Contract.RequiresNonNull(connection);

        connection.Disconnect();
    }

    private X509Certificate2 GetTlsCert(StratumEndpoint port)
    {
        if(!port.PoolEndpoint.Tls)
            return null;

        if(!certs.TryGetValue(port.PoolEndpoint.TlsPfxFile, out var cert))
        {
            cert = Guard(() => new X509Certificate2(port.PoolEndpoint.TlsPfxFile, port.PoolEndpoint.TlsPfxPassword), ex =>
            {
                logger.LogInformation("Failed to load TLS certificate {File}: {Message}", port.PoolEndpoint.TlsPfxFile, ex.Message);
                throw ex;
            });

            certs[port.PoolEndpoint.TlsPfxFile] = cert;
        }

        return cert;
    }

    private bool DisconnectIfBanned(Socket socket, IPEndPoint remoteEndpoint)
    {
        if(remoteEndpoint == null || banManager == null)
            return false;

        if(banManager.IsBanned(remoteEndpoint.Address))
        {
            logger.LogDebug("Disconnecting banned ip {RemoteAddress}", remoteEndpoint.Address);
            socket.Close();

            return true;
        }

        return false;
    }

    protected abstract Task OnRequestAsync(StratumConnection connection, TimestampedRequest request, CancellationToken ct);
}
