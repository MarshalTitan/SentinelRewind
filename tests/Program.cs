using System.IO.Compression;
using System.Text.Json;
using SentinelCore.Diagnostics;
using SentinelRewind;

int checks = 0;
void Check(bool condition, string reason)
{
    if (!condition) throw new InvalidOperationException(reason);
    checks++;
}

DateTime now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
var settings = new Settings { RetentionMinutes = -1, CaptureMinutes = int.MaxValue };
settings.Normalize();
Check(settings.RetentionMinutes == 30 && settings.CaptureMinutes == 5, "Repair unrecognized settings");
settings.RetentionMinutes = 1;
settings.Normalize();
Check(settings.CaptureMinutes == 1, "Clamp range to retention");
settings.RetentionMinutes = 30;
var recorder = new Recorder();
recorder.Configure(settings.Policy, now.AddMinutes(-31));
for (var i = 31; i >= 0; i--)
    recorder.Receive(new(SignalSource.Train, SignalKind.QueueCount, i), now.AddMinutes(-i));
foreach (var minutes in Settings.Durations)
{
    var snapshot = recorder.Freeze(now, minutes, []);
    Check(snapshot.Events.Length == minutes + 1, $"Inclusive chronological window of {minutes} minutes");
    Check(snapshot.Events.First().Number == minutes && snapshot.Events.Last().Number == 0, "Preserve order");
}
var preserved = recorder.Freeze(now, 15, []);
recorder.Configure(settings.Policy with { RetentionMinutes = 1 }, now);
Check(recorder.Freeze(now, 30, []).Events.Length == 2, "Shrinking retention applies immediately");
recorder.Clear();
Check(preserved.Events.Length == 16, "Frozen report is immutable after ring changes");

recorder.Configure(settings.Policy, now);
recorder.Receive(new((SignalSource)987, SignalKind.Warning, 0), now);
recorder.Receive(new(SignalSource.Hub, (SignalKind)987, 0), now);
recorder.Receive(new(SignalSource.Train, SignalKind.Warning, -1), now);
recorder.Receive(new(SignalSource.SRank, SignalKind.Error, 100001), now);
recorder.Receive(new(SignalSource.Rewind, SignalKind.Ready, 0), now);
Check(recorder.Freeze(now, 5, []).Events.Length == 0, "Reject unknown, out-of-range and spoofed local signals");
Check(Dependency.Identify("unlisted-private-item") == null && Dependency.Identify("3") == null, "No arbitrary plugin names");
Check(Dependency.Identify("sonar") == Service.SonarPlugin, "Approved dependency alias");
var version = new Version(1, 2, 3, 4);
var scan = Dependency.Scan([("sonar", true, version), ("SonarPlugin", false, version),
    ("SentinelFarms", true, version), ("SentinelSpoils", false, version), ("custom", true, version)]);
Check(scan.Length == Dependency.Known.Length && scan.Count(d => d.Loaded) == 2 &&
    scan[(int)Service.SonarPlugin].Loaded && scan[(int)Service.SentinelFarms].Status == "LOADED",
    "A loaded alias takes precedence and unlisted providers do not appear");
Check(scan[(int)Service.SentinelSpoils] is { Loaded: false, Status: "INSTALLED · INACTIVE", Version: not null } &&
    scan[(int)Service.SentinelReset] is { Loaded: false, Status: "MISSING", Version: null },
    "Installed but inactive and missing providers have separate neutral labels");
Check(Dependency.Scan([])[(int)Service.SentinelFarms].State == Availability.Missing &&
    Dependency.Scan([("SentinelFarms", true, version)])[(int)Service.SentinelFarms].Loaded,
    "Rescanning detects removal and reinstallation");
recorder.Receive(new(SignalSource.Train, SignalKind.NavigationFailed, 98765), now);
recorder.Receive(new(SignalSource.Train, SignalKind.Recovery, 98765), now);
recorder.Receive(new(SignalSource.Train, SignalKind.Stuck, 0), now);
var f = new Frames();
foreach (double frame in new[] { double.NaN, -10, 10, 20, 120 }) f.Record(frame);
recorder.Observe(new(now, SignalSource.Rewind, Observation: Observation.FrameHitch, Performance: f));
var dependencies = new[] { new Dependency(Service.SentinelTrain, Availability.Loaded, new Version(1, 2, 3, 4)) };
var issue = recorder.Freeze(now, 5, dependencies);
dependencies[0] = new(Service.SentinelHub, Availability.Missing, null);
Check(issue.Dependencies[0].Service == Service.SentinelTrain, "Freeze plugin listing");
Check(issue.Errors == 1 && issue.Warnings == 2, "Count typed failures and warnings");
Check(issue.Events[0].Number == null, "Drop unrelated signal values");
Check(issue.Performance.AverageMs == 50 && issue.Performance.Hitches == 1 && issue.Performance.PeakMs == 120, "Frame statistics");
Check(recorder.Summary(now).Contains("2 warnings") && recorder.Summary(now).Contains("1 error"), "Hub summary");
Check(recorder.Summary(now.AddMinutes(31)).Contains("0 errors"), "Expire even without new events");

foreach (var paused in new[] { settings.Policy with { Recording = false }, settings.Policy with
         { MonitorFrames = false, MonitorSignals = false, MonitorGame = false, MonitorDependencies = false } })
{
    recorder.Clear();
    recorder.Configure(paused, now);
    recorder.Receive(new(SignalSource.Train, SignalKind.NavigationSucceeded, 1), now);
    recorder.Observe(new(now, SignalSource.Rewind, SignalKind.Mounted));
    recorder.Observe(new(now, SignalSource.Rewind, Observation: Observation.FrameSample, Performance: f));
    recorder.Observe(new(now, SignalSource.Rewind, Observation: Observation.DependencyLost));
    Check(recorder.Freeze(now, 5, []).Events.Length == 0, "Honor collection preferences");
}
recorder.Configure(settings.Policy, now);
Parallel.For(0, Recorder.Capacity+5000, i => recorder.Receive(new(SignalSource.Hub, SignalKind.Warning, 0), now.AddSeconds(i % 3)));
var full = recorder.Freeze(now.AddSeconds(3), 5, []);
Check(full.Events.Length == Recorder.Capacity && full.Evictions == 5000, "Bound parallel writers");
Check(full.Warnings == Recorder.Capacity && full.Events.Select(e => e.Utc).SequenceEqual(full.Events.Select(e => e.Utc).Order()), "Chronological under contention");

using (var buffer = new MemoryStream())
{
    Archive.Write(buffer, issue, null);
    buffer.Position = 0;
    using var archive = new ZipArchive(buffer);
    Check(archive.Entries.Count == 4 && archive.GetEntry("timeline.png") == null, "No image without approval");
    string Read(string file)
    {
        using var reader = new StreamReader(archive.GetEntry(file)!.Open());
        return reader.ReadToEnd();
    }
    var report = Read("report.txt");
    Check(report.IndexOf("Navigation Failed", StringComparison.Ordinal) < report.IndexOf("Recovery attempted", StringComparison.Ordinal), "Human-readable chronology");
    string events = Read("events.json");
    using var history = JsonDocument.Parse(events);
    Check(history.RootElement.GetArrayLength() == 4 && !events.Contains("98765"), "No unapproved numeric data");
    var info = Read("diagnostics.json");
    using var diagnostics = JsonDocument.Parse(info);
    Check(info.Contains("1.2.3.4") && info.Contains("SentinelTrain") && !info.Contains("SentinelHub"), "Approved plugin snapshot");
    Check(!info.Contains("Minimized") && !info.Contains("Opacity") && !info.Contains("Design"), "Export recording settings only");
}
var directory = Directory.CreateTempSubdirectory();
try
{
    var name = Archive.Save(directory.FullName, issue, [137, 80, 78, 71]);
    using var exported = ZipFile.OpenRead(Path.Combine(directory.FullName, name));
    Check(exported.GetEntry("timeline.png")?.Length == 4, "Include approved bytes");
    Check(directory.GetFiles().Length == 1, "No intermediate file left behind");
}
finally { directory.Delete(true); }

var prefs = new Settings();
using (var feature = Demo.Create(prefs))
{
    Check(feature.History.Freeze(DateTime.UtcNow, 5, []).Events.Select(e => e.Utc).Distinct().Count() == 13, "Demo timeline preserves observed times");
    Check(!feature.Command("capture 10") && prefs.Page == 1 && prefs.CaptureMinutes == 10, "Review command");
    feature.Command("capture 47");
    Check(prefs.CaptureMinutes == 10, "Reject unsupported command range");
    Check(feature.Capture() && feature.Summary().Length <= 160, "Safe standalone capture and summary");
}
GameplayTests.Run(Check);
ReviewTests.Run(Check);
NavigationTests.Run(Check);
ProblemTests.Run(Check);
AutomationTests.Run(Check);
SentinelRewind.SurfaceTests.Run();
Console.WriteLine($"Sentinel Rewind passed {checks} checks.");
