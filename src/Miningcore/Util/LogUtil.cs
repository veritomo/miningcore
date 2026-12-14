using Microsoft.Extensions.Logging;

namespace Miningcore.Util;

public static class LogUtil
{
    public static LogLevel ParseLogLevel(string? level) => level?.Trim().ToLowerInvariant() switch
    {
        "trace" => LogLevel.Trace,
        "debug" => LogLevel.Debug,
        "info" or "information" => LogLevel.Information,
        "warn" or "warning" => LogLevel.Warning,
        "error" => LogLevel.Error,
        "fatal" or "critical" => LogLevel.Critical,
        "off" or "none" => LogLevel.None,
        _ => LogLevel.Information
    };

    public static string DotTerminate(string msg)
    {
        if(!msg.EndsWith('.'))
            msg += '.';

        return msg;
    }
}
