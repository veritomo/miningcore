using System.Text.Json;
using Miningcore.Serialization;

namespace Miningcore.Tests.Util;

public class Globals
{
    public static readonly JsonSerializerOptions JsonSerializerOptions = MiningcoreJson.Options;
}
