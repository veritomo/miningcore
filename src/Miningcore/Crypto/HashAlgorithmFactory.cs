using System.Collections.Concurrent;
using System.Text.Json;
using Miningcore.Crypto.Hashing.Algorithms;

namespace Miningcore.Crypto;

public static class HashAlgorithmFactory
{
    private static readonly ConcurrentDictionary<string, IHashAlgorithm> cache = new();

    public static IHashAlgorithm? GetHash(JsonElement? definition)
    {
        if(definition is not { ValueKind: JsonValueKind.Object } def)
            return null;

        if(!def.TryGetProperty("hash", out var hashProp))
            throw new NotSupportedException("Invalid or empty hash value");

        var hash = hashProp.GetString()?.ToLowerInvariant();

        if(string.IsNullOrEmpty(hash))
            throw new NotSupportedException($"Invalid or empty hash value {hash}");

        object?[]? parameters = null;
        if(def.TryGetProperty("args", out var argsProp) && argsProp.ValueKind == JsonValueKind.Array)
        {
            var list = new List<object?>();
            foreach(var token in argsProp.EnumerateArray())
            {
                if(token.ValueKind == JsonValueKind.Object)
                    list.Add(GetHash(token));
                else
                    list.Add(token);
            }

            parameters = list.ToArray();
        }

        return InstantiateHash(hash, parameters);
    }

    private static IHashAlgorithm InstantiateHash(string name, object?[]? parameters)
    {
        var isParameterized = parameters is { Length: > 0 };

        if(!isParameterized && cache.TryGetValue(name, out var result))
            return result;

        result = name switch
        {
            "sha256d" => new Sha256D(),
            "sha256s" => new Sha256S(),
            "reverse" when parameters is [IHashAlgorithm upstream, ..] => new DigestReverser(upstream),
            "null" => new Null(),
            _ => throw new NotSupportedException($"Unsupported hash algorithm '{name}'")
        };

        if(!isParameterized)
            cache.TryAdd(name, result);

        return result;
    }
}
