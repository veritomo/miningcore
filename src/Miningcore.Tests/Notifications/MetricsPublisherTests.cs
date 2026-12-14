using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
            recordedLongs.GetOrAdd(instrument.Name, _ => new()).Add((measurement, ToDict(tags))));
        listener.SetMeasurementEventCallback<double>((instrument, measurement, tags, _) =>
            recordedDoubles.GetOrAdd(instrument.Name, _ => new()).Add((measurement, ToDict(tags))));
        listener.SetMeasurementEventCallback<int>((instrument, measurement, tags, _) =>
            recordedInts.GetOrAdd(instrument.Name, _ => new()).Add((measurement, ToDict(tags))));

        listener.Start();

        publisher.RecordShare("btc-metrics-test", valid: true);
        publisher.RecordShare("btc-metrics-test", valid: false);
        publisher.RecordRpcRequest("btc-metrics-test", "getblocktemplate", TimeSpan.FromMilliseconds(12.5));
        publisher.RecordStratumRequest("btc-metrics-test", "mining.submit", TimeSpan.FromMilliseconds(2.25));
        publisher.RecordApiRequest("/api/pools", TimeSpan.FromMilliseconds(5.5));
        publisher.RecordConnections("btc-metrics-test", 42);
        publisher.RecordPoolHashrate("btc-metrics-test", 123456.5);

        listener.RecordObservableInstruments();

        Assert.Equal(2, recordedLongs["miningcore_shares_total"].Count);
        Assert.Single(recordedLongs["miningcore_valid_shares_total"]);
        Assert.Single(recordedLongs["miningcore_invalid_shares_total"]);
        Assert.Contains(recordedDoubles["miningcore_rpcrequest_execution_time"], x => Math.Abs(x.Value - 12.5) < 0.001);
        Assert.Contains(recordedDoubles["miningcore_stratum_request_execution_time"], x => Math.Abs(x.Value - 2.25) < 0.001);
        Assert.Contains(recordedDoubles["miningcore_api_request_execution_time"], x => Math.Abs(x.Value - 5.5) < 0.001);
        Assert.Contains(recordedInts["miningcore_pool_connections"], x => x.Value == 42 && Equals(x.Tags["pool"], "btc-metrics-test"));
        Assert.Contains(recordedDoubles["miningcore_pool_hashrate"], x => Math.Abs(x.Value - 123456.5) < 0.001 && Equals(x.Tags["pool"], "btc-metrics-test"));

        var prometheusText = publisher.RenderPrometheusText();
        Assert.Contains("# TYPE miningcore_pool_connections gauge\n", prometheusText);
        Assert.Contains("miningcore_pool_connections{pool=\"btc-metrics-test\"} 42\n", prometheusText);
        Assert.Contains("miningcore_pool_hashrate{pool=\"btc-metrics-test\"} 123456.5\n", prometheusText);
        Assert.Contains("miningcore_shares_total{pool=\"btc-metrics-test\"} 2\n", prometheusText);
        Assert.Contains("miningcore_valid_shares_total{pool=\"btc-metrics-test\"} 1\n", prometheusText);
        Assert.Contains("miningcore_invalid_shares_total{pool=\"btc-metrics-test\"} 1\n", prometheusText);
        Assert.Contains("miningcore_rpcrequest_execution_time_sum{pool=\"btc-metrics-test\",method=\"getblocktemplate\"} 12.5\n", prometheusText);
        Assert.Contains("miningcore_rpcrequest_execution_time_count{pool=\"btc-metrics-test\",method=\"getblocktemplate\"} 1\n", prometheusText);
        Assert.Contains("miningcore_stratum_request_execution_time_sum{pool=\"btc-metrics-test\",method=\"mining.submit\"} 2.25\n", prometheusText);
        Assert.Contains("miningcore_api_request_execution_time_sum{request=\"/api/pools\"} 5.5\n", prometheusText);
    }

    private static Dictionary<string, object?> ToDict(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var dict = new Dictionary<string, object?>();
        foreach(var tag in tags)
            dict[tag.Key] = tag.Value;
        return dict;
    }
}
