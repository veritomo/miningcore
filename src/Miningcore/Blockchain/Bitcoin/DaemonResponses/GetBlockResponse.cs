using System.Text.Json.Serialization;

namespace Miningcore.Blockchain.Bitcoin.DaemonResponses;

public class Block
{
    public uint Version { get; set; }
    public string Hash { get; set; } = string.Empty;
    public string PreviousBlockhash { get; set; } = string.Empty;
    public ulong Time { get; set; }
    public uint Height { get; set; }
    public string Bits { get; set; } = string.Empty;
    public double Difficulty { get; set; }
    public string Nonce { get; set; } = string.Empty;
    public uint Weight { get; set; }
    public uint Size { get; set; }
    public int Confirmations { get; set; }

    [JsonPropertyName("tx")]
    public string[] Transactions { get; set; } = [];
}
