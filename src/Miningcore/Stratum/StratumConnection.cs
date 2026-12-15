using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.JsonRpc;
using Miningcore.Serialization;
using Miningcore.Util;
using Contract = Miningcore.Contracts.Contract;

namespace Miningcore.Stratum;

public sealed class StratumConnection : IDisposable
{
    public StratumConnection(ILogger logger, TimeProvider clock, string connectionId, bool gpdrCompliantLogging)
    {
        this.logger = logger;

        receivePipe = new Pipe(PipeOptions.Default);

        sendQueue = Channel.CreateBounded<object>(new BoundedChannelOptions(SendQueueCapacity)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait
        });

        this.clock = clock;
        ConnectionId = connectionId;
        IsAlive = true;
        this.gpdrCompliantLogging = gpdrCompliantLogging;
    }

    private readonly ILogger logger;
    private readonly TimeProvider clock;
    private readonly ArrayBufferWriter<byte> sendBuffer = new(512);
    private Utf8JsonWriter? sendJsonWriter;

    private const int MaxInboundRequestLength = 0x8000;
    public static readonly Encoding Encoding = new UTF8Encoding(false);

    private Stream networkStream = null!;
    private readonly Pipe receivePipe;
    private readonly Channel<object> sendQueue;
    private BitcoinWorkerContext context = null!;
    private readonly CancellationTokenSource terminatedCts = new();
    private bool expectingProxyHeader;
    private readonly bool gpdrCompliantLogging;

    private const int SendQueueCapacity = 16;
    private static readonly TimeSpan sendTimeout = TimeSpan.FromMilliseconds(5000);

    #region API-Surface

    public async void DispatchAsync(Socket socket,
        StratumEndpoint endpoint, IPEndPoint remoteEndpoint, X509Certificate2? cert,
        Func<StratumConnection, JsonRpcRequest, CancellationToken, Task> onRequestAsync,
        Action<StratumConnection> onCompleted,
        Action<StratumConnection, Exception> onError,
        CancellationToken ct)
    {
        LocalEndpoint = endpoint.IPEndPoint;
        RemoteEndpoint = remoteEndpoint;

        expectingProxyHeader = endpoint.PoolEndpoint.TcpProxyProtocol?.Enable == true;

        try
        {
            socket.NoDelay = true;
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);

            await using var baseStream = new NetworkStream(socket, true);
            networkStream = baseStream;
            SslStream? sslStream = null;

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

            try
            {
                var tls = endpoint.PoolEndpoint.Tls;

                if(endpoint.PoolEndpoint.TlsAuto)
                    tls = await DetectSslHandshake(socket, cts.Token);

                var censoredAddress = RemoteEndpoint.Address.CensorOrReturn(gpdrCompliantLogging).ToString()!;

                if(tls)
                {
                    sslStream = new SslStream(networkStream, false);

                    await sslStream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = cert,
                        ClientCertificateRequired = false,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                    }, cts.Token);

                    networkStream = sslStream;

                    PoolLog.TlsConnectionAccepted(
                        logger,
                        ConnectionId,
                        sslStream.SslProtocol.ToString().ToUpperInvariant(),
                        sslStream.NegotiatedCipherSuite.ToString().ToUpperInvariant(),
                        censoredAddress,
                        RemoteEndpoint.Port,
                        endpoint.IPEndPoint.Port);
                }
                else
                {
                    PoolLog.ConnectionAccepted(logger, ConnectionId, censoredAddress, RemoteEndpoint.Port, endpoint.IPEndPoint.Port);
                }

                var tasks = new[]
                {
                    FillReceivePipeAsync(cts.Token),
                    ProcessReceivePipeAsync(endpoint.PoolEndpoint.TcpProxyProtocol, onRequestAsync, cts.Token),
                    ProcessSendQueueAsync(cts.Token)
                };

                await Task.WhenAny(tasks);

                await receivePipe.Reader.CompleteAsync();
                await receivePipe.Writer.CompleteAsync();
                sendQueue.Writer.TryComplete();

                cts.Cancel();

                var error = tasks.FirstOrDefault(t => t.IsFaulted)?.Exception;

                if(error == null)
                    onCompleted(this);
                else
                    onError(this, error);
            }
            finally
            {
                if(sslStream != null)
                    await sslStream.DisposeAsync();
            }
        }

        catch(Exception ex)
        {
            onError(this, ex);
        }

        finally
        {
            IsAlive = false;
            terminatedCts.Cancel();
            terminatedCts.Dispose();
            sendJsonWriter?.Dispose();
            sendJsonWriter = null;

            PoolLog.ConnectionClosed(logger, ConnectionId);
        }
    }

    public string ConnectionId { get; }
    public IPEndPoint LocalEndpoint { get; private set; } = null!;
    public IPEndPoint RemoteEndpoint { get; private set; } = null!;
    public DateTime? LastReceive { get; set; }
    public bool IsAlive { get; set; }
    public CancellationToken ConnectionAborted => terminatedCts.Token;
    public BitcoinWorkerContext Context => context;

    public void SetContext(BitcoinWorkerContext value)
    {
        context = value;
    }

    public Task RespondAsync<T>(T payload, object? id)
    {
        return RespondAsync(new JsonRpcResponse<T>(payload, id));
    }

    public Task RespondErrorAsync(StratumError code, string message, object? id, object? result = null)
    {
        return RespondAsync(new JsonRpcResponse(new JsonRpcError((int) code, message, null), id, result));
    }

    public Task RespondAsync<T>(JsonRpcResponse<T> response)
    {
        return SendAsync(response);
    }

    public Task NotifyAsync<T>(string method, T payload)
    {
        return NotifyAsync(new JsonRpcRequest<T>(method, payload, null));
    }

    public Task NotifyAsync<T>(JsonRpcRequest<T> request)
    {
        return SendAsync(request);
    }

    public void Disconnect()
    {
        networkStream?.Close();
    }

    public void Dispose()
    {
        terminatedCts.Dispose();
        sendJsonWriter?.Dispose();
        sendJsonWriter = null;
    }

    #endregion // API-Surface

    private Task SendAsync<T>(T payload)
    {
        Contract.RequiresNonNull(payload);

        if(!sendQueue.Writer.TryWrite(payload))
            throw new IOException("Sendqueue stalled");

        return Task.CompletedTask;
    }

    private async Task FillReceivePipeAsync(CancellationToken ct)
    {
        while(!ct.IsCancellationRequested)
        {
            logger.LogDebug("[{ConnectionId}] [NET] Waiting for data ...", ConnectionId);

            var memory = receivePipe.Writer.GetMemory(MaxInboundRequestLength + 1);

            var cb = await networkStream.ReadAsync(memory, ct);
            if(cb == 0)
                break;

            if(logger.IsEnabled(LogLevel.Debug))
                logger.LogDebug("[{ConnectionId}] [NET] Received data: {Data}", ConnectionId, Encoding.GetString(memory.Slice(0, cb).Span));

            LastReceive = clock.GetUtcNow().UtcDateTime;

            receivePipe.Writer.Advance(cb);

            var result = await receivePipe.Writer.FlushAsync(ct);
            if(result.IsCompleted)
                break;
        }
    }

    private async Task ProcessReceivePipeAsync(
        TcpProxyProtocolConfig? proxyProtocol,
        Func<StratumConnection, JsonRpcRequest, CancellationToken, Task> onRequestAsync,
        CancellationToken ct)
    {
        while(!ct.IsCancellationRequested)
        {
            logger.LogDebug("[{ConnectionId}] [PIPE] Waiting for data ...", ConnectionId);

            var result = await receivePipe.Reader.ReadAsync(ct);

            var buffer = result.Buffer;
            SequencePosition? position;

            if(buffer.Length > MaxInboundRequestLength)
                throw new InvalidDataException($"Incoming data exceeds maximum of {MaxInboundRequestLength}");

            if(logger.IsEnabled(LogLevel.Debug))
                logger.LogDebug("[{ConnectionId}] [PIPE] Received data: {Data}", ConnectionId, result.Buffer.AsString(Encoding));

            do
            {
                position = buffer.PositionOf((byte) '\n');

                if(position != null)
                {
                    var slice = buffer.Slice(0, position.Value);

                    if(!expectingProxyHeader || proxyProtocol == null || !ProcessProxyHeader(slice, proxyProtocol))
                        await ProcessRequestAsync(onRequestAsync, slice, ct);

                    buffer = buffer.Slice(buffer.GetPosition(1, position.Value));
                }
            } while(position != null);

            receivePipe.Reader.AdvanceTo(buffer.Start, buffer.End);

            if(result.IsCompleted)
                break;
        }
    }

    private static async Task<bool> DetectSslHandshake(Socket socket, CancellationToken ct)
    {
        const int BufSize = 1;
        var buf = ArrayPool<byte>.Shared.Rent(BufSize);

        try
        {
            var cb = await socket.ReceiveAsync(buf.AsMemory()[..BufSize], SocketFlags.Peek, ct);

            if(cb == 0)
                return false;

            if(cb < BufSize)
                throw new IOException($"Failed to peek at connection's first {BufSize} byte(s)");

            if(buf[0] == 0x16) // TLS 1.0 - 1.3
                return true;
        }

        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }

        return false;
    }

    private async Task ProcessSendQueueAsync(CancellationToken ct)
    {
        await foreach(var msg in sendQueue.Reader.ReadAllAsync(ct))
        {
            await SendMessage(msg, ct);
        }
    }

    private async Task SendMessage(object msg, CancellationToken ct)
    {
        sendBuffer.ResetWrittenCount();

        sendJsonWriter ??= new Utf8JsonWriter(sendBuffer);
        sendJsonWriter.Reset(sendBuffer);
        JsonSerializer.Serialize(sendJsonWriter, msg, MiningcoreJson.GetTypeInfo(msg.GetType()));
        sendJsonWriter.Flush();

        if(logger.IsEnabled(LogLevel.Debug))
            logger.LogDebug("[{ConnectionId}] Sending: {Data}", ConnectionId, Encoding.GetString(sendBuffer.WrittenSpan));

        var newlineSpan = sendBuffer.GetSpan(1);
        newlineSpan[0] = (byte) '\n';
        sendBuffer.Advance(1);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(sendTimeout);

        await networkStream.WriteAsync(sendBuffer.WrittenMemory, cts.Token);
        await networkStream.FlushAsync(cts.Token);
    }

    internal async Task ProcessRequestAsync(
        Func<StratumConnection, JsonRpcRequest, CancellationToken, Task> onRequestAsync,
        ReadOnlySequence<byte> lineBuffer,
        CancellationToken ct)
    {
        var request = DeserializeRequest(lineBuffer);

        if(request == null)
            throw new JsonException("Unable to deserialize request");

        await onRequestAsync(this, request, ct);
    }

    private static JsonRpcRequest? DeserializeRequest(ReadOnlySequence<byte> lineBuffer)
    {
        var reader = new Utf8JsonReader(lineBuffer);
        return JsonSerializer.Deserialize(ref reader, MiningcoreJsonContext.Default.JsonRpcRequest);
    }

    /// <summary>
    /// Returns true if the line was consumed
    /// </summary>
    private bool ProcessProxyHeader(ReadOnlySequence<byte> seq, TcpProxyProtocolConfig proxyProtocol)
    {
        expectingProxyHeader = false;

        var line = seq.AsString(Encoding);
        var peerAddress = RemoteEndpoint.Address;

        if(line.StartsWith("PROXY "))
        {
            var proxyAddresses = proxyProtocol.ProxyAddresses?.Select(IPAddress.Parse).ToArray();
            if(proxyAddresses == null || proxyAddresses.Length == 0)
                proxyAddresses = [IPAddress.Loopback, IPUtils.IPv4LoopBackOnIPv6, IPAddress.IPv6Loopback];

            if(proxyAddresses.Any(x => x.Equals(peerAddress)))
            {
                logger.LogDebug("[{ConnectionId}] Received Proxy-Protocol header: {Line}", ConnectionId, line);

                var parts = line.Split(" ");
                var remoteAddress = parts[2];
                var remotePort = parts[4];

                RemoteEndpoint = new IPEndPoint(IPAddress.Parse(remoteAddress), int.Parse(remotePort));
                logger.LogInformation("Real-IP via Proxy-Protocol: {RemoteAddress}", RemoteEndpoint.Address.CensorOrReturn(gpdrCompliantLogging));
            }

            else
            {
                throw new InvalidDataException($"Received spoofed Proxy-Protocol header from {peerAddress}");
            }

            return true;
        }

        if(proxyProtocol.Mandatory)
        {
            throw new InvalidDataException($"Missing mandatory Proxy-Protocol header from {peerAddress}. Closing connection.");
        }

        return false;
    }
}
