using System.Text.Json.Serialization;

namespace Miningcore.JsonRpc;

/// <summary>
/// 5.1 Error object
/// </summary>
public record JsonRpcError
{
    [JsonConstructor]
    public JsonRpcError(int code, string message, object? data)
        : this(code, message, data, null)
    {
    }

    public JsonRpcError(int code, string message, object? data, Exception? inner)
    {
        Code = code;
        Message = message;
        Data = data;
        InnerException = inner;
    }

    [JsonPropertyName("code")]
    public int Code { get; }

    [JsonPropertyName("message")]
    public string Message { get; }

    [JsonPropertyName("data")]
    public object? Data { get; }

    [JsonIgnore]
    public Exception? InnerException { get; }
}
