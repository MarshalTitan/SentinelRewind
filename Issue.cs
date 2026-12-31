using SentinelCore.Diagnostics;

namespace SentinelRewind;

internal sealed record RunData(int[] Actions,int? Interrupted,int? DamageTaken,int? HealingDone)
{
    internal static RunData Measure(IEnumerable<Entry> events)
    {
        var self=events.Where(e=>e.Game!=null).Select(e=>e.Game!).ToArray();
        static int? Sum(IEnumerable<long?> values)
        {
            var positive=values.Where(x=>x>0).ToArray();
            return positive.Length>0?(int)Math.Min(int.MaxValue,positive.Sum()??0):null;
        }
        return new(self.Where(g=>g is {Actor:Participant.Self,Event:Moment.ActionEffect,Action:not null})
                .Select(g=>(int)g.Action!.Value.Row).Take(4096).ToArray(),
            self.Any(g=>g.Actor==Participant.Self&&g.Event==Moment.CastEnded)?self.Count(g=>g.Actor==Participant.Self&&g.EarlyEnd):null,
            Sum(self.Select(g=>g.Received?.Damage)),Sum(self.Where(g=>g.Actor==Participant.Self).Select(g=>g.Effects?.Healing)));
    }
}

internal sealed record RunComparison(string Label,Entry Success,Entry Failure,string[] Lines)
{
    internal static IEnumerable<RunComparison> Compare(Entry[] events)
    {
        Dictionary<string,int> starts=[];
        Dictionary<(string,int?,bool),(Entry Start,Entry End,RunData Data,int Motion)> runs=[];
        for(int i=0;i<events.Length;i++)
        {
            var e=events[i];
            bool duty=e.Game is {Area.Duty:>0};
            if(duty && e.Game?.Event is not (Moment.DutyStarted or Moment.DutyRestarted or Moment.DutyWipe or Moment.DutyCompleted or Moment.DutyLeft))continue;
            if(!duty && e.Kind is not (SignalKind.Started or SignalKind.ActivityCompleted or SignalKind.WorkflowFailed or SignalKind.UnexpectedStop or SignalKind.Stopped or SignalKind.Cancelled))continue;
            string key=duty?"Duty #"+e.Game!.Area.Duty:e.Source.ToString();
            if(e.Kind==SignalKind.Started||e.Game?.Event is Moment.DutyStarted or Moment.DutyRestarted){starts[key]=i;continue;}
            if(!starts.Remove(key,out var from)||e.Kind is SignalKind.Stopped or SignalKind.Cancelled||e.Game?.Event==Moment.DutyLeft)continue;
            var segment=events[from..(i+1)];
            var ok=e.Kind==SignalKind.ActivityCompleted || e.Game?.Event==Moment.DutyCompleted;
            int? criterion=null;
            if(!duty)
            {
                var traces=segment.Where(x=>x.Source==e.Source && x.Trace is {Phase:Stage.Running or Stage.Waiting})
                    .Select(x=>x.Trace!).ToArray();
                if(traces.Length==0||traces[0].LocalTask==null||traces.Any(x=>x.LocalTask!=traces[0].LocalTask))continue;
                criterion=traces[0].LocalTask;
            }
            runs[(key,criterion,ok)]=(events[from],e,RunData.Measure(segment),segment.Count(x=>x.Game?.Event==Moment.MovementStarted));
        }
        foreach(var ((key,criterion,ok),a) in runs)
        {
            if(!ok||!runs.TryGetValue((key,criterion,false),out var b))continue;
            static string Numbers(RunData r)=>$"{r.Actions.Length} effects · {r.Interrupted?.ToString()??"?"} early endings";
            static string Sequence(RunData r)=>string.Join(", ",r.Actions.TakeLast(10));
            yield return new(key,a.End,b.End,[
                $"{key} · last success {(a.End.Utc-a.Start.Utc).TotalSeconds:0}s · {a.Motion} movement starts · {Numbers(a.Data)}",
                $"Last failure {(b.End.Utc-b.Start.Utc).TotalSeconds:0}s · {b.Motion} movement starts · {Numbers(b.Data)}",
                $"Success · action rows {Sequence(a.Data)}", $"Failure · action rows {Sequence(b.Data)}"]);
        }
    }
}

internal sealed record Issue(Service Service,Entry? At,string[] Lines,RunComparison[] Comparisons)
{
    internal string Text=>string.Join("\n",Lines.Concat(Comparisons.SelectMany(c=>c.Lines)));
    internal string Short=>string.Join("\n",Lines.Take(7));
    internal static Issue Diagnose(Snapshot snapshot,Service? requested)
    {
        var rows=snapshot.Events;
        bool Relevant(Entry e)=>requested==null||e.Service==requested||Watch.ServiceFor(e.Source)==requested;
        var pivot=rows.LastOrDefault(e=>Relevant(e)&&e.Bookmark!=Incident.None);
        if(pivot.Utc==default)pivot=rows.LastOrDefault(e=>Relevant(e)&&e.Level!=Severity.Info);
        bool incident=pivot.Utc!=default;
        if(!incident)pivot=rows.LastOrDefault(e=>Relevant(e)&&(e.Trace!=null||e.Navigation!=null||e.Work!=null));
        var service=requested??pivot.Service??(pivot.Utc==default?Service.SentinelRewind:Watch.ServiceFor(pivot.Source));
        var source=Watch.SourceFor(service);
        var deps=snapshot.Dependencies;
        var version=deps.FirstOrDefault(d=>d.Service==service).Version?.ToString()??"unknown";
        DateTime time=incident?pivot.Utc:snapshot.EndUtc;
        var before=rows.TakeWhile(e=>e.Utc<=time).ToArray();
        var context=before.Where(e=>time-e.Utc<TimeSpan.FromMinutes(2)).ToArray();
        var trace=before.LastOrDefault(e=>e.Source==source&&e.Trace!=null).Trace;
        string Event(Moment kind)
        {
            var row=context.LastOrDefault(e=>e.Game?.Event==kind&&e.Game.Actor==Participant.Self).Game?.Action;
            return row is {} action?$"{action.Name} #{action.Row}":"unavailable";
        }
        var last=context.LastOrDefault(e=>e.Game!=null).Game;
        var vitals=context.LastOrDefault(e=>e.Game?.Vitals!=null).Game?.Vitals;
        var target=context.LastOrDefault(e=>e.Game?.Event==Moment.TargetChanged).Game;
        var frames=context.LastOrDefault(e=>e.Performance.Count>0).Performance;
        var latency=context.LastOrDefault(e=>e.Game?.LatencyMs!=null).Game?.LatencyMs;
        string observation=incident?(pivot.Bookmark!=Incident.None?pivot.Bookmark.ToString():pivot.Action):"No incident detected in this capture";
        if(incident&&WorkReport.Related(pivot))observation=WorkReport.Problem(pivot);
        int duration=pivot.Duration;
        if(duration==0 && incident)
        {
            var start=before.LastOrDefault(e=>e.Source==source && (e.Kind==SignalKind.Started || e.Trace?.Phase==Stage.Running));
            if(start.Utc!=default && pivot.Kind is SignalKind.UnexpectedStop or SignalKind.WorkflowFailed)
                duration=(int)(time-start.Utc).TotalSeconds;
        }
        var lines=new List<string>{
            $"{service} {version} · local observations",
            $"Suspected issue · {observation}",
            $"Workflow · {trace?.Display??"no structured step recorded"}",
            $"{(pivot.Duration>0?"Observed duration":"Last active step duration")} · {(duration>0?duration+" s":"unavailable")}",
            $"Last local effect · {Event(Moment.ActionEffect)}",
            $"Last rejected action · {Event(Moment.RequestRejected)}",
            $"Timing · {(frames.AverageMs>0?$"{1000/frames.AverageMs:0} FPS":"FPS unknown")} · response {latency?.ToString()??"?"} ms",
            $"Anchor · {time:HH:mm:ss} UTC · nearby observations may be unrelated",
            last==null?"No game state recorded":$"Job #{last.Area.JobRow} Lv. {last.Area.Level} · zone #{last.Area.Territory} · duty #{last.Area.Duty}",
            vitals is {} hp?$"HP {hp.Hp}/{hp.MaxHp} · MP {hp.Mp}/{hp.MaxMp} · CP {hp.Cp}":"Resources unavailable",
            target==null?"No recent target change":$"Latest target · {target.Aim} · distance {target.Distance?.ToString("0.0")??"?"}",
        };
        if(context.LastOrDefault(e=>e.Service==service && e.Navigation!=null).Navigation is {} movement)
            lines.Insert(2,"Navigation · "+movement.Display);
        lines.AddRange(TravelReport.Details(context,service,snapshot.Policy.MonitorPositions && snapshot.Policy.MonitorGame));
        if(WorkReport.Related(pivot))
        {
            if(before.LastOrDefault(e=>e.Source==source&&e.Work!=null).Work is {} work)
                lines.Insert(2,"Automation · "+work.Display);
            int retries=context.Count(e=>e.Source==source&&(e.Kind is SignalKind.Recovery or SignalKind.Resumed||e.Navigation?.Code=="Recovery"));
            lines.Add($"Recent recovery and resume events · {retries}");
        }
        if(last is {} g)
            lines.Add($"Conditions · in combat {g.InCombat?.ToString()??"unknown"} · mounted {g.Mounted?.ToString()??"unknown"} · airborne {g.Flying?.ToString()??"unknown"}");
        if(pivot.Finding==Incident.Synthesis)lines.Add("Quality was full with no change in synthesis progress across the observation interval.");
        if(pivot.Finding==Incident.InactiveCombat)lines.Add("Combat with a targetable enemy. No local effect observed. Check encounter mechanics.");
        foreach(var e in context.Where(e=>e.Level==Severity.Error||e.Trace!=null||e.Source==source && e.Kind!=null).TakeLast(8))
            lines.Add($"{e.Utc:HH:mm:ss} · {e.Source} · {e.Trace?.Display??e.Action}");
        foreach(var d in deps.Where(d=>d.Service==service||d.Loaded))lines.Add($"{d.Service} · {d.State} {d.Version}");
        return new(service,incident?pivot:null,[..lines],[..RunComparison.Compare(rows)]);
    }
}
