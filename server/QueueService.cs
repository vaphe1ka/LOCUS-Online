using Npgsql;
using System.Runtime.InteropServices;

namespace Locus.Server;

// Private single-host supervisor. Use the exact existing claim/verify/
// publish paths, never a second implementation or an HTTP background job.
// Recover interrupted claims only after proving exclusive, clean workspace ownership.
internal static class QueueService
{
    internal sealed record QueueBucket(string Kind, string State, long Count, long LogicalBytes,
        DateTime? OldestActivityUtc,long UnknownActivityCount);
    internal sealed record Status(DateTime SnapshotUtc, DateTime RankingRefreshedUtc,
        long StorageCapacityBytes, long StorageFreeBytes,long StorageReserveBytes,IReadOnlyList<QueueBucket> Queues);

    // Operator-only read. One SQL snapshot, no locks on ingress or workers,
    // no per-job identities, and no filesystem scan in the health path.
    private static async Task<Status> ReadStatusAsync(NpgsqlDataSource db, CancellationToken ct)
    {
        var store = FileBlobStore.Open(Environment.GetEnvironmentVariable("LOCUS_OBJECT_ROOT"));
        var drive = new DriveInfo(store.Root);
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var command = new NpgsqlCommand("""
            WITH states(state) AS (VALUES ('uploading'),('retryable'),('queued'),('running')),
            work AS (
                SELECT 'publication' AS kind,state,archive_bytes AS bytes,
                    CASE state WHEN 'queued' THEN queued_at WHEN 'running' THEN running_at ELSE created_at END AS activity
                FROM publication_jobs WHERE state IN ('uploading','retryable','queued','running')
                UNION ALL
                SELECT 'replay',state,replay_bytes,
                    CASE state WHEN 'queued' THEN queued_at WHEN 'running' THEN running_at ELSE COALESCE(received_at,issued_at) END
                FROM attempts WHERE state IN ('uploading','retryable','queued','running')
            ),
            kinds(kind) AS (VALUES ('publication'),('replay')),
            totals AS (
                SELECT kind,state,count(*) AS count,COALESCE(sum(bytes),0)::bigint AS bytes,
                    min(activity) AS oldest,count(*) FILTER (WHERE activity IS NULL) AS unknown_activity
                FROM work GROUP BY kind,state
            )
            SELECT transaction_timestamp(),snapshot.refreshed_at,k.kind,s.state,
                COALESCE(t.count,0),COALESCE(t.bytes,0),t.oldest,COALESCE(t.unknown_activity,0)
            FROM global_ranking_snapshot snapshot CROSS JOIN kinds k CROSS JOIN states s
            LEFT JOIN totals t ON t.kind=k.kind AND t.state=s.state
            WHERE snapshot.singleton ORDER BY k.kind,s.state
            """, connection);
        await using var rows = await command.ExecuteReaderAsync(ct);
        var buckets = new List<QueueBucket>(8);
        DateTime snapshot = default, ranking = default;
        while (await rows.ReadAsync(ct))
        {
            snapshot = rows.GetDateTime(0);
            ranking = rows.GetDateTime(1);
            buckets.Add(new(rows.GetString(2), rows.GetString(3), rows.GetInt64(4),
                rows.GetInt64(5), rows.IsDBNull(6) ? null : rows.GetDateTime(6),rows.GetInt64(7)));
        }
        if (buckets.Count != 8) throw new InvalidOperationException("Missing queue status snapshot.");
        return new(snapshot, ranking, drive.TotalSize, drive.AvailableFreeSpace,store.ReserveBytes,buckets.AsReadOnly());
    }

    internal static async Task<int> RunAsync(string[] args)
    {
        if (args is ["status"] or ["check"] or ["metrics"])
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var db = Database.Connect(Environment.GetEnvironmentVariable("ConnectionStrings__Locus"));
            if (!await Database.ReadyAsync(db, budget.Token))
                throw new InvalidOperationException("Database schema not ready.");
            var status=await ReadStatusAsync(db,budget.Token);
            if(args[0]=="status")
            {
                WorkerProcess.Write(status);
                return 0;
            }
            var check=OperationalCheck.Evaluate(status);
            if(args[0]=="metrics")
            {
                // A threshold breach is data, not an export failure.
                // Write only after the complete fixed-size snapshot is built.
                Console.Write(QueueMetrics.Format(check));
                return 0;
            }
            WorkerProcess.Write(check);
            return check.Ok?0:2;
        }
        if(args is ["rebind-daemon",var stage,var input,var previous,"--offline"])
        {
            using var budget=new CancellationTokenSource(TimeSpan.FromSeconds(30));
            return await WorkerScheduler.RebindDaemonAsync(stage,input,previous,budget.Token);
        }
        if (args.Length != 3 || args[0] is not ("run" or "cycle" or "reconcile" or "reconcile-ingress"))
            throw new ArgumentException("Usage: queues status|check|metrics | run|cycle|reconcile|reconcile-ingress STAGE INPUT");
        var once = args[0] == "cycle";
        using var stopping = new CancellationTokenSource();
        ConsoleCancelEventHandler stop = (_, e) => { e.Cancel = true; stopping.Cancel(); };
        Console.CancelKeyPress += stop;
        // A service manager normally stops us with SIGTERM, not Ctrl+C.
        // Drain the currently admitted operation; keep its original deadline.
        using var terminate=OperatingSystem.IsLinux()
            ? PosixSignalRegistration.Create(PosixSignal.SIGTERM,context=>
            {
                context.Cancel=true;
                stopping.Cancel();
            }):null;
        try
        {
            await using var db = Database.Connect(Environment.GetEnvironmentVariable("ConnectionStrings__Locus"));
            using (var startup = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
            {
                var restricted=Environment.GetEnvironmentVariable("Deployment__RestrictedDatabase");
                if(restricted is not null&&!bool.TryParse(restricted,out _))
                    throw new InvalidOperationException("Invalid restricted database setting.");
                var separated=Environment.GetEnvironmentVariable("Deployment__SeparatedDatabaseRoles");
                if(separated is not null&&!bool.TryParse(separated,out _))
                    throw new InvalidOperationException("Invalid separated database roles setting.");
                if(string.Equals(separated,"true",StringComparison.OrdinalIgnoreCase))
                    await Database.RequireSeparatedRuntimeAsync(db,true,startup.Token);
                else if(string.Equals(restricted,"true",StringComparison.OrdinalIgnoreCase))
                    await Database.RequireRestrictedRuntimeAsync(db,startup.Token);
                else if(!await Database.ReadyAsync(db,startup.Token))
                    throw new InvalidOperationException("Database schema not ready.");
            }
            if (args[0] == "reconcile-ingress")
            {
                using var ingressBudget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                WorkerProcess.Write(await IngressAdmission.ReconcileAsync(db, ingressBudget.Token));
                return 0;
            }
            if (args[0] is "run" or "reconcile")
            {
                using var recoveryBudget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var recovered = await WorkerScheduler.ReconcileAsync(args[1], args[2], recoveryBudget.Token);
                if (args[0] == "reconcile") { WorkerProcess.Write(recovered); return 0; }
                if (recovered.Count != 0) WorkerProcess.Write(recovered);
            }
            if(stopping.IsCancellationRequested)return 0;
            var store=FileBlobStore.Open(Environment.GetEnvironmentVariable("LOCUS_OBJECT_ROOT"));
            if(!once)
            {
                ServiceNotify.Ready();
                WorkerProcess.Write(new{state="supervisor-ready"});
            }
            var consecutiveFailures = 0;
            var nextIngressCheck = 0L;
            var nextRetentionCheck = 0L;
            while (!stopping.IsCancellationRequested)
            {
                try
                {
                if (!once && Environment.TickCount64 >= nextIngressCheck)
                {
                    using var ingressBudget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    var ingress = await IngressAdmission.ReconcileAsync(db, ingressBudget.Token);
                    if (ingress.Publications + ingress.Replays != 0) WorkerProcess.Write(ingress);
                    nextIngressCheck = Environment.TickCount64 + 30000;
                }
                if(stopping.IsCancellationRequested)break;
                if (!once && Environment.TickCount64>=nextRetentionCheck)
                {
                    using var retentionBudget=new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    var retained=await RawRetention.RunAsync(store,db,true,retentionBudget.Token);
                    if (retained.ExpirePublications.Count+retained.ExpireReplays.Count+
                        retained.ReleasePublications.Count+retained.ReleaseReplays.Count!=0)
                        WorkerProcess.Write(retained);
                    // No filesystem scanning or physical deletion here.
                    nextRetentionCheck=Environment.TickCount64+(retained.Busy ? 30000 : 3600000);
                }
                // One job of each type per cycle prevents publication traffic
                // from starving replay verification and vice versa.
                if(stopping.IsCancellationRequested)break;
                ReplayVerification.Result? replay;
                using (var budget = new CancellationTokenSource(TimeSpan.FromMinutes(8)))
                    replay = await ReplayVerification.RunOneAsync(args[1], args[2], budget.Token);
                if (replay is not null) WorkerProcess.Write(replay);
                if (stopping.IsCancellationRequested) break;
                PublicationQueue.Job? publication;
                using (var budget = new CancellationTokenSource(TimeSpan.FromMinutes(8)))
                    publication = await PublicationQueue.RunOneAsync(db, args[1], args[2], budget.Token);
                if (publication is not null) WorkerProcess.Write(publication);
                if (once)
                {
                    if (replay is null && publication is null) WorkerProcess.Write(new { state = "idle" });
                    break;
                }
                consecutiveFailures = 0;
                if (replay is null && publication is null)
                    await Task.Delay(TimeSpan.FromSeconds(2), stopping.Token);
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested) { break; }
                catch (Exception) when (!once && !stopping.IsCancellationRequested)
                {
                    // The run counters in the database cap per-job retries.
                    // Infrastructure failures without a claim are also bounded.
                    if (++consecutiveFailures > 3) throw;
                    await Task.Delay(TimeSpan.FromSeconds(2 << consecutiveFailures), stopping.Token);
                    if(stopping.IsCancellationRequested)break;
                    using var recoveryBudget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    var recovered = await WorkerScheduler.ReconcileAsync(args[1], args[2], recoveryBudget.Token);
                    WorkerProcess.Write(recovered);
                }
            }
            return 0;
        }
        catch(OperationCanceledException) when(stopping.IsCancellationRequested){return 0;}
        finally { Console.CancelKeyPress -= stop; }
    }
}
