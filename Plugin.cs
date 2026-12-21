using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using SentinelCore.UI;

namespace SentinelRewind;

public sealed class Plugin : IDalamudPlugin
{
    private readonly Feature feature;
    private readonly SentinelHost host;

    public Plugin(IDalamudPluginInterface pi, ICommandManager commands,
        IFramework framework,
        IClientState clientState,
        ICondition condition,
        IObjectTable objectTable,
        ITargetManager targetManager,
        ITextureProvider textureProvider,
        ITextureReadbackProvider textureReadbackProvider,
        IDataManager data, IDutyState duty, IGameInteropProvider interop, IGameGui gui)
    {
        var settings = pi.GetPluginConfig() as Settings ?? new Settings();
        void Save() => pi.SavePluginConfig(settings);
        feature = new Feature(settings, Save, pi, framework, clientState, condition, objectTable, targetManager, textureProvider, textureReadbackProvider, data, duty, interop, gui);
        try
        {
            host = new SentinelHost(pi, commands, "SentinelRewind", "Sentinel Rewind", "/srewind",
                settings, Save, feature.Pages, feature.Draw, feature.ExtraDraw, feature.Command,
                feature.Summary, feature.Capture);
            feature.ConnectFocus(host.Reveal);
        }
        catch { feature.Dispose(); throw; }
    }

    public void Dispose()
    {
        try { host.Dispose(); }
        finally { feature.Dispose(); }
    }
}
