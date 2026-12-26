using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FFXIVLooseTextureCompiler.ImageProcessing;

namespace DragAndDropTexturing.Overlays
{
    public class AdvancedOverlayMod
    {
        public int FormatVersion { get; set; }
        public string Name { get; set; }
        public string Author { get; set; }

        /// <summary>Unconditional overlays, which win over <see cref="OptionGroups"/> when present.</summary>
        public List<AdvancedOverlay> Overlays { get; set; }

        public List<AdvancedOptionGroup> OptionGroups { get; set; }
        public List<AdvancedColorTableRow> ColorTableRows { get; set; }

        /// <summary>Looks the mod author shipped (<see cref="AdvancedPreset"/>).</summary>
        public List<AdvancedPreset> Presets { get; set; }
    }

    public class AdvancedOptionGroup
    {
        public string PenumbraGroupName { get; set; }
        public List<AdvancedOption> Options { get; set; }
    }

    public class AdvancedOption
    {
        public string Name { get; set; }
        public List<AdvancedOverlay> Overlays { get; set; }
        public List<AdvancedColorTableRow> ColorTableRows { get; set; }
    }

    public class AdvancedOverlay
    {
        [JsonProperty("MaterialGamePath")]
        [JsonConverter(typeof(MaterialGamePathConverter))]
        public List<string> MaterialGamePath { get; set; }

        public string Diffuse { get; set; }
        public string Normal { get; set; }

        /// <summary>Specular/multi map (Proteus Mask field).</summary>
        public string Mask { get; set; }

        /// <summary>Color-table region map (Proteus Index field).</summary>
        public string Index { get; set; }

        /// <summary>Scrolling emissive map for a gear characterscroll shell (Proteus Scroll field).</summary>
        public string Scroll { get; set; }

        public float? ScrollSpeedX { get; set; }

        public float? ScrollSpeedY { get; set; }

        public float? ScrollTilingX { get; set; }

        public float? ScrollTilingY { get; set; }

        public bool GenerateDiffuse { get; set; } = true;

        /// <summary>Explicit UV body type authored in the sidecar (bibo, gen3, gen2, tbse).</summary>
        public string SourceBodyType { get; set; }

        /// <summary>Skin = painted into skin (default). Gear = second-skin shader path (skipped by DDT).</summary>
        public string Layer { get; set; }

        public string Shader { get; set; }

        /// <summary>0–1 skin-tone masking strength for diffuse overlays. Null = full masking.</summary>
        public float? SkinToneMask { get; set; }
    }

    public class AdvancedColorTableRow
    {
        public int Row { get; set; }
        public AdvancedColorSubRow SubRowA { get; set; }
        public AdvancedColorSubRow SubRowB { get; set; }
    }

    public class AdvancedColorSubRow
    {
        public string Diffuse { get; set; }
        public float Emissive { get; set; }

        /// <summary>Hex color scaling the row emissive like "#FFFFFF".</summary>
        public string EmissiveColor { get; set; }

        /// <summary>Opacity adjustment −100…100. Zero = no change.</summary>
        public int Opacity { get; set; }

        /// <summary>The Proteus RowBlend name for how this sub-row's art combines with what is beneath it.</summary>
        public string Blend { get; set; }
    }

    public class ResolvedAdvancedOverlay
    {
        public string ModName { get; set; }

        /// <summary>The Penumbra mod directory this overlay was collected from.</summary>
        public string ModDirectory { get; set; }

        /// <summary>Penumbra option group the overlay came from, null when unconditional.</summary>
        public string OptionGroupName { get; set; }

        /// <summary>Option name within the group, null when unconditional.</summary>
        public string OptionLabel { get; set; }

        public string TargetBodyPart { get; set; } // "body", "face", "hair", "tail", "eyes", "eyebrows"
        public string UVType { get; set; } // "bibo", "gen3", "tbse", etc.
        public string DiffusePath { get; set; }
        public string NormalPath { get; set; }
        public string MaskPath { get; set; }
        public string IndexPath { get; set; }
        public bool GenerateDiffuse { get; set; } = true;
        public List<AdvancedColorTableRow> ColorTableRows { get; set; }
        public List<string> CoverageMaskPaths { get; set; } = new List<string>();
        /// <summary>True when overlay requires Proteus gear/shader path (skipped by DDT bake).</summary>
        public bool RequiresShaderPath { get; set; }

        /// <summary>0 to 1 skin-tone masking strength from the sidecar, null = full masking.</summary>
        public float? SkinToneMask { get; set; }
    }

    /// <summary>Deserialises MaterialGamePath as either a JSON string or array of strings.</summary>
    public class MaterialGamePathConverter : JsonConverter<List<string>>
    {
        public override List<string> ReadJson(JsonReader reader, Type objectType, List<string> existingValue, bool hasExistingValue, JsonSerializer serializer)
        {
            if (reader.TokenType == JsonToken.Null)
                return null;

            if (reader.TokenType == JsonToken.String)
                return new List<string> { reader.Value?.ToString() ?? "" };

            if (reader.TokenType == JsonToken.StartArray)
            {
                var list = new List<string>();
                while (reader.Read() && reader.TokenType != JsonToken.EndArray)
                {
                    if (reader.TokenType == JsonToken.String)
                        list.Add(reader.Value?.ToString() ?? "");
                }
                return list;
            }

            // An unexpected token type must not sink the whole sidecar parse.
            System.Diagnostics.Debug.WriteLine($"[AdvancedOverlayParser] MaterialGamePath unexpected token {reader.TokenType}, treating as absent.");
            reader.Skip();
            return null;
        }

        public override void WriteJson(JsonWriter writer, List<string> value, JsonSerializer serializer)
        {
            if (value == null || value.Count == 0)
            {
                writer.WriteNull();
                return;
            }

            if (value.Count == 1)
                writer.WriteValue(value[0]);
            else
            {
                writer.WriteStartArray();
                foreach (var s in value)
                    writer.WriteValue(s);
                writer.WriteEndArray();
            }
        }
    }

    public static class AdvancedOverlayParser
    {
        public const string ProteusSubdir = "Proteus";
        public const string MetadataFileName = "metadata.json";

        public static Dictionary<string, List<ResolvedAdvancedOverlay>> ActiveOverlays { get; set; } =
            new Dictionary<string, List<ResolvedAdvancedOverlay>>();

        /// <summary>Presets shipped by scanned mods, keyed by Penumbra mod directory.</summary>
        public static Dictionary<string, ModPresetEntry> ModPresets { get; set; } =
            new Dictionary<string, ModPresetEntry>();

        public class ModPresetEntry
        {
            /// <summary>The Penumbra mod directory the presets (and the sidecar) belong to.</summary>
            public string ModDirectory { get; set; }

            public string ModName { get; set; }
            public List<AdvancedPreset> Presets { get; set; } = new List<AdvancedPreset>();

            /// <summary>The sidecar the presets came from.</summary>
            public AdvancedOverlayMod Metadata { get; set; }

            /// <summary>Directory the sidecar's texture paths resolve against.</summary>
            public string SidecarRoot { get; set; }
        }

        /// <summary>
        /// Locates a Proteus/overlay sidecar. Checks Proteus/metadata.json first, then legacy locations.
        /// </summary>
        public static string FindMetadataJsonPath(string modRoot)
        {
            if (string.IsNullOrEmpty(modRoot) || !Directory.Exists(modRoot))
                return null;

            string proteusPath = Path.Combine(modRoot, ProteusSubdir, MetadataFileName);
            if (File.Exists(proteusPath))
                return proteusPath;

            string rootPath = Path.Combine(modRoot, MetadataFileName);
            if (File.Exists(rootPath))
                return rootPath;

            try
            {
                foreach (var subDir in Directory.GetDirectories(modRoot))
                {
                    string nestedPath = Path.Combine(subDir, MetadataFileName);
                    if (File.Exists(nestedPath))
                        return nestedPath;
                }
            }
            catch { }

            return null;
        }

        public static bool IsProteusPluginInstalled()
        {
            try
            {
                var pluginInterface = DragAndDropTexturing.Plugin.PluginInterface;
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

        public static bool HasOverlaySidecar(string modRoot)
        {
            if (IsProteusPluginInstalled())
                return false;
            return FindMetadataJsonPath(modRoot) != null;
        }

        public static AdvancedOverlayMod Parse(string jsonPath)
        {
            try
            {
                if (!File.Exists(jsonPath))
                    return null;

                string json = File.ReadAllText(jsonPath);
                return JsonConvert.DeserializeObject<AdvancedOverlayMod>(json);
            }
            catch
            {
                return null;
            }
        }

        public static void ResolveTexturePaths(AdvancedOverlay overlay, string sidecarRoot,
            out string diffusePath, out string normalPath, out string maskPath, out string indexPath)
        {
            diffusePath = ResolveRelativePath(sidecarRoot, overlay?.Diffuse);
            normalPath = ResolveRelativePath(sidecarRoot, overlay?.Normal);
            maskPath = ResolveRelativePath(sidecarRoot, overlay?.Mask);
            indexPath = ResolveRelativePath(sidecarRoot, overlay?.Index);
        }

        public static string ResolveRelativePath(string sidecarRoot, string relativePath)
        {
            if (string.IsNullOrEmpty(relativePath) || string.IsNullOrEmpty(sidecarRoot))
                return null;

            string fullPath = Path.Combine(sidecarRoot, relativePath.Replace("/", "\\"));
            return File.Exists(fullPath) ? fullPath : null;
        }

        public static bool HasRenderableTextures(string diffusePath, string normalPath, string maskPath)
        {
            return !string.IsNullOrEmpty(diffusePath)
                || !string.IsNullOrEmpty(normalPath)
                || !string.IsNullOrEmpty(maskPath);
        }

        public static void InferTargetFromMaterialPaths(IEnumerable<string> materialPaths, string sourceBodyType,
            out string targetPart, out string uvType)
        {
            targetPart = "body";
            uvType = "";

            if (!string.IsNullOrEmpty(sourceBodyType))
            {
                uvType = NormalizeSourceBodyType(sourceBodyType);
            }

            if (materialPaths == null)
                return;

            foreach (var path in materialPaths)
            {
                if (string.IsNullOrEmpty(path))
                    continue;

                string lower = path.ToLowerInvariant();
                if (lower.Contains("/eye/") && !lower.Contains("eyebrow"))
                    targetPart = "eyes";
                else if (lower.Contains("eyebrow") || lower.Contains("/ebrow"))
                    targetPart = "eyebrows";
                else if (lower.Contains("/face/"))
                    targetPart = "face";
                else if (lower.Contains("/hair/"))
                    targetPart = "hair";
                else if (lower.Contains("/tail/"))
                    targetPart = "tail";

                if (string.IsNullOrEmpty(uvType))
                {
                    uvType = InferBodyLayoutFromMaterialPath(lower);
                }
            }
        }

        /// <summary>
        /// Reads the body layout an overlay's art is drawn in from one of its material game paths,
        /// relabelling men's-group body materials to the men's layouts.
        /// </summary>
        private static string InferBodyLayoutFromMaterialPath(string lowerPath)
        {
            if (lowerPath.EndsWith("_bibo.mtrl", StringComparison.OrdinalIgnoreCase))
                return "bibo";
            if (lowerPath.EndsWith("_eve.mtrl", StringComparison.OrdinalIgnoreCase))
                return "gen3";

            if (lowerPath.Contains("/obj/body/", StringComparison.OrdinalIgnoreCase))
            {
                char? group = GroupOfRaceCode(HumanCodeFromPath(lowerPath));
                if (lowerPath.EndsWith("_b.mtrl", StringComparison.OrdinalIgnoreCase))
                    return group == 'M' ? "tbse" : "gen3";
                if (lowerPath.EndsWith("_a.mtrl", StringComparison.OrdinalIgnoreCase))
                    return group == 'M' ? "vanillamale" : "gen2";
            }

            // Legacy DDT substring checks.
            if (lowerPath.Contains("_bibo"))
                return "bibo";
            if (lowerPath.Contains("_gen3") || lowerPath.Contains("_eve") || lowerPath.Contains("tfgen3"))
                return "gen3";
            if (lowerPath.Contains("_tbse"))
                return "tbse";
            if (lowerPath.Contains("_gen2"))
                return "gen2";
            if (lowerPath.Contains("otopop"))
                return "otopop";
            if (lowerPath.Contains("relala"))
                return "relala";
            return "";
        }

        /// <summary>'F' or 'M' by a race code's first two digits, null for a layout of its own.</summary>
        private static char? GroupOfRaceCode(string? code)
        {
            if (code == null || code.Length != 5 || (code[0] != 'c' && code[0] != 'C'))
                return null;
            if (!int.TryParse(code.Substring(1, 2), out int race))
                return null;
            if (race is 11 or 12 or 15)
                return null;
            return race % 2 == 0 ? 'F' : 'M';
        }

        /// <summary>"c0101" from <c>chara/human/c0101/…</c>, else null (Proteus's HumanCode).</summary>
        private static string? HumanCodeFromPath(string lowerPath)
        {
            const string prefix = "chara/human/";
            if (!lowerPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return null;
            int slash = lowerPath.IndexOf('/', prefix.Length);
            return slash > prefix.Length ? lowerPath.Substring(prefix.Length, slash - prefix.Length) : null;
        }

        /// <summary>Maps Proteus's SourceBodyType vocabulary onto DDT's layout keywords.</summary>
        public static string NormalizeSourceBodyType(string sourceBodyType)
        {
            if (string.IsNullOrEmpty(sourceBodyType))
                return "";

            string normalized = sourceBodyType.Trim().ToLowerInvariant();
            if (normalized is "male vanilla" or "vanilla male" or "vanilla_male" or "vanillamale")
                return "vanillamale";
            return normalized;
        }

        /// <summary>
        /// Proteus RowBlend names in enum order (Paint=0 … Replace=5), for the color editor's combo.
        /// </summary>
        public static readonly string[] RowBlendNames = { "Paint", "Multiply", "Screen", "Overlay", "Add", "Replace" };

        /// <summary>Maps a Proteus RowBlend name or enum integer to a DDT <see cref="LayerBlendMode"/>.</summary>
        public static int MapRowBlendToLayerMode(string blend)
        {
            if (string.IsNullOrWhiteSpace(blend))
                return (int)LayerBlendMode.Normal;

            string trimmed = blend.Trim();

            // Proteus also writes the enum integers (Paint=0 … Replace=5).
            if (int.TryParse(trimmed, out int numeric))
            {
                switch (numeric)
                {
                    case 1: return (int)LayerBlendMode.Multiply;
                    case 2: return (int)LayerBlendMode.Screen;
                    case 3: return (int)LayerBlendMode.Overlay;
                    case 4: return (int)LayerBlendMode.Add;
                    default: return (int)LayerBlendMode.Normal; // Paint (0), Replace (5), unknown
                }
            }

            switch (trimmed.ToLowerInvariant())
            {
                case "multiply": return (int)LayerBlendMode.Multiply;
                case "screen": return (int)LayerBlendMode.Screen;
                case "overlay": return (int)LayerBlendMode.Overlay;
                case "add": return (int)LayerBlendMode.Add;
                default: return (int)LayerBlendMode.Normal; // paint, replace, unknown
            }
        }

        /// <summary>The <see cref="RowBlendNames"/> index a sub-row's Blend string selects (0 for absent/unknown).</summary>
        public static int RowBlendToComboIndex(string blend)
        {
            if (string.IsNullOrWhiteSpace(blend))
                return 0;

            string trimmed = blend.Trim();
            if (int.TryParse(trimmed, out int numeric) && numeric >= 0 && numeric < RowBlendNames.Length)
                return numeric;

            for (int i = 0; i < RowBlendNames.Length; i++)
            {
                if (string.Equals(RowBlendNames[i], trimmed, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            return 0;
        }

        public static bool IsShaderOnlyOverlay(AdvancedOverlay overlay)
        {
            if (overlay == null)
                return false;

            if (!string.IsNullOrEmpty(overlay.Shader)
                && overlay.Shader.Contains("scroll", StringComparison.OrdinalIgnoreCase))
                return true;

            return false;
        }

        public const string OverlayDescriptorDefaultGearShader = "character.shpk";

        public static ResolvedAdvancedOverlay CreateResolved(string modName, AdvancedOverlay overlay,
            string sidecarRoot, IList<AdvancedColorTableRow> colorTableRows, IList<string> coverageMaskPaths)
        {
            if (IsShaderOnlyOverlay(overlay))
            {
                ResolveTexturePaths(overlay, sidecarRoot, out _, out _, out _, out _);
                InferTargetFromMaterialPaths(overlay.MaterialGamePath, overlay.SourceBodyType,
                    out var targetPart, out var uvType);
                return new ResolvedAdvancedOverlay
                {
                    ModName = modName,
                    TargetBodyPart = targetPart,
                    UVType = uvType,
                    RequiresShaderPath = true,
                };
            }

            ResolveTexturePaths(overlay, sidecarRoot, out var diffPath, out var normPath, out var maskPath, out var indexPath);

            if (!HasRenderableTextures(diffPath, normPath, maskPath)
                && !(overlay.GenerateDiffuse && !string.IsNullOrEmpty(normPath)))
                return null;

            InferTargetFromMaterialPaths(overlay.MaterialGamePath, overlay.SourceBodyType,
                out var part, out var uv);

            var combinedCoverageMasks = new List<string>();
            if (!string.IsNullOrEmpty(maskPath) &&
                (maskPath.Contains("Masks", StringComparison.OrdinalIgnoreCase) || !maskPath.Contains("_m", StringComparison.OrdinalIgnoreCase)))
            {
                combinedCoverageMasks.Add(maskPath);
            }

            if (coverageMaskPaths != null)
            {
                foreach (var m in coverageMaskPaths)
                {
                    if (!string.IsNullOrEmpty(m) && !combinedCoverageMasks.Contains(m, StringComparer.OrdinalIgnoreCase))
                        combinedCoverageMasks.Add(m);
                }
            }

            string materialMaskPath = null;
            if (!string.IsNullOrEmpty(maskPath) && maskPath.Contains("_m", StringComparison.OrdinalIgnoreCase))
            {
                materialMaskPath = maskPath;
            }

            return new ResolvedAdvancedOverlay
            {
                ModName = modName,
                TargetBodyPart = part,
                UVType = uv,
                DiffusePath = diffPath,
                NormalPath = normPath,
                MaskPath = materialMaskPath,
                IndexPath = indexPath,
                GenerateDiffuse = overlay.GenerateDiffuse,
                SkinToneMask = overlay.SkinToneMask,
                ColorTableRows = colorTableRows != null ? new List<AdvancedColorTableRow>(colorTableRows) : null,
                CoverageMaskPaths = combinedCoverageMasks,
            };
        }

        public static bool IsOptionSelected(string optionName, int optionIndex, List<string> activeOptions)
        {
            if (activeOptions == null || activeOptions.Count == 0)
                return false;

            string trimmedName = optionName?.Trim() ?? "";
            foreach (var active in activeOptions)
            {
                string trimmedActive = active?.Trim() ?? "";
                if (trimmedActive.Equals(trimmedName, StringComparison.OrdinalIgnoreCase))
                    return true;

                if (int.TryParse(trimmedActive, out int idx) && idx == optionIndex)
                    return true;
            }

            return false;
        }
    }
}
