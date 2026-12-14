using System.Text.Json;
using System.Text.Json.Serialization;

namespace Miningcore.Blockchain.Bitcoin.DaemonResponses
{
    public class Founder
    {
        public string Payee { get; set; }
        public string Script { get; set; }
        public long Amount { get; set; }
    }

    public class FounderBlockTemplateExtra
    {
        public JsonElement? Founder { get; set; }

        [JsonPropertyName("founder_payments_started")]
        public bool FounderPaymentsStarted { get; set; }
    }
}
