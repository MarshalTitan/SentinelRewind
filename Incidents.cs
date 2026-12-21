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
    WorkflowError=64, UnexpectedStop=128, All=255
}

internal sealed class IncidentDetector
{
    internal static readonly (Incident Key,string Label)[] Choices =
    [
        (Incident.Death,"Death"), (Incident.Wipe,"Duty wipe"), (Incident.FrameDrop,"Frame drop"),
        (Incident.LatencySpike,"Latency spike"), (Incident.Navigation,"Navigation failure"),
        (Incident.RepeatedAction,"Repeated failure"), (Incident.WorkflowError,"Workflow error"),
        (Incident.UnexpectedStop,"Unexpected stop")
    ];
    private readonly Dictionary<SignalSource,(DateTime Start,uint Row,int Count)> failures=[];
    private double priorFrameMs;
    private double priorLatency;
    public void Reset()
    {
        failures.Clear();
        priorFrameMs=priorLatency=0;
    }

    public Incident Check(Entry e)
    {
        if (e.Game?.Event==Moment.Death) return Incident.Death;
        if (e.Game?.Event==Moment.DutyWipe) return Incident.Wipe;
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
            if (!failures.TryGetValue(e.Source,out var run) || run.Row!=row || e.Utc-run.Start>TimeSpan.FromSeconds(10))
                run=(e.Utc,row,0);
            failures[e.Source]=(run.Start,row,run.Count+1);
            return run.Count==2 ? Incident.RepeatedAction : Incident.None;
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
