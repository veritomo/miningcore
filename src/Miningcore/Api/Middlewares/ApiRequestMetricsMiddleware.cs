using System.Diagnostics;
using Miningcore.Notifications;

namespace Miningcore.Api.Middlewares;

/// <summary>
/// Records API request execution times
/// </summary>
public class ApiRequestMetricsMiddleware
{
    public ApiRequestMetricsMiddleware(RequestDelegate next, MetricsPublisher metrics)
    {
        this.next = next;
        this.metrics = metrics;
    }

    private readonly RequestDelegate next;
    private readonly MetricsPublisher metrics;

    public async Task Invoke(HttpContext context)
    {
        if(context.Request?.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase) == true)
        {
            var sw = Stopwatch.StartNew();

            try
            {
                await next.Invoke(context);
            }
            finally
            {
                var route = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "unmatched";
                metrics.RecordApiRequest(route, sw.Elapsed);
            }
        }
        else
        {
            await next.Invoke(context);
        }
    }
}
