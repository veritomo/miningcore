using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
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
    private const int ShardCount = 256;
    private const int ShardMask = ShardCount - 1;

    private sealed class ConnectionShard
    {
        public readonly Lock Gate = new();
        public readonly Dictionary<long, StratumConnection> Connections = [];
    }

    protected StratumServer(
        IServiceProvider serviceProvider,
        MetricsPublisher metrics,
        TimeProvider clock)
    {
        Contract.RequiresNonNull(serviceProvider);
        Contract.RequiresNonNull(metrics);
        Contract.RequiresNonNull(clock);

        this.serviceProvider = serviceProvider;
        this.metrics = metrics;
        this.clock = clock;

        shards = new ConnectionShard[ShardCount];
        for(var i = 0; i < ShardCount; i++)
            shards[i] = new ConnectionShard();
    }

    static StratumServer()
    {
        if(RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            // see: http://www.virtsync.com/c-error-codes-include-errno
            ignoredSocketErrors =
            [
                104, // ECONNRESET
                125, // ECANCELED
                103, // ECONNABORTED
                110, // ETIMEDOUT
                32,  // EPIPE
            ];
        }

        else
        {
            ignoredSocketErrors = [];
        }
    }

    private readonly ConnectionShard[] shards;
    private long nextNumericConnectionId;
    private int activeConnectionCount;
    protected static readonly ConcurrentDictionary<string, X509Certificate2> certs = new();
    protected static readonly HashSet<int> ignoredSocketErrors;

    protected readonly IServiceProvider serviceProvider;
    protected readonly MetricsPublisher metrics;
    protected readonly TimeProvider clock;
    protected ClusterConfig clusterConfig = null!;
    protected PoolConfig poolConfig = null!;
    protected IntegratedBanManager? banManager;
    protected ILogger logger = null!;

    protected int ConnectionCount => Volatile.Read(ref activeConnectionCount);

    protected Task RunAsync(CancellationToken ct, params StratumEndpoint[] endpoints)
    {
        Contract.RequiresNonNull(endpoints);

        logger.LogInformation("Stratum ports {Endpoints} online", string.Join(", ", endpoints.Select(x => $"{x.IPEndPoint.Address}:{x.IPEndPoint.Port}")));

        var tasks = endpoints.Select(port =>
        {
            var server = new Socket(SocketType.Stream, ProtocolType.Tcp);
            server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            server.Bind(port.IPEndPoint);
            server.Listen(65535);

            return Listen(server, port, ct);
        }).ToArray();

        return Task.WhenAll(tasks);
    }

    private async Task Listen(Socket server, StratumEndpoint port, CancellationToken ct)
    {
        using(server)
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
    }

    private void AcceptConnection(Socket socket, StratumEndpoint port, X509Certificate2? cert, CancellationToken ct)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var remoteEndpoint = socket.RemoteEndPoint as IPEndPoint;

                if(remoteEndpoint == null)
                {
                    socket.Close();
                    return;
                }

                if(DisconnectIfBanned(socket, remoteEndpoint))
                    return;

                var gpdrCompliant = clusterConfig.Logging?.GPDRCompliant == true;
                var numericId = Interlocked.Increment(ref nextNumericConnectionId);
                var connection = new StratumConnection(logger, clock, CorrelationIdGenerator.GetNextId(), gpdrCompliant, numericId);

                if(logger.IsEnabled(LogLevel.Information))
                    logger.LogInformation("[{ConnectionId}] Accepting connection from {RemoteAddress}:{RemotePort} ...",
                        connection.ConnectionId, remoteEndpoint.Address.CensorOrReturn(gpdrCompliant), remoteEndpoint.Port);

                RegisterConnection(connection);
                OnConnect(connection, port.IPEndPoint);

                await connection.DispatchAsync(socket, port, remoteEndpoint, cert, OnRequestAsync, OnConnectionComplete, OnConnectionError, ct);
            }
            catch(Exception ex)
            {
                logger.LogError(ex, "Error dispatching Stratum connection");
            }
        }, CancellationToken.None);
    }

    protected internal void RegisterConnection(StratumConnection connection)
    {
        var shard = shards[(int) (connection.NumericId & ShardMask)];
        lock(shard.Gate)
        {
            shard.Connections[connection.NumericId] = connection;
        }

        var count = Interlocked.Increment(ref activeConnectionCount);
        metrics.RecordConnections(count);
    }

    protected internal void UnregisterConnection(StratumConnection connection)
    {
        var shard = shards[(int) (connection.NumericId & ShardMask)];
        bool removed;
        lock(shard.Gate)
        {
            removed = shard.Connections.Remove(connection.NumericId);
        }

        if(removed)
        {
            var count = Interlocked.Decrement(ref activeConnectionCount);
            metrics.RecordConnections(count);
        }
    }

    protected internal void BroadcastPreEncoded(ReadOnlyMemory<byte> preEncodedJob, Action<StratumConnection>? beforeSend = null)
    {
        Parallel.For(0, ShardCount, shardIndex =>
        {
            var shard = shards[shardIndex];
            List<StratumConnection>? stalled = null;

            lock(shard.Gate)
            {
                foreach(var conn in shard.Connections.Values)
                {
                    if(!conn.IsAlive || !conn.Context.IsAuthorized)
                        continue;

                    try
                    {
                        beforeSend?.Invoke(conn);

                        if(!conn.TrySendPreEncoded(preEncodedJob))
                        {
                            stalled ??= [];
                            stalled.Add(conn);
                        }
                    }
                    catch
                    {
                        stalled ??= [];
                        stalled.Add(conn);
                    }
                }
            }

            if(stalled != null)
            {
                foreach(var conn in stalled)
                    Disconnect(conn);
            }
        });
    }

    protected internal void SweepConnections(Func<StratumConnection, bool> visitAndCheckDisconnect)
    {
        Parallel.For(0, ShardCount, shardIndex =>
        {
            var shard = shards[shardIndex];
            List<StratumConnection>? toDisconnect = null;

            lock(shard.Gate)
            {
                foreach(var conn in shard.Connections.Values)
                {
                    if(!conn.IsAlive)
                        continue;

                    if(visitAndCheckDisconnect(conn))
                    {
                        toDisconnect ??= [];
                        toDisconnect.Add(conn);
                    }
                }
            }

            if(toDisconnect != null)
            {
                foreach(var conn in toDisconnect)
                    Disconnect(conn);
            }
        });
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

        if(logger.IsEnabled(LogLevel.Debug))
            logger.LogDebug("[{ConnectionId}] Dispatching request '{Method}' [{RequestId}]", connection.ConnectionId, request.Method, request.Id);

        var tsRequest = new TimestampedRequest(request, clock.GetUtcNow());

        await OnRequestAsync(connection, tsRequest, ct);

        metrics.RecordStratumRequest(request.Method, clock.GetUtcNow() - tsRequest.Timestamp);
    }

    protected void OnConnectionError(StratumConnection connection, Exception ex)
    {
        if(ex is AggregateException && ex.InnerException != null)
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

            case ArgumentException:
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
        if(logger.IsEnabled(LogLevel.Debug))
            logger.LogDebug("[{ConnectionId}] Received EOF", connection.ConnectionId);

        UnregisterConnection(connection);
    }

    protected void Disconnect(StratumConnection connection)
    {
        Contract.RequiresNonNull(connection);

        connection.Disconnect();
    }

    private X509Certificate2? GetTlsCert(StratumEndpoint port)
    {
        if(!port.PoolEndpoint.Tls || string.IsNullOrEmpty(port.PoolEndpoint.TlsPfxFile))
            return null;

        if(!certs.TryGetValue(port.PoolEndpoint.TlsPfxFile, out var cert))
        {
            cert = Guard(() => X509CertificateLoader.LoadPkcs12FromFile(port.PoolEndpoint.TlsPfxFile, port.PoolEndpoint.TlsPfxPassword), ex =>
            {
                logger.LogInformation("Failed to load TLS certificate {File}: {Message}", port.PoolEndpoint.TlsPfxFile, ex.Message);
                throw ex;
            })!;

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
            if(logger.IsEnabled(LogLevel.Debug))
                logger.LogDebug("Disconnecting banned ip {RemoteAddress}", remoteEndpoint.Address);
            socket.Close();

            return true;
        }

        return false;
    }

    protected abstract Task OnRequestAsync(StratumConnection connection, TimestampedRequest tsRequest, CancellationToken ct);
}
