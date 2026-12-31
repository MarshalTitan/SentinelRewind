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
    private readonly GameIcons? icons;
    private Action? unregisterFocus;
    private volatile bool disposed;
    private volatile bool dependenciesDirty = true;
    private long nextDependencyCheck, nextSample, nextFrames, nextSummary;
    private Vector3? previous;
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
        ITextureProvider? textures, ITextureReadbackProvider? readback, IDataManager? data = null,
        IDutyState? duty = null, IGameInteropProvider? interop = null, IGameGui? gui = null)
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
        this.data=data;
        if (textures!=null && data!=null) icons=new GameIcons(textures,data);
        this.duty=duty;
        this.gui=gui;
        settings.Normalize();
        History.Configure(settings.Policy, DateTime.UtcNow);
        summary = History.Summary(DateTime.UtcNow);
        if (pi != null)
        {
            subscription = SentinelSignals.Listen(pi, Receive);
            ConnectNavigation();
            pi.ActivePluginsChanged += Changed;
        }
        if (client != null)
        {
            client.TerritoryChanged += Territory;
            client.Login += Clear;
            client.Logout += Logout;
        }
        if (condition != null) condition.ConditionChange += Condition;
        if (duty!=null)
        {
            duty.DutyStarted+=OnStarted;
            duty.DutyWiped+=OnWipe;
            duty.DutyRecommenced+=OnRestart;
            duty.DutyCompleted+=OnComplete;
        }
        if (interop!=null) feed=new(interop,actions);
        if (framework != null) framework.Update += Update;
    }

    public void ConnectFocus(Action reveal)
    {
        if (pi==null || unregisterFocus!=null) return;
        ConnectReports(reveal);
        try
        {
            var endpoint=pi.GetIpcProvider<long,bool>("SentinelRewind.Focus.v1");
            endpoint.RegisterFunc(RequestFocus);
            unregisterFocus=endpoint.UnregisterFunc;
        }
        catch { /* Local review remains available when IPC registration fails. */ }
    }

    public void Dispose()
    {
        disposed = true;
        try { unregisterNavigation?.Invoke(); } catch { }
        unregisterNavigation=null;
        DisconnectReports();
        try { unregisterFocus?.Invoke(); } catch { }
        unregisterFocus=null;
        if (framework != null) framework.Update -= Update;
        if (pi != null) pi.ActivePluginsChanged -= Changed;
        if (condition != null) condition.ConditionChange -= Condition;
        if (client != null)
        {
            client.TerritoryChanged -= Territory;
            client.Login -= Clear;
            client.Logout -= Logout;
        }
        if (duty!=null)
        {
            duty.DutyStarted-=OnStarted;
            duty.DutyWiped-=OnWipe;
            duty.DutyRecommenced-=OnRestart;
            duty.DutyCompleted-=OnComplete;
        }
        feed?.Dispose();
        subscription?.Dispose();
        Clear();
    }

    public bool Command(string args)
    {
        var words = args.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return false;
        if (words[0].Equals("capture", StringComparison.OrdinalIgnoreCase) || words[0].Equals("report", StringComparison.OrdinalIgnoreCase))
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
        if (framework is { IsInFrameworkUpdateThread: false }) return RequestReport("");
        Freeze();
        return true;
    }

    private void Freeze(Service? requested=null)
    {
        settings.Page = 1;
        if (pendingExport != null) { notice = "Wait for the current ZIP to finish."; return; }
        Discard();
        if (settings.Recording && settings.MonitorGame && settings.MonitorCombat) DrainActions();
        FlushFrames();
        frozen = History.Freeze(DateTime.UtcNow, settings.CaptureMinutes, Dependencies) with {Runtime=Runtime()};
        issue=Issue.Diagnose(frozen,requested);
        // Capture-time context is explicitly separate from the historic incident anchor.
        if(settings.Recording && settings.MonitorSignals && framework?.IsInFrameworkUpdateThread==true)
        {
            string? live=requested==Service.SentinelPrism
                ? TravelReport.Prism(ReadWork("Sentinel.SentinelPrism.NativeDiagnostics.v1"))
                : settings.MonitorGame && settings.MonitorPositions
                    ? TravelReport.Motion(ReadWork("SentinelHub.Movement.Live.v1")) : null;
            if(live!=null)
                issue=issue with {Lines=[..issue.Lines.Take(2),"At capture · "+live,..issue.Lines.Skip(2)]};
        }
        frozen=frozen with { Report=issue };
        overview = Archive.Overview(frozen);
        reportPage = 0;
        notice = "Frozen in memory. Review before exporting.";
    }

    private void Discard()
    {
        if (showFrozen) ReviewLive();
        frozen = null;issue=null;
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
        requests.Clear();
        ResetNavigation();
        watch.Reset();lastNpc=0;npcVisible=false;
        // Commit callbacks received under the previous settings before applying changes.
        DrainActions();
        settings.Normalize();
        History.Configure(settings.Policy, DateTime.UtcNow);
        if (!settings.Recording || !settings.MonitorGame)
        {
            priorZone=null;
            panels.Clear();
            ResetSample();
        }
        else if (!settings.MonitorCombat)
        {
            actions.Bind(0,0);
            selfCast=targetCast=default;
            movedWhileCasting=false;
            statuses.Clear();
        }
        nearby.Clear();
        response.Reset();
        if (!settings.MonitorPositions) location=null;
        if (!settings.Recording || !settings.MonitorFrames) frames = default;
        if (!settings.MonitorDependencies) Dependencies = [];
        dependenciesDirty = true;
        nextTimeline = nextSummary = 0;
        save();
    }

    private void Clear()
    {
        requests.Clear();
        ResetNavigation();
        History.Clear();watch.Reset();lastNpc=0;npcVisible=false;
        owner=0;
        priorZone=null;
        aliases.Clear();
        panels.Clear();
        ResetSample();
        frames = default;
        ReviewLive();
        filter=Lane.All;
        Discard();
        nextTimeline = nextSummary = 0;
        summary = History.Summary(DateTime.UtcNow);
    }

    private void Logout(int _, int __) => Clear();

    private void Receive(SentinelSignal signal)
    {
        if (!disposed) History.Receive(signal, DateTime.UtcNow);
    }

    private void Changed(IActivePluginsChangedEventArgs _) => dependenciesDirty = true;

    private void Territory(uint id)
    {
        if (area!=null) { DrainActions(); priorZone=area; }
        ResetSample();
        if (id is > 0 and <= ushort.MaxValue)
            History.Observe(new(DateTime.UtcNow, SignalSource.Rewind, SignalKind.TerritoryChanged, (int)id));
    }

    private void Condition(ConditionFlag flag, bool on)
    {
        if (client?.IsLoggedIn != true) return;
        SignalKind? kind = flag switch
        {
            ConditionFlag.Mounting or ConditionFlag.Mounting71 when on => SignalKind.MountRequested,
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
        OpenRequestedReport();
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
        acceptNavigation=settings.MonitorSignals;
        try { CheckProgress(now); }
        catch { watch.Reset(); nextWatch=now+5000; }
        if (!settings.MonitorGame || now < nextSample) return;
        nextSample = now + 100;
        try { Sample(now); }
        catch
        {
            ResetSample();
            nextSample = now + 5000;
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

    private void ScanDependencies(long now)
    {
        dependenciesDirty = false;
        nextDependencyCheck = now + 60_000;
        try
        {
            var found = Dependency.Scan(pi!.InstalledPlugins.Select(p => (p.InternalName, p.IsLoaded, p.Version)));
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
