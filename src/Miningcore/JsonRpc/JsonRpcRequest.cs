using System.Text.Json;
using System.Text.Json.Serialization;
using Miningcore.Serialization;

namespace Miningcore.JsonRpc;

public class JsonRpcRequest : JsonRpcRequest<object?>
{
    public JsonRpcRequest()
    {
    }

    public JsonRpcRequest(string method, object? parameters, object? id) : base(method, parameters, id)
    {
    }
}

public class JsonRpcRequest<T>
{
    public JsonRpcRequest()
    {
    }

    public JsonRpcRequest(string method, T parameters, object? id)
    {
        Method = method;
        Params = parameters;
        Id = id;
    }

    [JsonPropertyName("jsonrpc")]
    public string JsonRpc => "2.0";

    [JsonPropertyName("method")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string Method { get; set; } = string.Empty;

    [JsonPropertyName("params")]
    public object? Params { get; set; }

    [JsonPropertyName("id")]
    public object? Id { get; set; }

    [JsonExtensionData]
    public IDictionary<string, object>? Extra { get; set; }

    public TParam? ParamsAs<TParam>() where TParam : class
    {
        if(Params is JsonElement element)
            return element.Deserialize(MiningcoreJson.GetTypeInfo<TParam>());

        return (TParam?) Params;
    }
}
