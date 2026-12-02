using System.Diagnostics;
using Microsoft.AspNetCore.Routing;

namespace Locus.Server;

// Stable, low-cardinality route templates only. Never log client URLs,
// query strings, headers, request bodies, tokens or exception messages
// in the request completion event. ASP.NET's built-in metrics remain
// available to a local diagnostics consumer without another request timer.
internal static class RequestTelemetry
{
    private static readonly Action<ILogger,string,string,int,double,string,bool,Exception?> Completed =
        LoggerMessage.Define<string,string,int,double,string,bool>(
            LogLevel.Information, new EventId(1000,"RequestCompleted"),
            "HTTP {Method} {Route} {StatusCode} in {ElapsedMs} ms ({RequestId}, cancelled={Cancelled})");

    private static string Method(string value) => value switch
    {
        "GET" or "HEAD" or "POST" or "PUT" or "PATCH" or "DELETE" or "OPTIONS" => value,
        _ => "OTHER"
    };

    internal static void Use(WebApplication app)
    {
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Locus.Http");
        app.Use(async (context, next) =>
        {
            if (!logger.IsEnabled(LogLevel.Information))
            {
                await next(context);
                return;
            }
            var started = Stopwatch.GetTimestamp();
            var route = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "(unmatched)";
            var failed = false;
            try { await next(context); }
            catch { failed = true; throw; }
            finally
            {
                var status = failed && !context.Response.HasStarted ? 500 : context.Response.StatusCode;
                Completed(logger, Method(context.Request.Method), route, status,
                    Stopwatch.GetElapsedTime(started).TotalMilliseconds, context.TraceIdentifier,
                    context.RequestAborted.IsCancellationRequested, null);
            }
        });
    }
}
