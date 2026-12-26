using FFXIVLooseTextureCompiler;
using FFXIVLooseTextureCompiler.ImageProcessing;
using FFXIVLooseTextureCompiler.PathOrganization;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;

namespace DragAndDropTexturing.Overlays
{
    /// <summary>Writes DDT layer stacks as a loose Proteus overlay mod that Proteus composites at runtime.</summary>
    public static class ProteusNativeExporter
    {
        private static readonly JsonSerializerSettings JsonSettings = new JsonSerializerSettings
        {
            NullValueHandling = NullValueHandling.Ignore,
            DefaultValueHandling = DefaultValueHandling.Ignore,
            Formatting = Formatting.Indented,
        };

        /// <summary>Composites each texture set's layer stacks into overlay PNGs and writes the Proteus sidecar plus Penumbra meta into the mod directory.</summary>
        public static bool WriteMod(List<TextureSet> textureSets, string modDir, string modName, float exportScale, Action<string> log = null)
        {
            log ??= message => { };
            if (textureSets == null || textureSets.Count == 0)
            {
                ClearStaleProteusArtifacts(modDir, log);
                return false;
            }

            Directory.CreateDirectory(modDir);
            string proteusDir = Path.Combine(modDir, AdvancedOverlayParser.ProteusSubdir);
            Directory.CreateDirectory(proteusDir);

            var overlays = new List<AdvancedOverlay>();
            // The glow shells append their own row here so every descriptor sees the shared list.
            var rows = new List<AdvancedColorTableRow>
            {
                new AdvancedColorTableRow
                {
                    Row = 16,
                    SubRowA = new AdvancedColorSubRow { Diffuse = "#FFFFFF", Emissive = 0.0f },
                },
            };
            int index = 0;
            foreach (var set in textureSets)
                BuildOverlays(set, proteusDir, ref index, exportScale, log, overlays, rows);

            if (overlays.Count == 0)
            {
                log("[ProteusNative] No overlay layers to export, clearing stale Proteus artifacts.");
                ClearStaleProteusArtifacts(modDir, log);
                return false;
            }

            var sidecar = new AdvancedOverlayMod
            {
                FormatVersion = 1,
                Name = modName,
                Author = "Drag And Drop Texturing",
                Overlays = overlays,
                ColorTableRows = rows,
            };
            File.WriteAllText(Path.Combine(proteusDir, AdvancedOverlayParser.MetadataFileName), JsonConvert.SerializeObject(sidecar, JsonSettings));

            var meta = new PenumbraLooseModMeta
            {
                Identifier = StableGuid(modName),
                Name = modName,
            };
            File.WriteAllText(Path.Combine(modDir, "meta.json"), JsonConvert.SerializeObject(meta, JsonSettings));

            log($"[ProteusNative] Wrote a Proteus mod with {overlays.Count} overlay descriptor(s) to {modDir}.");
            return true;
        }

        private static void BuildOverlays(TextureSet set, string proteusDir, ref int index, float scale, Action<string> log, List<AdvancedOverlay> into, List<AdvancedColorTableRow> rows)
        {
            if (set == null) return;

            var overlay = BuildOverlay(set, proteusDir, "overlay" + index, scale, log);
            if (overlay != null)
            {
                index++;
                into.Add(overlay);
            }

            var glow = BuildGlowOverlay(set, proteusDir, "overlay" + index, scale, log, rows);
            if (glow != null)
                into.Add(glow);

            foreach (var child in set.ChildSets)
                BuildOverlays(child, proteusDir, ref index, scale, log, into, rows);
        }

        private static AdvancedOverlay BuildOverlay(TextureSet set, string proteusDir, string prefix, float scale, Action<string> log)
        {
            string material = set.InternalMaterialPath;
            if (string.IsNullOrEmpty(material))
            {
                log($"[ProteusNative] Skipping '{set.TextureSetName}' because it has no internal material path.");
                return null;
            }

            // Layers composite into the material layout like the bake path does so Proteus needs no UV remap.
            string targetUV = set.NotAPlayableItem ? "" : ImageManipulation.IdentifyTargetUV(set.InternalBasePath);

            string diffuse = CompositeRole(BuildBaseStack(set), targetUV, proteusDir, prefix + "_diffuse.png", scale, log);
            string normal = CompositeRole(BuildPlainStack(set.Normal, set.NormalUV, set.NormalOverlays, set.NormalOverlayUVs), targetUV, proteusDir, prefix + "_normal.png", scale, log);
            string mask = CompositeRole(BuildPlainStack(set.Mask, set.MaskUV, set.MaskOverlays, set.MaskOverlayUVs), targetUV, proteusDir, prefix + "_mask.png", scale, log);

            if (diffuse == null && normal == null && mask == null)
            {
                log($"[ProteusNative] Skipping '{set.TextureSetName}' because no role had overlay art.");
                return null;
            }

            var overlay = new AdvancedOverlay
            {
                MaterialGamePath = new List<string> { material },
            };
            if (diffuse != null) overlay.Diffuse = Path.GetFileName(diffuse);
            if (normal != null) overlay.Normal = Path.GetFileName(normal);
            if (mask != null) overlay.Mask = Path.GetFileName(mask);

            // Proteus treats a missing SkinToneMask as full masking so only write it when the base asks for less.
            if (set.BaseSkinToneMask < 1f) overlay.SkinToneMask = set.BaseSkinToneMask;

            return overlay;
        }

        private static AdvancedOverlay BuildGlowOverlay(TextureSet set, string proteusDir, string prefix, float scale, Action<string> log, List<AdvancedColorTableRow> rows)
        {
            if (string.IsNullOrEmpty(set.InternalMaterialPath)) return null;

            // Only body and face sets get a glow shell for now.
            AdvancedOverlayParser.InferTargetFromMaterialPaths(new[] { set.InternalMaterialPath }, null, out string part, out _);
            if (part != "body" && part != "face") return null;

            var stack = BuildGlowStack(set);
            if (!stack.Images.Any(image => !string.IsNullOrEmpty(image))) return null;

            string targetUV = set.NotAPlayableItem ? "" : ImageManipulation.IdentifyTargetUV(set.InternalBasePath);
            string comp = CompositeRole(stack, targetUV, proteusDir, prefix + "_glowcomp.png", scale, log);
            if (comp == null) return null;

            if (!TryLoadRgba(comp, out byte[] rgba, out int width, out int height))
            {
                log($"[ProteusNative] Glow composite for '{set.TextureSetName}' could not be read back.");
                TryDelete(comp);
                return null;
            }

            var intensity = new byte[width * height];
            for (int p = 0; p < intensity.Length; p++)
            {
                int i = p * 4;   // BGRA memory order puts red in byte 2.
                intensity[p] = (byte)((rgba[i + 2] * 299 + rgba[i + 1] * 587 + rgba[i] * 114) / 1000);
            }

            // The coverage art keeps the glow color and gates the shell with luminance as its alpha.
            var art = new byte[rgba.Length];
            // The scroll map is opaque because the brightness already rides in the RGB.
            var scroll = new byte[rgba.Length];
            for (int p = 0; p < intensity.Length; p++)
            {
                int i = p * 4;
                art[i] = rgba[i];
                art[i + 1] = rgba[i + 1];
                art[i + 2] = rgba[i + 2];
                art[i + 3] = intensity[p];
                scroll[i] = rgba[i];
                scroll[i + 1] = rgba[i + 1];
                scroll[i + 2] = rgba[i + 2];
                scroll[i + 3] = 255;
            }

            // Bare scroll names only resolve in the Proteus Effects subfolder so the scroll goes there.
            string effectsDir = Path.Combine(proteusDir, "Effects");
            Directory.CreateDirectory(effectsDir);

            string artPath = Path.Combine(proteusDir, prefix + "_glowart.png");
            string scrollPath = Path.Combine(effectsDir, prefix + "_glowscroll.png");
            string idPath = Path.Combine(proteusDir, prefix + "_glowid.png");
            SavePng(art, width, height, artPath);
            SavePng(scroll, width, height, scrollPath);
            SavePng(SingleRowIndex(width, height), width, height, idPath);
            TryDelete(comp);

            ConvertScrollToGen3(scrollPath, targetUV, log);

            EnsureGlowRow(rows);
            log($"[ProteusNative] Set '{set.TextureSetName}' contributes a glow shell descriptor.");

            return new AdvancedOverlay
            {
                MaterialGamePath = new List<string> { set.InternalMaterialPath },
                // Stating layer and shader outright keeps the scroll from being silently dropped by promotion rules.
                Layer = "Gear",
                Shader = "characterscroll.shpk",
                Diffuse = Path.GetFileName(artPath),
                Scroll = Path.GetFileName(scrollPath),
                Index = Path.GetFileName(idPath),
                // Zero speeds keep the sheet still and tiling of one keeps the map one-to-one.
                ScrollSpeedX = 0f,
                ScrollSpeedY = 0f,
                ScrollTilingX = 1f,
                ScrollTilingY = 1f,
            };
        }

        private static LayerStack BuildGlowStack(TextureSet set)
        {
            var stack = new LayerStack();
            AddLayer(stack, set.Glow, ResolveBaseUv(set.Glow, set.GlowUV), set.GlowTint, set.GlowBlendMode);
            for (int j = 0; j < set.GlowOverlays.Count; j++)
            {
                string overlayUv = j < set.GlowOverlayUVs.Count ? set.GlowOverlayUVs[j] : "";
                Vector4 tint = j < set.GlowOverlayTints.Count ? set.GlowOverlayTints[j] : Vector4.One;
                int blend = j < set.GlowOverlayBlendModes.Count ? set.GlowOverlayBlendModes[j] : 0;
                AddLayer(stack, set.GlowOverlays[j], ResolveOverlayUv(set.GlowOverlays[j], overlayUv), tint, blend);
            }
            return stack;
        }

        // A dedicated row keeps the glow shell away from row 16 that unindexed skin art samples.
        private static void EnsureGlowRow(List<AdvancedColorTableRow> rows)
        {
            if (rows.Any(r => r.Row == 1)) return;
            rows.Add(new AdvancedColorTableRow
            {
                Row = 1,
                SubRowA = new AdvancedColorSubRow
                {
                    // True black is the surface and 300% is the in-game tuned emissive for glow sheets.
                    Diffuse = "#000000",
                    Emissive = 3.0f,
                    EmissiveColor = "#FFFFFF",
                },
            });
        }

        // Every pixel addresses row 1 because v1 collapses the whole glow into one recolorable region.
        private static byte[] SingleRowIndex(int width, int height)
        {
            var id = new byte[width * height * 4];
            for (int p = 0; p < id.Length; p += 4)
            {
                id[p + 1] = 255;   // sub-row A
                id[p + 3] = 255;
            }
            return id;
        }

        private static bool TryLoadRgba(string path, out byte[] rgba, out int width, out int height)
        {
            rgba = null;
            width = 0;
            height = 0;
            try
            {
                using var bitmap = new Bitmap(path);
                width = bitmap.Width;
                height = bitmap.Height;
                var rect = new Rectangle(0, 0, width, height);
                var data = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try
                {
                    rgba = new byte[width * height * 4];
                    Marshal.Copy(data.Scan0, rgba, 0, rgba.Length);
                }
                finally
                {
                    bitmap.UnlockBits(data);
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void SavePng(byte[] rgba, int width, int height, string path)
        {
            using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            var rect = new Rectangle(0, 0, width, height);
            var data = bitmap.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                Marshal.Copy(rgba, 0, data.Scan0, rgba.Length);
            }
            finally
            {
                bitmap.UnlockBits(data);
            }
            bitmap.Save(path, ImageFormat.Png);
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        // The gear shell samples the scroll in its own space and never remaps it, so the sheet is pre-converted to gen3.
        private static void ConvertScrollToGen3(string scrollPath, string fromSpace, Action<string> log)
        {
            if (string.IsNullOrEmpty(fromSpace) || string.Equals(fromSpace, "gen3", StringComparison.OrdinalIgnoreCase))
                return;

            try
            {
                string mapPath = FastUVTransfer.GetBodyTransferMapPath(fromSpace, "gen3");
                if (mapPath == null)
                {
                    // Proteus keeps the same map set in its config, so borrow it when DDT ships no copy.
                    string configRoot = Path.GetDirectoryName(DragAndDropTexturing.Plugin.PluginInterface.GetPluginConfigDirectory());
                    string borrowed = Path.Combine(configRoot, "Proteus", "uvmaps", fromSpace.ToLower() + "_to_gen3_transfer.tif");
                    mapPath = File.Exists(borrowed) ? borrowed : null;
                }
                if (mapPath == null)
                {
                    log($"[ProteusNative] No {fromSpace} to gen3 map found, so the scroll stays unconverted.");
                    return;
                }

                // The source must be disposed before the save because GDI+ keeps the file locked while it lives.
                Bitmap converted;
                using (Bitmap source = new Bitmap(scrollPath))
                    converted = UVTransferMap.ApplyTransferMap(source, mapPath);

                if (converted == null)
                {
                    log($"[ProteusNative] Scroll conversion through {Path.GetFileName(mapPath)} produced nothing.");
                    return;
                }
                using (converted)
                    converted.Save(scrollPath, ImageFormat.Png);
                log($"[ProteusNative] Converted the scroll from {fromSpace} to gen3 space.");
            }
            catch (Exception ex)
            {
                log($"[ProteusNative] Scroll conversion failed: {ex.Message}");
            }
        }

        private static LayerStack BuildBaseStack(TextureSet set)
        {
            var stack = new LayerStack();
            AddLayer(stack, set.Base, ResolveBaseUv(set.Base, set.BaseUV), set.BaseTint, set.BaseBlendMode);
            for (int j = 0; j < set.BaseOverlays.Count; j++)
            {
                string overlayUv = j < set.BaseOverlayUVs.Count ? set.BaseOverlayUVs[j] : "";
                Vector4 tint = j < set.BaseOverlayTints.Count ? set.BaseOverlayTints[j] : Vector4.One;
                int blend = j < set.BaseOverlayBlendModes.Count ? set.BaseOverlayBlendModes[j] : 0;
                AddLayer(stack, set.BaseOverlays[j], ResolveOverlayUv(set.BaseOverlays[j], overlayUv), tint, blend);
            }
            return stack;
        }

        private static LayerStack BuildPlainStack(string baseLayer, string baseUv, List<string> overlays, List<string> overlayUvs)
        {
            var stack = new LayerStack();
            AddLayer(stack, baseLayer, ResolveBaseUv(baseLayer, baseUv), null, null);
            for (int j = 0; j < overlays.Count; j++)
            {
                string overlayUv = j < overlayUvs.Count ? overlayUvs[j] : "";
                AddLayer(stack, overlays[j], ResolveOverlayUv(overlays[j], overlayUv), null, null);
            }
            return stack;
        }

        private static void AddLayer(LayerStack stack, string image, string uv, Vector4? tint, int? blendMode)
        {
            stack.Images.Add(image);
            stack.Uvs.Add(uv);
            if (tint != null) stack.Tints.Add(tint.Value);
            if (blendMode != null) stack.Blends.Add(blendMode.Value);
        }

        private static string ResolveBaseUv(string image, string uv)
        {
            if (string.IsNullOrEmpty(uv))
                return ImageManipulation.HasTextIdentifiers(image) ? ImageManipulation.IdentifyUV(image) : "";
            return ResolveNamedUv(image, uv);
        }

        private static string ResolveOverlayUv(string image, string uv)
        {
            if (string.IsNullOrEmpty(uv)) return "";
            return ResolveNamedUv(image, uv);
        }

        private static string ResolveNamedUv(string image, string uv)
        {
            if (uv.ToLower() == "none") return "";
            if (uv.ToLower() == "auto") return ImageManipulation.IdentifyUV(image);
            return uv;
        }

        private static string CompositeRole(LayerStack stack, string targetUV, string proteusDir, string fileName, float scale, Action<string> log)
        {
            if (!stack.Images.Any(image => !string.IsNullOrEmpty(image))) return null;

            string outputPath = Path.Combine(proteusDir, fileName);
            if (File.Exists(outputPath)) File.Delete(outputPath);

            try
            {
                List<Vector4> tints = stack.Tints.Count > 0 ? stack.Tints : null;
                List<int> blends = stack.Blends.Count > 0 ? stack.Blends : null;
                string result = ImageManipulation.MergeImageLayers(stack.Images, stack.Uvs, targetUV, outputPath, scale, tints, blends);

                if (File.Exists(outputPath)) return outputPath;
                if (string.IsNullOrEmpty(result)) return null;

                // The single layer fast path returns the source path untouched so normalize whatever it handed back to PNG.
                if (result.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                {
                    File.Copy(result, outputPath, true);
                    return outputPath;
                }
                using (var bitmap = TexIO.ResolveBitmap(result))
                    bitmap.Save(outputPath, ImageFormat.Png);
                return outputPath;
            }
            catch (Exception ex)
            {
                log($"[ProteusNative] Composite failed for {fileName}: {ex.Message}");
                return null;
            }
        }

        private sealed class LayerStack
        {
            public List<string> Images { get; } = new List<string>();
            public List<string> Uvs { get; } = new List<string>();
            public List<Vector4> Tints { get; } = new List<Vector4>();
            public List<int> Blends { get; } = new List<int>();
        }

        // The loose meta stays so Penumbra keeps a valid empty mod while Proteus sees no sidecar to composite.
        private static void ClearStaleProteusArtifacts(string modDir, Action<string> log)
        {
            try
            {
                if (string.IsNullOrEmpty(modDir)) return;
                string proteusDir = Path.Combine(modDir, AdvancedOverlayParser.ProteusSubdir);
                if (Directory.Exists(proteusDir))
                    Directory.Delete(proteusDir, true);
            }
            catch (Exception ex)
            {
                log($"[ProteusNative] Failed to clear stale Proteus artifacts: {ex.Message}");
            }
        }

        // A stable identifier keeps Penumbra treating each re-export as the same mod.
        private static string StableGuid(string seed)
        {
            using var md5 = System.Security.Cryptography.MD5.Create();
            byte[] hash = md5.ComputeHash(System.Text.Encoding.UTF8.GetBytes(seed ?? ""));
            return new Guid(hash).ToString();
        }
    }

    /// <summary>Penumbra meta.json for a loose mod that carries no file redirects.</summary>
    public class PenumbraLooseModMeta
    {
        public int FileVersion { get; set; } = 4;
        public string Identifier { get; set; }
        public string Name { get; set; }
        public string Author { get; set; } = "Drag And Drop Texturing";
        public string Description { get; set; } = "Overlay exported by Drag And Drop Texturing for Proteus.";
        public string Version { get; set; } = "1.0";
        public string Website { get; set; } = "";
        public List<string> ModTags { get; set; } = new List<string> { "Proteus" };
        public PenumbraLooseModDefaultData DefaultData { get; set; } = new PenumbraLooseModDefaultData();
        public List<object> Groups { get; set; } = new List<object>();
    }

    public class PenumbraLooseModDefaultData
    {
        public Dictionary<string, string> Files { get; set; } = new Dictionary<string, string>();
        public Dictionary<string, List<object>> FileSwaps { get; set; } = new Dictionary<string, List<object>>();
        public List<object> Manipulations { get; set; } = new List<object>();
    }
}