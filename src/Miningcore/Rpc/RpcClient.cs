using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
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
    public RpcClient(DaemonEndpointConfig endPoint, JsonSerializerOptions serializerOptions, MetricsPublisher metrics, string poolId)
    {
        Contract.RequiresNonNull(serializerOptions);
        Contract.RequiresNonNull(metrics);
        Contract.Requires<ArgumentException>(!string.IsNullOrEmpty(poolId));

        config = endPoint;
        this.serializerOptions = serializerOptions;
        this.metrics = metrics;
        this.poolId = poolId;
    }

    private readonly JsonSerializerOptions serializerOptions;
    protected readonly DaemonEndpointConfig config;
    private readonly MetricsPublisher metrics;
    private readonly string poolId;

    private static readonly HttpClient httpClient = new(new HttpClientHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        ServerCertificateCustomValidationCallback = (message, cert, chain, errors) => true,
    });

    #region API-Surface

    public async Task<RpcResponse<TResponse>> ExecuteAsync<TResponse>(ILogger logger, string method, CancellationToken ct,
        object? payload = null, bool throwOnError = false)
    {
        Contract.Requires<ArgumentException>(!string.IsNullOrEmpty(method));

        try
        {
            var response = await RequestAsync(logger, ct, config, method, payload);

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

    public Task<RpcResponse<JsonElement?>> ExecuteAsync(ILogger logger, string method, CancellationToken ct, bool throwOnError = false)
    {
        return ExecuteAsync<JsonElement?>(logger, method, ct, null, throwOnError);
    }

    public async Task<RpcResponse<JsonElement?>[]> ExecuteBatchAsync(ILogger logger, CancellationToken ct, params RpcRequest[] batch)
    {
        Contract.RequiresNonNull(batch);

        try
        {
            var response = await BatchRequestAsync(logger, ct, config, batch);

            return response
                .Select(x => new RpcResponse<JsonElement?>(x.Result as JsonElement?, x.Error))
                .ToArray();
        }

        catch(Exception ex)
        {
            return Enumerable.Repeat(new RpcResponse<JsonElement?>(null, new JsonRpcError(-500, ex.Message, null, ex)), batch.Length).ToArray();
        }
    }

    #endregion // API-Surface

    private async Task<JsonRpcResponse> RequestAsync(ILogger logger, CancellationToken ct, DaemonEndpointConfig endPoint, string method, object? payload)
    {
        var sw = Stopwatch.StartNew();

        // build rpc request
        var rpcRequest = new JsonRpcRequest<object?>(method, payload, GetRequestId());

        // build url
        var protocol = endPoint.Ssl || endPoint.Http2 ? Uri.UriSchemeHttps : Uri.UriSchemeHttp;
        var requestUrl = $"{protocol}://{endPoint.Host}:{endPoint.Port}";

        if(!string.IsNullOrEmpty(endPoint.HttpPath))
            requestUrl += $"{(endPoint.HttpPath.StartsWith("/") ? string.Empty : "/")}{endPoint.HttpPath}";

        using var request = new HttpRequestMessage(HttpMethod.Post, requestUrl);
        if(endPoint.Http2)
            request.Version = new Version(2, 0);
        else
            request.Headers.ConnectionClose = false; // enable keep-alive

        // content
        var json = JsonSerializer.Serialize(rpcRequest, MiningcoreJsonContext.Default.JsonRpcRequestOfObject);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");

        // auth header
        if(!string.IsNullOrEmpty(endPoint.User))
        {
            var auth = $"{endPoint.User}:{endPoint.Password}";
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", auth.ToByteArrayBase64());
        }

        PoolLog.RpcRequest(logger, requestUrl, json);

        // send request
        using var response = await httpClient.SendAsync(request, ct);
        var responseContent = await response.Content.ReadAsStringAsync(ct);

        PoolLog.RpcResponse(logger, responseContent);

        // deserialize response
        var result = JsonSerializer.Deserialize(responseContent, MiningcoreJsonContext.Default.JsonRpcResponse)!;

        metrics.RecordRpcRequest(poolId, method, sw.Elapsed);

        return result;
    }

    private async Task<JsonRpcResponse<JsonElement?>[]> BatchRequestAsync(ILogger logger, CancellationToken ct, DaemonEndpointConfig endPoint, RpcRequest[] batch)
    {
        var sw = Stopwatch.StartNew();

        var rpcRequests = batch.Select(x => new JsonRpcRequest<object?>(x.Method, x.Payload, GetRequestId())).ToArray();

        // url
        var protocol = (endPoint.Ssl || endPoint.Http2) ? Uri.UriSchemeHttps : Uri.UriSchemeHttp;
        var requestUrl = $"{protocol}://{endPoint.Host}:{endPoint.Port}";

        if(!string.IsNullOrEmpty(endPoint.HttpPath))
            requestUrl += $"{(endPoint.HttpPath.StartsWith("/") ? string.Empty : "/")}{endPoint.HttpPath}";

        using var request = new HttpRequestMessage(HttpMethod.Post, requestUrl);
        if(endPoint.Http2)
            request.Version = new Version(2, 0);
        else
            request.Headers.ConnectionClose = false; // enable keep-alive

        // content
        var json = JsonSerializer.Serialize(rpcRequests, MiningcoreJsonContext.Default.JsonRpcRequestArrayOfObject);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");

        // auth header
        if(!string.IsNullOrEmpty(endPoint.User))
        {
            var auth = $"{endPoint.User}:{endPoint.Password}";
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", auth.ToByteArrayBase64());
        }

        PoolLog.RpcRequest(logger, requestUrl, json);

        // send request
        using var response = await httpClient.SendAsync(request, ct);
        var responseContent = await response.Content.ReadAsStringAsync(ct);

        PoolLog.RpcResponse(logger, responseContent);

        var result = JsonSerializer.Deserialize(responseContent, MiningcoreJsonContext.Default.JsonRpcResponseOfJsonElementArray)!;

        metrics.RecordRpcRequest(poolId, string.Join(", ", batch.Select(x => x.Method)), sw.Elapsed);

        return result;
    }

    protected static string GetRequestId()
    {
        var rpcRequestId = (DateTimeOffset.UtcNow.ToUnixTimeSeconds() + StaticRandom.Next(10)).ToString();
        return rpcRequestId;
    }
}
