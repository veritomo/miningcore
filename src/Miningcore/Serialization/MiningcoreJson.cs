using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Mvc;
using Miningcore.Api.Contracts;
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
[JsonSerializable(typeof(BitcoinJobManager.GbtLongPollRequest))]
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
[JsonSerializable(typeof(PPSPlusPaymentScheme.Config), TypeInfoPropertyName = "PpsPlusConfig")]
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
[JsonSerializable(typeof(ProblemDetails))]
[JsonSerializable(typeof(HttpValidationProblemDetails))]
[JsonSerializable(typeof(PoolOverviewResponse))]
[JsonSerializable(typeof(PoolHashratePoint[]))]
[JsonSerializable(typeof(PagedResponse<BlockSummary>))]
[JsonSerializable(typeof(PagedResponse<PayoutSummary>))]
[JsonSerializable(typeof(AddressHashrateSummary[]))]
[JsonSerializable(typeof(AddressOverviewResponse))]
[JsonSerializable(typeof(WorkerSnapshot[]))]
[JsonSerializable(typeof(PagedResponse<DailyEarningsEntry>))]
[JsonSerializable(typeof(PagedResponse<LedgerEntry>))]
[JsonSerializable(typeof(AddressSettingsResponse))]
[JsonSerializable(typeof(UpdateAddressSettingsRequest))]
[JsonSerializable(typeof(AdminUpdateAddressSettingsRequest))]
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
