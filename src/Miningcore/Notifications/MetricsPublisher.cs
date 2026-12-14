using Prometheus;

namespace Miningcore.Notifications;

public class MetricsPublisher
{
    private readonly Gauge poolConnectionsGauge = Metrics.CreateGauge(
        "miningcore_pool_connections", "Number of connections per pool", new GaugeConfiguration { LabelNames = new[] { "pool" } });

    private readonly Gauge poolHashrateGauge = Metrics.CreateGauge(
        "miningcore_pool_hashrate", "Hashrate per pool", new GaugeConfiguration { LabelNames = new[] { "pool" } });

    private readonly Counter shareCounter = Metrics.CreateCounter(
        "miningcore_shares_total", "Received shares per pool", new CounterConfiguration { LabelNames = new[] { "pool" } });

    private readonly Counter validShareCounter = Metrics.CreateCounter(
        "miningcore_valid_shares_total", "Valid received shares per pool", new CounterConfiguration { LabelNames = new[] { "pool" } });

    private readonly Counter invalidShareCounter = Metrics.CreateCounter(
        "miningcore_invalid_shares_total", "Invalid received shares per pool", new CounterConfiguration { LabelNames = new[] { "pool" } });

    private readonly Summary rpcRequestDurationSummary = Metrics.CreateSummary(
        "miningcore_rpcrequest_execution_time", "RPC request execution time ms", new SummaryConfiguration { LabelNames = new[] { "pool", "method" } });

    private readonly Summary stratumRequestDurationSummary = Metrics.CreateSummary(
        "miningcore_stratum_request_execution_time", "Stratum request execution time ms", new SummaryConfiguration { LabelNames = new[] { "pool", "method" } });

    private readonly Summary apiRequestDurationSummary = Metrics.CreateSummary(
        "miningcore_api_request_execution_time", "API request execution time ms", new SummaryConfiguration { LabelNames = new[] { "request" } });

    public void RecordShare(string poolId, bool valid)
    {
        shareCounter.WithLabels(poolId).Inc();

        if(valid)
            validShareCounter.WithLabels(poolId).Inc();
        else
            invalidShareCounter.WithLabels(poolId).Inc();
    }

    public void RecordRpcRequest(string poolId, string method, TimeSpan elapsed)
    {
        rpcRequestDurationSummary.WithLabels(poolId, method).Observe(elapsed.TotalMilliseconds);
    }

    public void RecordStratumRequest(string poolId, string method, TimeSpan elapsed)
    {
        stratumRequestDurationSummary.WithLabels(poolId, method).Observe(elapsed.TotalMilliseconds);
    }

    public void RecordApiRequest(string path, TimeSpan elapsed)
    {
        apiRequestDurationSummary.WithLabels(path).Observe(elapsed.TotalMilliseconds);
    }

    public void RecordConnections(string poolId, int count)
    {
        poolConnectionsGauge.WithLabels(poolId).Set(count);
    }

    public void RecordPoolHashrate(string poolId, double hashrate)
    {
        poolHashrateGauge.WithLabels(poolId).Set(hashrate);
    }
}
