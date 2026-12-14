using System.Text.Json;
using System.Text.Json.Serialization;
using Miningcore.Serialization;

namespace Miningcore.JsonRpc;

public class JsonRpcResponse : JsonRpcResponse<object>
{
    public JsonRpcResponse()
    {
    }

    public JsonRpcResponse(object result, object? id = null) : base(result, id)
    {
    }

    public JsonRpcResponse(JsonRpcError ex, object? id = null, object? result = null) : base(ex, id, result)
    {
    }
}

/// <summary>
/// Represents a Json Rpc Response
/// </summary>
public class JsonRpcResponse<T>
{
    public JsonRpcResponse()
    {
    }

    public JsonRpcResponse(T result, object? id = null)
    {
        Result = result;
        Id = id;
    }

    public JsonRpcResponse(JsonRpcError ex, object? id, object? result)
    {
        Error = ex;
        Id = id;
        Result = result;
    }

    [JsonPropertyName("result")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public object? Result { get; set; }

    [JsonPropertyName("error")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonRpcError? Error { get; set; }

    [JsonPropertyName("id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public object? Id { get; set; }

    [JsonExtensionData]
    public IDictionary<string, object>? Extra { get; set; }

    public TParam? ResultAs<TParam>() where TParam : class
    {
        if(Result is JsonElement element)
            return element.Deserialize(MiningcoreJson.GetTypeInfo<TParam>());

        return (TParam?) Result;
    }
}
