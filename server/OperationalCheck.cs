using System.Globalization;

namespace Locus.Server;

// Local operator probe, not a public monitoring endpoint. All readings
// are bounded, aggregate and independent of per-player or per-job data.
internal static class OperationalCheck
{
    internal sealed record Host(int LogicalCpusAvailable,double? HostLoad1m,
        long? HostMemoryBytes,long? HostAvailableMemoryBytes);
    internal sealed record Alert(string Code,string? Kind,string? State,long? Count,double? AgeSeconds);
    internal sealed record Result(bool Ok,QueueService.Status Status,Host Resources,IReadOnlyList<Alert> Alerts);

    private static int Threshold(string name,int fallback,int min,int max)
    {
        var raw=Environment.GetEnvironmentVariable(name);
        if(raw is null)return fallback;
        if(!int.TryParse(raw,NumberStyles.None,CultureInfo.InvariantCulture,out var parsed)||
            parsed<min||parsed>max)throw new InvalidOperationException("Invalid monitor threshold.");
        return parsed;
    }

    private static Host ReadHost()
    {
        double? load=null;
        long? memory=null,available=null;
        try
        {
            var fields=File.ReadAllText("/proc/loadavg").Split(' ',StringSplitOptions.RemoveEmptyEntries);
            if(fields.Length>0 && double.TryParse(fields[0],NumberStyles.Float,CultureInfo.InvariantCulture,out var value)
                && double.IsFinite(value)&&value>=0)load=value;
            foreach(var line in File.ReadLines("/proc/meminfo"))
            {
                if(!line.StartsWith("MemTotal:",StringComparison.Ordinal) &&
                    !line.StartsWith("MemAvailable:",StringComparison.Ordinal))continue;
                var parts=line.Split(' ',StringSplitOptions.RemoveEmptyEntries);
                if(parts.Length!=3||parts[2]!="kB"||
                    !long.TryParse(parts[1],NumberStyles.None,CultureInfo.InvariantCulture,out var kb)||
                    kb<0||kb>long.MaxValue/1024)continue;
                if(parts[0]=="MemTotal:")memory=kb*1024;
                else available=kb*1024;
            }
        }
        catch(IOException) { }
        catch(UnauthorizedAccessException) { }
        return new(Environment.ProcessorCount,load,memory,available);
    }

    internal static Result Evaluate(QueueService.Status status)
    {
        var queueLimit=Threshold("LOCUS_MONITOR_QUEUE_SECONDS",300,1,86400);
        var runningLimit=Threshold("LOCUS_MONITOR_RUNNING_SECONDS",540,1,86400);
        var alerts=new List<Alert>();
        if(status.StorageFreeBytes-status.StorageReserveBytes<BlobReference.MaxBytes)
            alerts.Add(new("objectCapacityLow",null,null,null,null));
        foreach(var bucket in status.Queues)
        {
            if(bucket.Count==0||bucket.State is not ("queued" or "running"))continue;
            if(bucket.UnknownActivityCount>0)
                alerts.Add(new("queueTimingUnknown",bucket.Kind,bucket.State,bucket.UnknownActivityCount,null));
            if(bucket.OldestActivityUtc is not DateTime oldest)continue;
            var age=(status.SnapshotUtc-oldest).TotalSeconds;
            if(age<0)
                alerts.Add(new("queueClockSkew",bucket.Kind,bucket.State,bucket.Count,age));
            else if(age>(bucket.State=="queued"?queueLimit:runningLimit))
                alerts.Add(new(bucket.State=="queued"?"queueAgeHigh":"jobAgeHigh",bucket.Kind,bucket.State,bucket.Count,age));
        }
        var host=ReadHost();
        if(host.HostAvailableMemoryBytes is long free && free<256L*1024*1024)
            alerts.Add(new("hostMemoryLow",null,null,null,null));
        return new(alerts.Count==0,status,host,alerts.AsReadOnly());
    }
}
