using System.Text.Json;
using Npgsql;

namespace Locus.Server;

internal static class AttemptApi
{
    private const string Route = "/api/v1/attempts/{requestId:guid}";

    internal static void Map(WebApplication app)
    {
        if (!app.Configuration.GetValue<bool>("Attempts:HttpEnabled")) return;
        IBlobStore store = FileBlobStore.Open(Environment.GetEnvironmentVariable("LOCUS_OBJECT_ROOT"));
        app.MapPut(Route, IssueAsync).RequireAuthorization(PlayerAuth.Policy);
        app.MapGet(Route, StatusAsync).RequireAuthorization(PlayerAuth.Policy);
        app.MapPut(Route + "/abandon", AbandonAsync).RequireAuthorization(PlayerAuth.Policy);
        app.MapGet(Route + "/score", ScoreAsync).RequireAuthorization(PlayerAuth.Policy);
        app.MapGet("/api/v1/attempts/history", HistoryAsync).RequireAuthorization(PlayerAuth.Policy);
        app.MapPut(Route + "/replay", (Guid requestId, HttpContext http, CurrentPlayer player, NpgsqlDataSource db) =>
            ReplayAsync(requestId, http, player, db, store)).RequireAuthorization(PlayerAuth.Policy);
    }

    private static Guid Owner(CurrentPlayer player) =>
        player.Value?.Id ?? throw new InvalidOperationException("Missing authorized player.");
    private static string Location(Guid request) => "/api/v1/attempts/" + request.ToString("D");

    private static async Task<IResult> StatusAsync(Guid requestId, CurrentPlayer player,
        NpgsqlDataSource db, CancellationToken ct)
    {
        var attempt = await ServerAttempts.FindAsync(db, Owner(player), requestId, ct);
        return attempt is null ? Results.NotFound() : Results.Ok(attempt);
    }

    private static async Task<IResult> ScoreAsync(Guid requestId, CurrentPlayer player,
        NpgsqlDataSource db, CancellationToken ct)
    {
        var score = await ReplayVerification.FindScoreAsync(db, Owner(player), requestId, ct);
        return score is null ? Results.NotFound() : Results.Ok(score);
    }

    private static Task<IResult> HistoryAsync(CurrentPlayer player, NpgsqlDataSource db,
        Guid? after, int? limit, CancellationToken ct) =>
        ScoreHistory.ListAsync(db, Owner(player), after, limit, ct);

    private static async Task<IResult> IssueAsync(Guid requestId, HttpContext http,
        CurrentPlayer player, NpgsqlDataSource db)
    {
        if (requestId == Guid.Empty) return Results.BadRequest();
        var error = BinaryIngress.SetBodyLimit(http, 1024, "application/json", out _);
        if (error != 0) return Results.StatusCode(error);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        budget.CancelAfter(TimeSpan.FromSeconds(15));
        var token = budget.Token;
        Guid revision;
        int rate;
        uint flags;
        try
        {
            using var doc = await JsonDocument.ParseAsync(http.Request.Body,
                new JsonDocumentOptions { MaxDepth = 4 }, token);
            var root = doc.RootElement;
            WorkerContract.Shape(root, "revisionId", "ratePercent", "modFlags");
            if (!root.GetProperty("revisionId").TryGetGuid(out revision) ||
                !root.GetProperty("ratePercent").TryGetInt32(out rate) ||
                !root.GetProperty("modFlags").TryGetUInt32(out flags) ||
                revision == Guid.Empty || !WorkerContract.ValidScoreSettings(rate, flags, 0))
                return Results.BadRequest();
        }
        catch (JsonException) { return Results.BadRequest(); }
        catch (InvalidOperationException) { return Results.BadRequest(); }
        catch (FormatException) { return Results.BadRequest(); }
        catch (BadHttpRequestException e) { return Results.StatusCode(e.StatusCode); }
        catch (OperationCanceledException) { return Results.StatusCode(408); }

        try
        {
            var issued = await ServerAttempts.IssueAsync(db, Owner(player), requestId, revision, rate, flags, token);
            return issued.Created ? Results.Created(Location(requestId), issued.Attempt) : Results.Ok(issued.Attempt);
        }
        catch (ServerAttempts.Missing) { return Results.NotFound(); }
        catch (ServerAttempts.Conflict) { return Results.Conflict(); }
        catch (ServerAttempts.Capacity) { return Results.StatusCode(429); }
        catch (UnauthorizedAccessException) { return Results.Forbid(); }
    }

    private static async Task<IResult> AbandonAsync(Guid requestId, HttpContext http,
        CurrentPlayer player, NpgsqlDataSource db)
    {
        if (requestId == Guid.Empty) return Results.BadRequest();
        var error = BinaryIngress.SetBodyLimit(http, 1024, "application/json", out _);
        if (error != 0) return Results.StatusCode(error);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        budget.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var doc = await JsonDocument.ParseAsync(http.Request.Body,
                new JsonDocumentOptions { MaxDepth = 2 }, budget.Token);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                doc.RootElement.EnumerateObject().Any()) return Results.BadRequest();
            return Results.Ok(await ServerAttempts.AbandonAsync(db, Owner(player), requestId, budget.Token));
        }
        catch (JsonException) { return Results.BadRequest(); }
        catch (BadHttpRequestException e) { return Results.StatusCode(e.StatusCode); }
        catch (OperationCanceledException) { return Results.StatusCode(408); }
        catch (ServerAttempts.Missing) { return Results.NotFound(); }
        catch (ServerAttempts.Conflict) { return Results.Conflict(); }
        catch (UnauthorizedAccessException) { return Results.Forbid(); }
    }

    private static IResult ReplayReceipt(ServerAttempts.Attempt attempt) =>
        attempt.State is "uploading" or "queued" or "running"
            ? Results.Accepted(Location(attempt.RequestId), attempt) : Results.Ok(attempt);

    private static async Task<IResult> ReplayAsync(Guid requestId, HttpContext http, CurrentPlayer player,
        NpgsqlDataSource db, IBlobStore store)
    {
        if (requestId == Guid.Empty) return Results.BadRequest();
        var error = BinaryIngress.ReadReference(http, ServerAttempts.MaxReplayBytes, out var blob);
        if (error != 0 || blob is null) return Results.StatusCode(error == 0 ? 503 : error);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        budget.CancelAfter(TimeSpan.FromMinutes(3));
        var token = budget.Token;
        var owner = Owner(player);
        ServerAttempts.Reservation reservation;
        try { reservation = await ServerAttempts.ReserveReplayAsync(db, owner, requestId, blob, token); }
        catch (ServerAttempts.Missing) { return Results.NotFound(); }
        catch (ServerAttempts.Conflict) { return Results.Conflict(); }
        catch (ServerAttempts.Capacity) { return Results.StatusCode(429); }
        catch (UnauthorizedAccessException) { return Results.Forbid(); }
        if (!reservation.Created) return ReplayReceipt(reservation.Attempt);

        var failure = await BinaryIngress.StoreAsync(store, http.Request.Body, blob, token);
        using var finish = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var attempt = await ServerAttempts.CompleteReplayAsync(db, owner, requestId, failure == 0, finish.Token);
        if (failure != 0) return Results.StatusCode(failure);
        return attempt.State == "queued" ? ReplayReceipt(attempt) : Results.Conflict();
    }
}
