namespace Locus.Server;

// Private single-host supervisor. Use the exact existing claim/verify/
// publish paths, never a second implementation or an HTTP background job.
// Stop on infrastructure failure; no automatic recovery of running claims.
internal static class QueueService
{
    internal static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 3 || args[0] is not ("run" or "cycle"))
            throw new ArgumentException("Usage: queues run|cycle STAGE INPUT");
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
            while (!stopping.IsCancellationRequested)
            {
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
                if (replay is null && publication is null)
                {
                    try { await Task.Delay(TimeSpan.FromSeconds(2), stopping.Token); }
                    catch (OperationCanceledException) when (stopping.IsCancellationRequested) { break; }
                }
            }
            return 0;
        }
        finally { Console.CancelKeyPress -= stop; }
    }
}
