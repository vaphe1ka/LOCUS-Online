using Locus.Server;
using Npgsql;
using System.Reflection;

// Release identity is available without DB, broker or worker configuration.
if (args is ["build-info"])
{
    var info=typeof(Database).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
    WorkerProcess.Write(new{schemaVersion=Database.SchemaVersion,targetFramework="net10.0",informationalVersion=info?.InformationalVersion??""});
    return 0;
}

if (args is ["blob-broker"])
{
    try { return await BlobBroker.RunAsync(); }
    catch(Exception) { Console.Error.WriteLine("Object broker stopped; inspect its private directory and storage configuration."); return 1; }
}
if (args.Length > 0 && args[0] == "blob-client")
{
    try { return await BrokerBlobStore.RunClientAsync(args[1..]); }
    catch(Exception) { Console.Error.WriteLine("Object broker client operation failed."); return 1; }
}

if (args.Length > 0 && args[0] == "privacy")
{
    try
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(2));
        return await AccountPrivacy.RunAsync(args[1..],timeout.Token);
    }
    catch(Exception) { Console.Error.WriteLine("Privacy operation failed."); return 1; }
}

if (args.Length > 0 && args[0] == "invitations")
{
    try
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        return await AccountInvitations.RunAsync(args[1..],timeout.Token);
    }
    catch(Exception) { Console.Error.WriteLine("Invitation operation failed."); return 1; }
}

if (args.Length > 0 && args[0] == "queues")
{
    try { return await QueueService.RunAsync(args[1..]); }
    catch (Exception) { Console.Error.WriteLine("Queue supervisor stopped; inspect database, labeled containers and private workspace. Reconcile only after confirming exclusive ownership."); return 1; }
}
if (args.Length > 0 && args[0] == "worker")
{
    try { return await WorkerProcess.RunAsync(args[1..], CancellationToken.None); }
    catch (Exception) { Console.Error.WriteLine("Worker execution or protocol failed."); return 1; }
}
if (args.Length > 0 && args[0] == "object")
{
    try { return await PackageStorage.ObjectCommandAsync(args[1..], CancellationToken.None); }
    catch (Exception) { Console.Error.WriteLine("Object operation failed."); return 1; }
}
if (args.Length > 0 && args[0] == "abort-replay-upload")
{
    try { return await ServerAttempts.AbortUploadAsync(args[1..], CancellationToken.None); }
    catch (Exception) { Console.Error.WriteLine("Replay upload reconciliation failed."); return 1; }
}
if (args.Length > 0 && args[0] == "replay-queue")
{
    try { return await ReplayVerification.RunAsync(args[1..], CancellationToken.None); }
    catch (Exception) { Console.Error.WriteLine("Replay verification operation failed."); return 1; }
}
if (args.Length > 0 && args[0] == "publication-queue")
{
    try { return await PublicationQueue.RunAsync(args[1..], CancellationToken.None); }
    catch (Exception) { Console.Error.WriteLine("Publication queue operation failed."); return 1; }
}
if (args.Length > 0 && args[0] == "publish-map")
{
    try { return await MapPublication.RunAsync(args[1..], CancellationToken.None); }
    catch (Exception) { Console.Error.WriteLine("Map publication failed."); return 1; }
}
if (args.Length > 0 && args[0] == "recalculate-scores")
{
    try
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(8));
        return await ScoreRecalculation.RunAsync(args[1..],timeout.Token);
    }
    catch(Exception) { Console.Error.WriteLine("Score recalculation failed; inspect generation and worker workspace before retry."); return 1; }
}
if (args.Length > 0 && args[0] == "moderation")
{
    try
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        return await ModerationAccess.RunAsync(args[1..],timeout.Token);
    }
    catch(Exception) { Console.Error.WriteLine("Moderation operation failed."); return 1; }
}
if (args.Length > 0 && args[0] == "ranking")
{
    try
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        return await RankPolicy.RunAsync(args[1..],timeout.Token);
    }
    catch (Exception) { Console.Error.WriteLine("Ranking operation failed or target ineligible."); return 1; }
}
if (args.Length == 1 && args[0] == "refresh-ranking")
{
    try
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await using var db = Database.Connect(Environment.GetEnvironmentVariable("ConnectionStrings__Locus"));
        await GlobalRanking.RefreshAsync(db,timeout.Token);
        Console.WriteLine("Global ranking snapshot refreshed.");
        return 0;
    }
    catch (Exception) { Console.Error.WriteLine("Global ranking refresh failed."); return 1; }
}
if (args.Length == 1 && args[0] == "migrate")
{
    try
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await using var db = Database.Connect(Environment.GetEnvironmentVariable("ConnectionStrings__Locus"));
        await Database.MigrateAsync(db, timeout.Token);
        Console.WriteLine("Database migration complete.");
        return 0;
    }
    catch (Exception) { Console.Error.WriteLine("Database migration failed."); return 1; }
}

if (args.Length > 0 && args[0] == "provision-player")
{
    if (args.Length != 3)
    {
        Console.Error.WriteLine("Usage: provision-player SUBJECT NAME");
        return 1;
    }
    try
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var db = Database.Connect(Environment.GetEnvironmentVariable("ConnectionStrings__Locus"));
        var id = await PlayerProvisioning.CreateAsync(db, Environment.GetEnvironmentVariable("Auth__Issuer"),
            args[1], args[2], timeout.Token);
        Console.WriteLine(id);
        return 0;
    }
    catch (ArgumentException) { Console.Error.WriteLine("Invalid player identity or name."); return 1; }
    catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.UniqueViolation)
    { Console.Error.WriteLine("Player name or identity already exists."); return 1; }
    catch (Exception) { Console.Error.WriteLine("Player provisioning failed."); return 1; }
}

var builder = WebApplication.CreateBuilder(args);
// Replace verbose raw-path/query request start/finish logs with a single
// structured, bounded route-template completion event.
builder.Logging.AddJsonConsole(options =>
{
    options.TimestampFormat = "O";
    options.UseUtcTimestamp = true;
});
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.AspNetCore.Routing.EndpointMiddleware", LogLevel.Warning);
if (string.IsNullOrEmpty(builder.Configuration["urls"]))
    builder.WebHost.UseUrls("http://127.0.0.1:5080");
ApiLimits.Configure(builder);
var serviceMode=new ServiceMode(builder.Configuration);
builder.Services.AddSingleton(serviceMode);
builder.Services.AddProblemDetails();
builder.Services.AddHttpContextAccessor();
PlayerAuth.Configure(builder);
builder.Services.AddSingleton<NpgsqlDataSource>(_ => Database.Connect(builder.Configuration.GetConnectionString("Locus")));
builder.Services.AddSingleton<IIngressBlobStore>(_=>BrokerBlobStore.OpenApi(builder.Configuration));
builder.Services.Configure<HostOptions>(options=>options.ShutdownTimeout=TimeSpan.FromMinutes(4));
await using var app = builder.Build();
// Resolve configuration immediately, not on the first public request.
var runtimeDb=app.Services.GetRequiredService<NpgsqlDataSource>();
var separatedDatabase=builder.Configuration.GetValue<bool>("Deployment:SeparatedDatabaseRoles");
if(separatedDatabase||builder.Configuration.GetValue<bool>("Deployment:RestrictedDatabase"))
{
    using var startup=new CancellationTokenSource(TimeSpan.FromSeconds(30));
    try
    {
        if(separatedDatabase)await Database.RequireSeparatedRuntimeAsync(runtimeDb,false,startup.Token);
        else await Database.RequireRestrictedRuntimeAsync(runtimeDb,startup.Token);
    }
    catch(Exception){Console.Error.WriteLine("Restricted database runtime check failed.");return 1;}
}
if(builder.Configuration.GetValue<bool>("Deployment:SeparatedObjectStore"))
{
    try
    {
        using var budget=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var store=app.Services.GetRequiredService<IIngressBlobStore>() as BrokerBlobStore
            ??throw new InvalidOperationException("Object broker required.");
        await store.CheckAsync(budget.Token);
    }
    catch(Exception){Console.Error.WriteLine("Separated object store configuration failed.");return 1;}
}
app.UseExceptionHandler();
app.UseRouting();
RequestTelemetry.Use(app);
app.Use(async (context, next) =>
{
    if (context.Request.Path.Equals("/api/v1/me", StringComparison.OrdinalIgnoreCase) ||
        context.Request.Path.Equals("/api/v1/me/", StringComparison.OrdinalIgnoreCase) ||
        context.Request.Path.StartsWithSegments("/api/v1/me/sets", StringComparison.OrdinalIgnoreCase) ||
        context.Request.Path.StartsWithSegments("/api/v1/map-publications", StringComparison.OrdinalIgnoreCase) ||
        context.Request.Path.StartsWithSegments("/api/v1/attempts", StringComparison.OrdinalIgnoreCase) ||
        context.Request.Path.StartsWithSegments("/api/v1/revisions", StringComparison.OrdinalIgnoreCase) ||
        context.Request.Path.StartsWithSegments("/api/v1/scores", StringComparison.OrdinalIgnoreCase) ||
        context.Request.Path.StartsWithSegments("/api/v1/moderation", StringComparison.OrdinalIgnoreCase) ||
        context.Request.Path.StartsWithSegments("/api/v1/reports", StringComparison.OrdinalIgnoreCase) ||
        context.Request.Path.StartsWithSegments("/api/v1/account", StringComparison.OrdinalIgnoreCase) ||
        context.Request.Path.StartsWithSegments("/api/v1/players", StringComparison.OrdinalIgnoreCase) ||
        context.Request.Path.StartsWithSegments("/api/v1/rankings", StringComparison.OrdinalIgnoreCase) ||
        context.Request.Path.StartsWithSegments("/api/v1/maps", StringComparison.OrdinalIgnoreCase))
        context.Response.Headers.CacheControl = "no-store";
    await next(context);
});
app.UseRateLimiter();
serviceMode.Use(app);
app.UseAuthentication();
app.UseAuthorization();
ReadApi.Map(app);
PlayerAuth.Map(app);
ModerationApi.Map(app);
CompetitionReview.Map(app);
SetModerationApi.Map(app);
ReportApi.Map(app);
AccountModeration.Map(app);
AccountInvitations.Map(app);
AccountPrivacy.Map(app);
OwnerLibraryApi.Map(app);
PublicationApi.Map(app);
AttemptApi.Map(app);
MapDelivery.Map(app);
await app.StartAsync();
ServiceNotify.Ready();
await app.WaitForShutdownAsync();
return 0;
