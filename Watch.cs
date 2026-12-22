using System.Numerics;
using System.Text.Json;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using SentinelCore.Diagnostics;
using SentinelCore.Ipc;
using SentinelCore.UI;

namespace SentinelRewind;

internal sealed record Synthesis(int Orders,int Crafts,int Quality,int MaxQuality,int Progress,
    int MaxProgress,int Durability,int MaxDurability,bool Crafting)
{
    public bool Valid => Crafting && Crafts>=0 && Quality>=0 && Quality<=MaxQuality &&
        Progress>=0 && Progress<MaxProgress && Durability>=0 && Durability<=MaxDurability;
    public bool Full => MaxQuality>0 && Quality==MaxQuality;
}
internal enum Stage { Running, Paused, Waiting, Stopping, Error, Idle }
internal enum Activity { Unknown, Crafting, Gathering, Hunting, Repair, Exchange, Arena, Duties, Travel, Leveling, Production, Leves }
internal sealed record Trace(Stage Phase, Activity Activity, int Done, int Total, bool WaitingForPlugin, Synthesis? Craft)
{
    // Never store arbitrary provider text. Step labels can contain private queue names.
    internal static Trace? Read(WorkflowState? state,Synthesis? craft=null)
    {
        if(state is not {Valid:true} || !Enum.TryParse<Stage>(state.Phase,out var phase)) return null;
        var activity=Activity.Unknown;
        foreach(var key in Enum.GetValues<Activity>().Skip(1))
            if(state.Step.Contains(key.ToString(),StringComparison.OrdinalIgnoreCase) ||
               state.Task.Contains(key.ToString(),StringComparison.OrdinalIgnoreCase))
            { activity=key; break; }
        if(state.Task.Contains("Carnivale",StringComparison.OrdinalIgnoreCase)) activity=Activity.Arena;
        return new(phase,craft!=null?Activity.Crafting:activity,state.Done,state.Total,
            phase==Stage.Waiting && state.Dependency.Length>0,craft is {Valid:true}?craft:null);
    }
    public string Display => $"{Phase} · {Activity} · {Done}/{(Total>0?Total.ToString():"?")}"+
        (WaitingForPlugin?" · dependency wait":"")+(Craft is {} c
        ? $" · quality {c.Quality}/{c.MaxQuality} · progress {c.Progress}/{c.MaxProgress} · durability {c.Durability}/{c.MaxDurability}" : "");
}

// Monotonic clocks, one notification per episode. No actor handles, screen text or provider strings leave this class.
internal sealed class Watch
{
    private readonly Dictionary<(SignalSource,Incident),long> began=[];
    private readonly Dictionary<SignalSource,Trace> latest=[];
    private readonly Dictionary<SignalSource,(Vector3 Origin,long At)> paths=[];
    private long lastEffect;
    public void Reset()
    {
        began.Clear(); latest.Clear(); paths.Clear(); lastEffect=0;
    }
    internal static Service ServiceFor(SignalSource source)=>source switch
    {
        SignalSource.SRank=>Service.SRankSentinel,SignalSource.Classy=>Service.ClassySentinel,
        SignalSource.PvP=>Service.PvPSentinel,_=>Enum.TryParse<Service>("Sentinel"+source,out var key)?key:Service.SentinelRewind
    };
    internal static SignalSource SourceFor(Service key) => Enum.GetValues<SignalSource>().FirstOrDefault(x=>ServiceFor(x)==key,SignalSource.Rewind);

    internal void Tick(long tick,DateTime utc,Recorder journal,SignalSource source,Trace? current,Vector3? pos,
        bool blocked,bool loading,bool confirm,bool combat,bool execution,int delay)
    {
        void Test(Incident kind,bool active,int seconds)
        {
            var key=(source,kind);
            if(!active){began.Remove(key);return;}
            if(began.TryAdd(key,tick))return;
            long start=began[key];
            if(start==long.MaxValue || tick-start<seconds*1000L)return;
            began[key]=long.MaxValue;
            journal.Observe(new(utc,source,Observation:Observation.Diagnostic,Service:ServiceFor(source),
                Trace:current,Finding:kind,Duration:(int)((tick-start)/1000)));
        }
        if(source==SignalSource.Rewind)
        {
            Test(Incident.Loading,loading,delay*2);
            Test(Incident.Prompt,confirm&&!loading,delay);
            if(execution)lastEffect=tick;
            Test(Incident.InactiveCombat,combat&&!blocked&&tick-lastEffect>1000,delay);
            return;
        }
        latest.TryGetValue(source,out var prior);
        if(current!=prior)
        {
            if(current!=null && (prior!=null || current.Phase!=Stage.Idle))
                journal.Observe(new(utc,source,Observation:Observation.Workflow,Service:ServiceFor(source),Trace:current));
            if(current==null)latest.Remove(source); else latest[source]=current;
        }
        bool active=current?.Phase==Stage.Running&&!blocked;
        bool waiting=current?.WaitingForPlugin==true&&!blocked && current.Activity!=Activity.Repair;
        Test(Incident.DependencyWait,waiting,delay*3);
        bool same=active&&prior?.Craft is {} a&&current?.Craft is {} b&&a.Crafts==b.Crafts&&a.Progress==b.Progress;
        Test(Incident.Synthesis,same&&current!.Craft!.Full&&prior!.Craft!.Full,delay);
        Test(Incident.Craft,same&&!current!.Craft!.Full&&prior!.Craft==current.Craft,delay*2);
        bool navigating=active&&pos!=null&&(current!.Activity==Activity.Travel || journal.Navigating(source));
        if(!navigating) paths.Remove(source);
        else if(!paths.TryGetValue(source,out var path)||Vector3.Distance(path.Origin,pos!.Value)>1)
        { paths[source]=(pos!.Value,tick); navigating=false; }
        Test(Incident.Motionless,navigating,delay);
    }
}

internal sealed partial class Feature
{
    private readonly Watch watch=new();
    private long nextWatch;
    private bool npcVisible;
    private uint lastNpc; // discarded at reset, never copied into history
    private int npcCount;
    private long firstNpc;
    private static readonly SignalSource[] providers=[SignalSource.Train,SignalSource.SRank,SignalSource.Leves,SignalSource.Workshop,SignalSource.Azure,SignalSource.Scheduler];

    private bool Visible(string name)
    {
        if(gui==null)return false;
        var a=gui.GetAddonByName(name,1);
        return !a.IsNull&&a.IsVisible;
    }
    private Synthesis? ReadProduction()
    {
        try
        {
            var ipc=pi!.GetIpcSubscriber<string>("Sentinel.SentinelWorkshop.Production.v1");
            if(ipc.HasFunction && ipc.InvokeFunc() is {Length:>1 and <2048} json &&
               JsonSerializer.Deserialize<Synthesis>(json) is {Valid:true} craft)return craft;
        }
        catch { }
        return null;
    }

    private void CheckProgress(long tick)
    {
        if(tick<nextWatch||pi==null||condition==null)return;
        nextWatch=tick+1000;
        var utc=DateTime.UtcNow;
        var local=objects?.LocalPlayer;
        bool loading=condition[ConditionFlag.BetweenAreas]||condition[ConditionFlag.BetweenAreas51];
        bool confirm=settings.MonitorGame&&(Visible("SelectYesno")||Visible("Request")||Visible("JournalResult"));
        bool blocked=loading||local==null||local.IsCasting||local.IsDead||condition[ConditionFlag.OccupiedInCutSceneEvent]||
            condition[ConditionFlag.WatchingCutscene]||condition[ConditionFlag.InDutyQueue]||condition[ConditionFlag.Gathering]||
            condition[ConditionFlag.Fishing]||confirm;
        if(settings.MonitorGame)
        {
            bool open=Visible("Talk")||Visible("SelectString");
            if(open&&!npcVisible&&targets?.Target is { } npc && npc.ObjectKind==Dalamud.Game.ClientState.Objects.Enums.ObjectKind.EventNpc)
            {
                if(lastNpc!=npc.EntityId||tick-firstNpc>settings.BurstSeconds*1000){lastNpc=npc.EntityId;firstNpc=tick;npcCount=0;}
                if(++npcCount==settings.Repeats)
                    History.Observe(new(utc,SignalSource.Rewind,Observation:Observation.Diagnostic,
                        Finding:Incident.RepeatedNpc,Duration:(int)((tick-firstNpc)/1000)));
            }
            npcVisible=open;
            bool active=inCombat&&settings.MonitorCombat&&targets?.Target is IBattleNpc {IsTargetable:true,IsDead:false}
                && feed?.Feed is ActionFeed.Effects or ActionFeed.RequestsAndEffects;
            watch.Tick(tick,utc,History,SignalSource.Rewind,null,null,blocked,loading,confirm,active,History.EffectSince(utc.AddSeconds(-1.5)),settings.DelaySeconds);
        }
        if(!settings.MonitorSignals)return;
        foreach(var source in providers)
        {
            var state=WorkflowPort.Read(pi,Watch.ServiceFor(source).ToString());
            var craft=source==SignalSource.Workshop&&state?.Phase=="Running"?ReadProduction():null;
            watch.Tick(tick,utc,History,source,Trace.Read(state,craft),settings.MonitorGame&&settings.MonitorPositions?local?.Position:null,
                blocked,loading,confirm,false,false,settings.DelaySeconds);
        }
    }
}
