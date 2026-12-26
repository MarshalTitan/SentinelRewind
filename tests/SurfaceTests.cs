using System.Numerics;
using Dalamud.Bindings.ImGui;
using SentinelCore.UI;

namespace SentinelRewind;

internal static class SurfaceTests
{
    public static unsafe void Run()
    {
        var ctx = ImGui.CreateContext();
        var count = 0;
        try
        {
            var io = ImGui.GetIO();
            io.IniFilename = null;
            io.LogFilename = null;
            io.DeltaTime = 1 / 60f;
            io.Fonts.AddFontDefault();
            if (!io.Fonts.Build()) throw new InvalidOperationException("Font build");
            var options = new Settings();
            using var feature = Demo.Create(options);
            ReviewTests.Populate(feature);
            feature.History.Observe(new(DateTime.UtcNow,SentinelCore.Diagnostics.SignalSource.Leves,
                Observation:Observation.Workflow,Work:new(WorkStep.Pickup,WorkProblem.None,false,0,1,0)));
            feature.Capture();
            using var panel = new SentinelPanel(options, "Sentinel Rewind", feature.Pages, () => { }, feature.Draw) { Open = true };
            foreach (var (width, height, scale) in new[] { (1920, 1080, 1f), (2560, 1440, 1.25f), (3840, 2160, 2f) })
            foreach (var theme in Enumerable.Range(0, ThemeSpec.BuiltIns.Count + 1))
            foreach (var size in new[] { .85f, 1f, 1.35f })
            {
                io.DisplaySize = new Vector2(width, height);
                io.FontGlobalScale = scale;
                panel.Open = false;
                options.Width = size == 1f ? 1506 : 720;
                options.Height = size == 1f ? 974 : 520;
                options.Design.TextScale = size;
                options.Theme = Math.Min(2,theme);
                using var preview = Appearance.Preview(theme==ThemeSpec.BuiltIns.Count ? ThemeSpec.BuiltIns[2] with {Accent=ThemeSpec.BuiltIns[4].Accent}:ThemeSpec.BuiltIns[theme]);
                panel.Open = true;
                foreach (var page in new[] { -2, -1, 0, 1, 2, 3, 4, 5 })
                {
                    options.Page = Math.Clamp(page,0,feature.Pages.Length);
                    feature.Mode=page switch { -2=>ReviewMode.Raw,-1=>ReviewMode.Detailed,_=>ReviewMode.Visual };
                    options.Minimized = page > feature.Pages.Length;
                    for (int pass = 0; pass < 2; pass++)
                    {
                        if (page == 2) options.Recording = pass == 1;
                        ImGui.NewFrame();
                        var stacks = (ctx.StyleVarStack.Size, ctx.ColorStack.Size, ctx.FontStack.Size, ctx.CurrentWindowStack.Size);
                        panel.Draw();
                        if (stacks != (ctx.StyleVarStack.Size, ctx.ColorStack.Size, ctx.FontStack.Size, ctx.CurrentWindowStack.Size))
                            throw new Exception($"Unbalanced page {page}");
                        ImGui.Render();
                        if (ImGui.GetDrawData().TotalVtxCount < 10) throw new Exception($"Empty window on {page}");
                    }
                    count++;
                }
            }
        }
        finally { ImGui.DestroyContext(ctx); }
        Console.WriteLine($"PASS {count} native page, minimize, resolution, text and theme combinations including a custom palette.");
    }
}
