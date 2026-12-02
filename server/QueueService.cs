namespace Locus.Server;

// Private single-host supervisor. Use the exact existing claim/verify/
// publish paths, never a second implementation or an HTTP background job.
// Recover interrupted claims only after proving exclusive, clean workspace ownership.
internal static class QueueService
{
    internal static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 3 || args[0] is not ("run" or "cycle" or "reconcile" or "reconcile-ingress"))
            throw new ArgumentException("Usage: queues run|cycle|reconcile|reconcile-ingress STAGE INPUT");
        var once = args[0] == "cycle";
        using var stopping = new CancellationTokenSource();
        ConsoleCancelEventHandler stop = (_, e) => { e.Cancel = true; stopping.Cancel(); };
        Console.CancelKeyPress += stop;
        try
        {
            await using var db = Database.Connect(Environment.GetEnvironmentVariable("ConnectionStrings__Locus"));
            using (var startup = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                if (!await Database.ReadyAsync(db, startup.Token))
                    throw new InvalidOperationException("Database schema not ready.");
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
            var consecutiveFailures = 0;
            var nextIngressCheck = 0L;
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
                // One job of each type per cycle prevents publication traffic
                // from starving replay verification and vice versa.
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
                    using var recoveryBudget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    var recovered = await WorkerScheduler.ReconcileAsync(args[1], args[2], recoveryBudget.Token);
                    WorkerProcess.Write(recovered);
                }
            }
            return 0;
        }
        finally { Console.CancelKeyPress -= stop; }
    }
}
