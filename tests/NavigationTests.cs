using SentinelCore.Navigation;
using System.IO.Compression;
using SentinelRewind;
using System.Text.Json;

internal static class NavigationTests
{
    internal static void Run(Action<bool,string> check)
    {
        const string privateValue="Private player and location";
        var state=new MtrStatus {
            Plugin="SentinelTrain",Workflow=privateValue,Version="2.0.1.0",ApiVersion=2,
            Installed=true,Enabled=true,Compatible=true,IsReady=true,CanFly=true,
            Status=privateValue,Error=privateValue,Destination=privateValue,Mode="Flight",Retries=1,Distance=27.5f
        };
        string Serialize(string code,MtrStatus? s=null)=>JsonSerializer.Serialize(new MtrEvent(code,s??state));
        check(NavigationObservation.Read(Serialize("TakeoffFailed")) is
            {Plugin:Service.SentinelTrain,ProviderVersion:"2.0.1.0",Distance:28,Level:Severity.Error},"Typed MTR failure");
        check(NavigationObservation.Read(Serialize(privateValue))==null &&
            NavigationObservation.Read(Serialize("Requested",state with {Plugin="SentinelRewind"}))==null &&
            NavigationObservation.Read("{")==null && NavigationObservation.Read(new string(' ',4097))==null,
            "Reject unknown, malformed and oversized navigation payloads");
        check(Dependency.Identify("SentinelPrism")==Service.SentinelPrism,"Prism is a report target");
        var appearance=TravelReport.Prism(JsonSerializer.Serialize(new {Schema=1,Detected=5,Partial=2,LastIssue=privateValue}));
        check(appearance!=null && appearance.Contains("2 partial") && !appearance.Contains(privateValue),"numeric Prism fields only");
        var live=TravelReport.Motion(JsonSerializer.Serialize(new {Schema=1,Owner=privateValue,State=privateValue,
            Buffs=privateValue,Provider=privateValue,Speed=5,Automated=false,Moving=true}));
        check(live!=null && !live.Contains(privateValue) && live.Contains("Manual or external"),"unknown inputs never imply automation");
        check(TravelReport.Prism("""{"Schema":1,"Detected":-2}""")==null && TravelReport.Motion("{}")==null,
            "invalid observations");
        foreach(var code in new[]{"MovingAway","Overshoot","MovementStalled","BuffRejected","ManualOverride","SprintRequested","PelotonRequested"})
            check(NavigationObservation.Read(Serialize(code))?.Code==code,"bounded event "+code);
        var now=DateTime.UtcNow;
        var recorder=new Recorder();
        var policy=new Settings().Policy;
        recorder.Configure(policy with {MonitorSignals=false},now);
        void Add(string code)
        {
            var observation=NavigationObservation.Read(Serialize(code))!;
            check(observation!=null,"Recognized event "+code);
            recorder.Observe(new(now,Watch.SourceFor(Service.SentinelTrain),Observation:Observation.Navigation,
                Service:Service.SentinelTrain,Navigation:observation));
        }
        Add("Requested");
        check(recorder.Freeze(now,1,[]).Events.Length==0,"Navigation respects signal opt-out");
        recorder.Configure(policy,now);
        foreach(string code in new[]{"Requested","DestinationChanged","MeshChanged","CalculationFailed","Stalled","LoopDetected",
            "Recovery","OwnershipConflict","UnexpectedCancellation","ProviderError","Paused","Resumed","Cancelled","Arrived",
            "ZoneChanged","TakeoffFailed","LandingFailed","MountFailed","Failed","Reserved","Released"})Add(code);
        var snapshot=recorder.Freeze(now,1,[]);
        check(snapshot.Events.Length==21 && snapshot.Events.All(x=>x.IsTravel) &&
            snapshot.Events.Any(x=>x.Bookmark==Incident.Navigation),"Movement lane and navigation incidents");
        var output=NavigationObservation.Report(snapshot);
        check(output.Contains("Hunt train") && output.Contains("TakeoffFailed") && output.Contains("Flight") &&
            !output.Contains(privateValue) && !Issue.Diagnose(snapshot,Service.SentinelTrain).Text.Contains(privateValue),
            "No arbitrary provider, workflow or destination text");
        using(var memory=new MemoryStream())
        {
            Archive.Write(memory,snapshot,null);
            memory.Position=0;
            using var zip=new ZipArchive(memory);
            foreach(var part in zip.Entries)
            {
                using var reader=new StreamReader(part.Open());
                string text=reader.ReadToEnd();
                check(!text.Contains(privateValue),"Navigation redaction in "+part.Name);
                if(part.Name=="diagnostics.json")
                {
                    using var doc=JsonDocument.Parse(text);
                    check(doc.RootElement.GetProperty("Navigation").GetArrayLength()==21,"Structured navigation archive");
                }
            }
        }
        for(int i=0;i<72;i++)Add("Recovery");
        check(NavigationObservation.Report(recorder.Freeze(now,1,[])).Split('\n').Length==65,"Bounded navigation report");
    }
}
