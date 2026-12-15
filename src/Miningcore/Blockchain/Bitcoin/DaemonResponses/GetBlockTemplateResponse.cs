using System.Text.Json.Serialization;

namespace Miningcore.Blockchain.Bitcoin.DaemonResponses;

public class BitcoinBlockTransaction
{
    public string Data { get; set; } = string.Empty;
    public string? TxId { get; set; }
    public string? Hash { get; set; }
    public decimal Fee { get; set; }
}

public class CoinbaseAux
{
    public string? Flags { get; set; }
}

public class BlockTemplate
{
    public uint Version { get; set; }
    public string PreviousBlockhash { get; set; } = string.Empty;
    public long CoinbaseValue { get; set; }
    public string? Target { get; set; }
    public string? NonceRange { get; set; }
    public uint MinTime { get; set; }
    public uint CurTime { get; set; }
    public string[]? Rules { get; set; }
    public string Bits { get; set; } = string.Empty;
    public uint Height { get; set; }
    public BitcoinBlockTransaction[] Transactions { get; set; } = [];
    public CoinbaseAux? CoinbaseAux { get; set; }

    [JsonPropertyName("default_witness_commitment")]
    public string? DefaultWitnessCommitment { get; set; }

    [JsonPropertyName("longpollid")]
    public string? LongPollId { get; set; }
}
