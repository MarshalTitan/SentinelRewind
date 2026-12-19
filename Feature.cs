using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using SentinelCore.Diagnostics;
using SentinelCore.UI;

namespace SentinelRewind;

internal sealed partial class Feature : IDisposable
{
    private readonly Settings settings;
    private readonly Action save;
    private readonly IDalamudPluginInterface? pi;
    private readonly IFramework? framework;
    private readonly IClientState? client;
    private readonly ICondition? condition;
    private readonly IObjectTable? objects;
    private readonly ITargetManager? targets;
    private readonly ITextureProvider? textures;
    private readonly ITextureReadbackProvider? readback;
    private readonly IDisposable? subscription;
    private volatile bool disposed;
    private volatile bool dependenciesDirty = true;
    private long nextDependencyCheck, nextSample, nextFrames, nextSummary;
    private Vector3? previous;
    private ulong previousTarget;
    private uint previousCast;
    private long movingUntil;
    private Frames frames;
    private volatile string summary = "";
    internal readonly Recorder History = new();
    internal Dependency[] Dependencies { get; set; } = [];
    private Snapshot? frozen;
    private string[] overview = [];
    private int reportPage;
    private string notice = "";
    private Task<string>? pendingExport;
    private string? exportedDirectory;

    public ObsidianPage[] Pages { get; } =
    [
        new(0, "Timeline", ObsidianIcon.History),
        new(1, "Capture", ObsidianIcon.Picture),
        new(2, "Dependencies", ObsidianIcon.Plug),
        new(3, "Recording", ObsidianIcon.Tune)
    ];

    public Feature(Settings settings, Action save, IDalamudPluginInterface? pi, IFramework? framework,
        IClientState? client, ICondition? condition, IObjectTable? objects, ITargetManager? targets,
        ITextureProvider? textures, ITextureReadbackProvider? readback)
    {
        this.settings = settings;
        this.save = save;
        this.pi = pi;
        this.framework = framework;
        this.client = client;
        this.condition = condition;
        this.objects = objects;
        this.targets = targets;
        this.textures = textures;
        this.readback = readback;
        settings.Normalize();
        History.Configure(settings.Policy, DateTime.UtcNow);
        summary = History.Summary(DateTime.UtcNow);
        if (pi != null)
        {
            subscription = SentinelSignals.Listen(pi, Receive);
            pi.ActivePluginsChanged += Changed;
        }
        if (client != null)
        {
            client.TerritoryChanged += Territory;
            client.Logout += Logout;
        }
        if (condition != null) condition.ConditionChange += Condition;
        if (framework != null) framework.Update += Update;
    }

    public void Dispose()
    {
        disposed = true;
        if (framework != null) framework.Update -= Update;
        if (pi != null) pi.ActivePluginsChanged -= Changed;
        if (condition != null) condition.ConditionChange -= Condition;
        if (client != null)
        {
            client.TerritoryChanged -= Territory;
            client.Logout -= Logout;
        }
        subscription?.Dispose();
        Clear();
    }

    public bool Command(string args)
    {
        var words = args.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return false;
        if (words[0].Equals("capture", StringComparison.OrdinalIgnoreCase))
        {
            if (words.Length == 1) Capture();
            else if (words.Length == 2 && int.TryParse(words[1], out var minutes)
                     && Settings.Durations.Contains(minutes) && minutes <= settings.RetentionMinutes)
            {
                settings.CaptureMinutes = minutes;
                save();
                Capture();
            }
            else
            {
                settings.Page = 1;
                notice = "Choose a capture range within your current retention window.";
            }
        }
        else
        {
            settings.Page = 1;
            notice = "Use /srewind capture followed by 1, 5, 10, 15 or 30.";
        }
        return false; // Always open the window for review.
    }

    public bool Capture()
    {
        if (disposed) return false;
        if (framework is { IsInFrameworkUpdateThread: false })
        {
            _ = framework.RunOnFrameworkThread(() => { if (!disposed) Freeze(); });
            return true;
        }
        Freeze();
        return true;
    }

    private void Freeze()
    {
        settings.Page = 1;
        if (pendingExport != null) { notice = "Wait for the current ZIP to finish."; return; }
        Discard();
        FlushFrames();
        frozen = History.Freeze(DateTime.UtcNow, settings.CaptureMinutes, Dependencies);
        overview = Archive.Overview(frozen);
        reportPage = 0;
        notice = "Frozen in memory. Review before exporting.";
    }

    private void Discard()
    {
        frozen = null;
        overview = [];
        exportedDirectory = null;
        notice = "";
        ReleaseImage();
    }

    private void Export()
    {
        if (frozen == null || pendingExport != null || pi == null) return;
        try
        {
            string directory = Path.Combine(pi.GetPluginConfigDirectory(), "Captures");
            var snapshot = frozen;
            byte[]? screenshot = includeImage ? imageBytes : null;
            exportedDirectory = directory;
            notice = "Writing ZIP locally…";
            pendingExport = Task.Run(() => Archive.Save(directory, snapshot, screenshot));
        }
        catch { notice = "Cannot access the Rewind configuration directory."; }
    }

    public void ExtraDraw()
    {
        if (pendingExport is { IsCompleted: true } task)
        {
            pendingExport = null;
            try { notice = $"Saved locally   ·   {task.GetAwaiter().GetResult()}"; }
            catch
            {
                notice = "Export failed. Check disk space and access to the plugin folder.";
                exportedDirectory = null;
            }
        }
    }

    public string Summary() => summary;

    private void Configure()
    {
        settings.Normalize();
        History.Configure(settings.Policy, DateTime.UtcNow);
        if (!settings.Recording || !settings.MonitorGame) ResetMovement();
        if (!settings.Recording || !settings.MonitorFrames) frames = default;
        if (!settings.MonitorDependencies) Dependencies = [];
        dependenciesDirty = true;
        nextTimeline = nextSummary = 0;
        save();
    }

    private void Clear()
    {
        History.Clear();
        ResetMovement();
        frames = default;
        timeline = null;
        visible = [];
        Discard();
        nextTimeline = nextSummary = 0;
        summary = History.Summary(DateTime.UtcNow);
    }

    private void ResetMovement()
    {
        previous = null;
        previousTarget = previousCast = 0;
        movingUntil = 0;
    }

    private void Logout(int _, int __) => Clear();

    private void Receive(SentinelSignal signal)
    {
        if (!disposed) History.Receive(signal, DateTime.UtcNow);
    }

    private void Changed(IActivePluginsChangedEventArgs _) => dependenciesDirty = true;

    private void Territory(uint id)
    {
        ResetMovement();
        if (id is > 0 and <= ushort.MaxValue)
            History.Observe(new(DateTime.UtcNow, SignalSource.Rewind, SignalKind.TerritoryChanged, (int)id));
    }

    private void Condition(ConditionFlag flag, bool on)
    {
        if (client?.IsLoggedIn != true) return;
        SignalKind? kind = flag switch
        {
            ConditionFlag.Mounting or ConditionFlag.Mounting71 when on => SignalKind.MountRequested,
            ConditionFlag.Mounted => on ? SignalKind.Mounted : SignalKind.Dismounted,
            ConditionFlag.InCombat => on ? SignalKind.CombatStarted : SignalKind.CombatEnded,
            ConditionFlag.Unconscious => on ? SignalKind.Death : SignalKind.Raised,
            _ => null
        };
        if (kind.HasValue) History.Observe(new(DateTime.UtcNow, SignalSource.Rewind, kind.Value));
    }

    private void Update(IFramework sender)
    {
        long now = Environment.TickCount64;
        if (now >= nextSummary)
        {
            nextSummary = now + 1000;
            summary = History.Summary(DateTime.UtcNow);
        }
        if (!settings.Recording) return;
        if (settings.MonitorDependencies && pi != null && (dependenciesDirty || now >= nextDependencyCheck))
            ScanDependencies(now);
        if (client?.IsLoggedIn != true) return;
        if (settings.MonitorFrames)
        {
            if (nextFrames == 0) nextFrames = now + 5000;
            frames.Record(sender.UpdateDelta.TotalMilliseconds);
            if (now >= nextFrames) FlushFrames();
        }
        if (!settings.MonitorGame || now < nextSample) return;
        nextSample = now + 250;
        try { Sample(now); }
        catch
        {
            nextSample = now + 5000;
            ResetMovement();
            Observe(Observation.GameUnavailable);
        }
    }

    private void FlushFrames()
    {
        if (frames.Count != 0)
            History.Observe(new(DateTime.UtcNow, SignalSource.Rewind,
                Observation: frames.Hitches > 0 ? Observation.FrameHitch : Observation.FrameSample, Performance: frames));
        frames = default;
        nextFrames = 0;
    }

    private void Observe(Observation what, Service? service = null) =>
        History.Observe(new(DateTime.UtcNow, SignalSource.Rewind, Observation: what, Service: service));

    private void Sample(long now)
    {
        var player = objects?.LocalPlayer;
        if (player == null || condition?[ConditionFlag.BetweenAreas] == true || condition?[ConditionFlag.BetweenAreas51] == true)
        {
            ResetMovement();
            return;
        }
        // Compare only in memory. Never send coordinates or target IDs to the recorder.
        var position = player.Position;
        if (previous is { } last && Vector3.DistanceSquared(last, position) > .0025f)
        {
            if (movingUntil == 0) Observe(Observation.MovementStarted);
            movingUntil = now + 1000;
        }
        else if (movingUntil != 0 && now >= movingUntil)
        {
            Observe(Observation.MovementStopped);
            movingUntil = 0;
        }
        previous = position;

        var target = targets?.Target?.GameObjectId ?? 0;
        if (target != previousTarget)
        {
            if (target == 0) Observe(Observation.TargetCleared);
            else History.Observe(new(DateTime.UtcNow, SignalSource.Rewind, SignalKind.TargetChanged));
            previousTarget = target;
        }
        // Action sheet IDs for Teleport / Return. Seeing a cast is not evidence of arrival.
        uint cast = player is { IsCasting: true, CastActionType: 1 } ? player.CastActionId : 0;
        if (cast != previousCast && cast is 5 or 6)
            Observe(cast == 5 ? Observation.TeleportCast : Observation.ReturnCast);
        previousCast = cast;
    }

    private void ScanDependencies(long now)
    {
        dependenciesDirty = false;
        nextDependencyCheck = now + 60_000;
        try
        {
            var found = Dependency.Known.Select(s => new Dependency(s, Availability.Missing, null)).ToArray();
            foreach (var plugin in pi!.InstalledPlugins)
            {
                if (Dependency.Identify(plugin.InternalName) is not { } key) continue;
                found[(int)key] = new(key, plugin.IsLoaded ? Availability.Loaded : Availability.Disabled, plugin.Version);
            }
            for (var i = 0; i < found.Length && i < Dependencies.Length; i++)
            {
                if (found[i] == Dependencies[i]) continue;
                Observe(found[i].State == Availability.Loaded ? Observation.DependencyLoaded
                    : Dependencies[i].State == Availability.Loaded ? Observation.DependencyLost
                    : Observation.DependencyChanged, found[i].Service);
            }
            Dependencies = found;
        }
        catch
        {
            Observe(Observation.InventoryUnavailable);
            Dependencies = [];
            nextDependencyCheck = now + 15_000;
        }
    }
}
