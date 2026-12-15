using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Diagnostics.Tracing;

if (args.Length != 2)
{
    Console.Error.WriteLine("Usage: RenderingTrace <input.etl> <new-output-directory>");
    return 2;
}

var input = Path.GetFullPath(args[0]);
var output = Path.GetFullPath(args[1]);
if (!File.Exists(input) || Directory.Exists(output) || File.Exists(output))
{
    Console.Error.WriteLine("The input ETL must exist and the output directory must not exist.");
    return 2;
}

var provider = new Guid("BDBD6677-5E50-4E32-9B40-953AA4F4F27B");
var rows = new List<Operation>();
using var source = new ETWTraceEventSource(input, TraceEventSourceType.FileOnly);
source.Dynamic.All += data =>
{
    if (data.ProviderGuid != provider || (int)data.ID != 1)
    {
        return;
    }

    if (data.PayloadByName("operation") is not string operation ||
        data.PayloadByName("surface") is not string surface ||
        data.PayloadByName("elapsedMicroseconds") is not long duration ||
        duration < 0)
    {
        throw new InvalidDataException("Unexpected rendering event payload.");
    }

    rows.Add(new Operation(data.ProcessID, data.ThreadID, data.TimeStampRelativeMSec, operation, surface, duration));
};
source.Process();
var lost = source.EventsLost;
if (rows.Count == 0 || lost != 0)
{
    Console.Error.WriteLine($"Unqualified trace: decoded events={rows.Count}, lost ETW events={lost}.");
    return 1;
}

rows.Sort((a, b) => a.CompletionMs.CompareTo(b.CompletionMs));
Directory.CreateDirectory(output);
using (var csv = new StreamWriter(Path.Combine(output, "timeline.csv"), false, new UTF8Encoding(false)))
{
    csv.WriteLine("ProcessId,ThreadId,CompletionMs,Operation,Surface,ElapsedMicroseconds");
    foreach (var row in rows)
    {
        csv.WriteLine(FormattableString.Invariant($"{row.ProcessId},{row.ThreadId},{row.CompletionMs:R},{Quote(row.Name)},{Quote(row.Surface)},{row.ElapsedMicroseconds}"));
    }
}

var operations = rows.GroupBy(r => new { r.ProcessId, r.Name, r.Surface })
    .OrderBy(g => g.Key.ProcessId).ThenBy(g => g.Key.Name, StringComparer.Ordinal).ThenBy(g => g.Key.Surface, StringComparer.Ordinal)
    .Select(g =>
    {
        var times = g.Select(r => r.ElapsedMicroseconds).OrderBy(t => t).ToArray();
        return new
        {
            g.Key.ProcessId,
            Operation = g.Key.Name,
            g.Key.Surface,
            Count = times.Length,
            P50Microseconds = NearestRank(times, 0.50),
            P95Microseconds = NearestRank(times, 0.95),
            MaxMicroseconds = times[^1],
        };
    }).ToArray();

// Correlate only operations in the same process, thread and initiation scope.
// These are application-level timestamps, not compositor presentation times.
var startups = rows.Where(r => r.Name == "Overlay.Initiate").Select(init =>
{
    var start = init.CompletionMs - init.ElapsedMicroseconds / 1000d;
    var children = rows.Where(r => r.ProcessId == init.ProcessId && r.ThreadId == init.ThreadId &&
        r.CompletionMs >= start && r.CompletionMs <= init.CompletionMs).ToArray();
    var shows = children.Where(r => r.Name == "WPF.Show").ToArray();
    var layouts = children.Where(r => r.Name == "Surface.RenderLayout").ToArray();
    return new
    {
        init.ProcessId,
        init.ThreadId,
        StartMs = start,
        TotalMs = init.ElapsedMicroseconds / 1000d,
        SurfaceShows = shows.Length,
        Layouts = layouts.Length,
        FirstShowMs = shows.Length == 0 ? (double?)null : shows[0].CompletionMs - start,
        LastLayoutMs = layouts.Length == 0 ? (double?)null : layouts[^1].CompletionMs - start,
        ShowCompletionGapsMs = shows.Zip(shows.Skip(1), (a, b) => b.CompletionMs - a.CompletionMs).ToArray(),
    };
}).ToArray();

var summary = new { DecodedEvents = rows.Count, LostEvents = lost, Startups = startups, Operations = operations };
File.WriteAllText(Path.Combine(output, "summary.json"), JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine($"Decoded {rows.Count} events; lost {lost}; output: {output}");
return 0;

static long NearestRank(long[] sorted, double percentile) => sorted[(int)Math.Ceiling(sorted.Length * percentile) - 1];

static string Quote(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";

internal sealed record Operation(int ProcessId, int ThreadId, double CompletionMs, string Name, string Surface, long ElapsedMicroseconds);
