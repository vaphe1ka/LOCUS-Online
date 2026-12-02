using System.Globalization;
using System.Text;

namespace Locus.Server;

// Local pull/textfile export. Fixed label domains only; no player/job IDs,
// secrets, paths or unbounded cardinality. Unknown clocks remain absent.
internal static class QueueMetrics
{
    internal static string Format(OperationalCheck.Result check)
    {
        var b=new StringBuilder(4096);
        void Type(string name)=>b.Append("# TYPE ").Append(name).AppendLine(" gauge");
        void Gauge(string name,double value,string labels="")
        {
            if(!double.IsFinite(value))throw new InvalidOperationException("Nonfinite operational metric.");
            b.Append(name).Append(labels).Append(' ')
                .Append(value.ToString("R",CultureInfo.InvariantCulture)).Append('\n');
        }
        static double Unix(DateTime value)=>new DateTimeOffset(value).ToUnixTimeMilliseconds()/1000.0;
        var s=check.Status;
        Type("locus_operational_snapshot_timestamp_seconds");
        Gauge("locus_operational_snapshot_timestamp_seconds",Unix(s.SnapshotUtc));
        Type("locus_ranking_snapshot_timestamp_seconds");
        Gauge("locus_ranking_snapshot_timestamp_seconds",Unix(s.RankingRefreshedUtc));
        Type("locus_object_capacity_bytes");Gauge("locus_object_capacity_bytes",s.StorageCapacityBytes);
        Type("locus_object_free_bytes");Gauge("locus_object_free_bytes",s.StorageFreeBytes);
        Type("locus_object_reserve_bytes");Gauge("locus_object_reserve_bytes",s.StorageReserveBytes);
        Type("locus_operational_ok");Gauge("locus_operational_ok",check.Ok?1:0);
        Type("locus_operational_alerts");
        foreach(var code in new[]{"objectCapacityLow","queueTimingUnknown","queueClockSkew","queueAgeHigh","jobAgeHigh","hostMemoryLow"})
            Gauge("locus_operational_alerts",check.Alerts.Count(a=>a.Code==code),"{code=\""+code+"\"}");
        foreach(var metric in new[]{"locus_queue_jobs","locus_queue_logical_bytes","locus_queue_unknown_timing_jobs",
            "locus_queue_oldest_activity_timestamp_seconds"})
        {
            Type(metric);
            foreach(var q in s.Queues)
            {
                if(q.Kind is not ("publication" or "replay")||q.State is not ("uploading" or "retryable" or "queued" or "running"))
                    throw new InvalidOperationException("Unknown queue metric label.");
                var labels="{kind=\""+q.Kind+"\",state=\""+q.State+"\"}";
                switch(metric)
                {
                    case "locus_queue_jobs":Gauge(metric,q.Count,labels);break;
                    case "locus_queue_logical_bytes":Gauge(metric,q.LogicalBytes,labels);break;
                    case "locus_queue_unknown_timing_jobs":Gauge(metric,q.UnknownActivityCount,labels);break;
                    default:if(q.OldestActivityUtc is DateTime oldest)Gauge(metric,Unix(oldest),labels);break;
                }
            }
        }
        Type("locus_runtime_logical_cpus");Gauge("locus_runtime_logical_cpus",check.Resources.LogicalCpusAvailable);
        if(check.Resources.HostLoad1m is double load)
        {Type("locus_host_load1");Gauge("locus_host_load1",load);}
        if(check.Resources.HostMemoryBytes is long memory)
        {Type("locus_host_memory_bytes");Gauge("locus_host_memory_bytes",memory);}
        if(check.Resources.HostAvailableMemoryBytes is long free)
        {Type("locus_host_available_memory_bytes");Gauge("locus_host_available_memory_bytes",free);}
        return b.ToString();
    }
}
