using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Miningcore.Blockchain;
using Miningcore.Blockchain.Bitcoin.Configuration;
using Miningcore.Blockchain.Bitcoin.DaemonResponses;
using Miningcore.Configuration;
using Miningcore.JsonRpc;

namespace Miningcore.Serialization;

public static class MiningcoreJson
{
    public static readonly JsonSerializerOptions Options = CreateOptions(writeIndented: false);
    public static readonly JsonSerializerOptions IndentedOptions = CreateOptions(writeIndented: true);

    private static JsonSerializerOptions CreateOptions(bool writeIndented) => new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = writeIndented,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        TypeInfoResolver = JsonTypeInfoResolver.Combine(MiningcoreJsonContext.Default, new DefaultJsonTypeInfoResolver())
    };
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(ClusterConfig))]
[JsonSerializable(typeof(BitcoinTemplate))]
[JsonSerializable(typeof(BitcoinPoolConfigExtra))]
[JsonSerializable(typeof(BitcoinDaemonEndpointConfigExtra))]
[JsonSerializable(typeof(BitcoinPoolPaymentProcessingConfigExtra))]
[JsonSerializable(typeof(Share))]
[JsonSerializable(typeof(JsonRpcRequest))]
[JsonSerializable(typeof(JsonRpcRequest<object>))]
[JsonSerializable(typeof(JsonRpcRequest<object[]>), TypeInfoPropertyName = "JsonRpcRequestOfObjectArray")]
[JsonSerializable(typeof(JsonRpcRequest<object>[]))]
[JsonSerializable(typeof(JsonRpcResponse))]
[JsonSerializable(typeof(JsonRpcResponse<JsonElement?>))]
[JsonSerializable(typeof(JsonRpcResponse<JsonElement?>[]))]
[JsonSerializable(typeof(JsonRpcError))]
[JsonSerializable(typeof(BlockTemplate))]
[JsonSerializable(typeof(BlockchainInfo))]
[JsonSerializable(typeof(MiningInfo))]
[JsonSerializable(typeof(NetworkInfo))]
[JsonSerializable(typeof(PeerInfo[]))]
[JsonSerializable(typeof(DaemonInfo))]
[JsonSerializable(typeof(ValidateAddressResponse))]
[JsonSerializable(typeof(AddressInfo))]
[JsonSerializable(typeof(Block))]
[JsonSerializable(typeof(Transaction))]
[JsonSerializable(typeof(Utxo[]))]
[JsonSerializable(typeof(Masternode[]))]
[JsonSerializable(typeof(Founder[]))]
[JsonSerializable(typeof(MasterNodeBlockTemplateExtra))]
[JsonSerializable(typeof(FounderBlockTemplateExtra))]
[JsonSerializable(typeof(MinerFundTemplateExtra))]
[JsonSerializable(typeof(PayeeBlockTemplateExtra))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(object[]))]
[JsonSerializable(typeof(Dictionary<string, object>))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
public partial class MiningcoreJsonContext : JsonSerializerContext
{
}
