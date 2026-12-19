using System.Text.RegularExpressions;
using SentinelCore.Diagnostics;
using SentinelCore.UI;

namespace SentinelRewind;

public sealed class Settings : SentinelPreferences
{
    public int RetentionMinutes { get; set; } = 30;
    public int CaptureMinutes { get; set; } = 5;
    public bool Recording { get; set; } = true;
    public bool MonitorGame { get; set; } = true;
    public bool MonitorSignals { get; set; } = true;
    public bool MonitorFrames { get; set; } = true;
    public bool MonitorDependencies { get; set; } = true;

    internal static readonly int[] Durations = [1, 5, 10, 15, 30];
    internal void Normalize()
    {
        if (!Durations.Contains(RetentionMinutes)) RetentionMinutes = 30;
        if (!Durations.Contains(CaptureMinutes)) CaptureMinutes = 5;
        CaptureMinutes = Math.Min(RetentionMinutes, CaptureMinutes);
    }

    // Never serialize the whole configuration into an export.
    internal Policy Policy => new(RetentionMinutes, Recording, MonitorGame, MonitorSignals, MonitorFrames, MonitorDependencies);
}

internal readonly record struct Policy(int RetentionMinutes, bool Recording, bool MonitorGame,
    bool MonitorSignals, bool MonitorFrames, bool MonitorDependencies);

internal enum Service
{
    SentinelRewind, SentinelHub, SRankSentinel, SentinelTrain, SentinelLeves, SentinelScheduler,
    SentinelRelay, ClassySentinel, SentinelHUD, SentinelProfiles, SentinelDuo, SentinelGoals,
    SentinelInventory, vnavmesh, Lifestream, SonarPlugin, HuntAlerts, Splatoon,
    SentinelSpoils, SentinelFarms, SentinelReset
}

internal enum Availability { Unknown, Missing, Disabled, Loaded }

internal readonly record struct Dependency(Service Service, Availability State, Version? Version)
{
    // These labels are deliberately excluded from the diagnostic export.
    internal bool Loaded => State == Availability.Loaded;
    internal string Status => State switch
    {
        Availability.Loaded => "LOADED",
        Availability.Disabled => "INSTALLED · INACTIVE",
        Availability.Missing => "MISSING",
        _ => "UNKNOWN"
    };
    internal string Name => Service switch
    {
        Service.SRankSentinel => "S Rank Sentinel",
        Service.ClassySentinel => "Classy Sentinel",
        Service.SonarPlugin => "Sonar",
        _ => Service.ToString().Replace("Sentinel", "Sentinel ")
    };

    internal static Dependency[] Scan(IEnumerable<(string Name, bool Loaded, Version Version)> plugins)
    {
        var found = Known.Select(s => new Dependency(s, Availability.Missing, null)).ToArray();
        foreach (var plugin in plugins)
        {
            if (Identify(plugin.Name) is not { } key || found[(int)key].Loaded) continue;
            found[(int)key] = new(key, plugin.Loaded ? Availability.Loaded : Availability.Disabled, plugin.Version);
        }
        return found;
    }

    public static Service? Identify(string? name)
    {
        if (string.Equals(name, "Sonar", StringComparison.OrdinalIgnoreCase)) return Service.SonarPlugin;
        if (name == null || name.Length > 30) return null;
        foreach (var service in Known)
            if (string.Equals(name, service.ToString(), StringComparison.OrdinalIgnoreCase)) return service;
        return null;
    }

    public static readonly Service[] Known = Enum.GetValues<Service>();
}

internal enum Observation
{
    Signal, MovementStarted, MovementStopped, TargetCleared, TeleportCast, ReturnCast,
    DependencyLoaded, DependencyLost, DependencyChanged, InventoryUnavailable,
    FrameSample, FrameHitch, GameUnavailable
}

internal enum Severity { Info, Warning, Error }

internal struct Frames
{
    public int Count { get; private set; }
    public double TotalMs { get; private set; }
    public double PeakMs { get; private set; }
    public int Hitches { get; private set; }
    public readonly double AverageMs => Count > 0 ? TotalMs / Count : 0;

    public void Record(double ms)
    {
        if (!double.IsFinite(ms) || ms <= 0) return;
        Count++;
        TotalMs += ms;
        PeakMs = Math.Max(PeakMs, ms);
        if (ms >= 100) Hitches++;
    }

    public void Merge(Frames other)
    {
        Count += other.Count;
        TotalMs += other.TotalMs;
        PeakMs = Math.Max(PeakMs, other.PeakMs);
        Hitches += other.Hitches;
    }
}

// Only typed local observations and a small set of numeric IPC fields can enter the ring.
// No strings, object identifiers, world IDs, positions, exception details or log lines.
internal readonly record struct Entry(
    DateTime Utc, SignalSource Source, SignalKind? Kind = null, int? Number = null,
    Observation Observation = Observation.Signal, Service? Service = null, Frames Performance = default)
{
    public Severity Level => Observation switch
    {
        Observation.DependencyLost or Observation.FrameHitch or Observation.InventoryUnavailable or
            Observation.GameUnavailable => Severity.Warning,
        _ => Kind switch
        {
            SignalKind.Error or SignalKind.TravelFailed or SignalKind.TeleportFailed or SignalKind.NavigationFailed
                or SignalKind.ControllerFailed or SignalKind.DependencyFailed or SignalKind.TagFailed => Severity.Error,
            SignalKind.Warning or SignalKind.Rejected or SignalKind.DependencyLost or SignalKind.Stuck
                or SignalKind.TimedOut or SignalKind.SlowFrame => Severity.Warning,
            _ => Severity.Info
        }
    };

    public string Origin => Source switch
    {
        SignalSource.SRank => "S Rank",
        SignalSource.Rewind when Observation is Observation.FrameHitch or Observation.FrameSample => "Framework",
        SignalSource.Rewind when Service != null => "Plugins",
        SignalSource.Rewind when Observation is Observation.InventoryUnavailable or Observation.GameUnavailable => "Rewind",
        SignalSource.Rewind => "Game",
        _ => Source.ToString()
    };

    public string Action => (Kind?.ToString() ?? Observation.ToString());
    private static readonly Regex Words = new("(?<=[a-z])(?=[A-Z])", RegexOptions.CultureInvariant);
    public string Message
    {
        get
        {
            if (Performance.Count > 0)
                return FormattableString.Invariant($"Frames   {Performance.AverageMs:0.0} ms avg   {Performance.PeakMs:0.0} ms peak   {Performance.Hitches} slow");
            var text = Kind switch
            {
                SignalKind.Recovery => "Recovery attempted",
                SignalKind.Stuck => "Movement stalled",
                _ => Words.Replace(Action, " ")
            };
            if (Service != null) text += $"   ·   {Service}";
            if (Number != null) text += $"   ·   {Number}";
            return text;
        }
    }

    public bool IsTravel => Observation is Observation.MovementStarted or Observation.MovementStopped
        or Observation.TeleportCast or Observation.ReturnCast || Kind is SignalKind.MountRequested or SignalKind.Mounted
        or SignalKind.Dismounted or SignalKind.NavigationRequested or SignalKind.NavigationSucceeded
        or SignalKind.NavigationFailed or SignalKind.TeleportRequested or SignalKind.TeleportSucceeded
        or SignalKind.TeleportFailed or SignalKind.TravelRequested or SignalKind.TravelSucceeded
        or SignalKind.TravelFailed or SignalKind.TerritoryChanged or SignalKind.Arrived or SignalKind.Stuck;
}

internal sealed record Snapshot(DateTime EndUtc, int Minutes, Policy Policy, Dependency[] Dependencies,
    Entry[] Events, long Evictions)
{
    public int Warnings { get; } = Events.Count(e => e.Level == Severity.Warning);
    public int Errors { get; } = Events.Count(e => e.Level == Severity.Error);
    public Frames Performance { get; } = Combine(Events);

    private static Frames Combine(Entry[] entries)
    {
        var frames = new Frames();
        foreach (var entry in entries) frames.Merge(entry.Performance);
        return frames;
    }
}

internal sealed class Recorder
{
    internal const int Capacity = 8192;
    private readonly Queue<Entry> events = new(Capacity);
    private Policy policy;
    private long evictions;
    private int warnings, errors;
    private DateTime last;
    private readonly Lock gate = new();

    private DateTime Advance(DateTime now)
    {
        if (now > last) last = now;
        var cutoff = last.AddMinutes(-policy.RetentionMinutes);
        while (events.TryPeek(out var entry) && entry.Utc < cutoff) Remove();
        return last;
    }

    private void Remove()
    {
        var previous = events.Dequeue();
        if (previous.Level == Severity.Warning) warnings--;
        if (previous.Level == Severity.Error) errors--;
    }

    internal void Configure(Policy value, DateTime utc)
    {
        lock (gate)
        {
            policy = value;
            Advance(utc);
        }
    }

    internal void Clear()
    {
        lock (gate)
        {
            events.Clear();
            last = default;
            warnings = errors = 0;
            evictions = 0;
        }
    }

    internal static string Count(int number, string noun) => $"{number} {noun}{(number == 1 ? "" : "s")}";
    internal static string Issues(int warningCount, int errorCount) =>
        $"{Count(warningCount, "warning")}   ·   {Count(errorCount, "error")}";

    internal string Summary(DateTime now)
    {
        lock (gate)
        {
            Advance(now);
            return $"{Issues(warnings, errors)}\n{(policy.Recording ? "Recording" : "Paused")}   ·   {policy.RetentionMinutes} min";
        }
    }

    // A broadcast may arrive on a provider's worker thread. Never access Dalamud or ImGui here.
    internal void Receive(SentinelSignal signal, DateTime now)
    {
        if (!signal.Valid || signal.Source == SignalSource.Rewind) return;
        int? number = signal.Kind switch
        {
            SignalKind.StateChanged when signal.Value < 256 => signal.Value,
            SignalKind.QueueCount or SignalKind.WindowMinutes or SignalKind.TerritoryChanged
                or SignalKind.SlowFrame => signal.Value,
            _ => null
        };
        lock (gate)
        {
            if (policy.MonitorSignals) Add(new(now, signal.Source, signal.Kind, number));
        }
    }

    internal void Observe(Entry entry)
    {
        lock (gate)
        {
            bool enabled = entry.Observation switch
            {
                Observation.FrameSample or Observation.FrameHitch => policy.MonitorFrames,
                Observation.DependencyChanged or Observation.DependencyLoaded or Observation.DependencyLost
                    or Observation.InventoryUnavailable => policy.MonitorDependencies,
                _ => policy.MonitorGame
            };
            if (enabled) Add(entry);
        }
    }

    private void Add(Entry entry)
    {
        if (!policy.Recording) return;
        var stamp = Advance(entry.Utc);
        if (events.Count == Capacity) { Remove(); evictions++; }
        events.Enqueue(entry with { Utc = stamp });
        if (entry.Level == Severity.Warning) warnings++;
        if (entry.Level == Severity.Error) errors++;
    }

    internal Snapshot Freeze(DateTime now, int minutes, Dependency[] dependencies)
    {
        Entry[] rows;
        long lost;
        Policy current;
        lock (gate)
        {
            now = Advance(now);
            current = policy;
            minutes = Math.Clamp(minutes, 1, current.RetentionMinutes);
            var cutoff = now.AddMinutes(-minutes);
            rows = events.Where(e => e.Utc >= cutoff).ToArray();
            lost = evictions;
        }
        return new(now, minutes, current, current.MonitorDependencies ? [.. dependencies] : [], rows, lost);
    }
}
