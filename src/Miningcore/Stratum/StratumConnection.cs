using System.Buffers;
using System.Diagnostics;
using System.Globalization;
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

internal readonly struct OutboundFrame
{
    public ReadOnlyMemory<byte> SharedPayload { get; }
    public byte[]? PooledBuffer { get; }
    public int Length { get; }

    private OutboundFrame(ReadOnlyMemory<byte> sharedPayload, byte[]? pooledBuffer, int length)
    {
        SharedPayload = sharedPayload;
        PooledBuffer = pooledBuffer;
        Length = length;
    }

    public static OutboundFrame FromShared(ReadOnlyMemory<byte> payload) =>
        new(payload, null, payload.Length);

    public static OutboundFrame FromPooled(byte[] buffer, int length) =>
        new(default, buffer, length);

    public ReadOnlyMemory<byte> Memory =>
        PooledBuffer != null ? PooledBuffer.AsMemory(0, Length) : SharedPayload;

    public void ReturnBuffer()
    {
        if(PooledBuffer != null)
            ArrayPool<byte>.Shared.Return(PooledBuffer);
    }
}

public sealed class StratumConnection : IDisposable
{
    public StratumConnection(ILogger logger, TimeProvider clock, string connectionId, bool gpdrCompliantLogging, long numericId = 0)
    {
        this.logger = logger;

        receivePipe = new Pipe(new PipeOptions(
            pauseWriterThreshold: MaxInboundRequestLength,
            resumeWriterThreshold: MaxInboundRequestLength / 2,
            minimumSegmentSize: ReceiveReadChunkSize,
            useSynchronizationContext: false));

        sendQueue = Channel.CreateBounded<OutboundFrame>(new BoundedChannelOptions(SendQueueCapacity)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait
        });

        this.clock = clock;
        ConnectionId = connectionId;
        NumericId = numericId;
        IsAlive = true;
        this.gpdrCompliantLogging = gpdrCompliantLogging;
    }

    private readonly ILogger logger;
    private readonly TimeProvider clock;

    [ThreadStatic]
    private static ArrayBufferWriter<byte>? tlsSendBuffer;

    [ThreadStatic]
    private static Utf8JsonWriter? tlsJsonWriter;

    private const int ReceiveReadChunkSize = 1024;
    private const int MaxInboundRequestLength = 0x8000;
    public static readonly Encoding Encoding = new UTF8Encoding(false);
    private static readonly IPAddress[] DefaultTrustedProxyAddresses =
        [IPAddress.Loopback, IPUtils.IPv4LoopBackOnIPv6, IPAddress.IPv6Loopback];

    private volatile Stream? networkStream;
    private readonly Pipe receivePipe;
    private readonly Channel<OutboundFrame> sendQueue;
    private BitcoinWorkerContext context = null!;
    private readonly CancellationTokenSource terminatedCts = new();
    private bool expectingProxyHeader;
    private readonly bool gpdrCompliantLogging;
    private long sendStartedTimestamp;

    private const int SendQueueCapacity = 32;
    internal static readonly TimeSpan SendTimeout = TimeSpan.FromMilliseconds(5000);

    #region API-Surface

    public async Task DispatchAsync(Socket socket,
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
                    sslStream = new SslStream(baseStream, false);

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
                    ProcessReceivePipeAsync(endpoint, onRequestAsync, cts.Token),
                    ProcessSendQueueAsync(cts.Token)
                };

                await Task.WhenAny(tasks);

                cts.Cancel();
                receivePipe.Reader.CancelPendingRead();
                receivePipe.Writer.CancelPendingFlush();
                sendQueue.Writer.TryComplete();
                Disconnect();

                await Task.WhenAll(tasks).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

                await receivePipe.Reader.CompleteAsync();
                await receivePipe.Writer.CompleteAsync();

                var error = tasks.FirstOrDefault(t => t.IsFaulted)?.Exception;

                if(error == null)
                    onCompleted(this);
                else
                    onError(this, error);
            }
            finally
            {
                networkStream = null;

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
            sendQueue.Writer.TryComplete();
            while(sendQueue.Reader.TryRead(out var remaining))
                remaining.ReturnBuffer();

            terminatedCts.Cancel();
            terminatedCts.Dispose();

            PoolLog.ConnectionClosed(logger, ConnectionId);
        }
    }

    public string ConnectionId { get; }
    internal long NumericId { get; }
    public IPEndPoint LocalEndpoint { get; private set; } = null!;
    public IPEndPoint RemoteEndpoint { get; private set; } = null!;
    public DateTime? LastReceive { get; set; }
    public bool IsAlive { get; set; }
    public CancellationToken ConnectionAborted => terminatedCts.Token;
    public BitcoinWorkerContext Context => context;

    internal bool IsSendStalled(long nowTimestamp, long timeoutTicks)
    {
        var started = Volatile.Read(ref sendStartedTimestamp);
        return started != 0 && (nowTimestamp - started) > timeoutTicks;
    }

    public void SetContext(BitcoinWorkerContext value)
    {
        context = value;
    }

    public Task RespondAsync<T>(T payload, object? id)
    {
        return RespondAsync(new JsonRpcResponse<T>(payload, id));
    }

    public Task RespondTrueAsync(object? id)
    {
        var frame = BuildRespondTrueFrame(id);
        return SendFrame(frame);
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

    public bool TrySendPreEncoded(ReadOnlyMemory<byte> utf8JsonLine)
    {
        return sendQueue.Writer.TryWrite(OutboundFrame.FromShared(utf8JsonLine));
    }

    public bool TrySendSetDifficulty(double difficulty)
    {
        var frame = BuildSetDifficultyFrame(difficulty);
        if(sendQueue.Writer.TryWrite(frame))
            return true;

        frame.ReturnBuffer();
        return false;
    }

    public Task SendSetDifficultyAsync(double difficulty)
    {
        return SendFrame(BuildSetDifficultyFrame(difficulty));
    }

    public void Disconnect()
    {
        try
        {
            networkStream?.Close();
        }
        catch
        {
            // Ignore concurrent socket close races
        }
    }

    public void Dispose()
    {
        sendQueue.Writer.TryComplete();
        while(sendQueue.Reader.TryRead(out var remaining))
            remaining.ReturnBuffer();

        terminatedCts.Dispose();
    }

    #endregion // API-Surface

    private Task SendAsync<T>(T payload)
    {
        Contract.RequiresNonNull(payload);

        var frame = SerializeToPooledFrame(payload);
        return SendFrame(frame);
    }

    private Task SendFrame(OutboundFrame frame)
    {
        if(!sendQueue.Writer.TryWrite(frame))
        {
            frame.ReturnBuffer();
            throw new IOException("Sendqueue stalled");
        }

        return Task.CompletedTask;
    }

    private static (ArrayBufferWriter<byte> Buffer, Utf8JsonWriter Writer) GetThreadLocalWriter()
    {
        var buffer = tlsSendBuffer;
        if(buffer == null)
        {
            buffer = new ArrayBufferWriter<byte>(512);
            tlsSendBuffer = buffer;
        }
        else
        {
            buffer.ResetWrittenCount();
        }

        var writer = tlsJsonWriter;
        if(writer == null)
        {
            writer = new Utf8JsonWriter(buffer);
            tlsJsonWriter = writer;
        }
        else
        {
            writer.Reset(buffer);
        }

        return (buffer, writer);
    }

    private static OutboundFrame FinalizeThreadLocalFrame(ArrayBufferWriter<byte> buffer)
    {
        var newlineSpan = buffer.GetSpan(1);
        newlineSpan[0] = (byte) '\n';
        buffer.Advance(1);

        var length = buffer.WrittenCount;
        var rented = ArrayPool<byte>.Shared.Rent(length);
        buffer.WrittenSpan.CopyTo(rented);
        return OutboundFrame.FromPooled(rented, length);
    }

    private static OutboundFrame SerializeToPooledFrame<T>(T payload)
    {
        var (buffer, writer) = GetThreadLocalWriter();
        JsonSerializer.Serialize(writer, payload!, MiningcoreJson.GetTypeInfo(payload!.GetType()));
        writer.Flush();
        return FinalizeThreadLocalFrame(buffer);
    }

    private static OutboundFrame BuildSetDifficultyFrame(double difficulty)
    {
        var (buffer, writer) = GetThreadLocalWriter();
        writer.WriteStartObject();
        writer.WriteString("jsonrpc", "2.0");
        writer.WriteString("method", BitcoinStratumMethods.SetDifficulty);
        writer.WriteStartArray("params");
        writer.WriteNumberValue(difficulty);
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.Flush();
        return FinalizeThreadLocalFrame(buffer);
    }

    private static OutboundFrame BuildRespondTrueFrame(object? id)
    {
        var (buffer, writer) = GetThreadLocalWriter();
        writer.WriteStartObject();
        writer.WriteBoolean("result", true);

        if(id is JsonElement je)
        {
            writer.WritePropertyName("id");
            je.WriteTo(writer);
        }
        else if(id is string s)
        {
            writer.WriteString("id", s);
        }
        else if(id is long l)
        {
            writer.WriteNumber("id", l);
        }
        else if(id is int i)
        {
            writer.WriteNumber("id", i);
        }
        else if(id != null)
        {
            writer.WritePropertyName("id");
            JsonSerializer.Serialize(writer, id, MiningcoreJson.GetTypeInfo(id.GetType()));
        }

        writer.WriteEndObject();
        writer.Flush();
        return FinalizeThreadLocalFrame(buffer);
    }

    private async Task FillReceivePipeAsync(CancellationToken ct)
    {
        while(!ct.IsCancellationRequested)
        {
            if(logger.IsEnabled(LogLevel.Debug))
                logger.LogDebug("[{ConnectionId}] [NET] Waiting for data ...", ConnectionId);

            var stream = networkStream;
            if(stream == null)
                break;

            var memory = receivePipe.Writer.GetMemory(ReceiveReadChunkSize);

            var cb = await stream.ReadAsync(memory, ct);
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
        StratumEndpoint endpoint,
        Func<StratumConnection, JsonRpcRequest, CancellationToken, Task> onRequestAsync,
        CancellationToken ct)
    {
        var proxyProtocol = endpoint.PoolEndpoint.TcpProxyProtocol;

        while(!ct.IsCancellationRequested)
        {
            if(logger.IsEnabled(LogLevel.Debug))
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

                    if(!expectingProxyHeader || proxyProtocol == null || !ProcessProxyHeader(slice, endpoint, proxyProtocol))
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
        await foreach(var frame in sendQueue.Reader.ReadAllAsync(ct))
        {
            try
            {
                await SendFrameAsync(frame, ct);
            }
            finally
            {
                frame.ReturnBuffer();
            }
        }
    }

    private async Task SendFrameAsync(OutboundFrame frame, CancellationToken ct)
    {
        var stream = networkStream ?? throw new IOException("Connection closed");
        var memory = frame.Memory;

        if(logger.IsEnabled(LogLevel.Debug))
            logger.LogDebug("[{ConnectionId}] Sending: {Data}", ConnectionId, Encoding.GetString(memory.Span));

        Volatile.Write(ref sendStartedTimestamp, Stopwatch.GetTimestamp());
        try
        {
            await stream.WriteAsync(memory, ct);
            await stream.FlushAsync(ct);
        }
        finally
        {
            Volatile.Write(ref sendStartedTimestamp, 0);
        }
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
    internal bool ProcessProxyHeader(ReadOnlySequence<byte> seq, StratumEndpoint endpoint, TcpProxyProtocolConfig proxyProtocol)
    {
        expectingProxyHeader = false;

        var line = seq.AsString(Encoding).TrimEnd('\r');
        var peerAddress = RemoteEndpoint.Address;

        if(line.StartsWith("PROXY ", StringComparison.Ordinal))
        {
            var proxyAddresses = endpoint.TrustedProxyAddresses is { Length: > 0 } configured
                ? configured
                : DefaultTrustedProxyAddresses;

            if(proxyAddresses.Any(x => x.IsEqual(peerAddress)))
            {
                if(logger.IsEnabled(LogLevel.Debug))
                    logger.LogDebug("[{ConnectionId}] Received Proxy-Protocol header: {Line}", ConnectionId, line);

                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if(parts.Length < 5 ||
                   !IPAddress.TryParse(parts[2], out var remoteAddress) ||
                   !int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var remotePort) ||
                   remotePort is < 0 or > 65535)
                {
                    throw new InvalidDataException($"Malformed Proxy-Protocol header from {peerAddress}");
                }

                RemoteEndpoint = new IPEndPoint(remoteAddress, remotePort);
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
