using System.IO.Compression;
using System.Text.Json;
using SentinelCore.Diagnostics;

namespace SentinelRewind;

internal static class AutomationTests
{
    internal static void Run(Action<bool,string> check)
    {
        const SignalSource leves=SignalSource.Leves, workshop=SignalSource.Workshop;
        const string label="Private example";
        string Live(string code,string problem="None")=>JsonSerializer.Serialize(new
        {
            Active=true,Paused=false,Code=code,Diagnostic=problem,Status=label,Owner=label,Order=label,Destination=label,
            Allowances=74,Reserve=10,Spent=20,Accepted=20,Deliveries=60,Done=20,Total=50,Missing=0
        });
        string Batch(string step,string problem="None")=>JsonSerializer.Serialize(new
        {
            Batch=step,Diagnostic=problem,Short=2,Intermediate=12,Crafts=8,Done=3,Total=12,Status=label
        });
        foreach(var bad in new[]{"",null,"{","{}",new string(' ',16385),"""{"Active":true,"Code":"Pickup","Code":"Reward"}""",
            Live("4"),Live("Pickup,Reward"),Live(label),"""{"Active":false,"Code":"HandIn"}"""})
            check(WorkSample.Read(leves,bad)==null,"reject unknown or malformed workflow");
        check(WorkSample.Read(leves,Live("Pickup",label)) is {Problem:WorkProblem.None,Deliveries:60,Allowances:74},
            "discard raw diagnostic text");
        check(WorkSample.Read(workshop,Batch("None"))==null&&WorkSample.Read(workshop,Batch("Blocked")) is {Missing:2},
            "distinguish idle Workshop from blocked production");
        check(WorkSample.Read(leves,"""{"Active":true,"Code":"Pickup","Accepted":-9,"Allowances":120,"Spent":null}""")
            is {Accepted:-1,Allowances:-1,Spent:-1},"unknown counters are not zero");
        var now=DateTime.UtcNow;
        var policy=new Settings().Policy;
        var history=new Recorder();
        var flow=new WorkWatch(leves);
        var production=new WorkWatch(workshop);
        void Reset()
        {
            history.Clear();
            history.Configure(policy,now);
            flow.Clear();
            production.Clear();
        }
        void Poll(WorkWatch source,int second,WorkSample? sample,bool blocked=false)=>
            source.Poll(history,sample,second*1000L,now.AddSeconds(second),blocked,10);
        Snapshot Shot()=>history.Freeze(now.AddSeconds(90),5,[new(Service.SentinelLeves,Availability.Loaded,new Version(1,2,3,4))]);
        int Marks()=>Shot().Events.Count(e=>e.Bookmark!=Incident.None);
        var pickup=WorkSample.Read(leves,Live("Pickup"))!;
        var running=WorkSample.Read(workshop,Batch("Running"))!;
        Reset();
        for(int i=0;i<20;i++)Poll(flow,i,pickup);
        check(Marks()==1&&Shot().Events.Last().Work?.Problem==WorkProblem.Dialogue,"one stall per episode");
        Reset();
        for(int i=0;i<14;i++)Poll(flow,i,pickup,i==7);
        Poll(flow,31,pickup);Poll(flow,32,null);
        for(int i=33;i<50;i++)Poll(flow,i,pickup with {Paused=true});
        check(Marks()==0,"exclude loading, sample gaps and pause");
        Reset();
        for(int i=0;i<=5;i++)Poll(flow,i,pickup with {Step=WorkStep.HandIn,Deliveries=i,Spent=10,Accepted=1});
        check(Marks()==0,"six deliveries do not consume six allowances");
        Poll(flow,6,pickup with {Spent=10,Accepted=3});
        check(Shot().Events.Last().Work?.Problem==WorkProblem.Allowance,"impossible acceptance cost");
        Reset();
        for(int i=0;i<=3;i++)Poll(flow,i,pickup with {Retries=i});
        check(Shot().Events.Last().Bookmark==Incident.Leves,"repeated pickup retries");
        Reset();
        for(int i=0;i<=32;i++)Poll(production,i,running with {Missing=0});
        check(Marks()==1&&Shot().Events.Last().Work?.Problem==WorkProblem.Subcraft,"possible subcraft stall");
        Reset();
        for(int i=0;i<=32;i++)Poll(production,i,running with {Missing=0,Gathered=i});
        check(Marks()==0,"material progress resets the stall clock");
        Poll(production,33,running with {Step=WorkStep.Blocked});
        check(Shot().Events.Last().Work?.Problem==WorkProblem.MissingMaterials,"blocked ingredient shortage");
        Reset();
        foreach(var reason in Enum.GetValues<WorkProblem>().Skip(1))
        {
            var row=WorkSample.Read(leves,Live("HandIn",reason.ToString()));
            Poll(flow,0,row);Poll(flow,1,row);
            check(Shot().Events.Last().Work?.Problem==reason&&Shot().Events.Last().Bookmark==Incident.Leves,
                "structured issue "+reason);
        }
        check(Marks()==Enum.GetValues<WorkProblem>().Length-1,"coalesce unchanged diagnostics");
        foreach(var reason in new[]{"Quality","Progress","Ownership","Capacity"})
            Poll(production,2,WorkSample.Read(workshop,Batch("Blocked",reason)));
        for(int i=0;i<3;i++)history.Observe(new(now.AddSeconds(3+i),leves,SignalKind.Recovery));
        check(Shot().Events.Last().Bookmark==Incident.StateLoop,"repeated recovery");
        var snapshot=Shot();
        var report=WorkReport.Copy(snapshot);
        check(report.Contains("1.2.3.4")&&report.Contains("hand-ins 60")&&report.Contains("recovery")&&
            report.Contains("inventory capacity")&&!report.Contains(label),"sanitized one-click automation report");
        var issue=Issue.Diagnose(snapshot,Service.SentinelWorkshop);
        check(issue.Text.Contains("inventory capacity")&&!issue.Text.Contains(label),"focused report");
        using(var stream=new MemoryStream())
        {
            Archive.Write(stream,snapshot with {Report=issue},null);
            stream.Position=0;
            using var zip=new ZipArchive(stream);
            foreach(var item in zip.Entries)
            {
                using var reader=new StreamReader(item.Open());
                string contents=reader.ReadToEnd();
                check(!contents.Contains(label),"no provider text in "+item.Name);
                if(item.Name=="diagnostics.json")check(contents.Contains("ItemMismatch"),"typed diagnostic archive");
            }
        }
        Reset();
        for(int i=0;i<90;i++)Poll(flow,i,pickup with {Deliveries=i});
        check(WorkReport.Copy(Shot()).Split('\n').Length<=42,"short bounded projection");
        Reset();
        history.Configure(policy with{MonitorSignals=false},now);
        Poll(flow,0,pickup);Poll(production,0,running);
        check(Shot().Events.Length==0,"opt-out drops automation events");
        var migrate=new Settings{DetectorSchema=1,IncidentMask=4194303};migrate.Normalize();
        var custom=new Settings{DetectorSchema=1,IncidentMask=5};custom.Normalize();
        check(migrate.IncidentMask==(int)Incident.All&&custom.IncidentMask==5,"preserve custom bookmarks during migration");
    }
}
