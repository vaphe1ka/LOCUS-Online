using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;

namespace Locus.Server;

// Local Unix HTTP transport. The API can stream immutable puts/reads but
// cannot traverse private shards, mutate committed objects or use Docker.
// Its kernel flock is independent of the broker's process/connection.
internal sealed class BrokerBlobStore : IIngressBlobStore, IDisposable
{
    private readonly string root;
    private readonly uint owner,group;
    private readonly string identity;
    private readonly HttpClient http;
    internal const string RootHeader="X-Locus-Store-Root";

    internal static string SocketPath(string? configured)
    {
        if(!OperatingSystem.IsLinux()||configured is null||!Path.IsPathFullyQualified(configured)||
            Path.GetFileName(configured)!="blob.sock"||System.Text.Encoding.UTF8.GetByteCount(configured)>100||
            Path.GetFullPath(configured)!=configured)
            throw new IOException("Expected an absolute local blob.sock path.");
        var parent=WorkerContainer.SafePath(Path.GetDirectoryName(configured)!,true);
        return Path.Combine(parent,"blob.sock");
    }

    internal static IIngressBlobStore OpenApi(IConfiguration configuration)
    {
        var socket=Environment.GetEnvironmentVariable("LOCUS_OBJECT_BROKER_SOCKET");
        if(socket is not null)return Open();
        if(configuration.GetValue<bool>("Deployment:SeparatedObjectStore"))
            throw new IOException("Separated object store requires the local broker.");
        if(LinuxPrivateFiles.SharedObjectGid() is not null)
            throw new IOException("HTTP must use the broker for a shared storage root.");
        return FileBlobStore.Open(Environment.GetEnvironmentVariable("LOCUS_OBJECT_ROOT"));
    }

    private static BrokerBlobStore Open()
    {
        if(!OperatingSystem.IsLinux())throw new PlatformNotSupportedException();
        var root=WorkerContainer.SafePath(Environment.GetEnvironmentVariable("LOCUS_OBJECT_ROOT")??"",true);
        var owner=LinuxPrivateFiles.ParseNonRootId(Environment.GetEnvironmentVariable("LOCUS_OBJECT_OWNER_UID"));
        var group=LinuxPrivateFiles.SharedObjectGid()??throw new IOException("Shared object group required.");
        LinuxPrivateFiles.RequireApiDaemonIsolation(owner);
        var socket=SocketPath(Environment.GetEnvironmentVariable("LOCUS_OBJECT_BROKER_SOCKET"));
        return new(root,owner,group,socket);
    }

    private BrokerBlobStore(string root,uint owner,uint group,string socket)
    {
        this.root=root;this.owner=owner;this.group=group;
        identity=LinuxPrivateFiles.RequireSharedDirectory(root,owner,group,true);
        void ValidateSocket()
        {
            _=LinuxPrivateFiles.RequireSharedDirectory(Path.GetDirectoryName(socket)!,owner,group,true,true);
            LinuxPrivateFiles.RequireBrokerSocket(socket,owner,group);
        }
        ValidateSocket();
        var handler=new SocketsHttpHandler
        {
            UseProxy=false,AllowAutoRedirect=false,UseCookies=false,
            MaxConnectionsPerServer=16,PooledConnectionLifetime=TimeSpan.FromMinutes(1),
            ConnectTimeout=TimeSpan.FromSeconds(5),
            ConnectCallback=async (_,ct)=>
            {
                ValidateSocket();
                var connection=new Socket(AddressFamily.Unix,SocketType.Stream,ProtocolType.Unspecified);
                try
                {
                    await connection.ConnectAsync(new UnixDomainSocketEndPoint(socket),ct);
                    return new NetworkStream(connection,ownsSocket:true);
                }
                catch { connection.Dispose();throw; }
            }
        };
        http=new HttpClient(handler){BaseAddress=new Uri("http://localhost"),Timeout=Timeout.InfiniteTimeSpan};
        http.DefaultRequestHeaders.Add(RootHeader,identity);
    }

    public IDisposable? TryLockIngress(bool exclusive)
    {
        if(exclusive)throw new UnauthorizedAccessException("HTTP cannot perform storage maintenance.");
        if(LinuxPrivateFiles.RequireSharedDirectory(root,owner,group,true)!=identity)
            throw new IOException("Object root changed; restart services.");
        return LinuxPrivateFiles.TryLockSharedDirectory(root,owner,group,true,false);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
    {
        try { return await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct); }
        catch(HttpRequestException e){throw new IOException("Object broker unavailable.",e);}
    }

    internal async Task CheckAsync(CancellationToken ct)
    {
        using var request=new HttpRequestMessage(HttpMethod.Get,"/health");
        using var reply=await SendAsync(request,ct);
        if(reply.StatusCode!=HttpStatusCode.NoContent)throw new IOException("Broker not ready.");
    }

    // Do not dispose the caller's input stream.
    private sealed class UploadContent(Stream source,long length):HttpContent
    {
        protected override bool TryComputeLength(out long size){size=length;return true;}
        protected override Task SerializeToStreamAsync(Stream stream,TransportContext? context)=>
            source.CopyToAsync(stream,65536);
        protected override Task SerializeToStreamAsync(Stream stream,TransportContext? context,CancellationToken ct)=>
            source.CopyToAsync(stream,65536,ct);
    }

    public async Task<BlobReference> PutAsync(Stream source,WorkerContract.Digest expected,CancellationToken ct)
    {
        var reference=BlobReference.FromDigest(expected);
        using var request=new HttpRequestMessage(HttpMethod.Put,"/blobs/"+reference.Sha256);
        request.Content=new UploadContent(source,reference.Bytes);
        request.Content.Headers.ContentType=new MediaTypeHeaderValue("application/octet-stream");
        request.Content.Headers.ContentLength=reference.Bytes;
        request.Headers.Add("X-Content-SHA256",reference.Sha256);
        using var reply=await SendAsync(request,ct);
        if(reply.StatusCode==HttpStatusCode.BadRequest)throw new BlobContentMismatchException();
        if(reply.StatusCode!=HttpStatusCode.NoContent)throw new IOException("Object broker refused upload.");
        return reference;
    }

    public async Task<Stream> OpenVerifiedAsync(WorkerContract.Digest expected,CancellationToken ct)
    {
        var reference=BlobReference.FromDigest(expected);
        using var request=new HttpRequestMessage(HttpMethod.Get,
            "/blobs/"+reference.Sha256+"?bytes="+reference.Bytes.ToString(CultureInfo.InvariantCulture));
        var reply=await SendAsync(request,ct);
        try
        {
            if(reply.StatusCode!=HttpStatusCode.OK||reply.Content.Headers.ContentLength!=reference.Bytes||
                reply.Content.Headers.ContentType?.MediaType!="application/octet-stream")
                throw new IOException("Object broker refused verified read.");
            return new ResponseStream(await reply.Content.ReadAsStreamAsync(ct),reply);
        }
        catch { reply.Dispose();throw; }
    }

    private sealed class ResponseStream(Stream source,HttpResponseMessage response):Stream
    {
        public override bool CanRead=>true;
        public override bool CanSeek=>false;
        public override bool CanWrite=>false;
        public override long Length=>throw new NotSupportedException();
        public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
        public override void Flush()=>throw new NotSupportedException();
        public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();
        public override void SetLength(long value)=>throw new NotSupportedException();
        public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
        public override int Read(byte[] buffer,int offset,int count)=>source.Read(buffer,offset,count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken ct=default)=>source.ReadAsync(buffer,ct);
        public override Task<int> ReadAsync(byte[] buffer,int offset,int count,CancellationToken ct)=>source.ReadAsync(buffer,offset,count,ct);
        protected override void Dispose(bool disposing)
        {
            if(disposing)response.Dispose();
            base.Dispose(disposing);
        }
        public override ValueTask DisposeAsync(){Dispose();return ValueTask.CompletedTask;}
    }

    public void Dispose()=>http.Dispose();

    // Diagnostic exercises the same client and root lease as HTTP.
    internal static async Task<int> RunClientAsync(string[] args)
    {
        using var client=Open();
        using var budget=new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct=budget.Token;
        if(args is ["check"])
        {
            await client.CheckAsync(ct);
            WorkerProcess.Write(new{state="ready"});
            return 0;
        }
        if(args is ["put",var path,var hash,var bytes])
        {
            using var lease=client.TryLockIngress(false)??throw new IOException("Object store busy.");
            var reference=await PackageStorage.PutFileAsync(client,WorkerContainer.SafePath(path,false),
                new(long.Parse(bytes,NumberStyles.None,CultureInfo.InvariantCulture),hash),ct);
            WorkerProcess.Write(reference);
            return 0;
        }
        if(args is ["verify",var digest,var size])
        {
            var reference=BlobReference.FromDigest(new(long.Parse(size,NumberStyles.None,CultureInfo.InvariantCulture),digest));
            await using var stream=await client.OpenVerifiedAsync(new(reference.Bytes,reference.Sha256),ct);
            using var sha256=System.Security.Cryptography.SHA256.Create();
            var actual=Convert.ToHexStringLower(await sha256.ComputeHashAsync(stream,ct));
            if(actual!=reference.Sha256)throw new IOException("Broker read digest mismatch.");
            WorkerProcess.Write(reference);
            return 0;
        }
        throw new ArgumentException("Usage: blob-client check|put FILE SHA256 BYTES|verify SHA256 BYTES");
    }
}
