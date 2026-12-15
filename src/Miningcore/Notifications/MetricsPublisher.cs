using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;

namespace Miningcore.Notifications;

public sealed class MetricsPublisher : IDisposable
{
    public const string MeterName = "Miningcore";
    internal const int MaxTrackedLabels = 64;
    internal const string OverflowLabel = "other";

    private readonly Meter meter = new(MeterName);
    private readonly Counter<long> shareCounter;
    private readonly Counter<long> validShareCounter;
    private readonly Counter<long> invalidShareCounter;
    private readonly Histogram<double> rpcRequestDuration;
    private readonly Histogram<double> stratumRequestDuration;
    private readonly Histogram<double> apiRequestDuration;
    private readonly Histogram<double> jobBroadcastDuration;
    private readonly Histogram<double> blockSubmitDuration;

    private int poolConnections;
    private double poolHashrate;
    private long totalShares;
    private long validShares;
    private long invalidShares;
    private readonly ConcurrentDictionary<string, DurationStats> rpcDurations = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DurationStats> stratumDurations = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DurationStats> apiDurations = new(StringComparer.Ordinal);
    private readonly DurationStats jobBroadcastStats = new();
    private readonly DurationStats blockSubmitStats = new();

    public MetricsPublisher()
    {
        shareCounter = meter.CreateCounter<long>(
            "miningcore_shares_total",
            description: "Received shares");

        validShareCounter = meter.CreateCounter<long>(
            "miningcore_valid_shares_total",
            description: "Valid received shares");

        invalidShareCounter = meter.CreateCounter<long>(
            "miningcore_invalid_shares_total",
            description: "Invalid received shares");

        rpcRequestDuration = meter.CreateHistogram<double>(
            "miningcore_rpcrequest_execution_time",
            unit: "ms",
            description: "RPC request execution time ms");

        stratumRequestDuration = meter.CreateHistogram<double>(
            "miningcore_stratum_request_execution_time",
            unit: "ms",
            description: "Stratum request execution time ms");

        apiRequestDuration = meter.CreateHistogram<double>(
            "miningcore_api_request_execution_time",
            unit: "ms",
            description: "API request execution time ms");

        jobBroadcastDuration = meter.CreateHistogram<double>(
            "miningcore_job_broadcast_duration_ms",
            unit: "ms",
            description: "Job broadcast fan-out duration ms");

        blockSubmitDuration = meter.CreateHistogram<double>(
            "miningcore_block_submit_duration_ms",
            unit: "ms",
            description: "Block candidate submission duration ms");

        _ = meter.CreateObservableGauge(
            "miningcore_pool_connections",
            () => Volatile.Read(ref poolConnections),
            description: "Number of active Stratum connections");

        _ = meter.CreateObservableGauge(
            "miningcore_pool_hashrate",
            () => Volatile.Read(ref poolHashrate),
            description: "Pool hashrate");
    }

    public void RecordShare(bool valid)
    {
        Interlocked.Increment(ref totalShares);
        shareCounter.Add(1);

        if(valid)
        {
            Interlocked.Increment(ref validShares);
            validShareCounter.Add(1);
        }
        else
        {
            Interlocked.Increment(ref invalidShares);
            invalidShareCounter.Add(1);
        }
    }

    public void RecordRpcRequest(string method, TimeSpan elapsed)
    {
        var ms = elapsed.TotalMilliseconds;
        var label = GetOrBucket(rpcDurations, method, out var stats);
        stats.Record(ms);

        rpcRequestDuration.Record(ms,
            new KeyValuePair<string, object?>("method", label));
    }

    public void RecordStratumRequest(string method, TimeSpan elapsed)
    {
        var ms = elapsed.TotalMilliseconds;
        var label = GetOrBucket(stratumDurations, method, out var stats);
        stats.Record(ms);

        stratumRequestDuration.Record(ms,
            new KeyValuePair<string, object?>("method", label));
    }

    public void RecordApiRequest(string path, TimeSpan elapsed)
    {
        var ms = elapsed.TotalMilliseconds;
        var label = GetOrBucket(apiDurations, path, out var stats);
        stats.Record(ms);

        apiRequestDuration.Record(ms,
            new KeyValuePair<string, object?>("request", label));
    }

    public void RecordJobBroadcast(TimeSpan elapsed)
    {
        var ms = elapsed.TotalMilliseconds;
        jobBroadcastStats.Record(ms);
        jobBroadcastDuration.Record(ms);
    }

    public void RecordBlockSubmit(TimeSpan elapsed)
    {
        var ms = elapsed.TotalMilliseconds;
        blockSubmitStats.Record(ms);
        blockSubmitDuration.Record(ms);
    }

    public void RecordConnections(int count)
    {
        Volatile.Write(ref poolConnections, count);
    }

    public void RecordPoolHashrate(double hashrate)
    {
        Volatile.Write(ref poolHashrate, hashrate);
    }

    public string RenderPrometheusText()
    {
        var sb = new StringBuilder(2048);

        WriteMetricHeader(sb, "miningcore_pool_connections", "gauge", "Number of active Stratum connections");
        sb.Append("miningcore_pool_connections ").Append(Volatile.Read(ref poolConnections).ToString(CultureInfo.InvariantCulture)).Append('\n');

        WriteMetricHeader(sb, "miningcore_pool_hashrate", "gauge", "Pool hashrate");
        sb.Append("miningcore_pool_hashrate ").Append(Volatile.Read(ref poolHashrate).ToString("G17", CultureInfo.InvariantCulture)).Append('\n');

        WriteMetricHeader(sb, "miningcore_shares_total", "counter", "Received shares");
        sb.Append("miningcore_shares_total ").Append(Interlocked.Read(ref totalShares).ToString(CultureInfo.InvariantCulture)).Append('\n');

        WriteMetricHeader(sb, "miningcore_valid_shares_total", "counter", "Valid received shares");
        sb.Append("miningcore_valid_shares_total ").Append(Interlocked.Read(ref validShares).ToString(CultureInfo.InvariantCulture)).Append('\n');

        WriteMetricHeader(sb, "miningcore_invalid_shares_total", "counter", "Invalid received shares");
        sb.Append("miningcore_invalid_shares_total ").Append(Interlocked.Read(ref invalidShares).ToString(CultureInfo.InvariantCulture)).Append('\n');

        WriteDurationSummary(sb, "miningcore_rpcrequest_execution_time", "RPC request execution time ms", "method", rpcDurations);
        WriteDurationSummary(sb, "miningcore_stratum_request_execution_time", "Stratum request execution time ms", "method", stratumDurations);
        WriteDurationSummary(sb, "miningcore_api_request_execution_time", "API request execution time ms", "request", apiDurations);
        WriteSingleDurationSummary(sb, "miningcore_job_broadcast_duration_ms", "Job broadcast fan-out duration ms", jobBroadcastStats);
        WriteSingleDurationSummary(sb, "miningcore_block_submit_duration_ms", "Block candidate submission duration ms", blockSubmitStats);

        return sb.ToString();
    }

    private static string GetOrBucket(ConcurrentDictionary<string, DurationStats> map, string key, out DurationStats stats)
    {
        var normalized = string.IsNullOrEmpty(key) ? "unknown" : key;

        if(map.TryGetValue(normalized, out stats!))
            return normalized;

        if(map.Count >= MaxTrackedLabels)
        {
            stats = map.GetOrAdd(OverflowLabel, static _ => new DurationStats());
            return OverflowLabel;
        }

        stats = map.GetOrAdd(normalized, static _ => new DurationStats());
        return normalized;
    }

    private static void WriteSingleDurationSummary(
        StringBuilder sb,
        string name,
        string help,
        DurationStats stats)
    {
        WriteMetricHeader(sb, name, "summary", help);
        var (count, sumMs) = stats.Snapshot();
        sb.Append(name).Append("_sum ").Append(sumMs.ToString("G17", CultureInfo.InvariantCulture)).Append('\n');
        sb.Append(name).Append("_count ").Append(count.ToString(CultureInfo.InvariantCulture)).Append('\n');
    }

    public void Dispose()
    {
        meter.Dispose();
        GC.SuppressFinalize(this);
    }

    private static void WriteMetricHeader(StringBuilder sb, string name, string type, string help)
    {
        sb.Append("# HELP ").Append(name).Append(' ').Append(help).Append('\n');
        sb.Append("# TYPE ").Append(name).Append(' ').Append(type).Append('\n');
    }

    private static void WriteDurationSummary(
        StringBuilder sb,
        string name,
        string help,
        string labelName,
        ConcurrentDictionary<string, DurationStats> map)
    {
        WriteMetricHeader(sb, name, "summary", help);
        foreach(var kv in map)
        {
            var (count, sumMs) = kv.Value.Snapshot();
            var label = EscapeLabelValue(kv.Key);
            sb.Append(name).Append("_sum{").Append(labelName).Append("=\"").Append(label).Append("\"} ")
                .Append(sumMs.ToString("G17", CultureInfo.InvariantCulture)).Append('\n');
            sb.Append(name).Append("_count{").Append(labelName).Append("=\"").Append(label).Append("\"} ")
                .Append(count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }
    }

    private static string EscapeLabelValue(string value)
    {
        if(string.IsNullOrEmpty(value))
            return string.Empty;

        return value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);
    }

    private sealed class DurationStats
    {
        private readonly Lock gate = new();
        private long count;
        private double sumMs;

        public void Record(double ms)
        {
            lock(gate)
            {
                count++;
                sumMs += ms;
            }
        }

        public (long Count, double SumMs) Snapshot()
        {
            lock(gate)
            {
                return (count, sumMs);
            }
        }
    }
}
