namespace Miningcore.Util;

public static class StaticRandom
{
    public static int Next()
    {
        return Random.Shared.Next();
    }

    public static int Next(int n)
    {
        return Random.Shared.Next(n);
    }
}
