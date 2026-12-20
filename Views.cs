using Dalamud.Bindings.ImGui;
using SentinelCore.UI;
using static SentinelCore.UI.Obsidian;

namespace SentinelRewind;

internal sealed partial class Feature
{
    private long nextTimeline;
    private Snapshot? timeline;
    private Entry[] visible = [];
    private int currentPage, filter;
    private bool clearing;
    private static readonly string[] Filters = ["All", "Travel", "Issues", "Frames", "Actions", "Game"];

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
        c.Text("Capture Issue", x + 57, 40, 22, width - 67, Mint, true);
        return c.Hit("freeze", x, 14, width, 51, $"Review the previous {settings.CaptureMinutes} minutes in memory.");
    }

    private float DrawTimeline(ObsidianCanvas c)
    {
        if (timeline == null || Environment.TickCount64 >= nextTimeline)
        {
            timeline = History.Freeze(DateTime.UtcNow, settings.RetentionMinutes, []);
            visible = timeline.Events.Where(e => filter switch
            {
                1 => e.IsTravel,
                2 => e.Level != Severity.Info,
                3 => e.Performance.Count > 0,
                4 => e.Game?.IsAction == true,
                5 => e.Game != null,
                _ => true
            }).Reverse().ToArray();
            nextTimeline = Environment.TickCount64 + 1000;
        }
        var snapshot = timeline;
        var w = c.Width;
        bool compact = w < 920;
        Heading(c, "Timeline", compact ? 235 : 460);
        if (!compact)
            c.Pill(settings.Recording ? "Recording" : "Paused", w - 445, 19, 178, 42, settings.Recording ? Mint : Gold, true);
        if (CaptureButton(c, compact ? 215 : 245)) Capture();
        bool live = settings.Recording && settings.MonitorGame && settings.MonitorCombat;
        var input = !live ? "Off" : feed?.Feed switch
        {
            ActionFeed.RequestsAndEffects => "Inputs + effects", ActionFeed.Effects => "Effects only",
            ActionFeed.Requests => "Inputs only", _ => "Cast bars only"
        };
        var block = (w - 30) / 3;
        Stat(c.At(0, 83, block, 134), ObsidianIcon.Layers, "Recorded", $"{snapshot.Events.Length:N0}",
            settings.Recording ? $"Last {settings.RetentionMinutes} min" : "Paused", Mint);
        Stat(c.At(block + 15, 83, block, 134), ObsidianIcon.Warning, "Issues", Recorder.Count(snapshot.Errors, "error"),
            Recorder.Count(snapshot.Warnings, "warning"), snapshot.Errors > 0 ? Danger : snapshot.Warnings > 0 ? Gold : Mint);
        Stat(c.At(2 * block + 30, 83, block, 134), ObsidianIcon.Pulse, "Confirmed actions",
            $"{snapshot.Counts.Confirmed:N0}", input,
            live && feed?.Feed!=ActionFeed.RequestsAndEffects ? Gold : Mint);

        int rows = Math.Clamp((int)((c.Height - (compact ? 443 : 390)) / 55), 6, 14);
        int pages = Math.Max(1, (visible.Length + rows - 1) / rows);
        currentPage = Math.Clamp(currentPage, 0, pages - 1);
        var panel = c.At(0, 235, w, (compact ? 188 : 137) + 55 * rows);
        panel.Card("Recent events", ObsidianIcon.History, reserve: compact ? 0 : 615);
        float chip = compact ? (w - 36) / Filters.Length : 100;
        for (int i = 0; i < Filters.Length; i++)
        {
            var x = (compact ? 20 : w - 612) + i * chip;
            var y = compact ? 70 : 12;
            var selected = filter == i;
            if (selected) panel.Fill(x, y, chip - 8, 37, Mint, 9, .14f);
            panel.Text(Filters[i], x + 2, y + 19, 18, chip - 12, selected ? Mint : Silver, selected, .5f);
            if (panel.Hit("filter-" + i, x, y, chip - 8, 37))
            {
                filter = i;
                nextTimeline = currentPage = 0;
            }
        }
        var top = compact ? 119 : 68;
        int start = currentPage * rows;
        int count = Math.Min(rows, visible.Length - start);
        if (count == 0)
        {
            panel.Icon(ObsidianIcon.History, w / 2, top + 91, 65, Muted);
            panel.Text(settings.Recording ? "No matching events yet" : "Recording paused", 24, top + 159, 26, w - 48, Ink, true, .5f);
            panel.Text("Check the filters and your recording preferences.", 24, top + 202, 19, w - 48, Muted, align: .5f);
        }
        for (int i = 0; i < count; i++)
        {
            var entry = visible[start + i];
            var y = top + 27 + i * 55;
            var dot = compact ? 148 : 163;
            var source = compact ? 120 : 177;
            if (i + 1 != count) panel.Line(dot, y, dot, y + 55, Rule, 1.6f);
            panel.Text(entry.Utc.ToLocalTime().ToString("HH:mm:ss.fff"), 18, y, 17, dot - 36, Muted);
            panel.Dot(dot, y, 11, Panel);
            panel.Dot(dot, y, 6.5f, Tone(entry));
            if (entry.Level != Severity.Info)
                panel.Fill(dot + 15, y - 22, w - dot - 34, 44, Tone(entry), 9, .07f);
            panel.Text(entry.Origin, dot + 28, y, 19, source - 34, Silver, true);
            panel.Text(entry.Message, dot + source, y, 20, w - dot - source - 26, entry.Level == Severity.Info ? Ink : Tone(entry));
            panel.Hit("event-" + i, 12, y - 24, w - 24, 48, Archive.Line(entry,snapshot.EndUtc));
            if (i + 1 != count) panel.Line(dot + 24, y + 27, w - 23, y + 27, Rule, 1, .5f);
        }
        Pager(panel, ref currentPage, pages, $"{visible.Length:N0} events   ·   Local time", panel.Height - 59);
        return 235 + panel.Height;
    }

    private static void Stat(ObsidianCanvas c, ObsidianIcon icon, string name, string value, string note, uint color)
    {
        c.Fill(0, 0, c.Width, c.Height, Panel, 13, 1, true);
        c.Fade(0x414648, c.Width, 105, .49f, true);
        c.Edge(0, 0, c.Width, c.Height, Rule, 13);
        c.Icon(icon, 33, 32, 26, color);
        c.Text(name, 57, 32, 19, c.Width - 68, Silver);
        c.Text(value, 20, 74, 31, c.Width - 32, Ink, true);
        c.Text(note, 21, 109, 17, c.Width - 35, color);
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
            notice = "Select Capture Issue to freeze a new window.";
        }
        c.Text(notice.Length == 0 ? "Choose a range, then select Capture Issue." : notice, 5, 158, 19, width - 12, Silver);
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
        if (exportedDirectory != null && pendingExport == null)
        {
            if (c.Button("folder", "Copy folder path", 4, y, 235, 39)) ImGui.SetClipboardText(exportedDirectory);
            y += 55;
        }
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
            SentinelStatusCard.DrawPlugin(d.Service.ToString(), d.Name, d.Status, d.Loaded,
                required: false, scale: c.Scale, description: d.Version == null ? null : $"Version {d.Version}");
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
        var card = c.At(0, 240, c.Width, 646);
        card.Card("Sources", ObsidianIcon.Layers);
        if (Row(0, "Record timeline", "Pause all sources while the existing timeline expires.", settings.Recording))
        { settings.Recording = !settings.Recording; Configure(); }
        if (Row(1, "Game activity", "Areas, duties, job, health, movement, mounts and targets.", settings.MonitorGame))
        { settings.MonitorGame = !settings.MonitorGame; Configure(); }
        if (Row(2, "Sentinel events", "Typed decisions and outcomes from participating plugins.", settings.MonitorSignals))
        { settings.MonitorSignals = !settings.MonitorSignals; Configure(); }
        if (Row(3, "Frame timing", "Average and peak framework intervals in five-second batches.", settings.MonitorFrames))
        { settings.MonitorFrames = !settings.MonitorFrames; Configure(); }
        if (Row(4, "Plugin availability", "Versions and load state for known Sentinel dependencies.", settings.MonitorDependencies))
        { settings.MonitorDependencies = !settings.MonitorDependencies; Configure(); }
        if (Row(5, "Actions and statuses", "Game activity must be on. Captures casts, inputs, effects and status changes.", settings.MonitorCombat))
        { settings.MonitorCombat = !settings.MonitorCombat; Configure(); }
        if (Row(6, "Record XYZ coordinates", "Adds positions and heading to game events. Clear memory to remove past entries.", settings.MonitorPositions))
        { settings.MonitorPositions = !settings.MonitorPositions; Configure(); }
        c.Text($"Up to {Recorder.Capacity:N0} events in memory. Clearing also discards the current preview.", 5, 917, 18, c.Width - 10, Muted);
        if (c.Button("clear", clearing ? "Confirm clear" : "Clear memory", 0, 950, 218, 44, ObsidianIcon.Close, Danger))
        {
            if (clearing) Clear();
            clearing = !clearing;
        }
        if (clearing && c.Button("cancel", "Cancel", 232, 950, 133, 44)) clearing = false;
        return 994;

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
