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
using Miningcore.Payments.PaymentSchemes;

namespace Miningcore.Serialization;

public static class MiningcoreJson
{
    public static JsonSerializerOptions Options => MiningcoreJsonContext.Default.Options;

    public static JsonTypeInfo<T> GetTypeInfo<T>()
    {
        return (JsonTypeInfo<T>) GetTypeInfo(typeof(T));
    }

    public static JsonTypeInfo GetTypeInfo(Type type)
    {
        return MiningcoreJsonContext.Default.GetTypeInfo(type)
            ?? throw new NotSupportedException($"Type '{type.FullName}' is not registered on {nameof(MiningcoreJsonContext)}.");
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(ClusterConfig))]
[JsonSerializable(typeof(Share))]
[JsonSerializable(typeof(JsonRpcRequest))]
[JsonSerializable(typeof(JsonRpcRequest<object>), TypeInfoPropertyName = "JsonRpcRequestOfObject")]
[JsonSerializable(typeof(JsonRpcRequest<object[]>), TypeInfoPropertyName = "JsonRpcRequestOfObjectArray")]
[JsonSerializable(typeof(JsonRpcRequest<object>[]), TypeInfoPropertyName = "JsonRpcRequestArrayOfObject")]
[JsonSerializable(typeof(JsonRpcResponse))]
[JsonSerializable(typeof(JsonRpcResponse<object[]>), TypeInfoPropertyName = "JsonRpcResponseOfObjectArray")]
[JsonSerializable(typeof(JsonRpcResponse<bool>), TypeInfoPropertyName = "JsonRpcResponseOfBoolean")]
[JsonSerializable(typeof(JsonRpcResponse<Dictionary<string, object>>), TypeInfoPropertyName = "JsonRpcResponseOfDictionary")]
[JsonSerializable(typeof(JsonRpcResponse<JsonElement?>), TypeInfoPropertyName = "JsonRpcResponseOfJsonElement")]
[JsonSerializable(typeof(JsonRpcResponse<JsonElement?>[]), TypeInfoPropertyName = "JsonRpcResponseOfJsonElementArray")]
[JsonSerializable(typeof(JsonRpcError))]
[JsonSerializable(typeof(BlockTemplate))]
[JsonSerializable(typeof(BitcoinJobManager.GbtRulesRequest))]
[JsonSerializable(typeof(BitcoinJobManager.GbtSubmitRequest))]
[JsonSerializable(typeof(BlockchainInfo))]
[JsonSerializable(typeof(MiningInfo))]
[JsonSerializable(typeof(NetworkInfo))]
[JsonSerializable(typeof(PeerInfo[]))]
[JsonSerializable(typeof(ValidateAddressResponse))]
[JsonSerializable(typeof(AddressInfo))]
[JsonSerializable(typeof(Miningcore.Blockchain.Bitcoin.DaemonResponses.Block), TypeInfoPropertyName = "DaemonBlock")]
[JsonSerializable(typeof(Transaction))]
[JsonSerializable(typeof(PPLNSPaymentScheme.Config), TypeInfoPropertyName = "PplnsConfig")]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(string[]), TypeInfoPropertyName = "StringArray")]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(uint))]
[JsonSerializable(typeof(ulong))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(object[]))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(JsonElement[]), TypeInfoPropertyName = "JsonElementArray")]
[JsonSerializable(typeof(Dictionary<string, object>))]
[JsonSerializable(typeof(Dictionary<string, decimal>), TypeInfoPropertyName = "DictionaryStringDecimal")]
[JsonSerializable(typeof(Dictionary<string, long>), TypeInfoPropertyName = "DictionaryStringInt64")]
[JsonSerializable(typeof(Dictionary<string, JsonElement>), TypeInfoPropertyName = "DictionaryStringJsonElement")]
[JsonSerializable(typeof(UpdateMinerSettingsRequest))]
[JsonSerializable(typeof(AdminGcStats))]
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

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(ClusterConfig))]
public partial class MiningcoreIndentedJsonContext : JsonSerializerContext
{
}
