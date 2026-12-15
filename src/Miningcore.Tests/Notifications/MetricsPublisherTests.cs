using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Miningcore.Notifications;
using Xunit;

namespace Miningcore.Tests.Notifications;

public class MetricsPublisherTests : TestBase
{
    [Fact]
    public void Record_Methods_Emit_SystemDiagnosticsMetrics_And_Render_Prometheus_Text()
    {
        using var publisher = new MetricsPublisher();
        var recordedLongs = new ConcurrentDictionary<string, List<(long Value, Dictionary<string, object?> Tags)>>();
        var recordedDoubles = new ConcurrentDictionary<string, List<(double Value, Dictionary<string, object?> Tags)>>();
        var recordedInts = new ConcurrentDictionary<string, List<(int Value, Dictionary<string, object?> Tags)>>();

        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if(instrument.Meter.Name == MetricsPublisher.MeterName)
                meterListener.EnableMeasurementEvents(instrument);
        };

        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
            recordedLongs.GetOrAdd(instrument.Name, _ => []).Add((measurement, ToDict(tags))));
        listener.SetMeasurementEventCallback<double>((instrument, measurement, tags, _) =>
            recordedDoubles.GetOrAdd(instrument.Name, _ => []).Add((measurement, ToDict(tags))));
        listener.SetMeasurementEventCallback<int>((instrument, measurement, tags, _) =>
            recordedInts.GetOrAdd(instrument.Name, _ => []).Add((measurement, ToDict(tags))));

        listener.Start();

        publisher.RecordShare(valid: true);
        publisher.RecordShare(valid: false);
        publisher.RecordRpcRequest("getblocktemplate", TimeSpan.FromMilliseconds(12.5));
        publisher.RecordStratumRequest("mining.submit", TimeSpan.FromMilliseconds(2.25));
        publisher.RecordApiRequest("/api/v1/pool", TimeSpan.FromMilliseconds(5.5));
        publisher.RecordConnections(42);
        publisher.RecordPoolHashrate(123456.5);

        listener.RecordObservableInstruments();

        Assert.Equal(2, recordedLongs["miningcore_shares_total"].Count);
        Assert.Single(recordedLongs["miningcore_valid_shares_total"]);
        Assert.Single(recordedLongs["miningcore_invalid_shares_total"]);
        Assert.Contains(recordedDoubles["miningcore_rpcrequest_execution_time"], x => Math.Abs(x.Value - 12.5) < 0.001);
        Assert.Contains(recordedDoubles["miningcore_stratum_request_execution_time"], x => Math.Abs(x.Value - 2.25) < 0.001);
        Assert.Contains(recordedDoubles["miningcore_api_request_execution_time"], x => Math.Abs(x.Value - 5.5) < 0.001);
        Assert.Contains(recordedInts["miningcore_pool_connections"], x => x.Value == 42);
        Assert.Contains(recordedDoubles["miningcore_pool_hashrate"], x => Math.Abs(x.Value - 123456.5) < 0.001);

        var prometheusText = publisher.RenderPrometheusText();
        Assert.Contains("# TYPE miningcore_pool_connections gauge\n", prometheusText);
        Assert.Contains("miningcore_pool_connections 42\n", prometheusText);
        Assert.Contains("miningcore_pool_hashrate 123456.5\n", prometheusText);
        Assert.Contains("miningcore_shares_total 2\n", prometheusText);
        Assert.Contains("miningcore_valid_shares_total 1\n", prometheusText);
        Assert.Contains("miningcore_invalid_shares_total 1\n", prometheusText);
        Assert.Contains("miningcore_rpcrequest_execution_time_sum{method=\"getblocktemplate\"} 12.5\n", prometheusText);
        Assert.Contains("miningcore_rpcrequest_execution_time_count{method=\"getblocktemplate\"} 1\n", prometheusText);
        Assert.Contains("miningcore_stratum_request_execution_time_sum{method=\"mining.submit\"} 2.25\n", prometheusText);
        Assert.Contains("miningcore_api_request_execution_time_sum{request=\"/api/v1/pool\"} 5.5\n", prometheusText);
    }

    [Fact]
    public void Duration_Metrics_Cap_Cardinality_And_Record_JobBroadcast_And_BlockSubmit()
    {
        using var publisher = new MetricsPublisher();

        for(var i = 0; i < MetricsPublisher.MaxTrackedLabels + 30; i++)
            publisher.RecordStratumRequest($"custom.method.{i}", TimeSpan.FromMilliseconds(1));

        publisher.RecordJobBroadcast(TimeSpan.FromMilliseconds(4.25));
        publisher.RecordBlockSubmit(TimeSpan.FromMilliseconds(1.75));

        var text = publisher.RenderPrometheusText();

        Assert.Contains("method=\"custom.method.0\"", text);
        Assert.DoesNotContain($"method=\"custom.method.{MetricsPublisher.MaxTrackedLabels + 5}\"", text);
        Assert.Contains($"miningcore_stratum_request_execution_time_count{{method=\"{MetricsPublisher.OverflowLabel}\"}} 30\n", text);
        Assert.Contains("miningcore_job_broadcast_duration_ms_sum 4.25\n", text);
        Assert.Contains("miningcore_job_broadcast_duration_ms_count 1\n", text);
        Assert.Contains("miningcore_block_submit_duration_ms_sum 1.75\n", text);
        Assert.Contains("miningcore_block_submit_duration_ms_count 1\n", text);
    }

    private static Dictionary<string, object?> ToDict(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var dict = new Dictionary<string, object?>();
        foreach(var tag in tags)
            dict[tag.Key] = tag.Value;
        return dict;
    }
}
