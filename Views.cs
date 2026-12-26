using Dalamud.Bindings.ImGui;
using SentinelCore.Navigation;
using SentinelCore.UI;
using static SentinelCore.UI.Obsidian;

namespace SentinelRewind;

internal sealed partial class Feature
{
    private long nextTimeline;
    private Snapshot? timeline;
    private int currentPage;
    private bool clearing;

    public void Draw(int page, ObsidianCanvas c)
    {
        float end = page switch
        {
            1 => DrawCapture(c),
            2 => DrawDependencies(c),
            3 => DrawRecording(c),
            _ => DrawTimeline(c)
        };
        c.At(0, 0, c.Width, end + 12).Finish();
    }

    private static uint Tone(Entry entry) => entry.Level switch
    {
        Severity.Error => Danger,
        Severity.Warning => Gold,
        _ => entry.Performance.Count > 0 ? Muted : Mint
    };

    private static void Heading(ObsidianCanvas c, string title, float reserve = 0) =>
        c.Text(title, 6, 40, 34, c.Width - reserve - 14, bold: true);

    private bool CaptureButton(ObsidianCanvas c, float width)
    {
        var x = c.Width - width;
        c.Fill(x, 14, width, 51, Mint, 11, .16f);
        c.Edge(x, 14, width, 51, Mint, 11);
        c.Icon(ObsidianIcon.Picture, x + 32, 40, 30, Mint);
        c.Text("Report Issue", x + 57, 40, 22, width - 67, Mint, true);
        return c.Hit("freeze", x, 14, width, 51, $"Review the previous {settings.CaptureMinutes} minutes in memory.");
    }

    private static void Pager(ObsidianCanvas c, ref int page, int total, string caption, float y)
    {
        c.Line(20, y, c.Width - 20, y);
        c.Text(caption, 22, y + 29, 17, c.Width - 319, Muted);
        c.Text($"{page + 1} / {total}", c.Width - 193, y + 29, 17, 76, Silver, align: .5f);
        if (page > 0 && c.Button("prev", "Previous", c.Width - 303, y + 10, 107, 38)) page--;
        if (page + 1 < total && c.Button("next", "Next", c.Width - 111, y + 10, 91, 38)) page++;
    }

    private float DrawCapture(ObsidianCanvas c)
    {
        Heading(c, "Issue capture", 245);
        if (CaptureButton(c, 230)) Freeze();
        var width = c.Width;
        if (Duration(c, 82, settings.CaptureMinutes, settings.RetentionMinutes) is int minutes)
        {
            settings.CaptureMinutes = minutes;
            save();
            notice = "Select Report Issue to freeze a new window.";
        }
        c.Text(notice.Length == 0 ? "Choose a range, then select Report Issue." : notice, 5, 158, 19, width - 12, Silver);
        if (frozen is not { } snapshot)
        {
            var prompt = c.At(0, 197, width, 210);
            prompt.Card("Local review", ObsidianIcon.Shield);
            prompt.Text("Captures stay in memory until you export a ZIP.", 24, 97, 21, width - 48, Mint, true);
            prompt.Text("Review actions, XYZ positions, zones, times and plugin versions before sharing.", 24, 139, 18, width - 48, Silver);
            prompt.Text("Screenshots are optional and limited to the reviewed timeline.", 24, 176, 18, width - 48, Silver);
            return 407;
        }
        c.Text($"Frozen   ·   {snapshot.Minutes} min   ·   {snapshot.EndUtc:HH:mm:ss} UTC", 5, 208, 20, width - 350, Mint, true);
        if (pendingExport == null)
        {
            if (c.Button("discard", "Discard", width - 329, 186, 123, 43)) { Discard(); return 243; }
            if (c.Button("export", "Export ZIP", width - 192, 186, 192, 43, ObsidianIcon.Bag, Mint,
                    "Write this frozen report and the approved image, if any, to the local Captures directory.")) Export();
        }
        var y = 248f;
        if (c.Button("inspect","Open frozen timeline",4,y,270,41,ObsidianIcon.History))
        {
            ReviewLive();
            settings.Page=0;
            filter=Lane.All;
            showFrozen=true;
            zoom=Zoom.Length-1;
        }
        y+=54;
        if (exportedDirectory != null && pendingExport == null)
        {
            if (c.Button("folder", "Copy folder path", 4, y, 235, 39)) ImGui.SetClipboardText(exportedDirectory);
            y += 55;
        }
        if (snapshot.Events.Any(WorkReport.Related))
        {
            if(c.Button("copyAutomation","Copy automation report",4,y,315,41,ObsidianIcon.History,Mint,
                    "Leves and Workshop. Copies versions, workflow steps, suspected problems and recovery. Excludes names, coordinates and images."))
                ImGui.SetClipboardText(WorkReport.Copy(snapshot));
            y+=54;
        }
        if (snapshot.Events.Any(e=>e.Navigation!=null))
        {
            if(c.Button("copyNavigation","Copy navigation report",4,y,315,41,ObsidianIcon.Map,Mint,
                    "Copies the last 64 recorded navigation transitions. Excludes coordinates and game screenshots."))
                ImGui.SetClipboardText(NavigationObservation.Report(snapshot));
            y+=54;
        }
        y = ShowIssue(c,y);
        y = ImageSection(c, snapshot, y);
        c.Text("report.txt   ·   events.json   ·   gameplay.json   ·   diagnostics.json" + (includeImage ? "   ·   timeline.png" : ""), 5, y + 12, 17, width - 12, Muted);
        y += 41;
        const int linesPerPage = 12;
        int lines = overview.Length + snapshot.Events.Length;
        int pages = Math.Max(1, (lines + linesPerPage - 1) / linesPerPage);
        int start = reportPage * linesPerPage;
        int count = Math.Min(linesPerPage, lines - start);
        var report = c.At(0, y, width, 140 + count * 36);
        report.Card("Export preview", ObsidianIcon.Book);
        for (int i = 0; i < count; i++)
        {
            int index = start + i;
            string line = index < overview.Length ? overview[index] : Archive.Line(snapshot.Events[index - overview.Length], snapshot.EndUtc);
            report.Hit("report-" + i, 14, 74 + 36 * i, width - 28, 34, line);
            report.Text(line, 24, 91 + 36 * i, 17, width - 48, index < overview.Length ? Silver : Ink);
        }
        Pager(report, ref reportPage, pages, "Chronological   ·   Local time", report.Height - 59);
        return y + report.Height;
    }

    private static int? Duration(ObsidianCanvas c, float top, int active, int limit)
    {
        var step = (c.Width + 10) / 5;
        for (int i = 0; i < Settings.Durations.Length; i++)
        {
            int minutes = Settings.Durations[i];
            if (minutes > limit)
                c.Text($"{minutes} min", step * i, top + 22, 18, step - 10, Muted, align: .5f);
            else if (c.Button($"minutes-{i}", $"{minutes} min", step * i, top, step - 10, 44,
                         color: active == minutes ? Mint : Ink)) return minutes;
        }
        return null;
    }

    private float DrawDependencies(ObsidianCanvas c)
    {
        Heading(c, "Dependencies");
        c.Text(!settings.MonitorDependencies ? "Plugin monitoring is off." : !settings.Recording ? "Paused   ·   Showing last scan."
            : "Optional plugins   ·   Load state and version only. Check readiness in each plugin.", 5, 92, 18, c.Width - 10, Muted);
        if (Dependencies.Length == 0)
        {
            var panel = c.At(0, 130, c.Width, 162);
            panel.Card("Plugin status", ObsidianIcon.Plug);
            panel.Text("No scan available.", 24, 109, 20, c.Width - 48, Muted);
            return 130 + panel.Height;
        }
        c.Cursor(0, 130);
        foreach (var d in Dependencies)
        {
            // Do not offer live actions from a paused recording's historical scan.
            if (d.Service == Service.MappingTheRealm && settings.Recording && settings.MonitorDependencies)
            {
                MtrDependency.Draw(pi, c.Scale, "Optional navigation provider for the plugins whose routes Rewind records.");
                continue;
            }
            SentinelStatusCard.DrawPlugin(d.Service.ToString(), d.Name, d.Status, d.Loaded,
                required: false, scale: c.Scale, description: d.Version == null ? null : $"Version {d.Version}");
        }
        return (ImGui.GetCursorScreenPos().Y - c.Origin.Y) / c.Scale;
    }

    private float DrawRecording(ObsidianCanvas c)
    {
        Heading(c, "Recording");
        c.Text("Rolling retention", 5, 99, 22, c.Width - 10, Ink, true);
        if (Duration(c, 129, settings.RetentionMinutes, 30) is int minutes)
        {
            settings.RetentionMinutes = minutes;
            Configure();
        }
        c.Text("Shorter retention removes older entries immediately. Frozen captures are separate.", 5, 204, 18, c.Width - 10, Muted);
        var card = c.At(0, 240, c.Width, 810);
        card.Card("Sources", ObsidianIcon.Layers);
        if (Row(0, "Record timeline", "Pause all sources while the existing timeline expires.", settings.Recording))
        { settings.Recording = !settings.Recording; Configure(); }
        if (Row(1, "Game activity", "Areas, duties, job, health, movement, mounts and targets.", settings.MonitorGame))
        { settings.MonitorGame = !settings.MonitorGame; Configure(); }
        if (Row(2, "Sentinel events", "Decisions, outcomes and navigation from participating plugins.", settings.MonitorSignals))
        { settings.MonitorSignals = !settings.MonitorSignals; Configure(); }
        if (Row(3, "Frame timing", "Average and peak framework intervals in five-second batches.", settings.MonitorFrames))
        { settings.MonitorFrames = !settings.MonitorFrames; Configure(); }
        if (Row(4, "Plugin availability", "Versions and load state for known Sentinel dependencies.", settings.MonitorDependencies))
        { settings.MonitorDependencies = !settings.MonitorDependencies; Configure(); }
        if (Row(5, "Actions and statuses", "Game activity must be on. Captures casts, inputs, effects and status changes.", settings.MonitorCombat))
        { settings.MonitorCombat = !settings.MonitorCombat; Configure(); }
        if (Row(6, "Record XYZ coordinates", "Adds positions and heading to game events. Clear memory to remove past entries.", settings.MonitorPositions))
        { settings.MonitorPositions = !settings.MonitorPositions; Configure(); }
        if (Row(7, "Action latency", "Match instant requests to effects. Requires action recording.", settings.MonitorLatency))
        { settings.MonitorLatency = !settings.MonitorLatency; Configure(); }
        if (Row(8, "Nearby enemy casts", "Sample additional hostile NPC cast bars during combat outside PvP.", settings.MonitorEnemies))
        { settings.MonitorEnemies = !settings.MonitorEnemies; Configure(); }
        float marksHeight=83+52*((IncidentDetector.Choices.Length+1)/2);
        var marks=c.At(0,1067,c.Width,marksHeight);
        marks.Card("Automatic bookmarks",ObsidianIcon.Star);
        for (int i=0;i<IncidentDetector.Choices.Length;i++)
        {
            var (key,label)=IncidentDetector.Choices[i];
            float w=(c.Width-38)/2, x=19+i%2*w, top=70+i/2*52;
            bool on=(settings.IncidentMask&(int)key)!=0;
            marks.Toggle(x+4,top+23,on);
            marks.Text(label,x+62,top+23,18,w-73,on?Ink:Muted);
            if (marks.Hit("bookmark-"+i,x,top,w-3,45))
            { settings.IncidentMask^=(int)key; Configure(); }
        }
        c.Cursor(6,1085+marksHeight);
        int delay=settings.DelaySeconds,burst=settings.BurstSeconds,repeats=settings.Repeats;
        bool share=settings.ShareRunStatistics;
        bool edit=ImGui.SliderInt("Stall threshold (s)",ref delay,10,300);
        edit|=ImGui.SliderInt("Repeat window (s)",ref burst,5,180);
        edit|=ImGui.SliderInt("Repeat count",ref repeats,2,12);
        edit|=ImGui.Checkbox("Share duty action rows and observed totals via local IPC",ref share);
        if(edit){settings.DelaySeconds=delay;settings.BurstSeconds=burst;settings.Repeats=repeats;settings.ShareRunStatistics=share;Configure();}
        float footer=(ImGui.GetCursorScreenPos().Y-c.Origin.Y)/c.Scale+22;
        c.Text($"Up to {Recorder.Capacity:N0} events in memory. Clearing also discards the current preview.", 5, footer, 18, c.Width - 10, Muted);
        if (c.Button("clear", clearing ? "Confirm clear" : "Clear memory", 0, footer+32, 218, 44, ObsidianIcon.Close, Danger))
        {
            if (clearing) Clear();
            clearing = !clearing;
        }
        if (clearing && c.Button("cancel", "Cancel", 232, footer+32, 133, 44)) clearing = false;
        return footer+80;

        bool Row(int index, string name, string hint, bool on)
        {
            var y = 63 + index * 82;
            if (index > 0) card.Line(22, y, c.Width - 22, y);
            card.Text(name, 24, y + 25, 20, c.Width - 138, Ink, true);
            card.Text(hint, 24, y + 56, 17, c.Width - 138, Muted);
            card.Toggle(c.Width - 78, y + 40, on);
            return card.Hit("setting-" + index, 12, y, c.Width - 24, 81);
        }
    }
}
