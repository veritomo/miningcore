using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.JsonRpc;
using Miningcore.Notifications;
using Miningcore.Serialization;
using Miningcore.Util;
using Contract = Miningcore.Contracts.Contract;

namespace Miningcore.Rpc;

/// <summary>
/// JsonRpc interface to blockchain node
/// </summary>
public class RpcClient
{
    private const string RedactedPayload = "[REDACTED]";
    private static readonly MediaTypeHeaderValue JsonMediaType = new("application/json") { CharSet = "utf-8" };

    private static readonly HttpClient secureClient = CreateHttpClient(validateCert: true, TimeSpan.FromSeconds(100));
    private static readonly HttpClient insecureClient = CreateHttpClient(validateCert: false, TimeSpan.FromSeconds(100));
    private static readonly HttpClient secureLongPollClient = CreateHttpClient(validateCert: true, Timeout.InfiniteTimeSpan);
    private static readonly HttpClient insecureLongPollClient = CreateHttpClient(validateCert: false, Timeout.InfiniteTimeSpan);

    private static long requestIdCounter;

    [SuppressMessage("Security", "CA5359:Do Not Disable Certificate Validation",
        Justification = "Only used when DaemonEndpointConfig.SslNoValidate is explicitly enabled for self-signed local daemon certificates.")]
    private static HttpClient CreateHttpClient(bool validateCert, TimeSpan timeout)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            EnableMultipleHttp2Connections = true,
            MaxConnectionsPerServer = 128,
            ConnectTimeout = TimeSpan.FromSeconds(10)
        };

        if(!validateCert)
        {
            handler.SslOptions.RemoteCertificateValidationCallback = static (_, _, _, _) => true;
        }

        return new HttpClient(handler)
        {
            Timeout = timeout
        };
    }

    public RpcClient(DaemonEndpointConfig endPoint, MetricsPublisher metrics)
    {
        Contract.RequiresNonNull(endPoint);
        Contract.RequiresNonNull(metrics);

        config = endPoint;
        this.metrics = metrics;

        var protocol = endPoint.Ssl || endPoint.Http2 ? Uri.UriSchemeHttps : Uri.UriSchemeHttp;
        var url = $"{protocol}://{endPoint.Host}:{endPoint.Port}";

        if(!string.IsNullOrEmpty(endPoint.HttpPath))
            url += $"{(endPoint.HttpPath.StartsWith('/') ? string.Empty : "/")}{endPoint.HttpPath}";

        requestUrl = url;

        if(!string.IsNullOrEmpty(endPoint.User))
        {
            var auth = $"{endPoint.User}:{endPoint.Password}";
            authHeader = new AuthenticationHeaderValue("Basic", auth.ToByteArrayBase64());
        }
    }

    protected readonly DaemonEndpointConfig config;
    private readonly MetricsPublisher metrics;
    private readonly string requestUrl;
    private readonly AuthenticationHeaderValue? authHeader;

    private HttpClient Client => config.SslNoValidate ? insecureClient : secureClient;
    private HttpClient LongPollClient => config.SslNoValidate ? insecureLongPollClient : secureLongPollClient;

    #region API-Surface

    public Task<RpcResponse<TResponse>> ExecuteAsync<TResponse>(ILogger logger, string method, CancellationToken ct,
        object? payload = null, bool throwOnError = false)
    {
        return ExecuteCoreAsync<TResponse>(Client, logger, method, payload, throwOnError, ct);
    }

    public Task<RpcResponse<TResponse>> ExecuteLongPollAsync<TResponse>(ILogger logger, string method, CancellationToken ct,
        object? payload = null)
    {
        return ExecuteCoreAsync<TResponse>(LongPollClient, logger, method, payload, throwOnError: false, ct);
    }

    public Task<RpcResponse<JsonElement?>> ExecuteAsync(ILogger logger, string method, CancellationToken ct, bool throwOnError = false)
    {
        return ExecuteAsync<JsonElement?>(logger, method, ct, null, throwOnError);
    }

    public async Task<RpcResponse<JsonElement?>> SendRawJsonAsync(
        ILogger logger,
        ReadOnlyMemory<byte> utf8Payload,
        string methodLabel,
        CancellationToken ct)
    {
        Contract.Requires<ArgumentException>(!string.IsNullOrEmpty(methodLabel));

        try
        {
            var sw = Stopwatch.StartNew();
            using var request = CreateRequestMessage();
            var content = new ReadOnlyMemoryContent(utf8Payload);
            content.Headers.ContentType = JsonMediaType;
            request.Content = content;

            if(logger.IsEnabled(LogLevel.Trace))
                PoolLog.RpcRequest(logger, requestUrl, $"[{methodLabel} raw {utf8Payload.Length} bytes]");

            using var response = await Client.SendAsync(request, ct);
            var responseContent = await response.Content.ReadAsStringAsync(ct);

            if(logger.IsEnabled(LogLevel.Trace))
                PoolLog.RpcResponse(logger, responseContent);

            var result = JsonSerializer.Deserialize(responseContent, MiningcoreJsonContext.Default.JsonRpcResponse)!;
            metrics.RecordRpcRequest(methodLabel, sw.Elapsed);

            return new RpcResponse<JsonElement?>(result.Result as JsonElement?, result.Error);
        }
        catch(TaskCanceledException)
        {
            return new RpcResponse<JsonElement?>(null, new JsonRpcError(-500, "Cancelled", null));
        }
        catch(Exception ex)
        {
            return new RpcResponse<JsonElement?>(null, new JsonRpcError(-500, ex.Message, null, ex));
        }
    }

    public async Task<RpcResponse<JsonElement?>[]> ExecuteBatchAsync(ILogger logger, CancellationToken ct, params RpcRequest[] batch)
    {
        Contract.RequiresNonNull(batch);

        try
        {
            var response = await BatchRequestAsync(logger, batch, ct);

            return [.. response.Select(x => new RpcResponse<JsonElement?>(x.Result as JsonElement?, x.Error))];
        }

        catch(Exception ex)
        {
            return [.. Enumerable.Repeat(new RpcResponse<JsonElement?>(null, new JsonRpcError(-500, ex.Message, null, ex)), batch.Length)];
        }
    }

    #endregion // API-Surface

    private async Task<RpcResponse<TResponse>> ExecuteCoreAsync<TResponse>(
        HttpClient client,
        ILogger logger,
        string method,
        object? payload,
        bool throwOnError,
        CancellationToken ct)
    {
        Contract.Requires<ArgumentException>(!string.IsNullOrEmpty(method));

        try
        {
            var response = await RequestAsync(client, logger, method, payload, ct);

            if(response.Result is JsonElement element)
            {
                if(typeof(TResponse) == typeof(JsonElement?) || typeof(TResponse) == typeof(JsonElement))
                    return new RpcResponse<TResponse>((TResponse) (object) element, response.Error);

                return new RpcResponse<TResponse>(element.Deserialize(MiningcoreJson.GetTypeInfo<TResponse>())!, response.Error);
            }

            if(response.Result == null)
                return new RpcResponse<TResponse>(default!, response.Error);

            return new RpcResponse<TResponse>((TResponse) response.Result, response.Error);
        }

        catch(TaskCanceledException)
        {
            return new RpcResponse<TResponse>(default!, new JsonRpcError(-500, "Cancelled", null));
        }

        catch(Exception ex)
        {
            if(throwOnError)
                throw;

            return new RpcResponse<TResponse>(default!, new JsonRpcError(-500, ex.Message, null, ex));
        }
    }

    private HttpRequestMessage CreateRequestMessage()
    {
        var request = new HttpRequestMessage(HttpMethod.Post, requestUrl);

        if(config.Http2)
            request.Version = HttpVersion.Version20;
        else
            request.Headers.ConnectionClose = false;

        if(authHeader != null)
            request.Headers.Authorization = authHeader;

        return request;
    }

    private async Task<JsonRpcResponse> RequestAsync(HttpClient client, ILogger logger, string method, object? payload, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();

        // build rpc request
        var rpcRequest = new JsonRpcRequest<object?>(method, payload, GetRequestId());

        using var request = CreateRequestMessage();

        // content
        var json = JsonSerializer.Serialize(rpcRequest, MiningcoreJsonContext.Default.JsonRpcRequestOfObject);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");

        if(logger.IsEnabled(LogLevel.Trace))
        {
            var loggedPayload = string.Equals(method, "walletpassphrase", StringComparison.OrdinalIgnoreCase)
                ? RedactedPayload
                : json;
            PoolLog.RpcRequest(logger, requestUrl, loggedPayload);
        }

        // send request
        using var response = await client.SendAsync(request, ct);
        var responseContent = await response.Content.ReadAsStringAsync(ct);

        if(logger.IsEnabled(LogLevel.Trace))
            PoolLog.RpcResponse(logger, responseContent);

        // deserialize response
        var result = JsonSerializer.Deserialize(responseContent, MiningcoreJsonContext.Default.JsonRpcResponse)!;

        metrics.RecordRpcRequest(method, sw.Elapsed);

        return result;
    }

    private async Task<JsonRpcResponse<JsonElement?>[]> BatchRequestAsync(ILogger logger, RpcRequest[] batch, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();

        var rpcRequests = batch.Select(x => new JsonRpcRequest<object?>(x.Method, x.Payload, GetRequestId())).ToArray();

        using var request = CreateRequestMessage();

        // content
        var json = JsonSerializer.Serialize(rpcRequests, MiningcoreJsonContext.Default.JsonRpcRequestArrayOfObject);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");

        if(logger.IsEnabled(LogLevel.Trace))
        {
            var hasSensitive = batch.Any(x => string.Equals(x.Method, "walletpassphrase", StringComparison.OrdinalIgnoreCase));
            PoolLog.RpcRequest(logger, requestUrl, hasSensitive ? RedactedPayload : json);
        }

        // send request
        using var response = await Client.SendAsync(request, ct);
        var responseContent = await response.Content.ReadAsStringAsync(ct);

        if(logger.IsEnabled(LogLevel.Trace))
            PoolLog.RpcResponse(logger, responseContent);

        var result = JsonSerializer.Deserialize(responseContent, MiningcoreJsonContext.Default.JsonRpcResponseOfJsonElementArray)!;

        metrics.RecordRpcRequest(string.Join(", ", batch.Select(x => x.Method)), sw.Elapsed);

        return result;
    }

    protected static string GetRequestId()
    {
        return Interlocked.Increment(ref requestIdCounter).ToString(CultureInfo.InvariantCulture);
    }
}
