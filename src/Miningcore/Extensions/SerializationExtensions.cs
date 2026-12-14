using System.Text.Json;
using Miningcore.Serialization;

namespace Miningcore.Extensions;

public static class SerializationExtensions
{
    public static T? SafeExtensionDataAs<T>(this IDictionary<string, object>? extra, params string[] wrappers)
    {
        if(extra == null)
            return default;

        try
        {
            object? current = extra;

            foreach(var key in wrappers)
            {
                if(current is IDictionary<string, object> dict)
                {
                    if(!dict.TryGetValue(key, out current))
                        return default;
                }
                else if(current is JsonElement element)
                {
                    if(element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(key, out var next))
                        return default;

                    current = next;
                }
                else
                {
                    return default;
                }
            }

            if(current is JsonElement finalElement)
                return finalElement.Deserialize<T>(MiningcoreJson.Options);

            var serialized = JsonSerializer.SerializeToElement(current, MiningcoreJson.Options);
            return serialized.Deserialize<T>(MiningcoreJson.Options);
        }

        catch
        {
            // ignored
        }

        return default;
    }
}
