using System.IO.Compression;
using System.Numerics;
using System.Text.Json;
using SentinelCore.Diagnostics;

namespace SentinelRewind;

internal static class GameplayTests
{
    internal static void Run(Action<bool,string> check)
    {
        const uint me=395840987, target=309876558;
        var panels=new PanelStates();
        foreach (var panel in Enum.GetValues<DutyPanel>())
        {
            check(!panels.Changed(panel,false) && panels.Changed(panel,true) && !panels.Changed(panel,true) &&
                panels.Changed(panel,false),"Record one shown and one hidden event for "+panel);
        }
        var labels=new Aliases();
        var alias=labels.Label(target,true);
        check(alias=="Player 1" && labels.Label(target,true)==alias && labels.Label(77,true)=="Player 2" &&
            labels.Label(88,false)=="Target 1","Stable pseudonyms");
        labels.Clear();
        check(labels.Label(77,true)=="Player 1" && labels.Label(0,false)==null,"No identity across resets");
        check(ActionBuffer.Destination(me,me,target)==Aim.Self && ActionBuffer.Destination(target,me,target)==Aim.CurrentTarget &&
            ActionBuffer.Destination(0xE0000000,me,target)==Aim.None,"Resolve self, selected and null targets");
        check(ActionBuffer.Role(target,me,target)==Participant.Target && ActionBuffer.Role(44,me,target)==Participant.Other &&
            ActionBuffer.Role(me,0,0)==Participant.None,"Classify incoming events");
        var now=new DateTime(2026,1,2,12,1,0,123,DateTimeKind.Utc);
        var buffer=new ActionBuffer();
        buffer.Bind(me,target,alias);
        var state=buffer.Capture();
        var note=new ActionNote(now,Moment.RequestAccepted,Participant.Self,Aim.CurrentTarget,1,16500,Alias:state.Alias);
        for (int i=0;i<ActionBuffer.Limit+3;i++) buffer.Push(note,state.Epoch);
        var found=new List<ActionNote>();
        check(buffer.Drain(found)==3 && found.Count==ActionBuffer.Limit,"Bound callback queue and report overflow");
        buffer.Push(note,state.Epoch);
        buffer.Bind(0,0);
        buffer.Bind(target,me);
        buffer.Push(note,state.Epoch);
        check(buffer.Drain(found)==0 && found.Count==0,"Reject callbacks from a stale session");
        var spot=Spot.Read(new Vector3(1.125f,20,-4),.123f);
        check(spot?.Y==20 && Spot.Read(new(float.NaN,0,0),0)==null,"Exclude invalid coordinates");
        var totals=new EffectTotals(1,0,0,0,0).Add(3,16,1,64).Add(4,50,2,0).Add(14,5,0,0);
        check(totals is { Damage:65552, Healing:50, Hits:1, AppliedStatuses:1 }, "Sum extended damage, healing and statuses");
        var area=new Area(99,"Arena",106,23,"Challenge","MCH",100);
        var ability=new Ability(16500,"Air Anchor",AbilityKind.Weaponskill,0,40000);
        var action=new Gameplay(Moment.RequestAccepted,area,Aim:Aim.CurrentTarget,Action:ability,
            Location:spot,Alias:alias,Distance:10.5f);
        var recorder=new Recorder();
        var policy=new Settings().Policy;
        void Push(Gameplay e,int offset=0) => recorder.Observe(new(now.AddSeconds(offset),SignalSource.Rewind,
            Observation:Observation.Gameplay,Game:e));
        recorder.Configure(policy,now.AddMinutes(-1));
        Push(action,-10);
        Push(action with {Event=Moment.ActionEffect,Effects=totals},-9);
        Push(action with {Event=Moment.ActionEffect,Actor=Participant.Other,Aim=Aim.Self,Alias=null},-8);
        Push(new(Moment.Position,area,Location:spot,Speed:2.3f),-7);
        Push(new(Moment.Death,area,Location:spot),-6);
        Push(new(Moment.Revived,area,Location:spot),-4);
        Push(new(Moment.DutyStarted,area));
        var snapshot=recorder.Freeze(now,1,[]) with {Runtime=new RuntimeInfo("English","build","15",TimeSpan.Zero,ActionFeed.RequestsAndEffects,true)};
        check(snapshot.Counts is {Submitted:1, Confirmed:1, Incoming:1, Positions:1, Deaths:1, DutyStarts:1},
            "Count local requests, confirmations and incoming effects separately");
        using var memory=new MemoryStream();
        Archive.Write(memory,snapshot,null);
        memory.Position=0;
        using var zip=new ZipArchive(memory);
        string Read(string file)
        {
            using var sr=new StreamReader(zip.GetEntry(file)!.Open());
            return sr.ReadToEnd();
        }
        string text=Read("report.txt");
        check(text.Contains(".123 INFO Self [-10.0s] Submitted Air Anchor") && text.Contains("-> Player 1") &&
            text.Contains("DBUG Movement") && text.Contains("Confirmed") && text.Contains("WARN Game") &&
            text.Contains("English") && text.Contains("Arena"),"Timestamped readable action and movement export");
        string data=Read("gameplay.json");
        using var parsed=JsonDocument.Parse(data);
        check(parsed.RootElement.GetArrayLength()==7 && parsed.RootElement[0].GetProperty("RelativeSeconds").GetInt32()==-10 &&
            parsed.RootElement[1].GetProperty("Data").GetProperty("Effects").GetProperty("Damage").GetInt64()==65552 &&
            data.Contains("Location") && data.Contains("Player 1"),"Structured gameplay detail and relative time");
        foreach (var file in zip.Entries)
        {
            var body=Read(file.Name);
            check(!body.Contains(me.ToString()) && !body.Contains(target.ToString()) && !body.Contains("EntityId"),
                "No actor handles in "+file.Name);
        }
        recorder.Clear();
        recorder.Configure(policy with {MonitorPositions=false,MonitorCombat=false},now);
        Push(action);
        Push(new(Moment.StatusGained,area,StatusRow:213));
        Push(new(Moment.Position,area,Location:spot));
        Push(new(Moment.Revived,area,Location:spot));
        var filtered=recorder.Freeze(now,5,[]);
        check(filtered.Events.Length==1 && filtered.Events[0].Game is {Event:Moment.Revived,Location:null},
            "Action and coordinate preferences also enforced by recorder");
    }
}
