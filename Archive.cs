using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SentinelRewind;

internal static class Archive
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    // SentinelCore intentionally keeps AssemblyVersion stable across package releases.
    private static Version? FileVersion(Assembly assembly) =>
        Version.TryParse(assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version, out var value)
            ? value : assembly.GetName().Version;
    private static readonly Version? CoreVersion = FileVersion(typeof(SentinelCore.Diagnostics.SentinelSignal).Assembly);
    private static readonly Version? PluginVersion = FileVersion(typeof(Feature).Assembly);

    public static string[] Overview(Snapshot snapshot)
    {
        var policy = snapshot.Policy;
        var f = snapshot.Performance;
        var lines = new List<string>
        {
            $"Sentinel Rewind {PluginVersion}   /   SentinelCore {CoreVersion}",
            $"{snapshot.EndUtc.AddMinutes(-snapshot.Minutes):yyyy-MM-dd HH:mm:ss} to {snapshot.EndUtc:yyyy-MM-dd HH:mm:ss} UTC",
            $"{snapshot.Events.Length} events   ·   {Recorder.Issues(snapshot.Warnings, snapshot.Errors)}",
            $"{snapshot.Evictions} capacity evictions since reset. Only recorded events are included.",
            $"Recording {OnOff(policy.Recording)}   ·   {policy.RetentionMinutes} min retention",
            $"Game {OnOff(policy.MonitorGame)}   ·   Signals {OnOff(policy.MonitorSignals)}   ·   Frames {OnOff(policy.MonitorFrames)}   ·   Plugins {OnOff(policy.MonitorDependencies)}",
            f.Count > 0
                ? FormattableString.Invariant($"{f.Count} frames   ·   {f.AverageMs:0.0} ms mean   ·   {f.PeakMs:0.0} ms peak   ·   {f.Hitches} at least 100 ms")
                : "No completed frame samples",
        };
        if(snapshot.Report is {} issue) lines.InsertRange(0,issue.Text.Split('\n'));
        if (snapshot.Runtime is {} runtime)
        {
            lines.Insert(1,$"Game {runtime.GameVersion}   ·   Dalamud {runtime.DalamudVersion}   ·   {runtime.Language}   ·   local offset {runtime.UtcOffset} from UTC");
            lines.Add($"Action feed {runtime.Feed}   ·   Ground requests {OnOff(runtime.GroundRequests)}");
        }
        if (snapshot.Events.LastOrDefault(e=>e.Game!=null).Game?.Area is {} last)
            lines.Insert(2,$"Last location {last.Zone} #{last.Territory}   ·   map {last.Map}   ·   {last.Job} {last.Level}"+
                (last.Duty>0?$"   ·   {last.DutyName} #{last.Duty}":""));
        var stats=snapshot.Counts;
        lines.Add($"Bookmarks {snapshot.Events.Count(e=>e.Bookmark!=Incident.None)}   ·   Instant action responses {snapshot.Events.Count(e=>e.Game?.LatencyMs!=null)}");
        lines.Add($"Actions {OnOff(policy.MonitorCombat)}   ·   Coordinates {OnOff(policy.MonitorPositions)}   ·   Current settings apply to new events");
        lines.Add($"Self   ·   {stats.Submitted} submitted   ·   {stats.Rejected} rejected   ·   {stats.Confirmed} confirmed effects");
        lines.Add($"{stats.Incoming} incoming actions   ·   {stats.Deaths} deaths   ·   {stats.DutyStarts} duty starts   ·   {stats.Positions} positions");
        lines.Add($"Dropped action observations {stats.Dropped}   ·   Requests and effects are independent observations.");
        lines.Add("Check positions, areas, actions and timestamps before sharing. Player labels are session aliases.");
        foreach (var group in snapshot.Events.Where(e => e.Level != Severity.Info).GroupBy(e => (e.Level, e.Origin, e.Action)))
            lines.Add($"{group.Key.Level}   ·   {group.Key.Origin}   ·   {group.Key.Action}   × {group.Count()}");
        foreach (var d in snapshot.Dependencies)
            lines.Add($"{d.Service}   ·   {d.State}   {d.Version}");
        return [.. lines];

        static string OnOff(bool value) => value ? "on" : "off";
    }

    public static string Line(Entry entry, DateTime? endUtc=null)
    {
        string level=entry.Level switch
        {
            Severity.Error => "ERRO",
            Severity.Warning => "WARN",
            _ when entry.Game?.Event is Moment.Position or Moment.Vitals || entry.Observation==Observation.FrameSample => "DBUG",
            _ => "INFO"
        };
        string relative=endUtc.HasValue
            ? FormattableString.Invariant($"[{(entry.Utc-endUtc.Value).TotalSeconds:+0.0;-0.0;0.0}s] ")
            : "";
        return $"{entry.Utc.ToLocalTime():HH:mm:ss.fff} {level} {entry.Origin} {relative}{entry.Message}" +
            (entry.Bookmark==Incident.None?"":$"   ·   Bookmark {entry.Bookmark}");
    }

    // Call only after the user reviews the frozen snapshot. No config path or host metadata in the ZIP.
    public static string Save(string directory, Snapshot snapshot, byte[]? approvedTimelinePng)
    {
        var token = Guid.NewGuid().ToString("N");
        var name = $"Rewind-{snapshot.EndUtc:yyyyMMdd-HHmmss}-{token[..8]}.zip";
        var temporary = Path.Combine(directory, $".{token}.tmp");
        Directory.CreateDirectory(directory);
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                Write(file, snapshot, approvedTimelinePng);
            File.Move(temporary, Path.Combine(directory, name));
        }
        finally { File.Delete(temporary); }
        return name;
    }

    internal static void Write(Stream destination, Snapshot snapshot, byte[]? approvedTimelinePng)
    {
        using var zip = new ZipArchive(destination, ZipArchiveMode.Create, true);
        using (var report = new StreamWriter(zip.CreateEntry("report.txt").Open(), new UTF8Encoding(false)))
        {
            foreach (var line in Overview(snapshot)) report.WriteLine(line);
            report.WriteLine();
            report.WriteLine("Chronological timeline (local time, relative to capture end)");
            foreach (var entry in snapshot.Events) report.WriteLine(Line(entry,snapshot.EndUtc));
        }
        using (var stream = zip.CreateEntry("events.json").Open())
            JsonSerializer.Serialize(stream, snapshot.Events.Select(e => new
            {
                e.Utc, e.Level, e.Origin, e.Action, e.Number, e.Service, e.Navigation, e.Bookmark, LatencyMs=e.Game?.LatencyMs,
                Performance = e.Performance.Count > 0 ? e.Performance : (Frames?)null
            }), Json);
        using (var stream = zip.CreateEntry("gameplay.json").Open())
            JsonSerializer.Serialize(stream, snapshot.Events.Where(e => e.Game!=null).Select(e => new
            {
                e.Utc, RelativeSeconds = Math.Round((e.Utc-snapshot.EndUtc).TotalSeconds,3), Data = e.Game
            }), Json);
        using (var stream = zip.CreateEntry("diagnostics.json").Open())
            JsonSerializer.Serialize(stream, new
            {
                Schema = 4, Report=snapshot.Report?.Text, snapshot.Runtime, Gameplay = snapshot.Counts,
                PluginVersion, CoreVersion, snapshot.EndUtc, snapshot.Minutes, snapshot.Policy,
                snapshot.Dependencies, snapshot.Performance, snapshot.Warnings, snapshot.Errors, snapshot.Evictions,
                Issues = snapshot.Events.Where(e => e.Level != Severity.Info)
                    .GroupBy(e => new { e.Level, e.Origin, e.Action }).Select(g => new { g.Key, Count = g.Count() }),
                Bookmarks = snapshot.Events.Where(e=>e.Bookmark!=Incident.None).Select(e=>new
                {
                    Seconds=Math.Round((e.Utc-snapshot.EndUtc).TotalSeconds,3), e.Source, e.Bookmark, e.Action
                }),
                Navigation = snapshot.Events.Where(e=>e.Navigation!=null).Select(e=>new {
                    Seconds=Math.Round((e.Utc-snapshot.EndUtc).TotalSeconds,3),e.Service,e.Navigation }),
                Workflow = snapshot.Events.Where(e=>e.Source!=SentinelCore.Diagnostics.SignalSource.Rewind)
                    .Select(e=>new { Seconds=Math.Round((e.Utc-snapshot.EndUtc).TotalSeconds,3),e.Source,e.Kind,e.Level,e.Number,e.Trace,e.Work,e.Duration }),
                IncludesTimelineImage = approvedTimelinePng != null
            }, Json);
        if (approvedTimelinePng != null)
        {
            using var image = zip.CreateEntry("timeline.png", CompressionLevel.NoCompression).Open();
            image.Write(approvedTimelinePng);
        }
    }
}
