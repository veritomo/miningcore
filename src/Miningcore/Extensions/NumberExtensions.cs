using System.Net;

namespace Miningcore.Extensions;

public static class NumberExtensions
{
    public static uint ToBigEndian(this uint value)
    {
        if(BitConverter.IsLittleEndian)
            return (uint) IPAddress.NetworkToHostOrder((int) value);

        return value;
    }
}
