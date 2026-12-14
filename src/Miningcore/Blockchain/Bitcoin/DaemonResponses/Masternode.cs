using System.Text.Json;
using System.Text.Json.Serialization;

namespace Miningcore.Blockchain.Bitcoin.DaemonResponses;

public class Masternode
{
    public string Payee { get; set; }
    public string Script { get; set; }
    public long Amount { get; set; }
}

public class SuperBlock
{
    public string Payee { get; set; }
    public long Amount { get; set; }
}

public class MasterNodeBlockTemplateExtra : PayeeBlockTemplateExtra
{
    public JsonElement? Masternode { get; set; }

    [JsonPropertyName("masternode_payments_started")]
    public bool MasternodePaymentsStarted { get; set; }

    /// <summary>
    /// Alternative version of the above property?
    /// </summary>
    [JsonPropertyName("masternode_payments")]
    public bool MasternodePayments { get; set; }

    [JsonPropertyName("masternode_payments_enforced")]
    public bool MasternodePaymentsEnforced { get; set; }

    /// <summary>
    /// Alternative version of the above property
    /// </summary>
    [JsonPropertyName("enforce_masternode_payments")]
    public bool EnforceMasternodePayments { get; set; }

    [JsonPropertyName("superblock")]
    public SuperBlock[] SuperBlocks { get; set; }

    [JsonPropertyName("superblocks_started")]
    public bool SuperblocksStarted { get; set; }

    [JsonPropertyName("superblocks_enabled")]
    public bool SuperblocksEnabled { get; set; }

    [JsonPropertyName("coinbase_payload")]
    public string CoinbasePayload { get; set; }

    [JsonExtensionData]
    public IDictionary<string, object> Extra { get; set; }
}
