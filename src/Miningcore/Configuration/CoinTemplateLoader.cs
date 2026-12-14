using System.Text.Json;
using Miningcore.Mining;
using Miningcore.Serialization;
using NLog;

namespace Miningcore.Configuration;

public static class CoinTemplateLoader
{
    private static readonly ILogger logger = LogManager.GetCurrentClassLogger();

    private static IEnumerable<KeyValuePair<string, CoinTemplate>> LoadTemplates(string filename)
    {
        using var stream = File.OpenRead(filename);
        using var doc = JsonDocument.Parse(stream);

        if(doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new PoolStartupException("Invalid coin-template file: dictionary of coin-templates expected");

        foreach(var property in doc.RootElement.EnumerateObject())
        {
            if(property.Value.ValueKind != JsonValueKind.Object)
                throw new PoolStartupException("Invalid coin-template file: dictionary of coin-templates expected");

            if(!property.Value.TryGetProperty("family", out var familyProp))
                throw new PoolStartupException($"Invalid coin-template '{property.Name}': missing 'family' property");

            var family = familyProp.Deserialize<CoinFamily>(MiningcoreJson.Options);
            var result = (CoinTemplate) property.Value.Deserialize(CoinTemplate.Families[family], MiningcoreJson.Options)!;

            // Patch explorer links
            if((result.ExplorerBlockLinks == null || result.ExplorerBlockLinks.Count == 0) &&
               !string.IsNullOrEmpty(result.ExplorerBlockLink))
            {
                result.ExplorerBlockLinks = new Dictionary<string, string>
                {
                    { "block", result.ExplorerBlockLink }
                };
            }

            // Record the source of the template
            result.Source = filename;

            yield return KeyValuePair.Create(property.Name, result);
        }
    }

    public static Dictionary<string, CoinTemplate> Load(string[] coinDefs)
    {
        var result = new Dictionary<string, CoinTemplate>();

        foreach(var filename in coinDefs)
        {
            var definitions = LoadTemplates(filename).ToArray();

            foreach(var definition in definitions)
            {
                var coinId = definition.Key;

                // log redefinitions
                if(result.ContainsKey(coinId))
                    logger.Warn($"Redefinition of coin '{coinId}' in file {filename}. First seen in {result[coinId].Source}");

                result[coinId] = definition.Value;
            }
        }

        return result;
    }
}
