using Npgsql;

namespace Locus.Server;

// Raw binary ingress only. No archive parsing or worker execution in HTTP.
internal static class PublicationApi
{
    private const string Route = "/api/v1/map-publications/{requestId:guid}";

    internal static void Map(WebApplication app)
    {
        // Explicit private opt-in; read-only development remains unchanged.
        if (!app.Configuration.GetValue<bool>("Publication:HttpEnabled")) return;
        var store = FileBlobStore.Open(Environment.GetEnvironmentVariable("LOCUS_OBJECT_ROOT"));
        app.MapPut(Route, (Guid requestId, HttpContext http, CurrentPlayer player, NpgsqlDataSource db) =>
            UploadAsync(requestId, http, player, db, store)).RequireAuthorization(PlayerAuth.Policy);
        app.MapGet(Route, StatusAsync).RequireAuthorization(PlayerAuth.Policy);
    }

    private static Guid Owner(CurrentPlayer player) =>
        player.Value?.Id ?? throw new InvalidOperationException("Missing authorized player.");

    private static object View(PublicationQueue.Job job) => new
    {
        job.Id, job.RequestId, job.ArchiveSha256, job.ArchiveBytes, job.State, job.Runs, job.PublicationId, job.UploadRuns,
        job.HasPrecondition, job.ExpectedSetId, job.ExpectedBasePublicationId, job.FailureCode,job.RightsVersion
    };

    private static string Location(Guid request) => "/api/v1/map-publications/" + request.ToString("D");

    private static IResult Receipt(PublicationQueue.Job job) =>
        job.State is "uploading" or "retryable" or "queued" or "running"
            ? Results.Accepted(Location(job.RequestId), View(job)) : Results.Ok(View(job));

    private static async Task<IResult> StatusAsync(Guid requestId, CurrentPlayer player,
        NpgsqlDataSource db, CancellationToken ct)
    {
        var job = await PublicationQueue.FindAsync(db, Owner(player), requestId, ct);
        return job is null ? Results.NotFound() : Results.Ok(View(job));
    }

    private static bool ReadTarget(HttpRequest request, out PublicationQueue.Target? target)
    {
        target = null;
        // A new HTTP receipt must explicitly acknowledge the current
        // rights statement. Never infer consent from prior local records.
        if (!request.Query.TryGetValue("rights",out var rights)||rights.Count!=1||rights[0]!="1"||
            !request.Query.TryGetValue("base", out var bases) || bases.Count != 1) return false;
        if (bases[0] == "none")
        {
            if (request.Query.Count != 2) return false;
            target = new(null, null);
            return true;
        }
        if (request.Query.Count != 3 || !request.Query.TryGetValue("set", out var sets) || sets.Count != 1 ||
            !Guid.TryParseExact(bases[0], "D", out var basis) || basis == Guid.Empty ||
            !Guid.TryParseExact(sets[0], "D", out var set) || set == Guid.Empty) return false;
        target = new(set, basis);
        return true;
    }

    private static async Task<IResult> UploadAsync(Guid requestId, HttpContext http, CurrentPlayer player,
        NpgsqlDataSource db, FileBlobStore store)
    {
        if (requestId == Guid.Empty || !ReadTarget(http.Request, out var target) || target is null)
            return Results.BadRequest();
        var error = BinaryIngress.ReadReference(http, BlobReference.MaxBytes, out var expected);
        if (error != 0 || expected is null) return Results.StatusCode(error == 0 ? 503 : error);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        budget.CancelAfter(TimeSpan.FromMinutes(3));
        var token = budget.Token;
        // Keep ownership through the durable finalization, including errors.
        using var lease = store.TryLockIngress(exclusive: false);
        if (lease is null) return Results.StatusCode(503);
        PublicationQueue.Admission admission;
        try { admission = await PublicationQueue.ReserveUploadAsync(db, Owner(player), requestId, expected, target, token); }
        catch (PublicationQueue.RequestConflict) { return Results.Conflict(); }
        catch (PublicationQueue.CapacityExceeded) { return Results.StatusCode(429); }
        catch (UnauthorizedAccessException) { return Results.Forbid(); }

        // A retry with identical declared identity returns existing state
        // unless the prior writer closed as retryable; only one writer at a time.
        if (!admission.Created) return Receipt(admission.Job);

        var failure = await BinaryIngress.StoreAsync(store, http.Request.Body, expected, token);

        // Complete even after the client disconnects. If SQL is unavailable
        // the persistent uploading reservation blocks unsafe reuse until
        // the supervisor confirms that no writer holds the root. Never enqueue partial input.
        using var finish = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var job = await PublicationQueue.CompleteUploadAsync(db, admission.Job.Id, failure == 0, finish.Token);
        return failure == 0 ? Receipt(job) : Results.StatusCode(failure);
    }
}
