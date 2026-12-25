using SentinelCore.Diagnostics;
using SentinelCore.Ipc;
namespace SentinelRewind;
internal static class ProblemTests
{
    internal static void Run(Action<bool,string> check)
    {
        var pending=new ReportRequest();
        check(!pending.Queue("SentinelWorkshop"),"Never enqueue before first logged-in tick");
        check(!pending.Take(true,out _),"Arm without phantom requests");
        check(!pending.Queue(null)&&!pending.Queue("Private label")&&!pending.Queue("MappingTheRealm"),
            "Reject arbitrary text and non-Sentinel dependency aliases");
        check(Task.Run(()=>pending.Queue("SentinelWorkshop")).GetAwaiter().GetResult()&&!pending.Queue("SentinelAzure"),
            "Accept a single cross-thread request and never replace it");
        check(pending.Take(true,out var service)&&service.Service==Service.SentinelWorkshop&&service.FocusUtc==null&&!pending.Take(true,out _),"Consume exactly once");
        check(pending.Queue("")&&pending.Take(true,out var general)&&general==default,"Generic Hub capture");
        pending.Queue("SentinelRelay");
        pending.Clear();
        check(!pending.Queue("")&&!pending.Take(true,out _),"No carryover on character change");
        pending.Queue("SentinelRoster");
        check(!pending.Take(false,out _)&&!pending.Take(true,out _),"Suppress requests across logout or pending export");
        int accepted=0;
        Parallel.For(0,32,_=>{if(pending.Queue("SentinelAzure"))Interlocked.Increment(ref accepted);});
        check(accepted==1,"Single slot under concurrent calls");
        pending.Clear(close:true);
        check(!pending.Take(true,out _)&&!pending.Queue(""),"Disposal is permanent");
        var now=DateTime.UtcNow;
        var recorder=new Recorder();
        var settings=new Settings{Repeats=1,DelaySeconds=2,BurstSeconds=700};settings.Normalize();
        check(settings is {Repeats:2,DelaySeconds:10,BurstSeconds:180},"Repair unsafe thresholds");
        recorder.Configure(settings.Policy,now);
        var watch=new Watch();
        var sample=new Synthesis(3,0,200,200,0,300,40,40,true);
        var step=Trace.Read(new WorkflowState("Running","PrivateLabel","PrivateTarget",0,2),sample)!;
        void Tick(int sec,Trace? trace,bool blocked=false)=>watch.Tick(sec*1000,now.AddSeconds(sec),recorder,
            SignalSource.Workshop,trace,null,blocked,false,false,false,false,10);
        Tick(0,step);Tick(1,step);Tick(8,step,true);Tick(9,step);Tick(11,step);
        check(!recorder.Freeze(now.AddSeconds(11),5,[]).Events.Any(e=>e.Bookmark!=Incident.None),"Exclude blocked seconds");
        Tick(19,step);Tick(20,step);
        var shot=recorder.Freeze(now.AddSeconds(20),5,[]);
        check(shot.Events.Count(e=>e.Bookmark==Incident.Synthesis)==1,"One suspected synthesis stall until progress changes");
        var issue=Issue.Diagnose(shot,null);
        check(issue.Service==Service.SentinelWorkshop&&issue.Text.Contains("durability 40/40")&&!issue.Text.Contains("Private"),"Positive structured evidence only");
        check(issue.Short.Length<1800&&issue.Text.Contains("10 s"),"Bound short report and supply duration");
        Tick(21,step with{Craft=sample with{Progress=40}});Tick(22,null);
        Tick(33,step with{Phase=Stage.Waiting,Craft=null});Tick(100,step with{Phase=Stage.Waiting,Craft=null});
        check(recorder.Freeze(now.AddSeconds(100),5,[]).Events.Count(e=>e.Bookmark!=Incident.None)==1,"Ordinary waits stay unmarked");
        var arena=Trace.Read(new WorkflowState("Running","Carnivale · Stage 12","Private step"),source:SignalSource.Azure)!;
        var other=Trace.Read(new WorkflowState("Running","Carnivale · Stage 13","Private step"),source:SignalSource.Azure)!;
        check(arena.ArenaStage==12&&arena.Display.Contains("stage 12")&&!arena.Display.Contains("Private"),"Allowlist stage numbers only");
        var serialized=System.Text.Json.JsonSerializer.Serialize(arena);
        check(!serialized.Contains("LocalTask")&&!serialized.Contains("Private"),"Do not export local task tokens or labels");
        check(Trace.Read(new WorkflowState("Running","Basket","Review"),source:SignalSource.Exchange)!.Activity==Activity.Purchase,
            "Provider fallback for Exchange");
        var timed=Trace.Read(new WorkflowState("Waiting","Fishing","Waiting for window",RemainingSeconds:300,Dependency:"Fishing"))!;
        check(timed.Intentional,"Timed and fishing waits suppress stall hints");
        Entry[] attempts=[
            new(now,SignalSource.Azure,SignalKind.Started),
            new(now.AddSeconds(1),SignalSource.Azure,Trace:arena),
            new(now.AddSeconds(2),SignalSource.Azure,SignalKind.UnexpectedStop),
            new(now.AddSeconds(3),SignalSource.Azure,SignalKind.Started),
            new(now.AddSeconds(4),SignalSource.Azure,Trace:other),
            new(now.AddSeconds(5),SignalSource.Azure,SignalKind.ActivityCompleted)];
        check(!RunComparison.Compare(attempts).Any(),"Do not equate other workflow tasks");
        attempts[4]=attempts[4] with{Trace=arena};
        check(RunComparison.Compare(attempts).Single().Label=="Azure","Compare equivalent workflow tasks");
        var detector=new IncidentDetector();
        Entry Request(int s)=>new(now.AddSeconds(s),SignalSource.Train,SignalKind.TeleportRequested);
        check(detector.Check(Request(0),2,10)==Incident.None&&detector.Check(Request(12),2,10)==Incident.None&&
            detector.Check(Request(13),2,10)==Incident.Teleports,"Bound repeated teleport attempts");
        Entry Duty(int sec,uint duty,Moment kind)=>new(now.AddSeconds(sec),SignalSource.Rewind,Observation:Observation.Gameplay,
            Game:new(kind,new Area(1,"",0,duty,"","",1)));
        var rows=new[]{Duty(1,3,Moment.DutyStarted),Duty(3,3,Moment.DutyWipe),Duty(6,3,Moment.DutyRestarted),Duty(12,3,Moment.DutyCompleted)};
        check(RunComparison.Compare(rows).Single().Label=="Duty #3","Compare same duty");
        rows[3]=Duty(15,4,Moment.DutyCompleted);
        check(!RunComparison.Compare(rows).Any(),"Do not mix duties");
        check(RunData.Measure(rows) is {DamageTaken:null,HealingDone:null,Interrupted:null},"Unknown outcomes");
        var focusRequests=new ReportRequest();
        focusRequests.Take(true,out _);
        var history=new Recorder();
        history.Configure(settings.Policy with{RetentionMinutes=1},now);
        var direction=new DateTimeOffset(now).ToUnixTimeMilliseconds();
        var after=now.AddSeconds(3);
        bool QueueFocus(long stamp)=>focusRequests.QueueFocus(stamp,history,null,after);
        check(!QueueFocus(direction)&&!QueueFocus(-1)&&!QueueFocus(long.MaxValue),"Missing and invalid coverage is rejected synchronously");
        history.Observe(new(now,SignalSource.Rewind,Observation:Observation.FrameSample));
        check(!QueueFocus(direction),"Frame samples alone cannot open a timeline");
        history.Observe(new(now,SignalSource.Azure,SignalKind.ActivityCompleted));
        var shotAtFocus=history.Freeze(after,1,[]);
        check(!QueueFocus(direction+2000)&&!QueueFocus(direction+4000),"Reject gaps and future timestamps");
        check(Task.Run(()=>QueueFocus(direction)).GetAwaiter().GetResult()&&!focusRequests.Queue("SentinelAzure"),
            "Accept covered worker focus without UI work or request replacement");
        check(focusRequests.Take(true,out var focus)&&focus.FocusUtc==direction&&focus.Service==null&&!focusRequests.Take(true,out _),
            "Consume focus once without triggering capture");
        check(focusRequests.Queue("")&&!QueueFocus(direction),"Focus cannot replace a pending report");
        focusRequests.Take(true,out _);
        QueueFocus(direction);
        focusRequests.Clear();
        check(!focusRequests.Take(true,out _),"No pending timeline jump after session change");
        history.Clear();
        check(!QueueFocus(direction)&&focusRequests.QueueFocus(direction,history,shotAtFocus,after),"Find retained frozen evidence only when present");
        focusRequests.Take(true,out _);
        check(!focusRequests.QueueFocus(direction,history,shotAtFocus,now.AddSeconds(61)),"Frozen previews do not bypass retention");
        focusRequests.Clear(close:true);
        check(!focusRequests.QueueFocus(direction,history,shotAtFocus,after),"Closed dispatch rejects focus");
    }
}
