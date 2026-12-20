using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;
using SentinelCore.UI;
using static SentinelCore.UI.Obsidian;

namespace SentinelRewind;

internal sealed partial class Feature
{
    private IDrawListTextureWrap? image;
    private Task<byte[]?>? encoding;
    private byte[]? imageBytes;
    private bool includeImage;
    private bool drawImage;

    private void ReleaseImage()
    {
        image?.Dispose();
        image = null;
        imageBytes = null;
        encoding = null;
        includeImage = drawImage = false;
    }

    private static async Task<byte[]?> Encode(ITextureReadbackProvider provider, IDalamudTextureWrap owned)
    {
        using (owned)
        using (var output = new MemoryStream())
        {
            try
            {
                var png = provider.GetSupportedImageEncoderInfos().First(codec =>
                    codec.MimeTypes.Contains("image/png", StringComparer.OrdinalIgnoreCase));
                await provider.SaveToStreamAsync(owned, png.ContainerGuid, output,
                    leaveWrapOpen: true, leaveStreamOpen: true).ConfigureAwait(false);
                return output.ToArray();
            }
            catch { return null; }
        }
    }

    // The only image source is an isolated ImGui child with an initially empty draw list.
    // No game framebuffer, file, clipboard, desktop capture or other window pixels are read.
    private void DrawScreenshot(ObsidianCanvas c, Snapshot snapshot)
    {
        if (image != null)
        {
            c.Draw.AddImage(image.Handle, c.Origin, c.Point(c.Width, c.Height));
            return;
        }
        c.Cursor(0, 0);
        var size = new Vector2(c.Width, c.Height) * c.Scale;
        bool show = ImGui.BeginChild("##RewindSanitizedTimeline", size, false, ImGuiWindowFlags.NoBackground |
            ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoInputs);
        try
        {
            if (!show) return;
            var list = ImGui.GetWindowDrawList();
            bool initiallyEmpty = list.VtxBuffer.Size == 0;
            c.Fill(0, 0, c.Width, c.Height, Panel, 12);
            c.Icon(ObsidianIcon.History, 28, 25, 26, Mint);
            c.Text($"Sentinel Rewind   /   {snapshot.EndUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} local", 52, 25, 20, c.Width - 70, Ink, true);
            int row = 0;
            foreach (var entry in snapshot.Events.TakeLast(5))
            {
                var y = 67 + 33 * row++;
                c.Dot(28, y, 5, Tone(entry));
                c.Text(Archive.Line(entry), 45, y, 17, c.Width - 62, Silver);
            }
            if (row == 0) c.Text("No events in this window.", 26, 70, 18, c.Width - 52, Muted);
            if (!drawImage) return;
            drawImage = false;
            if (!initiallyEmpty || textures == null || readback == null || size.X > 4096 || size.Y > 2048)
            {
                notice = "Screenshot unavailable at this size. The text export remains available.";
                return;
            }
            try
            {
                image = textures.CreateDrawListTexture("Rewind timeline");
                image.Size = size;
                image.ClearColor = Color(Panel);
                image.Draw(list, c.Origin, Vector2.One);
                encoding = Encode(readback, ((IDalamudTextureWrap)image).CreateWrapSharingLowLevelResource());
            }
            catch
            {
                ReleaseImage();
                notice = "Could not create the timeline screenshot.";
            }
        }
        finally { ImGui.EndChild(); }
    }

    private float ImageSection(ObsidianCanvas c, Snapshot snapshot, float y)
    {
        if (encoding is { IsCompleted: true } work)
        {
            imageBytes = work.IsCompletedSuccessfully ? work.Result : null;
            encoding = null;
            if (imageBytes == null)
            {
                ReleaseImage();
                notice = "PNG encoder unavailable. The text export remains available.";
            }
        }
        if (textures == null || readback == null) return y;
        if (image == null && !drawImage)
        {
            if (c.Button("render", "Preview screenshot", 0, y, 260, 43, ObsidianIcon.Picture)) drawImage = true;
            c.Text("Optional   ·   Last five events only", 275, y + 21, 17, c.Width - 280, Muted);
            if (!drawImage) return y + 58;
        }
        DrawScreenshot(c.At(0, y, c.Width, 224), snapshot);
        y += 237;
        if (imageBytes != null)
        {
            c.Toggle(8, y + 19, includeImage);
            c.Text("Include this screenshot in the ZIP", 70, y + 19, 19, c.Width - 230, Ink);
            if (c.Hit("approve", 0, y, c.Width - 160, 39)) includeImage = !includeImage;
            if (c.Button("removeImage", "Remove", c.Width - 150, y, 150, 39)) ReleaseImage();
        }
        else c.Text("Preparing image…", 8, y + 20, 18, c.Width - 12, Silver);
        return y + 55;
    }
}
