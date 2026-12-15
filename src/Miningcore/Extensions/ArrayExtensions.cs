using System.Numerics;
using System.Text;

namespace Miningcore.Extensions;

public static class ArrayExtensions
{
    public static BigInteger ToBigInteger(this Span<byte> value)
    {
        return new(value, true);
    }

    public static string ToHexString(this IEnumerable<byte> byteArray)
    {
        return ToHexString([.. byteArray]);
    }

    public static string ToHexString(this byte[] value, bool withPrefix = false)
    {
        return ToHexString(value.AsSpan(), withPrefix);
    }

    public static string ToHexString(this Span<byte> value, bool withPrefix = false)
    {
        return ToHexString((ReadOnlySpan<byte>) value, withPrefix);
    }

    public static string ToHexString(this ReadOnlySpan<byte> value, bool withPrefix = false)
    {
        if(value.Length == 0)
            return string.Empty;

        var hex = Convert.ToHexStringLower(value);
        return withPrefix ? string.Concat("0x", hex) : hex;
    }

    public static string ToByteArrayBase64(this string value)
    {
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
    }

    public static string ToHexString(this Span<byte> value, int? off, int? len, bool withPrefix = false)
    {
        if(value.Length == 0)
            return string.Empty;

        var start = off ?? 0;
        var length = len ?? (value.Length - start);
        if(length <= 0)
            return string.Empty;

        return ToHexString((ReadOnlySpan<byte>) value.Slice(start, length), withPrefix);
    }

    public static byte[] ReverseByteOrder(this byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);

        if(bytes.Length != 32)
            throw new ArgumentException("Expected 32-byte array.", nameof(bytes));

        var result = new byte[32];
        for(var i = 0; i < 8; i++)
            bytes.AsSpan(i * 4, 4).CopyTo(result.AsSpan((7 - i) * 4, 4));

        return result;
    }

    public static T[] ReverseInPlace<T>(this T[] arr)
    {
        Array.Reverse(arr);
        return arr;
    }
}
