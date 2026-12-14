using System.Text.Json.Serialization;

namespace Miningcore.Blockchain.Bitcoin.DaemonResponses;

public class PayeeBlockTemplateExtra
{
    public string Payee { get; set; }

    [JsonPropertyName("payee_amount")]
    public long? PayeeAmount { get; set; }
}
