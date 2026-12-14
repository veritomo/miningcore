using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Miningcore.Extensions;

namespace Miningcore.Api.Middlewares;

public class IPAccessWhitelistMiddleware
{
    public IPAccessWhitelistMiddleware(
        RequestDelegate next,
        string[] locations,
        IPAddress[] whitelist,
        bool gpdrCompliantLogging,
        ILogger<IPAccessWhitelistMiddleware> logger)
    {
        this.whitelist = whitelist;
        this.next = next;
        this.locations = locations;
        this.gpdrCompliantLogging = gpdrCompliantLogging;
        this.logger = logger;
    }

    private readonly RequestDelegate next;
    private readonly ILogger<IPAccessWhitelistMiddleware> logger;
    private readonly IPAddress[] whitelist;
    private readonly string[] locations;
    private readonly bool gpdrCompliantLogging;

    public async Task Invoke(HttpContext context)
    {
        if(locations.Any(x => context.Request.Path.Value?.StartsWith(x) == true))
        {
            var remoteAddress = context.Connection.RemoteIpAddress;
            if(remoteAddress == null || !whitelist.Any(x => x.Equals(remoteAddress)))
            {
                logger.LogInformation("Unauthorized request attempt to {Path} from {RemoteAddress}",
                    context.Request.Path.Value, remoteAddress?.CensorOrReturn(gpdrCompliantLogging));

                context.Response.StatusCode = (int) HttpStatusCode.Forbidden;
                await context.Response.WriteAsync("You are not in my access list. Good Bye.\n");
                return;
            }
        }

        await next.Invoke(context);
    }
}
