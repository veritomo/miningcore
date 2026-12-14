using System.Collections.Concurrent;
using Miningcore.Crypto.Hashing.Algorithms;
using Newtonsoft.Json.Linq;

namespace Miningcore.Crypto;

public static class HashAlgorithmFactory
{
    private static readonly ConcurrentDictionary<string, IHashAlgorithm> cache = new();

    public static IHashAlgorithm? GetHash(JObject? definition)
    {
        if(definition == null)
            return null;

        var hash = definition["hash"]?.Value<string>()?.ToLowerInvariant();

        if(string.IsNullOrEmpty(hash))
            throw new NotSupportedException($"Invalid or empty hash value {hash}");

        var parameters = definition["args"]?
            .Select(token => token.Type == JTokenType.Object ? GetHash((JObject) token) : token.Value<object>())
            .ToArray();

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
