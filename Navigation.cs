using System.Text.Json;
using SentinelCore.Navigation;

namespace SentinelRewind;

// Only this projection may enter the timeline. In particular, never keep the IPC
// payload, target coordinates, raw workflow labels, exception text or actor IDs.
internal sealed record NavigationObservation(
    Service Plugin, string Workflow, string ProviderVersion, int Api, string Code, string State,
    string Movement, int? Distance, int Retries, bool Owns, bool Pending, string Failure)
{
    public float? Stationary { get; init; }
    public int RecoveryCount { get; init; }
    public float? PathLength { get; init; }
    internal Severity Level => Code switch
    {
        "OwnershipConflict" or "Stalled" or "LoopDetected" or "Recovery" or "UnexpectedCancellation" or
        "MovingAway" or "Overshoot" or "MovementStalled" or "BuffRejected" => Severity.Warning,
        _ when Code.EndsWith("Failed",StringComparison.Ordinal) || Code=="ProviderError" => Severity.Error,
        _ => Severity.Info
    };
    internal string Display => $"{Plugin} · {Workflow} · MTR {ProviderVersion} / IPC {Api} · {Code} · {State} · {Movement}"+
        (Owns?" · owner":Pending?" · pending":"")+(Distance is {} d?$" · ~{d}y":"")+
        $" · retries {Retries}"+(Failure.Length>0?$" · {Failure}":"")+
        (Stationary is >0?$" · stationary {Stationary:0.0}s":"")+
        (PathLength is {} path?$" · path ~{path:0}y":"")+
        (RecoveryCount>0?$" · recoveries {RecoveryCount}":"");

    internal static NavigationObservation? Read(string? json)
    {
        if(json is not {Length:>0 and <=4096})return null;
        MtrEvent? ev;
        try{ev=JsonSerializer.Deserialize<MtrEvent>(json);}
        catch(JsonException){return null;}
        if(ev?.State is not {} s || Dependency.Identify(s.Plugin) is not {} id)return null;
        string? workflow=id switch
        {
            Service.SentinelHub=>"Provider check", Service.SRankSentinel=>"S-rank hunt", Service.SentinelTrain=>"Hunt train",
            Service.SentinelWorkshop=>"Workshop", Service.SentinelAzure=>"Blue Mage",
            Service.SentinelLeves=>"Leves", Service.SentinelAtlas=>"Route preview",
            Service.SentinelScheduler=>"Scheduled travel",Service.SentinelExchange=>"Exchange",
            _=>null
        };
        if(workflow==null || s.ApiVersion is <0 or >10000 || s.Retries is <0 or >100)return null;
        var code=ev.Code switch
        {
            "Requested" or "DestinationChanged" or "Arrived" or "Cancelled" or "Paused" or "Resumed" or
            "ZoneChanged" or "Released" or "Reserved" or "MeshChanged" or "Recovery" or
            "UnexpectedCancellation" or "OwnershipConflict" or "TakeoffFailed" or "LandingFailed" or "MountFailed" or
            "ManualOverride" or "MovingAway" or "Overshoot" or "SprintRequested" or "PelotonRequested" or
            "BuffRejected" or "MovementStalled" or "Stalled" or "ProviderError" or "Failed" or
            "CalculationFailed" or "LoopDetected"=>ev.Code,
            _=>null
        };
        if(code==null)return null;
        string state = !s.Installed?"Missing":!s.Enabled?"Disabled":s.Building?"Building":!s.Compatible?"IPC unavailable":
            s.Paused?"Paused":s.Busy?"Busy":s.IsReady?(s.CanFly?"Flight ready":"Ground ready"):"Loading";
        string failure=s.Error switch
        {
            null or ""=>"",
            "Unreachable" or "NoPath" or "OwnershipConflict" or "Stalled" or "TakeoffFailed" or "LandingFailed" or
            "RouteFailed" or "PathFailed" or "ProviderError" or "Interrupted" or "MountFailed" or
            "Route interrupted" or "Navigation data unavailable" or "MappingTheRealm disconnected" or
            "Provider rejected route" or "Retry unavailable" or "Retry rejected" or "Route stalled" or
            "Provider stop unavailable" or "Stop unconfirmed. Check MappingTheRealm." or
            "No progress towards destination" or "Stopped outside arrival radius" or
            "Route failed" or "Workflow did not accept command"=>s.Error,
            _=>"Navigation error"
        };
        var version=s.Version is {Length:>0 and <=32} && Version.TryParse(s.Version,out var parsed)?parsed.ToString():"unknown";
        string mode=s.Mode is "Ground" or "Flight" or "Travel" or "External" or "NPC" or "Interactable" or "Follow" or "Stopping" or "Idle"?s.Mode:"Other";
        var activity=s.Workflow switch
        {
            "Gathering" or "Delivery" or "Vendor" or "Shopping" or "AutoDuty" or "Carnivale" or "Quest" => s.Workflow,
            _=>workflow
        };
        int? distance=s.Distance is float d && d is >=0 and <=100000 ? (int)MathF.Round(d):null;
        return new(id,activity,version,s.ApiVersion,code,state,mode,distance,s.Retries,s.Owns,s.Pending,failure)
        {
            PathLength=s.RemainingPath is >=0 and <=100000?s.RemainingPath:null,
            Stationary=s.StationarySeconds is >=0 and <=86400?s.StationarySeconds:null,
            RecoveryCount=Math.Clamp(s.Recoveries,0,1000000)
        };
    }

    internal static string Report(Snapshot snapshot) => "Sentinel Rewind · MappingTheRealm · seconds before capture end\n"+
        string.Join("\n",snapshot.Events.Where(e=>e.Navigation!=null).TakeLast(64)
            .Select(e=>$"{(snapshot.EndUtc-e.Utc).TotalSeconds:0.0}s · {e.Navigation!.Display}"));
}

internal sealed partial class Feature
{
    private Action? unregisterNavigation;
    private readonly Lock navigationGate=new();
    private readonly Dictionary<Service,(NavigationObservation Last,long Until)> navigationRecent=[];
    private int eventCount;
    private long nextWindow;
    private volatile bool acceptNavigation;

    private void ConnectNavigation()
    {
        try
        {
            var endpoint=pi!.GetIpcProvider<string,bool>("SentinelRewind.Navigation.Event.v1");
            endpoint.RegisterFunc(ReceiveNavigation);
            unregisterNavigation=endpoint.UnregisterFunc;
        }catch{ /* The ordinary Sentinel signal listener is independent. */ }
    }

    private void ResetNavigation()
    {
        lock(navigationGate)
        {
            acceptNavigation=false;
            navigationRecent.Clear();
            eventCount=0;
            nextWindow=0;
        }
    }

    // This endpoint does not access game objects, files or UI on the caller's thread.
    internal bool ReceiveNavigation(string json)
    {
        if(disposed||!acceptNavigation)return false;
        lock(navigationGate)
        {
            if(disposed||!acceptNavigation)return false;
            long now=Environment.TickCount64;
            if(now>=nextWindow){nextWindow=now+1000;eventCount=0;}
            if(eventCount>=48)return false;
            eventCount++;
            if(NavigationObservation.Read(json) is not {} item)return false;
            if(navigationRecent.TryGetValue(item.Plugin,out var old) && old.Last==item && now<old.Until)return true;
            navigationRecent[item.Plugin]=(item,now+750);
            History.Observe(new(DateTime.UtcNow,Watch.SourceFor(item.Plugin),Observation:Observation.Navigation,
                Service:item.Plugin,Navigation:item));
            return true;
        }
    }
}
