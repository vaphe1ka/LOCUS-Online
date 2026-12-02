using System.Diagnostics;
using System.Text.Json;

namespace Locus.Server;

// Keep CLI JSON receipts unchanged. Diagnostics go to stderr, with no
// player identity, digest, path or exception text. Queue wait is from the
// last queued transition; execution includes input, worker and DB commit.
internal sealed class JobTelemetry : IDisposable
{
    private readonly string kind;
    private readonly Guid id;
    private readonly double? queueWaitMs;
    private readonly long started = Stopwatch.GetTimestamp();
    private string state = "interrupted";

    internal JobTelemetry(string kind, Guid id, double? queueWaitMs)
    {
        this.kind=kind;
        this.id=id;
        // A wall-clock correction must not be reported as a negative wait.
        this.queueWaitMs=queueWaitMs is >=0 ? queueWaitMs : null;
    }

    internal T Complete<T>(T result,string outcome)
    {
        state=outcome;
        return result;
    }

    public void Dispose()
    {
        Console.Error.WriteLine(JsonSerializer.Serialize(new
        {
            eventName="jobCompleted",kind,jobId=id,state,queueWaitMs,
            executionMs=Stopwatch.GetElapsedTime(started).TotalMilliseconds
        }));
    }
}
