namespace Miningcore.Util;

internal static partial class PoolLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "[{ConnectionId}] Connection from {RemoteAddress}:{RemotePort} accepted on port {LocalPort}")]
    public static partial void ConnectionAccepted(ILogger logger, string connectionId, string remoteAddress, int remotePort, int localPort);

    [LoggerMessage(Level = LogLevel.Information, Message = "[{ConnectionId}] {Protocol}-{Cipher} Connection from {RemoteAddress}:{RemotePort} accepted on port {LocalPort}")]
    public static partial void TlsConnectionAccepted(ILogger logger, string connectionId, string protocol, string cipher, string remoteAddress, int remotePort, int localPort);

    [LoggerMessage(Level = LogLevel.Information, Message = "[{ConnectionId}] Connection closed")]
    public static partial void ConnectionClosed(ILogger logger, string connectionId);

    [LoggerMessage(Level = LogLevel.Information, Message = "[{ConnectionId}] Share accepted: D={Difficulty}")]
    public static partial void ShareAccepted(ILogger logger, string connectionId, double difficulty);

    [LoggerMessage(Level = LogLevel.Information, Message = "[{ConnectionId}] Share rejected: {Reason} [{UserAgent}]")]
    public static partial void ShareRejected(ILogger logger, string connectionId, string reason, string? userAgent);

    [LoggerMessage(Level = LogLevel.Information, Message = "Broadcasting job {JobId}")]
    public static partial void BroadcastingJob(ILogger logger, object? jobId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Broadcasted job {JobId} to {ConnectionCount} connection(s) in {ElapsedMs:0.00}ms")]
    public static partial void JobBroadcastCompleted(ILogger logger, string jobId, int connectionCount, double elapsedMs);

    [LoggerMessage(Level = LogLevel.Information, Message = "Submitted block {BlockHeight} [{BlockHash}] in {ElapsedMs:0.00}ms (accepted={Accepted})")]
    public static partial void BlockSubmitted(ILogger logger, long blockHeight, string blockHash, double elapsedMs, bool accepted);

    [LoggerMessage(Level = LogLevel.Trace, Message = "Sending RPC request to {Url}: {Payload}")]
    public static partial void RpcRequest(ILogger logger, string url, string payload);

    [LoggerMessage(Level = LogLevel.Trace, Message = "Received RPC response: {Payload}")]
    public static partial void RpcResponse(ILogger logger, string payload);
}
