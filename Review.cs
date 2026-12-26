using System.Text.Json;
using System.Text.Json.Serialization;
using SentinelCore.Diagnostics;

namespace SentinelRewind;

[Flags]
internal enum Lane
{
    All=0, Actions=1, Incoming=2, Healing=4, Statuses=8, Enemy=16, Movement=32, Life=64,
    Performance=128, Latency=256, Sentinel=512, Issues=1024, Duties=2048, Bookmarks=4096, Game=8192
}

internal enum ReviewMode { Visual, Detailed, Raw }

internal readonly record struct SpanUtc(DateTime Start,DateTime End)
{
    public bool Contains(DateTime stamp) => stamp>=Start && stamp<=End;
    public float X(DateTime stamp) => Math.Clamp((float)((stamp-Start).TotalSeconds/(End-Start).TotalSeconds),0,1);
    public static SpanUtc Of(Snapshot snapshot,int seconds,DateTime? center)
    {
        int length=Math.Clamp(seconds,1,snapshot.Minutes*60);
        var end=center?.AddSeconds(length/2d)??snapshot.EndUtc;
        end=end>snapshot.EndUtc?snapshot.EndUtc:end;
        var earliest=snapshot.EndUtc.AddSeconds(length-60*snapshot.Minutes);
        if (end<earliest) end=earliest;
        return new(end.AddSeconds(-length),end);
    }
}

internal enum Metric { HP, MP, FPS, Frame, Latency }

internal sealed class Review
{
    internal static readonly (Lane Key,string Label)[] Categories =
    [
        (Lane.All,"All"),(Lane.Actions,"Actions"),(Lane.Incoming,"Hits taken"),(Lane.Healing,"Healing"),
        (Lane.Statuses,"Statuses"),(Lane.Enemy,"Enemy"),(Lane.Movement,"Movement"),(Lane.Life,"Life / KO"),
        (Lane.Performance,"Frames"),(Lane.Latency,"Latency"),(Lane.Sentinel,"Sentinel"),(Lane.Issues,"Issues"),
        (Lane.Duties,"Duties"),(Lane.Bookmarks,"Marked"),(Lane.Game,"Game")
    ];
    private static readonly JsonSerializerOptions Json=new()
    {
        DefaultIgnoreCondition=JsonIgnoreCondition.WhenWritingNull,
        Converters={new JsonStringEnumConverter()},WriteIndented=true
    };
    public static string[] Raw(Entry e) => JsonSerializer.Serialize(new
    {
        e.Utc,e.Source,e.Kind,e.Number,e.Observation,e.Service,e.Bookmark,e.Trace,e.Work,e.Duration,
        Performance=e.Performance.Count>0?e.Performance:(Frames?)null,e.Game
    },Json).Split('\n');

    public static Lane Classify(Entry e)
    {
        var flags=Lane.All;
        if (e.Bookmark!=Incident.None) flags|=Lane.Bookmarks;
        if (e.Source!=SignalSource.Rewind || e.Service!=null) flags|=Lane.Sentinel;
        if (e.Level!=Severity.Info || e.Game is {Event:Moment.RequestRejected} or {EarlyEnd:true}) flags|=Lane.Issues;
        if (e.Performance.Count>0) flags|=Lane.Performance;
        if (e.IsTravel) flags|=Lane.Movement;
        if (e.Game is not {} g) return flags;
        flags|=Lane.Game;
        if (g.IsAction && g.Actor==Participant.Self) flags|=Lane.Actions;
        if (g.Hostile==true && g.Event is Moment.CastStarted or Moment.CastEnded) flags|=Lane.Enemy;
        if (g.Received?.Damage>0) flags|=Lane.Incoming;
        if (g.Received?.Healing>0 || g.Effects?.Healing>0 && g.Actor==Participant.Self) flags|=Lane.Healing;
        if (g.StatusRow!=null) flags|=Lane.Statuses;
        if (g.LatencyMs!=null) flags|=Lane.Latency;
        if (g.Event is Moment.Death or Moment.Revived) flags|=Lane.Life;
        if (g.Event is Moment.DutyStarted or Moment.DutyWipe or Moment.DutyRestarted or Moment.DutyCompleted
            or Moment.DutyEntered or Moment.DutyLeft or Moment.DutyWindow) flags|=Lane.Duties;
        return flags;
    }

    // Cross-plugin lookups only search this session's retained data. Never open the last
    // available frame when the requested event has fallen outside the recording.
    internal static bool Nearby(in Entry entry,DateTime time)
    {
        var limit=entry.Game?.Event==Moment.Death ? 2000 : 1500;
        return (entry.Game!=null || entry.Source!=SignalSource.Rewind) &&
            Math.Abs((entry.Utc-time).TotalMilliseconds)<=limit;
    }

    public static Entry? Find(Snapshot snapshot,DateTime time)
    {
        if (time<snapshot.EndUtc.AddMinutes(-snapshot.Minutes) || time>snapshot.EndUtc.AddSeconds(1)) return null;
        Entry? death=null,other=null;
        double deadMs=2000,otherMs=1500;
        foreach (ref readonly var e in snapshot.Events.AsSpan())
        {
            if(!Nearby(e,time))continue;
            var ms=Math.Abs((e.Utc-time).TotalMilliseconds);
            if (e.Game?.Event==Moment.Death && ms<=deadMs) { death=e; deadMs=ms; }
            if (ms<=otherMs && (e.Game!=null || e.Source!=SignalSource.Rewind)) { other=e; otherMs=ms; }
        }
        return death??other;
    }

    public static int Priority(Entry e) => e.Game?.Event switch
    {
        Moment.Death or Moment.DutyWipe => 6,
        Moment.Revived or Moment.DutyStarted or Moment.DutyCompleted or Moment.DutyRestarted => 5,
        _ when e.Bookmark!=Incident.None => 4,
        _ when e.Level!=Severity.Info => 3,
        Moment.ActionEffect or Moment.CastStarted => 2,
        _ => 1
    };

    internal const int Columns=180;
    internal const int Markers=60;
    // Invalid samples remain null. Keep the low water mark for vitals and FPS,
    // peak times for frames and latency. Bound geometry even for a 30-minute session.
    public readonly float?[,] Graph=new float?[5,Columns];
    public readonly float[] Max=[100,100,60,33,150];
    public readonly float?[] Last=new float?[5];
    public readonly Entry?[] Ticks=new Entry?[Markers];
    public readonly SpanUtc Window;
    public readonly Entry[] Rows;
    public readonly Entry[] Sequence;
    public readonly Entry[] Active;
    public readonly Resources? SelectedVitals;
    public readonly int BookmarkCount;

    private void Point(Metric metric,int column,float value)
    {
        int k=(int)metric;
        var old=Graph[k,column];
        if (old==null || (metric is Metric.Frame or Metric.Latency ? value>old : value<old))
            Graph[k,column]=value;
        Last[k]=value;
        Max[k]=Math.Max(Max[k],value);
    }

    public Review(Snapshot snapshot,SpanUtc window,Lane filter,Entry? selected)
    {
        Window=window;
        var rows=new List<Entry>();
        var actions=new List<Entry>();
        var statuses=new Dictionary<uint,Entry>();
        DateTime stop=selected?.Utc??window.End;
        foreach (ref readonly var e in snapshot.Events.AsSpan())
        {
            if (e.Utc>window.End) break;
            if (e.Game is {} g && e.Utc<=stop)
            {
                if (g.Event is Moment.Zone or Moment.Session)
                { statuses.Clear(); SelectedVitals=null; }
                if (g.Vitals is {} v) SelectedVitals=v;
                if (g.StatusRow is {} row)
                {
                    if (g.Event==Moment.StatusLost) statuses.Remove(row);
                    else statuses[row]=e;
                }
            }
            if (e.Utc<window.Start) continue;
            float x=window.X(e.Utc);
            int col=(int)(x*(Columns-1));
            if (e.Game?.Vitals is {} vitals)
            {
                if (vitals.MaxHp>0) Point(Metric.HP,col,vitals.Hp*100f/vitals.MaxHp);
                if (vitals.MaxMp>0) Point(Metric.MP,col,vitals.Mp*100f/vitals.MaxMp);
            }
            if (e.Performance.AverageMs>0)
            {
                Point(Metric.FPS,col,(float)(1000/e.Performance.AverageMs));
                Point(Metric.Frame,col,(float)e.Performance.PeakMs);
            }
            if (e.Game?.LatencyMs is int ms) Point(Metric.Latency,col,ms);
            if (e.Bookmark!=Incident.None) BookmarkCount++;
            if (filter!=Lane.All && (Classify(e)&filter)==0) continue;
            int index=(int)(x*(Markers-1));
            if (Ticks[index] is not {} prior || Priority(e)>=Priority(prior)) Ticks[index]=e;
            if (e.Game is {IsAction:true, Actor:Participant.Self} && e.Utc<=stop) actions.Add(e);
            rows.Add(e);
        }
        Active=[.. statuses.Values.OrderByDescending(e=>e.Utc).Take(60)];
        rows.Reverse();
        Rows=rows.ToArray();
        Sequence=actions.TakeLast(28).ToArray();
    }
}
