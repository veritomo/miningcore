using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;

namespace Miningcore.Notifications;

public class MetricsPublisher : IDisposable
{
    public const string MeterName = "Miningcore";

    private readonly Meter meter = new(MeterName);
    private readonly Counter<long> shareCounter;
    private readonly Counter<long> validShareCounter;
    private readonly Counter<long> invalidShareCounter;
    private readonly Histogram<double> rpcRequestDuration;
    private readonly Histogram<double> stratumRequestDuration;
    private readonly Histogram<double> apiRequestDuration;
    private readonly ObservableGauge<int> poolConnectionsGauge;
    private readonly ObservableGauge<double> poolHashrateGauge;

    private readonly ConcurrentDictionary<string, int> poolConnections = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, double> poolHashrates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ShareCounts> shareCounts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Pool, string Method), DurationStats> rpcDurations = new();
    private readonly ConcurrentDictionary<(string Pool, string Method), DurationStats> stratumDurations = new();
    private readonly ConcurrentDictionary<string, DurationStats> apiDurations = new(StringComparer.Ordinal);

    public MetricsPublisher()
    {
        shareCounter = meter.CreateCounter<long>(
            "miningcore_shares_total",
            description: "Received shares per pool");

        validShareCounter = meter.CreateCounter<long>(
            "miningcore_valid_shares_total",
            description: "Valid received shares per pool");

        invalidShareCounter = meter.CreateCounter<long>(
            "miningcore_invalid_shares_total",
            description: "Invalid received shares per pool");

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

        poolConnectionsGauge = meter.CreateObservableGauge(
            "miningcore_pool_connections",
            ObservePoolConnections,
            description: "Number of connections per pool");

        poolHashrateGauge = meter.CreateObservableGauge(
            "miningcore_pool_hashrate",
            ObservePoolHashrates,
            description: "Hashrate per pool");
    }

    public void RecordShare(string poolId, bool valid)
    {
        var counts = shareCounts.GetOrAdd(poolId, static _ => new ShareCounts());
        counts.Increment(valid);

        var tag = new KeyValuePair<string, object?>("pool", poolId);
        shareCounter.Add(1, tag);

        if(valid)
            validShareCounter.Add(1, tag);
        else
            invalidShareCounter.Add(1, tag);
    }

    public void RecordRpcRequest(string poolId, string method, TimeSpan elapsed)
    {
        var ms = elapsed.TotalMilliseconds;
        rpcDurations.GetOrAdd((poolId, method), static _ => new DurationStats()).Record(ms);

        rpcRequestDuration.Record(ms,
            new KeyValuePair<string, object?>("pool", poolId),
            new KeyValuePair<string, object?>("method", method));
    }

    public void RecordStratumRequest(string poolId, string method, TimeSpan elapsed)
    {
        var ms = elapsed.TotalMilliseconds;
        stratumDurations.GetOrAdd((poolId, method), static _ => new DurationStats()).Record(ms);

        stratumRequestDuration.Record(ms,
            new KeyValuePair<string, object?>("pool", poolId),
            new KeyValuePair<string, object?>("method", method));
    }

    public void RecordApiRequest(string path, TimeSpan elapsed)
    {
        var ms = elapsed.TotalMilliseconds;
        apiDurations.GetOrAdd(path, static _ => new DurationStats()).Record(ms);

        apiRequestDuration.Record(ms,
            new KeyValuePair<string, object?>("request", path));
    }

    public void RecordConnections(string poolId, int count)
    {
        poolConnections[poolId] = count;
    }

    public void RecordPoolHashrate(string poolId, double hashrate)
    {
        poolHashrates[poolId] = hashrate;
    }

    public string RenderPrometheusText()
    {
        var sb = new StringBuilder(2048);

        WriteMetricHeader(sb, "miningcore_pool_connections", "gauge", "Number of connections per pool");
        foreach(var kv in poolConnections)
            WriteSingleLabelSample(sb, "miningcore_pool_connections", "pool", kv.Key, kv.Value.ToString(CultureInfo.InvariantCulture));

        WriteMetricHeader(sb, "miningcore_pool_hashrate", "gauge", "Hashrate per pool");
        foreach(var kv in poolHashrates)
            WriteSingleLabelSample(sb, "miningcore_pool_hashrate", "pool", kv.Key, kv.Value.ToString("G17", CultureInfo.InvariantCulture));

        WriteMetricHeader(sb, "miningcore_shares_total", "counter", "Received shares per pool");
        foreach(var kv in shareCounts)
            WriteSingleLabelSample(sb, "miningcore_shares_total", "pool", kv.Key, kv.Value.Total.ToString(CultureInfo.InvariantCulture));

        WriteMetricHeader(sb, "miningcore_valid_shares_total", "counter", "Valid received shares per pool");
        foreach(var kv in shareCounts)
            WriteSingleLabelSample(sb, "miningcore_valid_shares_total", "pool", kv.Key, kv.Value.Valid.ToString(CultureInfo.InvariantCulture));

        WriteMetricHeader(sb, "miningcore_invalid_shares_total", "counter", "Invalid received shares per pool");
        foreach(var kv in shareCounts)
            WriteSingleLabelSample(sb, "miningcore_invalid_shares_total", "pool", kv.Key, kv.Value.Invalid.ToString(CultureInfo.InvariantCulture));

        WriteDurationSummary(sb, "miningcore_rpcrequest_execution_time", "RPC request execution time ms", rpcDurations);
        WriteDurationSummary(sb, "miningcore_stratum_request_execution_time", "Stratum request execution time ms", stratumDurations);

        WriteMetricHeader(sb, "miningcore_api_request_execution_time", "summary", "API request execution time ms");
        foreach(var kv in apiDurations)
        {
            var (count, sumMs) = kv.Value.Snapshot();
            var label = EscapeLabelValue(kv.Key);
            sb.Append("miningcore_api_request_execution_time_sum{request=\"").Append(label).Append("\"} ")
                .Append(sumMs.ToString("G17", CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("miningcore_api_request_execution_time_count{request=\"").Append(label).Append("\"} ")
                .Append(count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        return sb.ToString();
    }

    public void Dispose()
    {
        meter.Dispose();
    }

    private IEnumerable<Measurement<int>> ObservePoolConnections()
    {
        foreach(var kv in poolConnections)
            yield return new Measurement<int>(kv.Value, new KeyValuePair<string, object?>("pool", kv.Key));
    }

    private IEnumerable<Measurement<double>> ObservePoolHashrates()
    {
        foreach(var kv in poolHashrates)
            yield return new Measurement<double>(kv.Value, new KeyValuePair<string, object?>("pool", kv.Key));
    }

    private static void WriteMetricHeader(StringBuilder sb, string name, string type, string help)
    {
        sb.Append("# HELP ").Append(name).Append(' ').Append(help).Append('\n');
        sb.Append("# TYPE ").Append(name).Append(' ').Append(type).Append('\n');
    }

    private static void WriteSingleLabelSample(StringBuilder sb, string name, string labelName, string labelValue, string value)
    {
        sb.Append(name).Append('{').Append(labelName).Append("=\"").Append(EscapeLabelValue(labelValue)).Append("\"} ").Append(value).Append('\n');
    }

    private static void WriteDurationSummary(
        StringBuilder sb,
        string name,
        string help,
        ConcurrentDictionary<(string Pool, string Method), DurationStats> map)
    {
        WriteMetricHeader(sb, name, "summary", help);
        foreach(var kv in map)
        {
            var (count, sumMs) = kv.Value.Snapshot();
            var pool = EscapeLabelValue(kv.Key.Pool);
            var method = EscapeLabelValue(kv.Key.Method);
            sb.Append(name).Append("_sum{pool=\"").Append(pool).Append("\",method=\"").Append(method).Append("\"} ")
                .Append(sumMs.ToString("G17", CultureInfo.InvariantCulture)).Append('\n');
            sb.Append(name).Append("_count{pool=\"").Append(pool).Append("\",method=\"").Append(method).Append("\"} ")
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

    private sealed class ShareCounts
    {
        private long total;
        private long valid;
        private long invalid;

        public long Total => Interlocked.Read(ref total);
        public long Valid => Interlocked.Read(ref valid);
        public long Invalid => Interlocked.Read(ref invalid);

        public void Increment(bool isValid)
        {
            Interlocked.Increment(ref total);
            if(isValid)
                Interlocked.Increment(ref valid);
            else
                Interlocked.Increment(ref invalid);
        }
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
