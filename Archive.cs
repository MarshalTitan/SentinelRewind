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
        foreach (var group in snapshot.Events.Where(e => e.Level != Severity.Info).GroupBy(e => (e.Level, e.Origin, e.Action)))
            lines.Add($"{group.Key.Level}   ·   {group.Key.Origin}   ·   {group.Key.Action}   × {group.Count()}");
        foreach (var d in snapshot.Dependencies)
            lines.Add($"{d.Service}   ·   {d.State}   {d.Version}");
        return [.. lines];

        static string OnOff(bool value) => value ? "on" : "off";
    }

    public static string Line(Entry entry) =>
        $"{entry.Utc:HH:mm:ss.fff}   {entry.Level}   {entry.Origin}   {entry.Message}";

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
            report.WriteLine("Chronological timeline (UTC)");
            foreach (var entry in snapshot.Events) report.WriteLine(Line(entry));
        }
        using (var stream = zip.CreateEntry("events.json").Open())
            JsonSerializer.Serialize(stream, snapshot.Events.Select(e => new
            {
                e.Utc, e.Level, e.Origin, e.Action, e.Number, e.Service,
                Performance = e.Performance.Count > 0 ? e.Performance : (Frames?)null
            }), Json);
        using (var stream = zip.CreateEntry("diagnostics.json").Open())
            JsonSerializer.Serialize(stream, new
            {
                Schema = 1,
                PluginVersion, CoreVersion, snapshot.EndUtc, snapshot.Minutes, snapshot.Policy,
                snapshot.Dependencies, snapshot.Performance, snapshot.Warnings, snapshot.Errors, snapshot.Evictions,
                Issues = snapshot.Events.Where(e => e.Level != Severity.Info)
                    .GroupBy(e => new { e.Level, e.Origin, e.Action }).Select(g => new { g.Key, Count = g.Count() }),
                IncludesTimelineImage = approvedTimelinePng != null
            }, Json);
        if (approvedTimelinePng != null)
        {
            using var image = zip.CreateEntry("timeline.png", CompressionLevel.NoCompression).Open();
            image.Write(approvedTimelinePng);
        }
    }
}
