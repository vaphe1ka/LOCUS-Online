using System.Globalization;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace Locus.Server;

// No database, worker or public network endpoints. The only write operation
// is the existing immutable content-addressed store PutAsync.
internal static class BlobBroker
{
    internal static async Task<int> RunAsync()
    {
        var phase="configuration";
        try { return await ServeAsync(p=>phase=p); }
        catch(Exception e)
        {
            // Fixed phases and exception class only: never print host paths,
            // request bodies, connection strings or configuration values.
            Console.Error.WriteLine($"Object broker failure: {phase}; {e.GetType().Name}; 0x{e.HResult:x8}");
            // Method identities are useful for runtime diagnostics without
            // logging exception messages or source paths.
            foreach(var frame in new System.Diagnostics.StackTrace(e,false).GetFrames().Take(8))
            {
                var method=frame.GetMethod();
                Console.Error.WriteLine($"  {method?.DeclaringType?.FullName}.{method?.Name}");
            }
            return 1;
        }
    }

    private static async Task<int> ServeAsync(Action<string> phase)
    {
        if(!OperatingSystem.IsLinux())throw new PlatformNotSupportedException();
        var group=LinuxPrivateFiles.SharedObjectGid()??throw new IOException("Shared object group required.");
        var owner=LinuxPrivateFiles.EffectiveUid();
        var store=FileBlobStore.Open(Environment.GetEnvironmentVariable("LOCUS_OBJECT_ROOT"));
        phase("object-root");
        var identity=LinuxPrivateFiles.RequireSharedDirectory(store.Root,owner,group,false);
        // Existing shards must still be private after migration to the
        // group-readable root. This is bounded by the 256 shard names.
        foreach(var entry in Directory.EnumerateFileSystemEntries(store.Root).Take(258))
        {
            var name=Path.GetFileName(entry);
            if(name!=".allocation"&&(name.Length!=2||name.Any(c=>c is not (>= '0' and <= '9' or >= 'a' and <= 'f'))))
                throw new IOException("Unexpected shared object root entry.");
            LinuxPrivateFiles.RequirePrivateDirectory(entry);
        }
        phase("socket-directory");
        var socket=BrokerBlobStore.SocketPath(Environment.GetEnvironmentVariable("LOCUS_OBJECT_BROKER_SOCKET"));
        var directory=Path.GetDirectoryName(socket)!;
        store.RequireSeparate(directory);
        using var ownership=LinuxPrivateFiles.TryLockSharedDirectory(directory,owner,group,false,true,true)
            ??throw new IOException("Object broker already active.");
        LinuxPrivateFiles.RemoveStaleBrokerSocket(socket,owner,group);

        phase("host-build");
        // Empty builder avoids external environment/JSON providers and
        // does not mutate the host configuration after construction.
        var builder=WebApplication.CreateEmptyBuilder(new WebApplicationOptions
        {
            Args=Array.Empty<string>(),
            ApplicationName=typeof(BlobBroker).Assembly.GetName().Name!,
            EnvironmentName=Environments.Production,
            ContentRootPath=AppContext.BaseDirectory
        });
        phase("host-services");
        builder.WebHost.UseKestrelCore();
        builder.Services.AddRouting();
        builder.Services.AddLogging();
        phase("host-limits");
        builder.Configuration["Limits:ConcurrentRequests"]="16";
        builder.Configuration["Limits:Connections"]="32";
        ApiLimits.Configure(builder);
        phase("host-listener");
        builder.WebHost.ConfigureKestrel(options=>
        {
            // Explicit empty endpoint configuration, even if a Kestrel
            // configuration loader was registered by the default builder.
            options.Configure(new ConfigurationBuilder().Build(),reloadOnChange:false);
            options.ListenUnixSocket(socket,listen=>listen.Protocols=HttpProtocols.Http1);
        });
        builder.Services.Configure<HostOptions>(options=>options.ShutdownTimeout=TimeSpan.FromMinutes(4));
        phase("host-finalize");
        await using var app=builder.Build();
        app.UseRouting();
        app.UseRateLimiter();
        app.Use(async (http,next)=>
        {
            http.Response.Headers.CacheControl="no-store";
            if(!http.Request.Headers.TryGetValue(BrokerBlobStore.RootHeader,out var root)||
                root.Count!=1||root[0]!=identity||
                LinuxPrivateFiles.RequireSharedDirectory(store.Root,owner,group,false)!=identity)
            {http.Response.StatusCode=409;return;}
            await next(http);
        });
        app.MapGet("/health",()=>Results.NoContent());
        app.MapPut("/blobs/{digest}",async Task<IResult> (string digest,HttpContext http)=>
        {
            var error=BinaryIngress.ReadReference(http,BlobReference.MaxBytes,out var reference);
            if(error!=0||reference is null)return Results.StatusCode(error==0?400:error);
            if(reference.Sha256!=digest)return Results.BadRequest();
            using var budget=CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
            budget.CancelAfter(TimeSpan.FromMinutes(3));
            error=await BinaryIngress.StoreAsync(store,http.Request.Body,reference,budget.Token);
            return error==0?Results.NoContent():Results.StatusCode(error);
        });
        app.MapGet("/blobs/{digest}",async (string digest,HttpContext http)=>
        {
            if(http.Request.Query.Count!=1||!http.Request.Query.TryGetValue("bytes",out var values)||
                values.Count!=1||!long.TryParse(values[0],NumberStyles.None,CultureInfo.InvariantCulture,out var bytes))
            {http.Response.StatusCode=400;return;}
            BlobReference reference;
            try { reference=BlobReference.FromDigest(new(bytes,digest)); }
            catch(ArgumentException){http.Response.StatusCode=400;return;}
            using var budget=CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
            budget.CancelAfter(TimeSpan.FromMinutes(3));
            try
            {
                await using var stream=await store.OpenVerifiedAsync(new(reference.Bytes,reference.Sha256),budget.Token);
                http.Response.ContentType="application/octet-stream";
                http.Response.ContentLength=reference.Bytes;
                await stream.CopyToAsync(http.Response.Body,65536,budget.Token);
            }
            catch(Exception e) when(e is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                if(http.Response.HasStarted)http.Abort();
                else {http.Response.ContentLength=null;http.Response.StatusCode=503;}
            }
        });
        try
        {
            phase("listener-start");
            await app.StartAsync();
            // The one Unix listener is the entire deployment contract.
            // Never consider a host with any extra bound address ready.
            var addresses=app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
                .Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()?.Addresses;
            if(addresses is null||addresses.Count!=1||addresses.Single()!="http://unix:"+socket)
                throw new IOException("Unexpected broker listener.");
            phase("socket-mode");
            LinuxPrivateFiles.ConfigureBrokerSocket(socket,owner,group);
            phase("service-notify");
            ServiceNotify.Ready();
            WorkerProcess.Write(new{state="broker-ready"});
            phase("serving");
            await app.WaitForShutdownAsync();
            return 0;
        }
        finally
        {
            await app.StopAsync();
            LinuxPrivateFiles.RemoveStaleBrokerSocket(socket,owner,group);
        }
    }
}
