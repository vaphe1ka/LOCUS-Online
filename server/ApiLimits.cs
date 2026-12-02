using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace Locus.Server;

// Bound work before token validation or a database connection. Fixed
// process-wide partitions avoid attacker-controlled IP/subject cardinality.
// Durable per-account upload/attempt quotas remain independent.
internal static class ApiLimits
{
    private static int Read(IConfiguration config,string key,int fallback,int min,int max)
    {
        var value=config.GetValue<int?>("Limits:"+key)??fallback;
        if(value<min||value>max)throw new InvalidOperationException("Invalid API resource limit.");
        return value;
    }

    private static bool Liveness(HttpContext context) =>
        HttpMethods.IsGet(context.Request.Method) &&
        string.Equals(context.Request.Path.Value,"/health/live",StringComparison.OrdinalIgnoreCase);

    internal static void Configure(WebApplicationBuilder builder)
    {
        var concurrency=Read(builder.Configuration,"ConcurrentRequests",64,1,512);
        var rate=Read(builder.Configuration,"RequestsPerSecond",512,1,8192);
        var burst=Read(builder.Configuration,"RequestBurst",1024,1,16384);
        var connections=Read(builder.Configuration,"Connections",128,1,1024);

        builder.WebHost.ConfigureKestrel(options=>
        {
            options.Limits.MaxConcurrentConnections=connections;
            options.Limits.MaxConcurrentUpgradedConnections=0;
            options.Limits.RequestHeadersTimeout=TimeSpan.FromSeconds(10);
            options.Limits.KeepAliveTimeout=TimeSpan.FromSeconds(30);
            options.Limits.MaxRequestHeadersTotalSize=32*1024;
            options.Limits.MaxRequestHeaderCount=64;
            // BinaryIngress raises this per request only after validating
            // exact content length and endpoint-specific payload limits.
            options.Limits.MaxRequestBodySize=64*1024;
            options.Limits.Http2.MaxStreamsPerConnection=32;
        });

        builder.Services.AddRateLimiter(options=>
        {
            var concurrent=PartitionedRateLimiter.Create<HttpContext,string>(context=>
                Liveness(context) ? RateLimitPartition.GetNoLimiter("live") :
                RateLimitPartition.GetConcurrencyLimiter("api",_=>new ConcurrencyLimiterOptions
                {
                    PermitLimit=concurrency,QueueLimit=0,QueueProcessingOrder=QueueProcessingOrder.OldestFirst
                }));
            var tokens=PartitionedRateLimiter.Create<HttpContext,string>(context=>
                Liveness(context) ? RateLimitPartition.GetNoLimiter("live") :
                RateLimitPartition.GetTokenBucketLimiter("api",_=>new TokenBucketRateLimiterOptions
                {
                    TokenLimit=burst,TokensPerPeriod=rate,ReplenishmentPeriod=TimeSpan.FromSeconds(1),
                    AutoReplenishment=true,QueueLimit=0,QueueProcessingOrder=QueueProcessingOrder.OldestFirst
                }));
            options.GlobalLimiter=PartitionedRateLimiter.CreateChained(concurrent,tokens);
            options.RejectionStatusCode=StatusCodes.Status429TooManyRequests;
            options.OnRejected=(context,_)=>
            {
                context.HttpContext.Response.Headers.RetryAfter="1";
                context.HttpContext.Response.Headers.CacheControl="no-store";
                return ValueTask.CompletedTask;
            };
        });
    }
}
