using System.Text.Json;
using SentinelCore.Diagnostics;

namespace SentinelRewind;

// Only fixed categories and bounded counters leave the IPC reader. Status,
// destination, queue names, character identity and order IDs are never retained.
internal enum WorkStep
{
    Idle, Production, Navigation, Objective, Pickup, HandIn, Reward, Inventory, Allowance,
    Paused, Blocked, Resume, Queued, Running, Crafting
}

internal enum WorkProblem
{
    None, NpcMismatch, Dialogue, Acceptance, HandIn, ItemMismatch, MissingMaterials, Subcraft,
    Quality, Progress, Ownership, Capacity, Recovery, Reward, Allowance
}

internal sealed record WorkSample(WorkStep Step, WorkProblem Problem, bool Paused,
    int Done, int Total, int Missing, int Accepted=-1, int Deliveries=-1, int Spent=-1,
    int Allowances=-1, int Reserve=-1, int Intermediate=-1, int Crafts=-1, int Gathered=-1,
    int Retrieved=-1, int Progress=-1, int Quality=-1, int Retries=-1)
{
    internal string Display
    {
        get
        {
            static string Value(int value) => value<0?"?":value.ToString();
            return $"{Step}{(Paused?" · paused":"")} · done {Value(Done)}/{(Total>0?Value(Total):"?")} · short {Value(Missing)}"+
                (Accepted>=0?$" · accepted {Accepted} · hand-ins {Value(Deliveries)} · allowances {Value(Allowances)} · spent {Value(Spent)}":"")+
                (Crafts>=0?$" · crafts {Crafts} · intermediate {Value(Intermediate)} · gathered {Value(Gathered)} · retrieved {Value(Retrieved)}":"")+
                (Progress>=0?$" · progress {Progress} · quality {Value(Quality)}":"")+
                (Retries>0?$" · retries {Retries}":"");
        }
    }

    internal static WorkSample? Read(SignalSource source,string? json)
    {
        if(json is not {Length:>1 and <=16384})return null;
        try
        {
            using var doc=JsonDocument.Parse(json,new JsonDocumentOptions{MaxDepth=8,AllowDuplicateProperties=false});
            var root=doc.RootElement;
            if(root.ValueKind!=JsonValueKind.Object)return null;
            bool Flag(string key)=>root.TryGetProperty(key,out var value)&&value.ValueKind==JsonValueKind.True;
            int Count(string key,int max=10_000_000)=>root.TryGetProperty(key,out var raw)&&
                raw.ValueKind==JsonValueKind.Number&&raw.TryGetInt32(out int x)&&x>=0&&x<=max?x:-1;
            string? Code(string key)=>root.TryGetProperty(key,out var value)&&value.ValueKind==JsonValueKind.String?value.GetString():null;
            string? reason=Code("Diagnostic");
            if(!Enum.TryParse<WorkProblem>(reason,out var problem)||Enum.GetName(problem)!=reason)problem=WorkProblem.None;
            int done=Count("Done"),total=Count("Total");
            if(source==SignalSource.Leves)
            {
                string? code=Code("Code");
                if(!Flag("Active")||!Enum.TryParse<WorkStep>(code,out var step)||Enum.GetName(step)!=code||
                   step is WorkStep.Idle or WorkStep.Queued or WorkStep.Running or WorkStep.Crafting)return null;
                return new(step,problem,Flag("Paused")||step==WorkStep.Paused,done,total,Count("Missing"),
                    Count("Accepted"),Count("Deliveries"),Count("Spent"),Count("Allowances",100),Count("Reserve",100),
                    Retries:Count("Retries",10));
            }
            if(source!=SignalSource.Workshop)return null;
            bool craft=Flag("Crafting");
            WorkStep batch=Code("Batch") switch
            {
                "Queued"=>WorkStep.Queued,"Running"=>WorkStep.Running,"Blocked"=>WorkStep.Blocked,
                "Paused"=>WorkStep.Paused,_=>WorkStep.Idle
            };
            if(!craft&&batch==WorkStep.Idle&&problem==WorkProblem.None)return null;
            return new(craft&&batch is WorkStep.Running or WorkStep.Idle?WorkStep.Crafting:batch,
                problem,batch==WorkStep.Paused,done,total,Count("Short"),Intermediate:Count("Intermediate"),
                Crafts:Count("Crafts"),Gathered:Count("Gathered"),Retrieved:Count("Retrieved"),
                Progress:craft?Count("Progress"):-1,Quality:craft?Count("Quality"):-1);
        }
        catch(JsonException){return null;}
    }
}

// Two instances, one per provider. A missing sample terminates the episode.
// Timeouts are suggestions, never evidence that a game action failed.
internal sealed class WorkWatch(SignalSource source)
{
    private WorkSample? previous;
    private long since;
    private bool reported;
    private long lastTick;
    internal void Clear(){previous=null;since=lastTick=0;reported=false;}

    internal void Poll(Recorder history,WorkSample? current,long tick,DateTime utc,bool unavailable,int delay)
    {
        if(current==null||unavailable){Clear();return;}
        // A long gap (loading or framework suspension) is not observed stall time.
        if(previous!=null&&(tick<lastTick||tick-lastTick>5000))Clear();
        lastTick=tick;
        void Emit(WorkProblem problem,int seconds)
        {
            bool warning=problem!=WorkProblem.None;
            var kind=source==SignalSource.Leves?Incident.Leves:Incident.Production;
            history.Observe(new(utc,source,Observation:warning?Observation.Diagnostic:Observation.Workflow,
                Service:Watch.ServiceFor(source),Finding:warning?kind:Incident.None,Duration:seconds,
                Work:current with {Problem=problem}));
        }
        if(previous!=current)
        {
            var prior=previous;
            previous=current;
            since=tick;
            reported=false;
            var issue=current.Problem;
            if(issue==WorkProblem.None&&!current.Paused&&source==SignalSource.Leves)
            {
                // Ordinary and 10-allowance pickups can be mixed. Do not compare
                // the live balance across a regeneration tick or character change.
                if(current.Accepted>0&&current.Spent>=0&&
                    (current.Spent<current.Accepted||current.Spent>10*current.Accepted||
                     (current.Spent-current.Accepted)%9!=0))
                    issue=WorkProblem.Allowance;
                else if(prior is {Paused:false,Accepted:>=0} && current.Accepted>prior.Accepted &&
                        current.Reserve>=0 && current.Allowances>=0 && current.Allowances<current.Reserve)
                    issue=WorkProblem.Allowance;
            }
            if(issue==WorkProblem.None&&current.Step==WorkStep.Blocked&&source==SignalSource.Workshop&&current.Missing>0)
                issue=WorkProblem.MissingMaterials;
            reported=issue!=WorkProblem.None;
            if(reported&&prior?.Problem==issue)return;
            Emit(issue,0);
            return;
        }
        if(reported||current.Paused||tick-since<delay*1000L)return;
        var stalled=current.Step switch
        {
            WorkStep.Pickup=>WorkProblem.Dialogue,
            WorkStep.HandIn=>WorkProblem.HandIn,
            WorkStep.Reward=>WorkProblem.Reward,
            // Keep passive queue waits, gathering, crafting and stock shortages
            // separate from possible intermediate production stalls.
            WorkStep.Running when current.Intermediate>0&&current.Missing==0&&tick-since>=delay*3000L=>WorkProblem.Subcraft,
            _=>WorkProblem.None
        };
        if(stalled==WorkProblem.None)return;
        reported=true;
        Emit(stalled,(int)((tick-since)/1000));
    }
}

internal static class WorkReport
{
    internal static bool Related(Entry row)=>row.Source is SignalSource.Leves or SignalSource.Workshop;
    internal static string Problem(Entry e)
    {
        if(e.Navigation?.Code=="OwnershipConflict")return "navigation ownership conflict";
        if(e.Work is { Problem:not WorkProblem.None } work)return work.Problem switch
        {
            WorkProblem.NpcMismatch=>"unexpected NPC or conversation",WorkProblem.Dialogue=>"stalled dialogue",
            WorkProblem.Acceptance=>"acceptance not confirmed",WorkProblem.HandIn=>"hand-in not confirmed",
            WorkProblem.ItemMismatch=>"item selection or inventory change mismatch",WorkProblem.MissingMaterials=>"missing ingredients",
            WorkProblem.Subcraft=>"intermediate production stalled",WorkProblem.Quality=>"craft quality target missed",
            WorkProblem.Progress=>"craft progress target missed",WorkProblem.Ownership=>"navigation ownership conflict",
            WorkProblem.Capacity=>"inventory capacity",WorkProblem.Recovery=>"recovery loop",
            WorkProblem.Reward=>"missing reward confirmation",WorkProblem.Allowance=>"allowance discrepancy",_=>"unknown"
        };
        return e.Bookmark switch
        {
            Incident.Repath=>"repeated movement or recovery",Incident.StateLoop=>"repeated recovery or state",
            Incident.Synthesis=>"progress stalled at full quality",Incident.Craft=>"synthesis stalled",
            Incident.Navigation=>"movement failure",Incident.Leves=>"repeated pickup attempts",
            _=>e.Bookmark!=Incident.None?e.Bookmark.ToString():e.Action
        };
    }
    internal static string Copy(Snapshot snapshot)
    {
        var rows=snapshot.Events.Where(Related).ToArray();
        var problem=rows.LastOrDefault(e=>e.Bookmark!=Incident.None||e.Level!=Severity.Info);
        var lines=new List<string>{"Sentinel Rewind · Leves and Workshop · seconds before capture end",
            problem.Utc==default?"No recorded problem":$"Suspected issue · {problem.Source} · {Problem(problem)}"};
        foreach(var plugin in new[]{Service.SentinelLeves,Service.SentinelWorkshop,Service.SentinelInventory,Service.MappingTheRealm,Service.SentinelRewind})
        {
            var version=snapshot.Dependencies.FirstOrDefault(x=>x.Service==plugin).Version;
            lines.Add($"{plugin} {version?.ToString()??"unknown"}");
        }
        foreach(var source in new[]{SignalSource.Leves,SignalSource.Workshop})
        {
            var sample=rows.LastOrDefault(e=>e.Source==source&&e.Work!=null);
            if(sample.Work is {} work)lines.Add($"{source} last observed · {work.Display}");
        }
        int recoveries=rows.Count(e=>e.Kind is SignalKind.Recovery or SignalKind.Resumed||e.Navigation?.Code=="Recovery");
        lines.Add($"Recovery and resume events · {recoveries}");
        foreach(var row in rows.Where(e=>e.Work!=null||e.Navigation!=null||e.Bookmark!=Incident.None||
            e.Kind is SignalKind.Recovery or SignalKind.Resumed or SignalKind.Paused).TakeLast(32))
        {
            var action=row.Work?.Display??row.Navigation?.Display??row.Trace?.Display??row.Action;
            string warning=row.Bookmark==Incident.None?"":" · possible "+Problem(row);
            lines.Add($"{(snapshot.EndUtc-row.Utc).TotalSeconds:0.0}s · {row.Source} · {action}{warning}");
        }
        return string.Join("\n",lines);
    }
}
