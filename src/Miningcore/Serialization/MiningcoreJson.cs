using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Miningcore.Api.Requests;
using Miningcore.Api.Responses;
using Miningcore.Blockchain;
using Miningcore.Blockchain.Bitcoin;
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
[JsonSerializable(typeof(BitcoinAddressType))]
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
[JsonSerializable(typeof(ValidateAddressResponse))]
[JsonSerializable(typeof(AddressInfo))]
[JsonSerializable(typeof(Miningcore.Blockchain.Bitcoin.DaemonResponses.Block), TypeInfoPropertyName = "DaemonBlock")]
[JsonSerializable(typeof(Transaction))]
[JsonSerializable(typeof(Utxo[]))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(object[]))]
[JsonSerializable(typeof(Dictionary<string, object>))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
[JsonSerializable(typeof(UpdateMinerSettingsRequest))]
[JsonSerializable(typeof(AdminGcStats))]
[JsonSerializable(typeof(GetPoolsResponse))]
[JsonSerializable(typeof(GetPoolResponse))]
[JsonSerializable(typeof(GetPoolStatsResponse))]
[JsonSerializable(typeof(MinerPerformanceStats[]))]
[JsonSerializable(typeof(Miningcore.Api.Responses.Block[]), TypeInfoPropertyName = "ApiBlockArray")]
[JsonSerializable(typeof(PagedResultResponse<Miningcore.Api.Responses.Block[]>), TypeInfoPropertyName = "PagedApiBlockArray")]
[JsonSerializable(typeof(Miningcore.Api.Responses.Payment[]), TypeInfoPropertyName = "ApiPaymentArray")]
[JsonSerializable(typeof(PagedResultResponse<Miningcore.Api.Responses.Payment[]>), TypeInfoPropertyName = "PagedApiPaymentArray")]
[JsonSerializable(typeof(Miningcore.Api.Responses.MinerStats))]
[JsonSerializable(typeof(BalanceChange[]))]
[JsonSerializable(typeof(PagedResultResponse<BalanceChange[]>))]
[JsonSerializable(typeof(Miningcore.Persistence.Model.Projections.AmountByDate[]))]
[JsonSerializable(typeof(PagedResultResponse<Miningcore.Persistence.Model.Projections.AmountByDate[]>))]
[JsonSerializable(typeof(Miningcore.Api.Responses.WorkerPerformanceStatsContainer[]))]
[JsonSerializable(typeof(MinerSettings))]
public partial class MiningcoreJsonContext : JsonSerializerContext
{
}
