using SentinelCore.Diagnostics;
using System.IO.Compression;

namespace SentinelRewind;

internal static class ReviewTests
{
    private static readonly Area Place=new(123,"Arena",456,12,"Challenge","BLU",80,36);
    private static readonly Ability Instant=new(23,"Ability",AbilityKind.Ability,0,15000);
    private static readonly Gameplay Effect=new(Moment.ActionEffect,Place,Action:Instant,LatencyMs:340,
        Effects:new(1,1400,20,1,0),Received:new(1,100,20,1,0));
    private static Entry At(DateTime utc,Gameplay game) =>
        new(utc,SignalSource.Rewind,Observation:Observation.Gameplay,Game:game);

    internal static DateTime Populate(Feature feature)
    {
        var stamp=DateTime.UtcNow;
        var journal=feature.History;
        journal.Observe(At(stamp,new(Moment.StatusGained,Place,StatusRow:77,Status:"Status")));
        journal.Observe(At(stamp,new(Moment.Vitals,Place,Vitals:new(2400,6000,5800,10000,0,0))));
        journal.Observe(At(stamp,Effect));
        journal.Observe(At(stamp,new(Moment.Death,Place)));
        if (!feature.Focus(new DateTimeOffset(stamp).ToUnixTimeMilliseconds())) throw new Exception("Missing focus");
        return stamp;
    }

    internal static void Run(Action<bool,string> assert)
    {
        var now=DateTime.UtcNow;
        var config=new Settings{RetentionMinutes=10};
        using var feature=Demo.Create(config);
        var time=Populate(feature);
        var snapshot=feature.History.Freeze(DateTime.UtcNow,10,[]);
        var view=new Review(snapshot,SpanUtc.Of(snapshot,60,null),Lane.All,null);
        assert(feature.Selection?.Game?.Event==Moment.Death && config.Page==0,"Death focus wins over neighboring effects");
        assert(!feature.Focus(0) && !feature.Focus(long.MaxValue),"Out of retention and invalid timestamps rejected");
        assert(Review.Find(snapshot,time.AddSeconds(-70))==null,"Do not focus unrelated times");
        assert(view.Active.Length==1 && view.Active[0].Game?.StatusRow==77,"Sampled status at selection");
        assert(view.Last[(int)Metric.HP]==40 && view.Last[(int)Metric.MP]==58 &&
            view.Last[(int)Metric.FPS]>55 && view.Last[(int)Metric.Latency]==340,"Independent chart scales");
        assert(view.Sequence.Length==1 && view.BookmarkCount==4,"Actions, navigation and gameplay markers");
        assert(view.Ticks.Any(x=>x?.Game?.Event==Moment.Death),"Preserve important markers on crowded ticks");
        var filtered=new Review(snapshot,SpanUtc.Of(snapshot,30,time),Lane.Incoming|Lane.Life,null);
        assert(filtered.Rows.Length==2 && filtered.Rows[0].Bookmark==Incident.Death,"Union filter preserves latest first");
        assert(Review.Classify(At(now,Effect)).HasFlag(Lane.Actions|Lane.Incoming|Lane.Healing|Lane.Latency),"Direct effects on self");
        assert(!Review.Classify(At(now,Effect with {Received=null})).HasFlag(Lane.Incoming),"Exclude others' damage");
        var interrupted=new Gameplay(Moment.CastEnded,Place,Participant.Target,Action:Instant,
            CastMs:750,ExpectedMs:3000,Hostile:true,MovedDuringCast:true);
        assert(interrupted.EarlyEnd && Review.Classify(At(now,interrupted)).HasFlag(Lane.Enemy|Lane.Issues),
            "Hostile cast and early end");
        assert(!(interrupted with {CastMs=2750}).EarlyEnd,"Allow sample jitter");
        assert(Review.Raw(At(now,interrupted)).Any(x=>x.Contains("MovedDuringCast")),"Detailed local data");
        assert(SpanUtc.Of(snapshot,10,snapshot.EndUtc.AddHours(-3)).Start==snapshot.EndUtc.AddMinutes(-10),
            "Clamp panning at start");
        assert(SpanUtc.Of(snapshot,1800,time).End==snapshot.EndUtc,"Clamp panning at end");

        assert(CastState.Remaining(3,2)==1000 && CastState.Remaining(3,float.NaN)==0 &&
            CastState.Remaining(3,4)==0,"Compute remaining time without extrapolating partial bars");
        var enemy=new Recorder();
        enemy.Configure(config.Policy with {MonitorEnemies=false},now);
        enemy.Observe(At(now,interrupted with { Actor=Participant.Enemy }));
        enemy.Observe(At(now,interrupted));
        assert(enemy.Freeze(now,1,[]).Events.Single().Game?.Actor==Participant.Target,"Nearby NPC preference preserves targeted casts");
        enemy.Configure(config.Policy,now);
        enemy.Observe(At(now,interrupted with { Actor=Participant.Enemy }));
        assert(enemy.Freeze(now,1,[]).Events.Last().Game?.Actor==Participant.Enemy,"Sample additional hostile NPC bars");
        var clock=new ResponseClock();
        var request=new ActionNote(now,Moment.RequestAccepted,Participant.Self,Aim.Self,1,23,Sequence:22,Tick:800);
        var reply=request with {Event=Moment.ActionEffect,Tick=1040};
        assert(clock.Sample(request,Instant)==null && clock.Sample(reply with {Sequence=23},Instant)==null &&
            clock.Sample(reply with {Actor=Participant.Other},Instant)==null && clock.Sample(reply,Instant)==240 &&
            clock.Sample(reply,Instant)==null,"Measure local instant once per matching sequence");
        clock.Sample(request,Instant with {BaseCastMs=1500});
        assert(clock.Sample(reply,Instant)==null,"Exclude natural cast durations");
        clock.Sample(request,Instant);
        clock.Reset();
        assert(clock.Sample(reply,Instant)==null,"Reject stale latency samples");
        var history=new Recorder();
        history.Configure(config.Policy,now);
        for (int i=0;i<5;i++) history.Receive(new(SignalSource.Azure,SignalKind.ActionFailed,99998),now.AddSeconds(i));
        history.Receive(new(SignalSource.Workshop,SignalKind.UnexpectedStop),now.AddSeconds(6));
        history.Receive(new(SignalSource.Train,SignalKind.Stopped),now.AddSeconds(7));
        history.Receive(new(SignalSource.Leves,SignalKind.WorkflowFailed),now.AddSeconds(8));
        var frames=new Frames();
        frames.Record(180);
        history.Observe(new(now.AddSeconds(9),SignalSource.Rewind,Observation:Observation.FrameHitch,Performance:frames));
        history.Observe(At(now.AddSeconds(10),new(Moment.DutyWipe,Place)));
        var flagged=history.Freeze(now.AddSeconds(11),1,[]);
        assert(flagged.Events.Where(e=>e.Bookmark!=Incident.None).Select(e=>e.Bookmark)
            .SequenceEqual(new[]{Incident.RepeatedAction,Incident.UnexpectedStop,Incident.WorkflowError,Incident.FrameDrop,Incident.Wipe}),
            "Deduplicate failure burst, ignore normal stop, mark workflow and performance incidents");
        using var mem=new MemoryStream();
        Archive.Write(mem,flagged,null);
        mem.Position=0;
        using var zip=new ZipArchive(mem);
        using var reader=new StreamReader(zip.GetEntry("diagnostics.json")!.Open());
        var body=reader.ReadToEnd();
        assert(body.Contains("Workflow") && body.Contains("Azure") && body.Contains("Bookmarks") &&
            !body.Contains("99998") && !body.Contains("Sequence"),"Sanitize workflow diagnostics");
        history.Clear();
        history.Configure(config.Policy with {MonitorLatency=false,IncidentMask=Incident.None},now);
        history.Observe(At(now,Effect));
        history.Observe(At(now,new(Moment.Death,Place)));
        var disabled=history.Freeze(now,1,[]);
        assert(disabled.Events.Length==2 && disabled.Events.All(e=>e.Bookmark==Incident.None && e.Game?.LatencyMs==null),
            "Disable bookmarks separately from normal collection");
    }
}
