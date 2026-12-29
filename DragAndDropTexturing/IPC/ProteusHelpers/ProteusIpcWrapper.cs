using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace DragAndDropTexturing.IPC.ProteusHelpers;

/// <summary>
/// One overlay row of a Proteus sidecar, mirroring the shape Proteus's <c>Proteus.SetColorTable</c> gate expects.
/// <see cref="Blend"/> and <see cref="PrintOnto"/> are Proteus's enum names ("Multiply", "Screen", "OwnPaint", ...),
/// serialized as strings the way Proteus's own JSON converter does.
/// </summary>
public sealed class ProteusColorTableRow
{
    [JsonPropertyName("Row")] public int Row { get; set; }
    [JsonPropertyName("SubRowA")] public int SubRowA { get; set; }
    [JsonPropertyName("SubRowB")] public int SubRowB { get; set; }
    [JsonPropertyName("Diffuse")] public string? Diffuse { get; set; }
    [JsonPropertyName("Emissive")] public float Emissive { get; set; }
    [JsonPropertyName("EmissiveColor")] public string? EmissiveColor { get; set; }
    [JsonPropertyName("Opacity")] public float Opacity { get; set; }
    [JsonPropertyName("Blend")] public string? Blend { get; set; }
    [JsonPropertyName("PrintOnto")] public string? PrintOnto { get; set; }
}

/// <summary>
/// Raw subscriber to the IPC gates Proteus provides (<c>Proteus.*</c>). Proteus ships no API package, so the gate
/// labels and signatures are hand-rolled here from its public IPC contract; the tuple element order below is part
/// of that contract and must match Proteus's registration exactly. Every gate is wrapped in try/catch — calling
/// into a plugin that is unloaded or malformed throws across the gate instead of returning a value.
/// </summary>
public class ProteusIpcWrapper
{
    // Gate labels Proteus registers (see solona-m/proteus, Proteus/Interop/IpcProvider.cs).
    private const string ApiVersionLabel = "Proteus.ApiVersion";
    private const string GetOverlaysLabel = "Proteus.GetOverlays";
    private const string GetActiveOverlaysLabel = "Proteus.GetActiveOverlays";
    private const string RecompositeLabel = "Proteus.Recomposite";
    private const string GetColorTableLabel = "Proteus.GetColorTable";
    private const string SetColorTableLabel = "Proteus.SetColorTable";

    // Proteus's overlay tuple: (name, path, modCount, rowMetadata or null).
    private readonly ICallGateSubscriber<List<(string name, string path, int modCount, Dictionary<string, List<string>>? rows)>>? _getOverlays;
    private readonly ICallGateSubscriber<List<(string name, string path, int modCount, Dictionary<string, List<string>>? rows)>>? _getActiveOverlays;
    private readonly ICallGateSubscriber<(int major, int minor)>? _apiVersion;
    private readonly ICallGateSubscriber<object?>? _recomposite;
    private readonly ICallGateSubscriber<string, string, string, string>? _getColorTable;
    private readonly ICallGateSubscriber<string, string, string, string, bool>? _setColorTable;

    // Set by the constructor, same as PenumbraAndGlamourerIpcWrapper. Nothing to dispose afterwards: there are no
    // event subscriptions, and plain call gates unregister themselves when Proteus unloads.
    public static ProteusIpcWrapper? Instance { get; private set; }

    public ProteusIpcWrapper(IDalamudPluginInterface dalamudPluginInterface)
    {
        Instance = this;
        // GetIpcSubscriber never throws while the provider is absent; only invoking does.
        _getOverlays = dalamudPluginInterface.GetIpcSubscriber<List<(string, string, int, Dictionary<string, List<string>>?)>>(GetOverlaysLabel);
        _getActiveOverlays = dalamudPluginInterface.GetIpcSubscriber<List<(string, string, int, Dictionary<string, List<string>>?)>>(GetActiveOverlaysLabel);
        _apiVersion = dalamudPluginInterface.GetIpcSubscriber<(int, int)>(ApiVersionLabel);
        _recomposite = dalamudPluginInterface.GetIpcSubscriber<object?>(RecompositeLabel);
        _getColorTable = dalamudPluginInterface.GetIpcSubscriber<string, string, string, string>(GetColorTableLabel);
        _setColorTable = dalamudPluginInterface.GetIpcSubscriber<string, string, string, string, bool>(SetColorTableLabel);
    }

    /// <summary>True when Proteus has registered at least one of its gates; a cheap liveness check before heavier calls.</summary>
    public bool IsProteusIpcAvailable =>
        _recomposite is { HasAction: true } ||
        _getOverlays is { HasFunction: true } ||
        _setColorTable is { HasFunction: true };

    /// <summary>Proteus's API version, or null when the gate is absent or throws.</summary>
    public (int Major, int Minor)? TryGetApiVersion()
    {
        try
        {
            var version = _apiVersion?.InvokeFunc();
            return version;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Every overlay Proteus currently knows about (name, mod dir path, mod count, row metadata), or null when the
    /// gate is absent or Proteus threw while assembling the list. May throw from Proteus's side if a third-party
    /// sidecar is malformed, hence the catch.
    /// </summary>
    public List<(string Name, string Path, int ModCount, Dictionary<string, List<string>>? Rows)>? GetOverlays()
    {
        try
        {
            return _getOverlays?.InvokeFunc();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// The overlays currently applied to the local player, or null when the gate is absent or threw.
    /// </summary>
    public List<(string Name, string Path, int ModCount, Dictionary<string, List<string>>? Rows)>? GetActiveOverlays()
    {
        try
        {
            return _getActiveOverlays?.InvokeFunc();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Ask Proteus to re-run its composite pass, same shape as the inline call DDT used before. Returns false when
    /// the gate is absent or the call threw; Proteus schedules its own delay, so this is fire-and-forget.
    /// </summary>
    public bool Recomposite()
    {
        try
        {
            if (_recomposite is { HasAction: true })
            {
                _recomposite.InvokeAction();
                return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Read back one color row Proteus holds for a mod's sidecar. Arguments are Proteus's own: mod dir name, mod
    /// name, group path. Returns null when the gate is absent or the call threw.
    /// </summary>
    public string? GetColorTable(string modDir, string modName, string groupPath)
    {
        try
        {
            return _getColorTable?.InvokeFunc(modDir, modName, groupPath);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Push raw row JSON to Proteus for one mod's sidecar. Returns false when the gate is absent, Proteus rejected
    /// the payload (bad enum string, malformed JSON — Proteus returns false rather than throwing), or the master
    /// switch is off.
    /// </summary>
    public bool SetColorTable(string modDir, string modName, string groupPath, string rowsJson)
    {
        try
        {
            return _setColorTable is { HasFunction: true } && _setColorTable.InvokeFunc(modDir, modName, groupPath, rowsJson);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Serialize rows the way Proteus expects its SetColorTable payload: exact PascalCase property names, Blend and
    /// PrintOnto as enum-name strings. Null blend/print-onto fields are emitted as null.
    /// </summary>
    public static string SerializeRowsJson(IEnumerable<ProteusColorTableRow> rows)
    {
        return JsonSerializer.Serialize(rows, new JsonSerializerOptions
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
            WriteIndented = false,
        });
    }

    /// <summary>
    /// Convenience wrapper over <see cref="SetColorTable"/> that takes typed rows. Ordering rule when combining
    /// with an export: WriteMod → ReloadMod → Recomposite → confirm via GetOverlays → SetColorTable; SetColorTable
    /// saves the whole in-memory entry, so pushing stale metadata would overwrite a freshly written sidecar.
    /// </summary>
    public bool SetColorTableRows(string modDir, string modName, string groupPath, IEnumerable<ProteusColorTableRow> rows)
    {
        return SetColorTable(modDir, modName, groupPath, SerializeRowsJson(rows));
    }

    /// <summary>
    /// Poll <see cref="GetOverlays"/> until the given mod directory name shows up in the list, for use right after
    /// a Recomposite: Proteus's discovery pass has a default delay and the list is empty before the first discovery.
    /// Returns (true, entry name) once the mod dir appears; (false, null) when it never shows up within the timeout.
    /// </summary>
    public static Task<(bool Found, string? EntryName)> WaitForOverlayAsync(string modDirName, int timeoutMs = 3000, int intervalMs = 400)
    {
        return Task.Run(async () =>
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                var overlays = Instance?.GetOverlays();
                if (overlays != null)
                {
                    foreach (var overlay in overlays)
                    {
                        // Proteus keys its list by mod dir path; match on the folder name like Penumbra does.
                        if (string.Equals(Path.GetFileName(overlay.Path?.TrimEnd('/', '\\') ?? string.Empty), modDirName, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(Path.GetFileName(modDirName.TrimEnd('/', '\\')), overlay.Path?.TrimEnd('/', '\\'), StringComparison.OrdinalIgnoreCase))
                        {
                            return (true, overlay.Name);
                        }
                    }
                }

                await Task.Delay(intervalMs);
            }

            return (false, (string?)null);
        });
    }
}
