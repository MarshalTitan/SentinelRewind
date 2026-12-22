using System.Numerics;
using Dalamud.Bindings.ImGui;
using SentinelCore.Diagnostics;
using SentinelCore.UI;
using static SentinelCore.UI.Obsidian;

namespace SentinelRewind;

internal sealed partial class Feature
{
    private static readonly string[] Modes=["Visual Timeline","Detailed Events","Raw Data"];
    private static readonly int[] Zoom=[10,30,60,180,300,600,900,1800];
    private static readonly string[] Series=["HP","MP","FPS","Peak","Delay"];
    private static readonly uint[] Colors=[Mint,Blue,Mint,Gold,Blue];
    private int zoom=2;
    private Lane filter;
    internal ReviewMode Mode { get; set; }
    private DateTime? anchor;
    private bool showFrozen;
    private Review? track;
    internal Entry? Selection { get; private set; }
    private string[] raw=[];
    private bool scrollFocus;

    private void ReviewLive()
    {
        timeline=null;
        track=null;
        showFrozen=false;
        scrollFocus=false;
        anchor=null;
        currentPage=0;
        Selection=null;
        raw=[];
        nextTimeline=0;
    }

    internal bool Focus(long unixMilliseconds)
    {
        var now=DateTime.UtcNow;
        if(disposed || !History.Covers(unixMilliseconds,now,frozen))return false;
        var time=DateTimeOffset.FromUnixTimeMilliseconds(unixMilliseconds).UtcDateTime;
        var live=History.Freeze(now,settings.RetentionMinutes,[]);
        var hit=Review.Find(live,time);
        var captured=frozen==null?null:Review.Find(frozen,time);
        if(captured is {} old && old.Utc<now.AddMinutes(-settings.RetentionMinutes))captured=null;
        bool useCapture=captured!=null && (hit==null || captured?.Game?.Event==Moment.Death && hit?.Game?.Event!=Moment.Death);
        if ((useCapture?captured:hit) is not {} found) return false;
        ReviewLive();
        showFrozen=useCapture;
        settings.Page=0;
        Mode=ReviewMode.Visual;
        filter=Lane.All;
        zoom=1;
        SelectEvent(found,true);
        return true;
    }

    private void SelectEvent(Entry entry,bool center=false)
    {
        Selection=entry;
        raw=Review.Raw(entry);
        if (center || track==null) anchor=entry.Utc;
        else if (anchor==null) anchor=track.Window.Start.AddTicks((track.Window.End-track.Window.Start).Ticks/2);
        scrollFocus=center;
        track=null;
    }

    private Review Refresh()
    {
        if (timeline==null || !showFrozen && Environment.TickCount64>=nextTimeline)
        {
            timeline=showFrozen && frozen!=null ? frozen : History.Freeze(DateTime.UtcNow,settings.RetentionMinutes,[]);
            nextTimeline=Environment.TickCount64+1000;
            if (Selection is {} selection && !timeline.Events.Contains(selection))
            {
                Selection=null;
                raw=[];
            }
            track=null;
        }
        zoom=Math.Min(zoom,Array.IndexOf(Zoom,timeline.Minutes*60));
        var window=SpanUtc.Of(timeline,Zoom[zoom],anchor);
        if (Selection is {} chosen && !window.Contains(chosen.Utc)) { Selection=null; raw=[]; }
        return track??=new Review(timeline,window,filter,Selection);
    }

    private void Jump(Snapshot snapshot,bool forward)
    {
        DateTime pivot=Selection?.Utc??(forward?snapshot.EndUtc.AddMinutes(-snapshot.Minutes):snapshot.EndUtc.AddTicks(1));
        foreach (var entry in forward?snapshot.Events.AsEnumerable():snapshot.Events.Reverse())
            if (entry.Bookmark!=Incident.None && (forward?entry.Utc>pivot:entry.Utc<pivot))
            {
                filter=Lane.All;
                zoom=1;
                SelectEvent(entry,true);
                break;
            }
    }

    private void Symbol(ObsidianCanvas c,Entry entry,float x,float y,float size)
    {
        if (!ImGui.IsRectVisible(c.Point(x,y),c.Point(x+size,y+size))) return;
        var (kind,id)=entry.Game switch
        {
            {Action:{IconRow:>0} a}=>(GameIconKind.Raw,a.IconRow.Value),
            {Action:{Kind:AbilityKind.Item} item}=>(GameIconKind.Item,item.Row%1000000),
            {Action:{} skill}=>(GameIconKind.Action,skill.Row),
            {StatusRow:uint row}=>(GameIconKind.Status,row),
            {MountRow:uint mount}=>(GameIconKind.Mount,mount),
            {Event:Moment.JobChanged or Moment.Session} g=>(GameIconKind.Job,g.Area.JobRow),
            {Event:Moment.DutyStarted or Moment.DutyEntered or Moment.DutyCompleted or Moment.DutyWipe} g=>(GameIconKind.Duty,g.Area.Duty),
            _=>(GameIconKind.Plugin,0u)
        };
        if (icons!=null && id>0)
        {
            c.Cursor(x,y);
            icons.Draw(kind,id,new Vector2(size*c.Scale));
            return;
        }
        var glyph=entry.Game?.Event switch
        {
            Moment.Death=>ObsidianIcon.Skull,
            Moment.Revived or Moment.Vitals=>ObsidianIcon.Pulse,
            _ when entry.Bookmark!=Incident.None=>ObsidianIcon.Star,
            _ when entry.Level!=Severity.Info=>ObsidianIcon.Warning,
            _ when entry.IsTravel=>ObsidianIcon.Map,
            _ when entry.Performance.Count>0=>ObsidianIcon.Pulse,
            _ when entry.Source!=SignalSource.Rewind=>ObsidianIcon.Crest,
            _ when entry.Game?.Action!=null=>ObsidianIcon.Target,
            _=>ObsidianIcon.History
        };
        c.Icon(glyph,x+size/2,y+size/2,size*.78f,TintOf(entry));
    }

    private static uint TintOf(Entry e)=>e.Game switch
    {
        {Event:Moment.Death or Moment.DutyWipe or Moment.RequestRejected} or {EarlyEnd:true}=>Danger,
        {Received:{Damage:>0}}=>Danger,
        {Effects:{Healing:>0}}=>Mint,
        {StatusRow:not null}=>Blue,
        {Event:Moment.CastStarted or Moment.RequestAccepted}=>Gold,
        _=>Tone(e)
    };

    private float DrawTimeline(ObsidianCanvas c)
    {
        if (showFrozen && frozen==null) ReviewLive();
        var review=Refresh();
        var snapshot=timeline!;
        var w=c.Width;
        bool compact=w<925;
        Heading(c,showFrozen?"Frozen timeline":"Timeline",compact?210:475);
        if (!compact) c.Pill(settings.Recording?"Recording":"Paused",w-410,20,170,40,settings.Recording?Mint:Gold,true);
        if (CaptureButton(c,compact?198:217)) Capture();
        float tab=(w+8)/3;
        for (int i=0;i<3;i++)
            if (c.Button("view-"+i,Modes[i],i*tab,78,tab-8,42,color:(int)Mode==i?Mint:Silver))
                Mode=(ReviewMode)i;
        float chip=(w+5)/(compact?5:8);
        for (int i=0;i<Review.Categories.Length;i++)
        {
            var (key,label)=Review.Categories[i];
            int cols=compact?5:8;
            float x=i%cols*chip,top=132+39*(i/cols);
            bool on=key==Lane.All?filter==Lane.All:(filter&key)!=0;
            if (on) c.Fill(x,top,chip-5,34,Mint,8,.15f);
            c.Text(label,x+3,top+17,17,chip-11,on?Mint:Silver,on,.5f);
            if (c.Hit("lane-"+i,x,top,chip-5,34,key==Lane.Enemy?"Hostile target and nearby enemy cast bars":null))
            {
                filter=key==Lane.All?Lane.All:filter^key;
                currentPage=0;
                Selection=null;
                raw=[];
                track=null;
            }
        }
        float y=compact?257:218;
        var window=review.Window;
        float step=(w+6)/6;
        if (c.Button("pan-left","Earlier",0,y,step-6,39)) Pan(-1);
        if (c.Button("pan-right","Later",step,y,step-6,39)) Pan(1);
        if (c.Button("zoom-in","Zoom +",2*step,y,step-6,39)) ChangeZoom(-1);
        if (c.Button("zoom-out","Zoom −",3*step,y,step-6,39)) ChangeZoom(1);
        if (c.Button("full","All time",4*step,y,step-6,39)) { zoom=Zoom.Length-1; track=null; currentPage=0; }
        if (c.Button("live","Live",5*step,y,step-6,39,color:!showFrozen && anchor==null?Mint:Ink))
        { ReviewLive(); zoom=2; return y+45; }
        y+=48;
        c.Text($"{window.Start.ToLocalTime():HH:mm:ss} – {window.End.ToLocalTime():HH:mm:ss}   ·   {review.Rows.Length:N0} events   ·   {review.BookmarkCount} marked",
            3,y+17,18,w-244,Silver);
        if (c.Button("earlier-mark","‹ Mark",w-226,y,109,35,ObsidianIcon.Star,Gold,"Previous bookmark in recording")) Jump(snapshot,false);
        if (c.Button("later-mark","Mark ›",w-110,y,110,35,ObsidianIcon.Star,Gold,"Next bookmark in recording")) Jump(snapshot,true);
        y+=45;
        if (Mode==ReviewMode.Visual) y=Graph(c,review,y);
        if (Selection is {} e) y=Inspect(c,review,e,y);
        else if (Mode==ReviewMode.Raw)
        {
            c.Text("Select any event to inspect its recorded fields.",4,y+21,19,w-8,Muted);
            y+=44;
        }
        return Rows(c,review,snapshot,y);

        void Pan(int direction)
        {
            var length=(window.End-window.Start).TotalSeconds;
            anchor=window.Start.AddSeconds((.5+direction*.75)*length);
            Selection=null;
            raw=[];
            currentPage=0;
            track=null;
        }
        void ChangeZoom(int direction)
        {
            zoom=Math.Clamp(zoom+direction,0,Array.IndexOf(Zoom,snapshot.Minutes*60));
            if (Selection is {} selected) anchor=selected.Utc;
            currentPage=0;
            track=null;
        }
    }

    private float Graph(ObsidianCanvas c,Review review,float top)
    {
        var w=c.Width;
        var g=c.At(0,top,w,286);
        g.Fill(0,0,w,g.Height,Panel,13,1,true);
        g.Edge(0,0,w,g.Height,Rule);
        float start=129,span=w-start-19;
        for (int i=0;i<5;i++)
        {
            float y=12+31*i;
            string unit=i<2?"%":i>2?" ms":"";
            string label=review.Last[i] is {} last?$"{last:0}"+unit:"—";
            g.Text(Series[i],13,y+12,16,47,Colors[i],true);
            g.Text(label,61,y+12,16,63,Silver,align:1);
            g.Line(start,y+25,w-19,y+25,Rule,1,.5f);
            int previous=-1;
            float px=0,py=0;
            for (int k=0;k<Review.Columns;k++)
            {
                if (review.Graph[i,k] is not float value) continue;
                float x=start+span*k/(Review.Columns-1);
                float h=y+23-21*value/review.Max[i];
                if (previous>=0 && (k-previous)*(review.Window.End-review.Window.Start).TotalSeconds/(Review.Columns-1)<=12)
                    g.Line(px,py,x,h,Colors[i],1.8f);
                else g.Dot(x,h,2.3f,Colors[i]);
                previous=k; px=x; py=h;
            }
        }
        g.Text("Events",13,185,17,106,Silver,true);
        g.Line(start,186,w-19,186,Rule,1.5f);
        for (int i=0;i<review.Ticks.Length;i++)
        {
            if (review.Ticks[i] is not {} tick) continue;
            float x=start+span*review.Window.X(tick.Utc);
            uint tone=TintOf(tick);
            bool important=Review.Priority(tick)>=4;
            if (important) g.Line(x,10,x,193,tone,1.4f,.62f);
            g.Dot(x,186,important?5.5f:3,tone);
        }
        if (Selection is {} selected && review.Window.Contains(selected.Utc))
        {
            float x=start+span*review.Window.X(selected.Utc);
            g.Line(x,8,x,201,Ink,1.5f);
            g.Circle(x,186,8,Ink);
        }
        float normalized=Math.Clamp(((ImGui.GetMousePos().X-g.Origin.X)/g.Scale-start)/span,0f,1f);
        Entry? nearest=null;
        float distance=float.MaxValue;
        foreach (var point in review.Ticks)
            if (point is {} entry && Math.Abs(review.Window.X(entry.Utc)-normalized)<distance)
            { nearest=entry; distance=Math.Abs(review.Window.X(entry.Utc)-normalized); }
        if (g.Hit("graph-pick",start-5,7,span+10,196,nearest is {} hover?Archive.Line(hover):"No matching events") &&
            nearest is {} choice) SelectEvent(choice);
        g.Text("Sequence",13,228,17,110,Silver,true);
        var actions=review.Sequence;
        int count=Math.Min(actions.Length,(int)(span/39));
        for (int i=0;i<count;i++)
        {
            var action=actions[actions.Length-count+i];
            float x=start+i*39;
            Symbol(g,action,x,211,33);
            g.Line(x,246,x+33,246,TintOf(action),3);
            if (g.Hit("sequence-"+i,x,209,36,42,Archive.Line(action))) SelectEvent(action);
        }
        if (count==0) g.Text("No local actions in this filter",start,228,17,span,Muted);
        string feedName=(!settings.MonitorCombat || !settings.MonitorGame || !settings.Recording)?"Off":feed?.Feed switch
        {
            ActionFeed.RequestsAndEffects=>"Inputs + effects", ActionFeed.Effects=>"Effects only",
            ActionFeed.Requests=>"Inputs only", _=>"Cast bars only"
        };
        g.Text($"Now · {feedName}     Peak · frame time     Delay · instant action response",13,266,16,w-26,Muted);
        return top+g.Height+12;
    }

    private float Inspect(ObsidianCanvas c,Review review,Entry item,float y)
    {
        bool showJson=Mode==ReviewMode.Raw;
        int n=Math.Min(review.Active.Length,Math.Max(1,(int)((c.Width-155)/37)));
        int lines=showJson?raw.Length:0;
        float extra=lines*23f;
        var p=c.At(0,y,c.Width,170+extra);
        var w=p.Width;
        p.Fill(0,0,w,p.Height,Panel,11,1,true);
        p.Edge(0,0,w,p.Height,TintOf(item),11);
        Symbol(p,item,16,15,43);
        p.Text($"{item.Utc.ToLocalTime():HH:mm:ss.fff}   {item.Origin}   ·   {item.Action}",73,26,19,w-133,TintOf(item),true);
        p.Text(item.Message,73,54,17,w-107,Ink);
        p.Hit("focus-line",12,9,w-72,60,Archive.Line(item));
        if (p.Button("clear-select","",w-52,13,39,38,ObsidianIcon.Close))
        { Selection=null; raw=[]; track=null; return y+180; }
        var stats=review.SelectedVitals;
        string health=stats is {} v?$"HP {v.Hp:N0}/{v.MaxHp:N0}   ·   MP {v.Mp:N0}/{v.MaxMp:N0}":"No vitals observed";
        string context=item.Game switch
        {
            {Event:Moment.CastEnded} cast=>$"Observed {cast.CastMs} ms · expected {cast.ExpectedMs} ms   ·   "+
                (cast.MovedDuringCast==true?"Movement observed   ·   ":"")+(cast.EarlyEnd?"Possible interruption":"End observed"),
            {Event:Moment.CastStarted} cast=>$"Expected cast {cast.CastMs} ms   ·   {cast.Area.Zone}",
            {Received:{} hit}=>$"Received {hit.Damage:N0} damage   ·   {hit.Healing:N0} healing   ·   {hit.Hits} hits",
            {} game=>$"{game.Area.Zone}   ·   {game.Area.Job} {game.Area.Level}   {game.Location}",
            _ when item.Performance.Count>0=>$"FPS {1000/item.Performance.AverageMs:0.0}   ·   {item.Performance.Count} frames",
            _=>$"{item.Source}   ·   {item.Level}   ·   {item.Action}"
        };
        p.Text(context,17,82,17,w-34,Silver);
        p.Text(health+(item.Bookmark!=Incident.None?$"   ·   Marked {item.Bookmark}":""),17,108,17,w-34,Silver);
        p.Text($"Statuses  {review.Active.Length}",17,141,17,127,Muted,true);
        for (int i=0;i<n;i++)
        {
            var status=review.Active[i];
            float x=145+i*37;
            Symbol(p,status,x,124,32);
            if (p.Hit("active-"+i,x,124,33,34,Archive.Line(status))) SelectEvent(status,true);
        }
        if (n==0) p.Text("No active status samples",145,141,17,w-155,Muted);
        if (n<review.Active.Length)
            p.Hit("status-list",13,122,130,36,string.Join("\n",review.Active.Select(a=>a.Message)));
        for (int i=0;i<lines;i++)
        {
            p.Text(raw[i],17,173+i*23,16,w-34,Silver);
            p.Hit("json-"+i,13,162+i*23,w-26,22,raw[i]);
        }
        return y+p.Height+12;
    }

    private float Rows(ObsidianCanvas c,Review review,Snapshot snapshot,float top)
    {
        var w=c.Width;
        var entries=review.Rows;
        int rows=Math.Clamp((int)(c.Height/54),7,18);
        int pages=Math.Max(1,(entries.Length+rows-1)/rows);
        if (scrollFocus && Selection is {} selection && track!=null)
        {
            currentPage=Math.Max(0,Array.IndexOf(entries,selection))/rows;
            scrollFocus=false;
        }
        currentPage=Math.Clamp(currentPage,0,pages-1);
        int start=currentPage*rows,count=Math.Min(rows,entries.Length-start);
        var panel=c.At(0,top,w,132+Math.Max(count,2)*54);
        panel.Card("Events",ObsidianIcon.History,reserve:Math.Max(0,w-200));
        panel.Text($"{snapshot.Counts.Confirmed} confirmed   ·   {snapshot.Counts.Rejected} rejected   ·   {snapshot.Counts.Dropped} dropped",
            199,31,17,w-219,Silver,align:1);
        if (count==0)
            panel.Text("No matching events. Check the time range, filters and recording settings.",16,117,19,w-32,Muted,align:.5f);
        for (int i=0;i<count;i++)
        {
            var e=entries[start+i];
            float mid=91+i*54;
            uint tone=TintOf(e);
            bool selected=Selection==e;
            if (selected || e.Bookmark!=Incident.None)
                panel.Fill(13,mid-24,w-26,48,selected?Mint:tone,8,selected ? .16f : .08f);
            panel.Text(e.Utc.ToLocalTime().ToString("HH:mm:ss.fff"),21,mid,16,109,Muted);
            if (e.Bookmark!=Incident.None) panel.Icon(ObsidianIcon.Star,143,mid,19,Gold);
            Symbol(panel,e,165,mid-18,36);
            var label=Mode==ReviewMode.Raw?e.Source+" / "+e.Action:e.Origin;
            float source=Mode==ReviewMode.Raw?214:w<850?107:149;
            panel.Text(label,215,mid,17,source-7,tone,true);
            panel.Text(e.Message,215+source,mid,18,w-237-source,Ink);
            if (panel.Hit("row-"+i,11,mid-25,w-22,50,Archive.Line(e,snapshot.EndUtc))) SelectEvent(e);
            if (i+1<count) panel.Line(21,mid+27,w-22,mid+27,Rule,1,.45f);
        }
        Pager(panel,ref currentPage,pages,$"{entries.Length:N0} events   ·   Local time",panel.Height-59);
        return top+panel.Height;
    }
}
