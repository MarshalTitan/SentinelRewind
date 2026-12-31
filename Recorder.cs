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
    public bool MonitorPositions { get; set; } = true;
    public bool MonitorCombat { get; set; } = true;
    public bool MonitorEnemies { get; set; } = true;
    public bool MonitorLatency { get; set; } = true;
    public int DetectorSchema {get;set;}
    public int Repeats {get;set;}=3;
    public int BurstSeconds {get;set;}=30;
    public int DelaySeconds {get;set;}=45;
    public bool ShareRunStatistics {get;set;}
    public int IncidentMask { get; set; } = (int)Incident.All;
    public bool MonitorFrames { get; set; } = true;
    public bool MonitorDependencies { get; set; } = true;

    internal static readonly int[] Durations = [1, 5, 10, 15, 30];
    internal void Normalize()
    {
        if(DetectorSchema==0 && IncidentMask==255)IncidentMask=(int)Incident.All;
        if(DetectorSchema<2 && IncidentMask==4194303)IncidentMask=(int)Incident.All;
        DetectorSchema=2;
        Repeats=Math.Clamp(Repeats,2,12);
        BurstSeconds=Math.Clamp(BurstSeconds,5,180);
        DelaySeconds=Math.Clamp(DelaySeconds,10,300);
        IncidentMask &= (int)Incident.All;
        if (!Durations.Contains(RetentionMinutes)) RetentionMinutes = 30;
        if (!Durations.Contains(CaptureMinutes)) CaptureMinutes = 5;
        CaptureMinutes = Math.Min(RetentionMinutes, CaptureMinutes);
    }

    // Never serialize the whole configuration into an export.
    internal Policy Policy => new(RetentionMinutes, Recording, MonitorGame, MonitorSignals, MonitorFrames, MonitorDependencies, MonitorPositions, MonitorCombat, MonitorLatency, (Incident)IncidentMask, MonitorEnemies, Repeats, BurstSeconds);
}

internal readonly record struct Policy(int RetentionMinutes, bool Recording, bool MonitorGame,
    bool MonitorSignals, bool MonitorFrames, bool MonitorDependencies, bool MonitorPositions=true, bool MonitorCombat=true,
    bool MonitorLatency=true, Incident IncidentMask=Incident.All, bool MonitorEnemies=true, int Repeats=3, int BurstSeconds=30);

internal enum Service
{
    SentinelRewind, SentinelHub, SRankSentinel, SentinelTrain, SentinelLeves, SentinelScheduler,
    SentinelRelay, ClassySentinel, SentinelHUD, SentinelProfiles, SentinelDuo, SentinelGoals,
    SentinelInventory, MappingTheRealm, Lifestream, SonarPlugin, HuntAlerts, Splatoon,
    SentinelSpoils, SentinelFarms, SentinelReset, SentinelAzure, SentinelWorkshop, BossMod, BossModReborn, RotationSolver, WrathCombo, AutoDuty, Questionable,
    SentinelRoster, SentinelExchange, SentinelGlamour, SentinelAtlas, PvPSentinel, SentinelPrism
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
    FrameSample, FrameHitch, GameUnavailable, Gameplay, Workflow, Diagnostic, Navigation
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
// Gameplay labels come from game sheets or generated session aliases. Never use actor names.
internal readonly record struct Entry(
    DateTime Utc, SignalSource Source, SignalKind? Kind = null, int? Number = null,
    Observation Observation = Observation.Signal, Service? Service = null, Frames Performance = default, Gameplay? Game = null, Incident Bookmark=Incident.None, Trace? Trace=null,Incident Finding=Incident.None,int Duration=0, NavigationObservation? Navigation=null, WorkSample? Work=null)
{
    public Severity Level => Observation switch
    {
        Observation.Navigation when Navigation!=null => Navigation.Level,
        Observation.Diagnostic => Severity.Warning,
        Observation.Gameplay when Game?.Event is Moment.ActionFeedOverflow or Moment.ActionFeedUnavailable
            or Moment.Death or Moment.DutyWipe or Moment.JumpStalled => Severity.Warning,
        Observation.Gameplay when Game?.EarlyEnd==true || Bookmark!=Incident.None => Severity.Warning,
        Observation.DependencyLost or Observation.FrameHitch or Observation.InventoryUnavailable or
            Observation.GameUnavailable => Severity.Warning,
        _ => Kind switch
        {
            SignalKind.WorkflowFailed or SignalKind.UnexpectedStop or SignalKind.ActionFailed or SignalKind.Error or SignalKind.TravelFailed or SignalKind.TeleportFailed or SignalKind.NavigationFailed
                or SignalKind.ControllerFailed or SignalKind.DependencyFailed or SignalKind.TagFailed => Severity.Error,
            SignalKind.Interrupted or SignalKind.Warning or SignalKind.Rejected or SignalKind.DependencyLost or SignalKind.Stuck
                or SignalKind.TimedOut or SignalKind.SlowFrame => Severity.Warning,
            _ => Severity.Info
        }
    };

    public string Origin => Source switch
    {
        SignalSource.SRank => "S Rank",
        SignalSource.Rewind when Game is {} item => item.Actor switch
        {
            Participant.Target => item.Alias??"Target",
            Participant.Other => "Incoming",
            Participant.Enemy => item.Alias??"Enemy",
            _ => item.IsAction?"Self":item.IsMovement?"Movement":"Game"
        },
        SignalSource.Rewind when Observation is Observation.FrameHitch or Observation.FrameSample => "Framework",
        SignalSource.Rewind when Service != null => "Plugins",
        SignalSource.Rewind when Observation is Observation.InventoryUnavailable or Observation.GameUnavailable => "Rewind",
        SignalSource.Rewind => "Game",
        _ => Source.ToString()
    };

    public string Action => Work?.Step.ToString() ?? Navigation?.Code ?? (Game?.Event.ToString() ?? Kind?.ToString() ?? Observation.ToString());
    private static readonly Regex Words = new("(?<=[a-z])(?=[A-Z])", RegexOptions.CultureInvariant);
    public string Message
    {
        get
        {
            if(Work!=null)return Work.Display+(Finding==Incident.None?"":" · possible "+WorkReport.Problem(this));
            if(Navigation!=null)return Navigation.Display;
            if(Finding!=Incident.None)return $"Possible {Finding} · {Duration}s · {Trace?.Display}";
            if(Trace!=null)return Trace.Display;
            if (Game is {} game) return game.Describe;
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

    public bool IsTravel => Navigation!=null || Game?.IsMovement==true || Observation is Observation.MovementStarted or Observation.MovementStopped
        or Observation.TeleportCast or Observation.ReturnCast || Kind is SignalKind.MountRequested or SignalKind.Mounted
        or SignalKind.Dismounted or SignalKind.NavigationRequested or SignalKind.NavigationSucceeded
        or SignalKind.NavigationFailed or SignalKind.TeleportRequested or SignalKind.TeleportSucceeded
        or SignalKind.TeleportFailed or SignalKind.TravelRequested or SignalKind.TravelSucceeded
        or SignalKind.TravelFailed or SignalKind.TerritoryChanged or SignalKind.Arrived or SignalKind.Stuck;
}

internal sealed record Snapshot(DateTime EndUtc, int Minutes, Policy Policy, Dependency[] Dependencies,
    Entry[] Events, long Evictions, RuntimeInfo? Runtime = null, Issue? Report=null)
{
    public int Warnings { get; } = Events.Count(e => e.Level == Severity.Warning);
    public int Errors { get; } = Events.Count(e => e.Level == Severity.Error);
    public Frames Performance { get; } = Combine(Events);
    public GameCounts Counts { get; } = GameCounts.From(Events);

    private static Frames Combine(Entry[] entries)
    {
        var frames = new Frames();
        foreach (var entry in entries) frames.Merge(entry.Performance);
        return frames;
    }
}

internal sealed class Recorder
{
    internal const int Capacity = 32768;
    private readonly Queue<Entry> events = new(Capacity);
    private Policy policy;
    private long evictions;
    private int warnings, errors, incidentCount;
    private readonly IncidentDetector detector=new();
    private Incident latest;
    internal bool Navigating(SignalSource s){lock(gate)return detector.Paths.Contains(s);}
    internal bool EffectSince(DateTime utc){lock(gate)return detector.Effect>=utc;}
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
        if (previous.Bookmark!=Incident.None && --incidentCount==0) latest=Incident.None;
        if (previous.Level == Severity.Warning) warnings--;
        if (previous.Level == Severity.Error) errors--;
    }

    internal void Configure(Policy value, DateTime utc)
    {
        lock (gate)
        {
            detector.Reset();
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
            warnings = errors = incidentCount = 0;
            latest=Incident.None;
            detector.Reset();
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
            var notes=incidentCount==0?"No bookmarks":$"{incidentCount} marked · {latest}";
            return $"{(policy.Recording ? "Recording" : "Paused")} · {notes}\n{Issues(warnings, errors)}";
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
                Observation.Navigation => policy.MonitorSignals && entry.Navigation!=null,
                Observation.Workflow or Observation.Diagnostic when entry.Source!=SignalSource.Rewind=>policy.MonitorSignals,
                Observation.Gameplay when entry.Game==null => false,
                Observation.Gameplay when entry.Game is { Event:Moment.Position } => policy.MonitorGame && policy.MonitorPositions,
                Observation.Gameplay when entry.Game?.Actor==Participant.Enemy => policy.MonitorGame && policy.MonitorCombat && policy.MonitorEnemies,
                Observation.Gameplay when entry.Game is { IsAction:true } or { StatusRow:not null } or { Event:Moment.ActionFeedOverflow or Moment.ActionFeedUnavailable } => policy.MonitorGame && policy.MonitorCombat,
                Observation.FrameSample or Observation.FrameHitch => policy.MonitorFrames,
                Observation.DependencyChanged or Observation.DependencyLoaded or Observation.DependencyLost
                    or Observation.InventoryUnavailable => policy.MonitorDependencies,
                _ => policy.MonitorGame
            };
            if (enabled)
            {
                if (!policy.MonitorLatency && entry.Game is { LatencyMs:not null } measured)
                    entry=entry with {Game=measured with {LatencyMs=null}};
                if (!policy.MonitorPositions && entry.Game is { Location:not null } game)
                    entry=entry with {Game=game with {Location=null}};
                Add(entry);
            }
        }
    }

    private void Add(Entry entry)
    {
        if (!policy.Recording) return;
        var stamp = Advance(entry.Utc);
        if (events.Count == Capacity) { Remove(); evictions++; }
        entry=entry with {Utc=stamp};
        var incident=detector.Check(entry,policy.Repeats,policy.BurstSeconds)&policy.IncidentMask;
        if(entry.Finding!=Incident.None && incident==Incident.None)return;
        if (incident!=Incident.None) { incidentCount++; latest=incident; }
        entry=entry with {Bookmark=incident};
        events.Enqueue(entry);
        if (entry.Level == Severity.Warning) warnings++;
        if (entry.Level == Severity.Error) errors++;
    }

    // Synchronous IPC preflight. No history mutation, game access, snapshot
    // allocations or UI work on the caller's thread.
    internal bool Covers(long unixMilliseconds,DateTime now,Snapshot? frozen)
    {
        if(unixMilliseconds<0 || unixMilliseconds>253402300799999L)return false;
        var stamp=DateTimeOffset.FromUnixTimeMilliseconds(unixMilliseconds).UtcDateTime;
        lock(gate)
        {
            var cutoff=now.AddMinutes(-policy.RetentionMinutes);
            if(stamp<cutoff || stamp>now)return false;
            foreach(var e in events)
            {
                if(e.Utc>stamp && (e.Utc-stamp).TotalSeconds>2)break;
                if(e.Utc>=cutoff && Review.Nearby(e,stamp))return true;
            }
            return frozen!=null && Review.Find(frozen,stamp) is {} hit && hit.Utc>=cutoff;
        }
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
