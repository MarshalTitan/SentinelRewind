using SentinelCore.Diagnostics;

namespace SentinelRewind;

// Sequence values are ephemeral, local correlation keys. Never serialize them.
// This measures elapsed time for the matching instant request and game effect,
// including client processing. No network probes or timing adjustments.
internal sealed class ResponseClock
{
    private readonly (ushort Sequence,uint Row,long Tick)[] pending=new (ushort,uint,long)[16];
    internal void Reset() => Array.Clear(pending);

    internal int? Sample(ActionNote note,Ability skill)
    {
        if (note.Actor!=Participant.Self || note.Sequence==0 || skill.BaseCastMs!=0 ||
            skill.Kind is not (AbilityKind.Spell or AbilityKind.Weaponskill or AbilityKind.Ability)) return null;
        ref var slot=ref pending[note.Sequence%pending.Length];
        if (note.Event==Moment.RequestAccepted)
        {
            slot=(note.Sequence,note.Row,note.Tick);
            return null;
        }
        if (note.Event!=Moment.ActionEffect || slot.Sequence!=note.Sequence || slot.Row!=note.Row) return null;
        long delay=note.Tick-slot.Tick;
        slot=default;
        return delay is >0 and <=5000?(int)delay:null;
    }
}

[Flags]
internal enum Incident
{
    None=0, Death=1, Wipe=2, FrameDrop=4, LatencySpike=8, Navigation=16, RepeatedAction=32,
    WorkflowError=64, UnexpectedStop=128, Motionless=256, Repath=512, Teleports=1024, Craft=2048,
    Synthesis=4096, Interrupted=8192, InactiveCombat=16384, RepeatedNpc=32768, Prompt=65536,
    StateLoop=131072, AvailabilityChange=262144, Loading=524288, RepeatWipe=1048576, DependencyWait=2097152, Leves=4194304, Production=8388608, All=16777215
}

internal sealed class IncidentDetector
{
    internal static readonly (Incident Key,string Label)[] Choices =
    [
        (Incident.Death,"Death"), (Incident.Wipe,"Duty wipe"), (Incident.FrameDrop,"Frame drop"),
        (Incident.LatencySpike,"Latency spike"), (Incident.Navigation,"Navigation failure"),
        (Incident.RepeatedAction,"Repeated failure"), (Incident.WorkflowError,"Workflow error"),
        (Incident.UnexpectedStop,"Unexpected stop"),
        (Incident.Motionless,"Navigation without motion"),(Incident.Repath,"Repeated navigation"),
        (Incident.Teleports,"Repeated teleport"),(Incident.Craft,"Craft stalled"),(Incident.Synthesis,"Full quality stalled"),
        (Incident.Interrupted,"Casts ending early"),(Incident.InactiveCombat,"No combat effects"),
        (Incident.RepeatedNpc,"Repeated NPC dialogue"),(Incident.Prompt,"Unresolved prompt"),
        (Incident.StateLoop,"Repeated workflow state"),(Incident.AvailabilityChange,"Plugin unloaded"),
        (Incident.Loading,"Long loading screen"),(Incident.RepeatWipe,"Repeated wipes"),(Incident.DependencyWait,"Long dependency wait"),
        (Incident.Leves,"Levequest delivery"),(Incident.Production,"Production orders")
    ];
    private readonly Dictionary<SignalSource,(DateTime Start,uint Row,int Count)> failures=[];
    internal readonly HashSet<SignalSource> Paths=[];
    internal DateTime Effect;
    private readonly Dictionary<(SignalSource,Incident),(DateTime Start,int Count,int Value)> bursts=[];
    private double priorFrameMs;
    private double priorLatency;
    public void Reset()
    {
        failures.Clear(); Paths.Clear(); bursts.Clear(); Effect=default;
        priorFrameMs=priorLatency=0;
    }

    public Incident Check(Entry e,int repeats=3,int seconds=30)
    {
        if(e.Finding!=Incident.None)return e.Finding;
        if(e.Observation==Observation.DependencyLost)return Incident.AvailabilityChange;
        if(e.Game is { Event:Moment.ActionEffect, Actor:Participant.Self })Effect=e.Utc;
        if(e.Kind==SignalKind.NavigationRequested)Paths.Add(e.Source);
        if(e.Kind is SignalKind.NavigationSucceeded or SignalKind.NavigationFailed or SignalKind.Arrived or SignalKind.TravelSucceeded or
            SignalKind.Stopped or SignalKind.Paused or SignalKind.Cancelled or SignalKind.ActivityCompleted||e.Trace?.Phase is Stage.Idle or Stage.Paused)
        { Paths.Remove(e.Source); bursts.Remove((e.Source,Incident.Repath)); }
        if(e.Kind==SignalKind.TeleportSucceeded)bursts.Remove((e.Source,Incident.Teleports));
        if(e.Game?.Event is Moment.DutyCompleted or Moment.DutyLeft)bursts.Remove((e.Source,Incident.RepeatWipe));
        if(e.Kind is SignalKind.Stopped or SignalKind.Started or SignalKind.ActivityCompleted)bursts.Remove((e.Source,Incident.StateLoop));
        Incident Burst(Incident k,int value=0)
        {
            var key=(e.Source,k);
            if(!bursts.TryGetValue(key,out var r)||r.Value!=value||e.Utc-r.Start>TimeSpan.FromSeconds(k==Incident.RepeatWipe?seconds*20:seconds))
                r=(e.Utc,0,value);
            bursts[key]=(r.Start,r.Count+1,value);
            return r.Count+1==repeats?k:Incident.None;
        }
        if(WorkReport.Related(e))
        {
            if(e.Kind is SignalKind.ActivityCompleted or SignalKind.Stopped or SignalKind.Started or SignalKind.LeveCompleted)
                bursts.Remove((e.Source,Incident.StateLoop));
            if(e.Kind==SignalKind.Recovery)return Burst(Incident.StateLoop,-1);
            if(e.Work is {Step:WorkStep.Pickup,Retries:>0} pickup && pickup.Retries==repeats)
                return Incident.Leves;
        }
        if(e.Navigation is {} navigation)
        {
            if(navigation.Code=="OwnershipConflict")return Incident.Navigation;
            if(navigation.Level==Severity.Error || navigation.Code=="Stalled")return Incident.Navigation|Burst(Incident.Repath,-1);
            if(navigation.Code=="LoopDetected")return Incident.Repath;
            if(navigation.Code=="Recovery")return Burst(Incident.Repath);
        }
        if(e.Kind==SignalKind.NavigationRequested)return Burst(Incident.Repath);
        if(e.Kind==SignalKind.TeleportRequested || e.Observation==Observation.TeleportCast)return Burst(Incident.Teleports);
        if(e.Kind==SignalKind.StateChanged && e.Number is {} state)return Burst(Incident.StateLoop,state);
        if(e.Game is {Actor:Participant.Self,EarlyEnd:true})return Burst(Incident.Interrupted);
        if (e.Game?.Event==Moment.Death) return Incident.Death;
        if (e.Game?.Event==Moment.DutyWipe) return Incident.Wipe|Burst(Incident.RepeatWipe,(int)e.Game.Area.Duty);
        if (e.Performance.Count>0)
        {
            var ms=e.Performance.AverageMs;
            var drop=e.Performance.PeakMs>=150 || ms>=50 || priorFrameMs>0 && ms>=priorFrameMs*1.75;
            priorFrameMs=ms;
            return drop ? Incident.FrameDrop : Incident.None;
        }
        if (e.Game?.LatencyMs is int delay)
        {
            bool spike=delay>=300 || priorLatency>0 && delay>=priorLatency*2 && delay>=priorLatency+80;
            priorLatency=priorLatency>0?priorLatency*.8+delay*.2:delay;
            failures.Remove(e.Source);
            return spike ? Incident.LatencySpike : Incident.None;
        }
        if (e.Game is { Event:Moment.ActionEffect, Actor:Participant.Self } ||
            e.Kind is SignalKind.Started or SignalKind.ActivityCompleted or SignalKind.Stopped)
            failures.Remove(e.Source);
        if (e.Game?.Event==Moment.RequestRejected || e.Kind is SignalKind.ActionFailed or SignalKind.Rejected)
        {
            uint row=e.Game?.Action?.Row??0;
            if (!failures.TryGetValue(e.Source,out var run) || run.Row!=row || e.Utc-run.Start>TimeSpan.FromSeconds(seconds))
                run=(e.Utc,row,0);
            failures[e.Source]=(run.Start,row,run.Count+1);
            return run.Count+1==repeats ? Incident.RepeatedAction : Incident.None;
        }
        return e.Kind switch
        {
            SignalKind.NavigationFailed or SignalKind.TravelFailed or SignalKind.TeleportFailed or SignalKind.Stuck => Incident.Navigation,
            SignalKind.UnexpectedStop => Incident.UnexpectedStop,
            SignalKind.WorkflowFailed or SignalKind.ControllerFailed or SignalKind.DependencyFailed or SignalKind.Error
                or SignalKind.TimedOut or SignalKind.Interrupted => Incident.WorkflowError,
            _ => Incident.None
        };
    }
}
