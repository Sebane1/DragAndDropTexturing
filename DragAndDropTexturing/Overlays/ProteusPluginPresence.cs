using System;

namespace DragAndDropTexturing.Overlays
{
    /// <summary>
    /// Dalamud-side Proteus detection. The core sidecar parser cannot enumerate installed plugins itself
    /// (the core library carries no Dalamud reference), so the plugin feeds the answer through
    /// <see cref="FFXIVLooseTextureCompiler.Proteus.AdvancedOverlayParser.IsProteusPluginInstalledProbe"/>.
    /// </summary>
    public static class ProteusPluginPresence
    {
        public static bool IsInstalled()
        {
            try
            {
                var pluginInterface = Plugin.PluginInterface;
                if (pluginInterface != null && pluginInterface.InstalledPlugins != null)
                {
                    foreach (var plugin in pluginInterface.InstalledPlugins)
                    {
                        if (plugin.IsLoaded &&
                            (string.Equals(plugin.Name, "Proteus", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(plugin.InternalName, "Proteus", StringComparison.OrdinalIgnoreCase)))
                        {
                            return true;
                        }
                    }
                }
            }
            catch { }
            return false;
        }
    }
}
