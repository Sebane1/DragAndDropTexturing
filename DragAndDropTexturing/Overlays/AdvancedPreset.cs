using System.Collections.Generic;

namespace DragAndDropTexturing.Overlays
{
    /// <summary>
    /// A named look shipped by a Proteus mod author in the sidecar's <c>Presets[]</c>.
    /// </summary>
    public class AdvancedPreset
    {
        public string Name { get; set; }
        public string Description { get; set; }

        /// <summary>Penumbra option group name → the option names ticked in it.</summary>
        public Dictionary<string, List<string>> Options { get; set; }

        public AdvancedPresetColors Colors { get; set; }
    }

    /// <summary>A preset's colour override (Proteus's <c>OverlayColorOverride</c>).</summary>
    public class AdvancedPresetColors
    {
        /// <summary>Mod-level rows ("Top").</summary>
        public List<AdvancedColorTableRow> Top { get; set; }

        /// <summary>group → option → rows.</summary>
        public Dictionary<string, Dictionary<string, List<AdvancedColorTableRow>>> Options { get; set; }

        /// <summary>The option's rows when present, else the mod-level Top rows.</summary>
        public List<AdvancedColorTableRow> Resolve(string groupName, string optionLabel)
        {
            if (groupName != null && optionLabel != null && Options != null
                && Options.TryGetValue(groupName, out var opts)
                && opts.TryGetValue(optionLabel, out var rows))
                return rows;
            return Top;
        }
    }
}