using FFXIVLooseTextureCompiler.Proteus;
using Penumbra.Api.Enums;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace DragAndDropTexturing.Overlays
{
    /// <summary>
    /// Applies a preset shipped in a Proteus mod's sidecar, sending its options through Penumbra
    /// and its colour rows into DDT's settings for every overlay the sidecar describes.
    /// </summary>
    public static class ProteusPresetApplier
    {
        public static (bool Success, string Message) ApplyPreset(
            Plugin plugin,
            Guid collectionId,
            AdvancedOverlayParser.ModPresetEntry entry,
            AdvancedPreset preset)
        {
            if (preset == null || entry == null)
                return (false, "preset or mod entry is null");

            var message = new StringBuilder();
            bool optionsOk = true;

            // 1) Ticked options, through Penumbra.
            if (preset.Options != null)
            {
                foreach (var pair in preset.Options)
                {
                    string group = pair.Key;
                    var optionNames = pair.Value;
                    if (string.IsNullOrEmpty(group) || optionNames == null || optionNames.Count == 0)
                        continue;

                    try
                    {
                        PenumbraApiEc ec = PenumbraAndGlamourerIpcWrapper.Instance.TrySetModSettings.Invoke(
                            collectionId, entry.ModDirectory, group, optionNames, entry.ModName);
                        plugin?.PluginLog?.Information(
                            $"[Drag And Drop] Preset '{preset.Name}': group '{group}' → {string.Join(", ", optionNames)} = {ec}");
                        if (ec != PenumbraApiEc.Success && ec != PenumbraApiEc.NothingChanged)
                            optionsOk = false;
                    }
                    catch (Exception ex)
                    {
                        optionsOk = false;
                        plugin?.PluginLog?.Warning($"[Drag And Drop] Preset '{preset.Name}': setting group '{group}' failed: {ex.Message}");
                    }
                }
            }

            // 2) Colour rows, into DDT's per-collection settings.
            int coloured = 0;
            if (preset.Colors != null && entry.Metadata != null && !string.IsNullOrEmpty(entry.SidecarRoot))
            {
                var config = plugin?.Configuration;
                if (config != null)
                {
                    config.CollectionSortedPenumbraOverlayColorRows ??= new Dictionary<string, Dictionary<string, List<AdvancedColorTableRow>>>();
                    string collectionKey = collectionId.ToString();
                    if (!config.CollectionSortedPenumbraOverlayColorRows.TryGetValue(collectionKey, out var rowsByOverlay)
                        || rowsByOverlay == null)
                    {
                        rowsByOverlay = new Dictionary<string, List<AdvancedColorTableRow>>();
                        config.CollectionSortedPenumbraOverlayColorRows[collectionKey] = rowsByOverlay;
                    }

                    foreach (var context in EnumerateOverlayContexts(entry.Metadata))
                    {
                        var presetRows = preset.Colors.Resolve(context.GroupName, context.OptionLabel);
                        if (presetRows == null || presetRows.Count == 0)
                            continue;

                        var resolved = AdvancedOverlayParser.CreateResolved(
                            entry.ModName, context.Overlay, entry.SidecarRoot, context.ColorRows, null);
                        if (resolved == null || resolved.RequiresShaderPath)
                            continue;

                        string overlayKey = ProteusColorTableHelper.GetOverlayKey(resolved);
                        if (string.IsNullOrEmpty(overlayKey))
                            continue;

                        // Start from the mod's defaults so the preset reproduces its look, then
                        // overlay the rows it carries.
                        var editable = ProteusColorTableHelper.CreateEditableRowSet(resolved.ColorTableRows);
                        foreach (var presetRow in presetRows)
                        {
                            if (presetRow == null) continue;
                            var target = editable.FirstOrDefault(r => r.Row == presetRow.Row);
                            if (target == null) continue; // outside the editable row set
                            if (presetRow.SubRowA != null)
                                target.SubRowA = ProteusColorTableHelper.CloneSubRow(presetRow.SubRowA);
                            if (presetRow.SubRowB != null)
                                target.SubRowB = ProteusColorTableHelper.CloneSubRow(presetRow.SubRowB);
                        }
                        rowsByOverlay[overlayKey] = editable;
                        coloured++;
                    }

                    if (coloured > 0)
                        config.Save();
                }
            }

            message.Append(optionsOk
                ? "options applied"
                : "some option groups were rejected by Penumbra");
            message.Append($"; colour rows written for {coloured} overlay(s)");

            return (optionsOk || coloured > 0, message.ToString());
        }

        /// <summary>Every overlay the sidecar describes, with the group/option context collection gives it.</summary>
        private static IEnumerable<OverlayContext> EnumerateOverlayContexts(AdvancedOverlayMod metadata)
        {
            bool hasUnconditional = metadata.Overlays != null && metadata.Overlays.Count > 0;
            if (hasUnconditional)
            {
                foreach (var overlay in metadata.Overlays)
                    yield return new OverlayContext(overlay, null, "(unconditional)", metadata.ColorTableRows);
                yield break;
            }

            if (metadata.OptionGroups == null)
                yield break;

            foreach (var group in metadata.OptionGroups)
            {
                if (group?.Options == null) continue;
                foreach (var option in group.Options)
                {
                    if (option?.Overlays == null) continue;
                    foreach (var overlay in option.Overlays)
                        yield return new OverlayContext(overlay, group.PenumbraGroupName, option.Name,
                            option.ColorTableRows ?? metadata.ColorTableRows);
                }
            }
        }

        private sealed class OverlayContext
        {
            public OverlayContext(AdvancedOverlay overlay, string groupName, string optionLabel, List<AdvancedColorTableRow> colorRows)
            {
                Overlay = overlay;
                GroupName = groupName;
                OptionLabel = optionLabel;
                ColorRows = colorRows;
            }

            public AdvancedOverlay Overlay { get; }
            public string GroupName { get; }
            public string OptionLabel { get; }
            public List<AdvancedColorTableRow> ColorRows { get; }
        }
    }
}