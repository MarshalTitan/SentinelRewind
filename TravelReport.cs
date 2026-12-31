using System.Text.Json;
using SentinelCore.Navigation;

namespace SentinelRewind;

// Only enum-like labels and bounded scalars leave these readers. Discard raw IPC on return.
internal static class TravelReport
{
    private sealed record Meter(int Schema,string Owner,string State,string Provider,string Buffs,
        float? Speed,float? Remaining,float? IdleSeconds,bool Automated,bool Moving,bool Mounted,bool Flying);
    private sealed record Native(int Schema,bool Enabled,int Detected,int FullyThemed,int Partial,
        int Unsupported,int ContrastRisks,int ResourceIssues);

    internal static string? Prism(string? json)
    {
        if(json is not {Length:>1 and <=4096})return null;
        try
        {
            if(JsonSerializer.Deserialize<Native>(json) is not {Schema:1} p ||
                new[]{p.Detected,p.FullyThemed,p.Partial,p.Unsupported,p.ContrastRisks,p.ResourceIssues}
                    .Any(x=>x<0 || x>1000000))return null;
            return $"Prism · {(p.Enabled?"active":"off")} · {p.Detected} detected · {p.FullyThemed} themed · {p.Partial} partial · {p.Unsupported} unsupported · {p.ContrastRisks} contrast warnings · {p.ResourceIssues} resource issues";
        }catch(JsonException){return null;}
    }

    internal static string? Motion(string? json)
    {
        if(json is not {Length:>1 and <=4096})return null;
        try
        {
            if(JsonSerializer.Deserialize<Meter>(json) is not {Schema:1} m ||
                m.Speed is not (>=0 and <=60) || m.Remaining is <0 or >100000 ||
                m.IdleSeconds is <0 or >864000)return null;
            var active=m.Automated && Dependency.Identify(m.Owner) is {} who && Watch.SourceFor(who)!=SentinelCore.Diagnostics.SignalSource.Rewind
                ? "Route owner "+who : m.Moving?"Manual or external movement":"No confirmed route";
            string state=m.State switch
            {
                "Walking" or "Running" or "Stationary" or "Sprinting" or "Mounted" or "Jogging" or "Flying" or
                "Diving" or "Swimming" or "Landing" or "Mounting" or "Teleporting" or "Blocked"=>m.State,
                _=>"Other"
            };
            string provider=m.Provider is "MappingTheRealm" or "External" ? m.Provider:"none confirmed";
            string buffs=m.Buffs is "Sprint" or "Peloton" or "Jog" or "Sprint + Jog" or "Sprint + Peloton" or
                "Jog + Peloton" or "Sprint + Jog + Peloton" ? m.Buffs:"none observed";
            return $"{active} · {provider} · {state} · {m.Speed:0.00} y/s · buffs {buffs}"+
                (m.Automated && m.Remaining is {} d?$" · {d:0.0}y left":"")+
                (m.IdleSeconds is >0?$" · stationary {m.IdleSeconds:0.0}s":"");
        }catch(JsonException){return null;}
    }

    internal static IEnumerable<string> Details(Entry[] context,Service service,bool positions)
    {
        var events=context.Where(x=>x.Navigation?.Plugin==service).ToArray();
        if(events.Length==0)return [];
        var route=events[^1].Navigation!;
        var result=new List<string>();
        result.Add("Route changes · "+string.Join(" → ",events.TakeLast(6).Select(x=>x.Navigation!.Code)));
        if(positions && context.LastOrDefault(x=>x.Game?.Location!=null).Game?.Location is {} where)
            result.Add("Last observed position · "+where);
        if(events.LastOrDefault(x=>x.Navigation!.Code=="Arrived").Utc is var arrival && arrival!=default)
            result.Add($"Last navigation arrival · {arrival:HH:mm:ss} UTC · interaction unconfirmed");
        if(events.LastOrDefault(x=>x.Level!=Severity.Info && x.Navigation!.Code!="Recovery").Navigation is {} fault)
            result.Add("Last route warning · "+fault.Code+" · "+fault.Failure);
        if(events.Any(x=>x.Navigation!.Code=="ManualOverride"))
            result.Add("Movement input detected. A subsequent local effect cannot be attributed to the paused plugin.");
        if(context.Any(x=>x.Game is {EarlyEnd:true,MovedDuringCast:true}))
            result.Add("Movement coincided with a cast ending early.");
        if(events.Count(x=>x.Navigation!.Code=="Requested")>=4 &&
            events.Count(x=>x.Navigation!.Code=="Arrived")==0)
            result.Add("Repeated route requests without observed arrival. Check the destination, terrain and owner.");
        if(route.Code is "Stalled" or "LoopDetected" or "MovingAway" or "Overshoot")
            result.Add("Check destination height and whether a path is available on the intended floor.");
        result.Add("Action attribution · a local attack, interaction or kill alone cannot verify an automated step.");
        return result;
    }
}
