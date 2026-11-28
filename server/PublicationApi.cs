using Microsoft.AspNetCore.Http.Features;
using Npgsql;

namespace Locus.Server;

// Raw binary ingress only. No archive parsing or worker execution in HTTP.
internal static class PublicationApi
{
    private const string Route = "/api/v1/map-publications/{requestId:guid}";
    private const string HashHeader = "X-Content-SHA256";

    internal static void Map(WebApplication app)
    {
        // Explicit private opt-in; read-only development remains unchanged.
        if (!app.Configuration.GetValue<bool>("Publication:HttpEnabled")) return;
        IBlobStore store = FileBlobStore.Open(Environment.GetEnvironmentVariable("LOCUS_OBJECT_ROOT"));
        app.MapPut(Route, (Guid requestId, HttpContext http, CurrentPlayer player, NpgsqlDataSource db) =>
            UploadAsync(requestId, http, player, db, store)).RequireAuthorization(PlayerAuth.Policy);
        app.MapGet(Route, StatusAsync).RequireAuthorization(PlayerAuth.Policy);
    }

    private static Guid Owner(CurrentPlayer player) =>
        player.Value?.Id ?? throw new InvalidOperationException("Missing authorized player.");

    private static object View(PublicationQueue.Job job) => new
    {
        job.Id, job.RequestId, job.ArchiveSha256, job.ArchiveBytes, job.State, job.Runs, job.PublicationId
    };

    private static string Location(Guid request) => "/api/v1/map-publications/" + request.ToString("D");

    private static IResult Receipt(PublicationQueue.Job job) =>
        job.State is "uploading" or "queued" or "running"
            ? Results.Accepted(Location(job.RequestId), View(job)) : Results.Ok(View(job));

    private static async Task<IResult> StatusAsync(Guid requestId, CurrentPlayer player,
        NpgsqlDataSource db, CancellationToken ct)
    {
        var job = await PublicationQueue.FindAsync(db, Owner(player), requestId, ct);
        return job is null ? Results.NotFound() : Results.Ok(View(job));
    }

    private static async Task<IResult> UploadAsync(Guid requestId, HttpContext http, CurrentPlayer player,
        NpgsqlDataSource db, IBlobStore store)
    {
        var request = http.Request;
        if (requestId == Guid.Empty) return Results.BadRequest();
        if (!string.Equals(request.ContentType, "application/octet-stream", StringComparison.OrdinalIgnoreCase) ||
            request.Headers.ContainsKey("Content-Encoding"))
            return Results.StatusCode(415);
        if (request.ContentLength is not long length || request.Headers.ContainsKey("Transfer-Encoding"))
            return Results.StatusCode(411);
        if (length < 1) return Results.BadRequest();
        if (length > BlobReference.MaxBytes) return Results.StatusCode(413);
        if (!request.Headers.TryGetValue(HashHeader, out var hashes) || hashes.Count != 1 ||
            hashes[0] is not string hash)
            return Results.BadRequest();
        var digest = new WorkerContract.Digest(length, hash);
        BlobReference expected;
        try { expected = BlobReference.FromDigest(digest); }
        catch (ArgumentException) { return Results.BadRequest(); }

        // Set Kestrel's endpoint-specific size budget before reading any
        // bytes. Other endpoints retain their normal server limit.
        var limit = http.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (limit is null || limit.IsReadOnly) return Results.StatusCode(503);
        limit.MaxRequestBodySize = length;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        budget.CancelAfter(TimeSpan.FromMinutes(3));
        var token = budget.Token;
        PublicationQueue.Admission admission;
        try { admission = await PublicationQueue.ReserveUploadAsync(db, Owner(player), requestId, expected, token); }
        catch (PublicationQueue.RequestConflict) { return Results.Conflict(); }
        catch (PublicationQueue.CapacityExceeded) { return Results.StatusCode(429); }
        catch (UnauthorizedAccessException) { return Results.Forbid(); }

        // A retry with identical declared identity returns existing state;
        // it never starts another writer or overwrites a reservation.
        if (!admission.Created) return Receipt(admission.Job);

        int failure = 0;
        try { await store.PutAsync(request.Body, digest, token); }
        catch (BlobContentMismatchException) { failure = 400; }
        catch (BadHttpRequestException error) { failure = error.StatusCode; }
        catch (OperationCanceledException) { failure = 408; }
        catch (IOException) { failure = 503; }
        catch (UnauthorizedAccessException) { failure = 503; }

        // Complete even after the client disconnects. If SQL is unavailable
        // the persistent uploading reservation blocks unsafe reuse until
        // an offline operator reconciles it. Never enqueue partial input.
        using var finish = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var job = await PublicationQueue.CompleteUploadAsync(db, admission.Job.Id, failure == 0, finish.Token);
        return failure == 0 ? Receipt(job) : Results.StatusCode(failure);
    }
}
