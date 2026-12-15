namespace Miningcore.Util;

public static class CorrelationIdGenerator
{
    // Base32 encoding - in ascii sort order for easy text based sorting
    private const string Encode32Chars = "0123456789ABCDEFGHIJKLMNOPQRSTUV";

    // Seed the _lastConnectionId for this application instance with
    // the number of 100-nanosecond intervals that have elapsed since 12:00:00 midnight, January 1, 0001
    // for a roughly increasing _lastId over restarts
    private static long _lastId = DateTime.UtcNow.Ticks;

    public static string GetNextId()
    {
        return GenerateId(Interlocked.Increment(ref _lastId));
    }

    private static string GenerateId(long id)
    {
        return string.Create(13, id, static (buffer, value) =>
        {
            buffer[0] = Encode32Chars[(int) (value >> 60) & 31];
            buffer[1] = Encode32Chars[(int) (value >> 55) & 31];
            buffer[2] = Encode32Chars[(int) (value >> 50) & 31];
            buffer[3] = Encode32Chars[(int) (value >> 45) & 31];
            buffer[4] = Encode32Chars[(int) (value >> 40) & 31];
            buffer[5] = Encode32Chars[(int) (value >> 35) & 31];
            buffer[6] = Encode32Chars[(int) (value >> 30) & 31];
            buffer[7] = Encode32Chars[(int) (value >> 25) & 31];
            buffer[8] = Encode32Chars[(int) (value >> 20) & 31];
            buffer[9] = Encode32Chars[(int) (value >> 15) & 31];
            buffer[10] = Encode32Chars[(int) (value >> 10) & 31];
            buffer[11] = Encode32Chars[(int) (value >> 5) & 31];
            buffer[12] = Encode32Chars[(int) value & 31];
        });
    }
}
