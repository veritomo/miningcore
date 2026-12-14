using System.Text.Json.Serialization;

namespace Miningcore.Blockchain.Bitcoin.DaemonResponses;

public class AddressInfo
{
    [JsonPropertyName("address")]
    public string? Address { get; set; }

    [JsonPropertyName("scriptPubKey")]
    public string? ScriptPubKey { get; set; }

    [JsonPropertyName("ismine")]
    public bool IsMine { get; set; }

    [JsonPropertyName("iswatchonly")]
    public bool IsWatchOnly { get; set; }

    [JsonPropertyName("isscript")]
    public bool IsScript { get; set; }

    [JsonPropertyName("ischange")]
    public bool IsChange { get; set; }

    [JsonPropertyName("iswitness")]
    public bool IsWitness { get; set; }
}
