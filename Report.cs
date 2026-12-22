using System.Text.Json;
using Dalamud.Bindings.ImGui;
using SentinelCore.Ipc;
using SentinelCore.UI;
using static SentinelCore.UI.Obsidian;

namespace SentinelRewind;

internal readonly record struct ReviewRequest(Service? Service,long? FocusUtc);

// Calls can originate from an ImGui draw callback or a worker. Only an approved
// service or matching timestamp crosses the thread boundary. No client, file or window
// access and no callback/delegate from the requesting plugin.
internal sealed class ReportRequest
{
    private readonly Lock gate = new();
    private bool active, occupied, closed;
    private ReviewRequest requested;

    internal bool Queue(string? id)
    {
        if(id==null || id.Length>30)return false;
        lock(gate)
        {
            if(!active || closed || occupied)return false;
            var key=Dependency.Identify(id);
            if(id.Length!=0 && (key==null || HubDirectory.Find(id)==null))return false;
            requested=new(key,null);
            occupied=true;
            return true;
        }
    }

    internal bool QueueFocus(long utc,Recorder history,Snapshot? frozen,DateTime now)
    {
        lock(gate)
        {
            if(!active || closed || occupied || !history.Covers(utc,now,frozen))return false;
            requested=new(null,utc);
            occupied=true;
            return true;
        }
    }

    // Re-arm only after the next logged-in update. The queue is dropped across
    // logins, recording resets or an export starting before the next tick.
    internal bool Take(bool available,out ReviewRequest key)
    {
        lock(gate)
        {
            active=available&&!closed;
            bool deliver=active&&occupied;
            key=deliver?requested:default;
            occupied=false;
            requested=default;
            return deliver;
        }
    }

    internal void Clear(bool close=false)
    {
        lock(gate)
        {
            active=occupied=false;
            requested=default;
            closed|=close;
        }
    }
}

internal sealed partial class Feature
{
    private readonly ReportRequest requests=new();
    private Action? showReport;
    private bool RequestReport(string id)=>!disposed && framework!=null &&
        Volatile.Read(ref pendingExport)==null && requests.Queue(id);
    private bool RequestFocus(long utc)=>!disposed && framework!=null && Volatile.Read(ref pendingExport)==null &&
        requests.QueueFocus(utc,History,Volatile.Read(ref frozen),DateTime.UtcNow);
    private void OpenRequestedReport()
    {
        if(!requests.Take(!disposed && client?.IsLoggedIn==true && pendingExport==null,out var key))return;
        if(disposed || showReport==null || pendingExport!=null)return;
        try
        {
            if(key.FocusUtc is long utc)
            {
                // Recheck at delivery in case retention changed or the event was evicted.
                if(!Focus(utc))return;
            }
            else Freeze(key.Service); // A new report always clears old screenshot approval.
            showReport();
        }
        catch { notice="Could not prepare a report. Try again from Capture."; }
    }

    private Issue? issue;
    private PlanningPort? planner;
    private Action? stopReport,stopRun,stopRecording;
    private void ConnectReports(Action reveal)
    {
        if(pi==null)return;
        showReport=reveal;
        bool Ready()=>!disposed&&framework is {IsInFrameworkUpdateThread:true};
        try
        {
            var provider=pi.GetIpcProvider<string,bool>("SentinelRewind.Report.v1");
            provider.RegisterFunc(RequestReport);
            stopReport=provider.UnregisterFunc;
        }catch{}
        try
        {
            var gate=pi.GetIpcProvider<string,bool>("SentinelRewind.Recording.v1");
            gate.RegisterFunc(verb=>{
                if(verb=="Capture")return RequestReport("");
                if(!Ready())return false;
                if(verb is not ("Pause" or "Resume"))return false;
                settings.Recording=verb=="Resume";Configure();return true;
            });
            stopRecording=gate.UnregisterFunc;
        }catch{}
        try
        {
            var run=pi.GetIpcProvider<long,long,string>("SentinelRewind.Run.v1");
            run.RegisterFunc((from,to)=>{
                if(!Ready()||!settings.ShareRunStatistics||!settings.Recording||!settings.MonitorGame||!settings.MonitorCombat||
                    client?.IsLoggedIn!=true||client.IsPvP||PlanningPort.Private(pi))return "";
                var now=DateTimeOffset.UtcNow;
                if(to<=from||from<now.AddMinutes(-settings.RetentionMinutes).ToUnixTimeMilliseconds()||to>now.ToUnixTimeMilliseconds()+1000)return "";
                var start=DateTimeOffset.FromUnixTimeMilliseconds(from).UtcDateTime;
                var end=DateTimeOffset.FromUnixTimeMilliseconds(to).UtcDateTime;
                var rows=History.Freeze(now.UtcDateTime,settings.RetentionMinutes,[]).Events.Where(e=>e.Utc>=start&&e.Utc<=end).ToArray();
                var dutyRows=rows.Where(e=>e.Game?.Area.Duty>0).ToArray();
                if(dutyRows.Length==0||dutyRows.Any(e=>e.Game!.Area.Duty!=dutyRows[0].Game!.Area.Duty||e.Game.Action?.IsPvP==true))return "";
                return JsonSerializer.Serialize(RunData.Measure(dutyRows));
            });
            stopRun=run.UnregisterFunc;
        }catch{}
        planner=new PlanningPort(pi,"SentinelRewind",()=>[],snapshot:()=>JsonSerializer.Serialize(new {
            settings.DelaySeconds,settings.BurstSeconds,settings.Repeats,settings.IncidentMask}),restore:(json,apply)=>{
            using var doc=JsonDocument.Parse(json);
            var root=doc.RootElement;
            int delay=root.GetProperty("DelaySeconds").GetInt32(),burst=root.GetProperty("BurstSeconds").GetInt32(),
                repeats=root.GetProperty("Repeats").GetInt32(),mask=root.GetProperty("IncidentMask").GetInt32();
            if(delay is <10 or >300 || burst is <5 or >180 || repeats is <2 or >12 || mask<0 || mask>(int)Incident.All)return false;
            if(apply){settings.DelaySeconds=delay;settings.BurstSeconds=burst;settings.Repeats=repeats;settings.IncidentMask=mask;Configure();}
            return true;
        });
    }

    private void DisconnectReports()
    {
        requests.Clear(close:true);
        showReport=null;
        foreach(var close in new[]{stopReport,stopRun,stopRecording})try{close?.Invoke();}catch{}
        planner?.Dispose();
    }
    private float ShowIssue(ObsidianCanvas c,float y)
    {
        if(issue==null)return y;
        float w=(c.Width-12)/2;
        if(c.Button("copyReport","Copy report",0,y,w,39))ImGui.SetClipboardText(issue.Text);
        if(c.Button("copyShort","Copy for Discord",w+12,y,w,39))ImGui.SetClipboardText(issue.Short);
        y+=47;
        void Go(Entry e)
        {
            ReviewLive();showFrozen=true;Mode=ReviewMode.Visual;filter=Lane.All;zoom=1;settings.Page=0;SelectEvent(e,true);
        }
        if(issue.At is {} hit && c.Button("incident","Show incident",0,y,w,39))Go(hit);
        if(issue.Service!=Service.SentinelRewind&&HubDirectory.Find(issue.Service.ToString()) is {} plugin&&
            c.Button("related","Open "+plugin.ShortTitle,w+12,y,w,39))
        {
            notice="Plugin unavailable. Check Dependencies.";
            try
            {
                var ipc=pi?.GetIpcSubscriber<bool>(plugin.OpenSettings);
                if(ipc?.HasFunction==true&&ipc.InvokeFunc())notice="Plugin opened.";
            }catch{}
        }
        y+=49;
        foreach(var line in issue.Lines.Take(8))
        {
            c.Text(line,6,y+15,18,c.Width-12,Silver);c.Hit("hint"+y,4,y,c.Width-8,30,line);y+=31;
        }
        foreach(var pair in issue.Comparisons)
        {
            foreach(var line in pair.Lines){c.Text(line,6,y+15,18,c.Width-12,Ink);c.Hit("run"+y,4,y,c.Width-8,30,line);y+=31;}
            if(c.Button("success"+y,"Successful run",0,y,w,39))Go(pair.Success);
            if(c.Button("failure"+y,"Failed run",w+12,y,w,39))Go(pair.Failure);
            y+=48;
        }
        return y+8;
    }
}
