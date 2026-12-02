namespace Locus.Server;

// Startup-selected read-only maintenance, not a database migration lock.
// Existing workers and trusted local CLI are not affected. Stop and drain
// them separately for offline backups or schema upgrades.
internal sealed class ServiceMode
{
    internal bool ReadOnly { get; }
    internal int RetryAfterSeconds { get; }
    internal string Name => ReadOnly ? "read-only" : "online";
    internal ServiceMode(IConfiguration config)
    {
        ReadOnly=config.GetValue<bool>("Maintenance:ReadOnly");
        RetryAfterSeconds=config.GetValue<int?>("Maintenance:RetryAfterSeconds")??120;
        if(RetryAfterSeconds is <1 or >3600)
            throw new InvalidOperationException("Invalid maintenance retry budget.");
    }
    internal void Use(WebApplication app)
    {
        app.MapGet("/api/v1/service",() => Results.Ok(new{
            mode=Name,retryAfterSeconds=ReadOnly?RetryAfterSeconds:0
        })).AllowAnonymous();
        app.Use(async (http,next)=>
        {
            if(http.Request.Path.StartsWithSegments("/api/v1",StringComparison.OrdinalIgnoreCase))
            {
                if(http.Request.Path.Equals("/api/v1/service",StringComparison.OrdinalIgnoreCase)||
                    http.Request.Path.Equals("/api/v1/service/",StringComparison.OrdinalIgnoreCase))
                    http.Response.Headers.CacheControl="no-store";
                // Reject all mutating methods, including future endpoints,
                // before authorization/database work or body admission.
                if(ReadOnly&&!HttpMethods.IsGet(http.Request.Method)&&
                    !HttpMethods.IsHead(http.Request.Method)&&!HttpMethods.IsOptions(http.Request.Method))
                {
                    http.Response.StatusCode=StatusCodes.Status503ServiceUnavailable;
                    http.Response.Headers.CacheControl="no-store";
                    http.Response.Headers.RetryAfter=RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    return;
                }
            }
            await next(http);
        });
    }
}
