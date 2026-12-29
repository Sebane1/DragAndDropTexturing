using Dalamud.Game.Command;
using Dalamud.IoC;
using Dalamud.Plugin;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using DragAndDropTexturing.VideoPlayback;
using DragAndDropTexturing.Windows;
using RoleplayingVoice;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Enums;
using GameObjectHelper.ThreadSafeDalamudObjectTable;
using FFXIVLooseTextureCompiler.Export;
using Dalamud.Game.ClientState.Objects.Types;

namespace DragAndDropTexturing;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ITextureProvider TextureProvider { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] public static IClientState ClientState { get; private set; } = null!;
    [PluginService] public static Dalamud.Plugin.Services.IKeyState KeyState { get; private set; } = null!;
    [PluginService] public static Dalamud.Plugin.Services.IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] internal static IDataManager DataManager { get; private set; } = null!;
    [PluginService] internal static ISigScanner SigScanner { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    [PluginService] internal static IGameGui GameGui { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static Dalamud.Interface.DragDrop.IDragDropManager DragDropManager { get; private set; } = null!;
    [PluginService] internal static ICondition Condition { get; private set; } = null!;

    private const string CommandName = "/ddt";
    private PenumbraAndGlamourerIpcWrapper _penumbraAndGlamourerIpcWrapper;
    private IChatGui _chat;
    private int _playerCount;
    private ThreadSafeGameObjectManager _safeGameObjectManager;
    private IPluginLog _pluginLog;
    private EmoteReaderHooks _emoteReaderHooks;
    private ActionReaderHooks _actionReaderHooks;
    private AudioReaderHooks _audioReaderHooks;
    private ContextualLayerManager _contextualLayerManager;
    private OnionLayerModManager _onionLayerModManager;
    private AnimatedLayerManager _animatedLayerManager;
    private TestApi _testApi;

    public Configuration Configuration { get; init; }

    public readonly WindowSystem WindowSystem = new("DragAndDropTexturing");
    public MainWindow MainWindow { get; init; }
    public PsdImportWindow PsdImportWindow { get; init; }
    public MdlPreviewWindow MdlPreviewWindow { get; init; }
    public List<TexturePaintingWindow> TexturePaintingWindows { get; init; } = new();

    public void OpenPaintWindow(ICharacter targetCharater, string editPath = null, string categoryKey = null)
    {
        if (editPath != null)
        {
            foreach (var existingWindow in TexturePaintingWindows)
            {
                if (string.Equals(existingWindow.EditSourcePath, editPath, StringComparison.OrdinalIgnoreCase))
                {
                    existingWindow.IsOpen = true;
                    existingWindow.BringToFront();
                    return;
                }
            }
        }

        var window = new TexturePaintingWindow(this);
        window.TargetCharacter = targetCharater;
        window.ContextCategoryKey = categoryKey;
        if (editPath != null)
        {
            window.WindowName = $"Texture Painter - {Path.GetFileName(editPath)}###PaintWindow_{Guid.NewGuid()}";
            window.OpenForEditing(editPath, categoryKey);
        }
        else
        {
            window.WindowName = $"Texture Painter###PaintWindow_{Guid.NewGuid()}";
            window.IsOpen = true;
        }
        TexturePaintingWindows.Add(window);
        WindowSystem.AddWindow(window);
    }
    internal DragAndDropTextureWindow? DragAndDropTextures { get; private set; }
    public IChatGui Chat { get => _chat; set => _chat = value; }
    public ThreadSafeGameObjectManager SafeGameObjectManager { get => _safeGameObjectManager; set => _safeGameObjectManager = value; }
    public IPluginLog PluginLog { get => _pluginLog; set => _pluginLog = value; }
    public ContextualLayerManager ContextualLayerManager => _contextualLayerManager;
    public OnionLayerModManager OnionLayerModManager => _onionLayerModManager;
    public AnimatedLayerManager AnimatedLayerManager => _animatedLayerManager;

    public Plugin(IClientState clientState, IChatGui chatGui, IObjectTable objectTable, IFramework framework, IPluginLog pluginLog, IGameInteropProvider gameInteropProvider)
    {
        _pluginLog = pluginLog;
        LooseTextureCompilerCore.GlobalPathStorage.OriginalBaseDirectory = PluginInterface.AssemblyLocation.DirectoryName;
        // The sidecar parser and native exporter live in the Dalamud-free core library, so the host feeds them
        // the two things only the host can reach: the installed-plugin probe and its config directory.
        FFXIVLooseTextureCompiler.Proteus.AdvancedOverlayParser.IsProteusPluginInstalledProbe = Overlays.ProteusPluginPresence.IsInstalled;
        FFXIVLooseTextureCompiler.Proteus.ProteusNativeExporter.HostConfigDirectory = PluginInterface.GetPluginConfigDirectory();
        _penumbraAndGlamourerIpcWrapper = new PenumbraAndGlamourerIpcWrapper(PluginInterface);
        // Sets its own static Instance; the gates it subscribes to unregister when Proteus unloads, so there is
        // nothing extra to dispose here.
        new DragAndDropTexturing.IPC.ProteusHelpers.ProteusIpcWrapper(PluginInterface);
        _chat = chatGui;
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        // RunMigrations();
        FFXIVLooseTextureCompiler.FastUVTransfer.EnableCrossGenderConversion = Configuration.EnableCrossGenderConversion;
        FFXIVLooseTextureCompiler.ImageProcessing.SkinToneSuppressor.GlobalStrength = Configuration.SkinToneSuppression;
        FFXIVLooseTextureCompiler.ImageProcessing.D3D11Backend.Enabled = Configuration.UseD3D11Layering;
        FFXIVLooseTextureCompiler.ImageProcessing.DecodeCache.Enabled = Configuration.UseDecodeCache;
        if (Configuration.UseD3D11Layering) {
            FFXIVLooseTextureCompiler.ImageProcessing.D3D11Backend.PreWarm();
        }
        _tbseMapsCts = new CancellationTokenSource();
        LooseTextureCompilerCore.TbseTransferMaps.MapsMissing += OnTbseMapsMissing;
        DragAndDropTextures = PluginInterface.Create<DragAndDropTextureWindow>();

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Opens the config window. Subcommands: /ddt export, re-export all textures, /ddt clear, clear virtual cache."
        });

        PluginInterface.UiBuilder.Draw += DrawUI;
        PluginInterface.UiBuilder.DisableCutsceneUiHide = true;
        PluginInterface.UiBuilder.DisableGposeUiHide = true;
        PluginInterface.UiBuilder.OpenMainUi += ToggleMainUI;
        Framework.Update += OnFrameworkUpdate;
        if (DragAndDropTextures is not null)
        {
            WindowSystem.AddWindow(DragAndDropTextures);
            DragAndDropTextures.Plugin = this;
            DragAndDropTextures.IsOpen = true;
        }
        MainWindow = new MainWindow(this);
        WindowSystem.AddWindow(MainWindow);
        PsdImportWindow = new PsdImportWindow(this);
        WindowSystem.AddWindow(PsdImportWindow);
        MdlPreviewWindow = new MdlPreviewWindow();
        WindowSystem.AddWindow(MdlPreviewWindow);
        // Painting windows are now spawned dynamically via OpenPaintWindow()
        _safeGameObjectManager = new ThreadSafeGameObjectManager(clientState, objectTable, framework, pluginLog);
        BackupTexturePaths.OverrideMode = Configuration.UsePriorityBodyMod;

        if (Configuration.LanguageOverride >= 0)
        {
            DragAndDropTexturing.LanguageHelpers.Translator.UiLanguage = (DragAndDropTexturing.LanguageHelpers.LanguageEnum)Configuration.LanguageOverride;
        }
        else
        {
            DragAndDropTexturing.LanguageHelpers.Translator.UiLanguage = clientState.ClientLanguage switch
            {
                Dalamud.Game.ClientLanguage.Japanese => DragAndDropTexturing.LanguageHelpers.LanguageEnum.Japanese,
                Dalamud.Game.ClientLanguage.French => DragAndDropTexturing.LanguageHelpers.LanguageEnum.French,
                Dalamud.Game.ClientLanguage.German => DragAndDropTexturing.LanguageHelpers.LanguageEnum.German,
                _ => DragAndDropTexturing.LanguageHelpers.LanguageEnum.English,
            };
        }
        DragAndDropTexturing.LanguageHelpers.Translator.LoadCache(Path.Combine(PluginInterface.ConfigDirectory.FullName, "translation_cache.json"));

        try
        {
            Ktisis.Interop.Alloc.Init();
        }
        catch (Exception ex)
        {
            pluginLog.Error(ex, "Failed to initialize Ktisis matrix allocator.");
        }

        try
        {
            _emoteReaderHooks = new EmoteReaderHooks(gameInteropProvider, clientState, _safeGameObjectManager);
            _actionReaderHooks = new ActionReaderHooks(gameInteropProvider);
            _audioReaderHooks = new AudioReaderHooks(gameInteropProvider, SigScanner);
            _contextualLayerManager = new ContextualLayerManager(this, _emoteReaderHooks, _actionReaderHooks, _audioReaderHooks);
            _onionLayerModManager = new OnionLayerModManager(this);
            _animatedLayerManager = new AnimatedLayerManager(this);
        }
        catch (Exception ex)
        {
            pluginLog.Error(ex, "Failed to initialize ContextualLayerManager, EmoteReaderHooks, or ActionReaderHooks");
        }

        try
        {
            string vfsPath = Path.Combine(PluginInterface.ConfigDirectory.FullName, "vfs.dat");
            //FFXIVLooseTextureCompiler.ImageProcessing.TexIO.LoadVFS(vfsPath);
        }
        catch (Exception ex)
        {
            pluginLog.Error(ex, "Failed to load VFS.");
        }

        if (Configuration.TestApiEnabled)
        {
            _testApi = new TestApi(this);
            _testApi.Start();
        }
    }

    /// <summary>Starts or stops the localhost test API without a plugin reload.</summary>
    public void ToggleTestApi(bool enabled)
    {
        if (enabled && _testApi == null)
        {
            _testApi = new TestApi(this);
            _testApi.Start();
        }
        else if (!enabled && _testApi != null)
        {
            _testApi.Dispose();
            _testApi = null;
        }
    }

    private void RunMigrations()
    {
        try
        {
            string configDir = PluginInterface.ConfigDirectory.FullName;
            string oldExports = Path.Combine(configDir, "ContextualLayers", "Exports");
            string oldSavedOverlays = Path.Combine(configDir, "ContextualLayers", "SavedOverlays");

            string newExports = Path.Combine(configDir, "Exports");
            string newSavedOverlays = Path.Combine(configDir, "SavedOverlays");

            if (Directory.Exists(oldExports))
            {
                if (!Directory.Exists(newExports)) Directory.CreateDirectory(newExports);
                foreach (var file in Directory.GetFiles(oldExports))
                {
                    string dest = Path.Combine(newExports, Path.GetFileName(file));
                    if (!File.Exists(dest)) File.Move(file, dest);
                }
                try { Directory.Delete(oldExports, false); } catch { }
            }

            if (Directory.Exists(oldSavedOverlays))
            {
                if (!Directory.Exists(newSavedOverlays)) Directory.CreateDirectory(newSavedOverlays);
                foreach (var file in Directory.GetFiles(oldSavedOverlays))
                {
                    string dest = Path.Combine(newSavedOverlays, Path.GetFileName(file));
                    if (!File.Exists(dest)) File.Move(file, dest);
                }
                try { Directory.Delete(oldSavedOverlays, false); } catch { }
            }

            // Migrate paths in Configuration
            bool configUpdated = false;
            string target1A = "ContextualLayers\\SavedOverlays";
            string target1B = "ContextualLayers/SavedOverlays";
            string rep1 = "SavedOverlays";
            string target2A = "ContextualLayers\\Exports";
            string target2B = "ContextualLayers/Exports";
            string rep2 = "Exports";

            if (Configuration != null)
            {
                if (Configuration.TextureHistory != null)
                {
                    foreach (var list in Configuration.TextureHistory.Values)
                    {
                        if (list == null) continue;
                        for (int i = 0; i < list.Count; i++)
                        {
                            if (!string.IsNullOrEmpty(list[i]))
                            {
                                if (list[i].Contains(target1A, StringComparison.OrdinalIgnoreCase) ||
                                    list[i].Contains(target1B, StringComparison.OrdinalIgnoreCase) ||
                                    list[i].Contains(target2A, StringComparison.OrdinalIgnoreCase) ||
                                    list[i].Contains(target2B, StringComparison.OrdinalIgnoreCase))
                                {
                                    list[i] = list[i].Replace(target1A, rep1, StringComparison.OrdinalIgnoreCase)
                                                     .Replace(target1B, rep1, StringComparison.OrdinalIgnoreCase)
                                                     .Replace(target2A, rep2, StringComparison.OrdinalIgnoreCase)
                                                     .Replace(target2B, rep2, StringComparison.OrdinalIgnoreCase);
                                    configUpdated = true;
                                }
                            }
                        }
                    }
                }

                if (Configuration.RecentLayers != null)
                {
                    for (int i = 0; i < Configuration.RecentLayers.Count; i++)
                    {
                        if (!string.IsNullOrEmpty(Configuration.RecentLayers[i]))
                        {
                            if (Configuration.RecentLayers[i].Contains(target1A, StringComparison.OrdinalIgnoreCase) ||
                                Configuration.RecentLayers[i].Contains(target1B, StringComparison.OrdinalIgnoreCase) ||
                                Configuration.RecentLayers[i].Contains(target2A, StringComparison.OrdinalIgnoreCase) ||
                                Configuration.RecentLayers[i].Contains(target2B, StringComparison.OrdinalIgnoreCase))
                            {
                                Configuration.RecentLayers[i] = Configuration.RecentLayers[i].Replace(target1A, rep1, StringComparison.OrdinalIgnoreCase)
                                                                                             .Replace(target1B, rep1, StringComparison.OrdinalIgnoreCase)
                                                                                             .Replace(target2A, rep2, StringComparison.OrdinalIgnoreCase)
                                                                                             .Replace(target2B, rep2, StringComparison.OrdinalIgnoreCase);
                                configUpdated = true;
                            }
                        }
                    }
                }

                if (configUpdated)
                {
                    Configuration.Save();
                }
            }
        }
        catch (Exception ex)
        {
            _pluginLog?.Error(ex, "Failed to run directory migrations.");
        }
    }
    public Dalamud.Game.ClientState.Objects.Types.IGameObject[] GetNearestObjects()
    {
        _playerCount = 0;
        List<Dalamud.Game.ClientState.Objects.Types.IGameObject> gameObjects = new List<Dalamud.Game.ClientState.Objects.Types.IGameObject>();
        foreach (var item in _safeGameObjectManager)
        {
            if (Vector3.Distance(SafeGameObjectManager.LocalPlayer.Position, item.Position) < 3f
                && item.GameObjectId != SafeGameObjectManager.LocalPlayer.GameObjectId && !(item.Name.TextValue.Contains("Cnpc") || item.Name.TextValue.Contains("Reborn")))
            {
                gameObjects.Add((item as Dalamud.Game.ClientState.Objects.Types.IGameObject));
            }
            if (item.ObjectKind == ObjectKind.Pc)
            {
                _playerCount++;
            }
        }
        return gameObjects.ToArray();
    }

    public void Dispose()
    {
        WindowSystem.RemoveAllWindows();

        LooseTextureCompilerCore.TbseTransferMaps.MapsMissing -= OnTbseMapsMissing;
        try { _tbseMapsCts?.Cancel(); } catch { }
        _tbseMapsCts?.Dispose();

        _animatedLayerManager?.Shutdown();
        _contextualLayerManager?.Dispose();
        _onionLayerModManager?.Dispose();
        _emoteReaderHooks?.Dispose();
        _actionReaderHooks?.Dispose();
        _audioReaderHooks?.Dispose();
        // Unhook from Framework.Update/ClientState and drop the shared static object dictionaries;
        // without this the manager stays subscribed after unload and keeps re-copying the object table.
        _safeGameObjectManager?.Dispose();
        DragAndDropTextures?.Dispose();
        MainWindow?.Dispose();
        PsdImportWindow?.Dispose();
        MdlPreviewWindow?.Dispose();
        foreach (var window in TexturePaintingWindows)
        {
            window.Dispose();
        }
        TexturePaintingWindows.Clear();
        _testApi?.Dispose();
        _testApi = null;
        // Release the Penumbra/Glamourer IPC subscriptions so their hubs do not keep this
        // plugin rooted after unload. Runs after DragAndDropTextures.Dispose(), which
        // unsubscribes the main window's handlers from the wrapper's events.
        _penumbraAndGlamourerIpcWrapper?.Dispose();
        CommandManager.RemoveHandler(CommandName);
        Framework.Update -= OnFrameworkUpdate;
        PluginInterface.UiBuilder.Draw -= DrawUI;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleMainUI;

        try
        {
            Ktisis.Interop.Alloc.Dispose();
        }
        catch
        {
            // Best-effort cleanup on unload.
        }

        // Release all GPU resources held in static caches to prevent VRAM leaks on plugin reload
        try
        {
            FFXIVLooseTextureCompiler.ImageProcessing.ComputeSharpLayering.ClearCache();
            FFXIVLooseTextureCompiler.ImageProcessing.ComputeSharpUVTransfer.ClearCache();
            FFXIVLooseTextureCompiler.ImageProcessing.TexIO.VirtualFileSystem.Clear();
            FFXIVLooseTextureCompiler.ImageProcessing.UnderlayCache.Clear();
            FFXIVLooseTextureCompiler.ImageProcessing.D3D11Backend.Shutdown();
            // The BC7 compression helper holds a raw D3D11 device/context that nothing else releases.
            Penumbra.LTCImport.Dds.Direct3D11Helper.Release();
        }
        catch (Exception ex)
        {
            _pluginLog.Error(ex, "Failed to release GPU resources during dispose.");
        }

        try
        {
            string vfsPath = Path.Combine(PluginInterface.ConfigDirectory.FullName, "vfs.dat");
            //FFXIVLooseTextureCompiler.ImageProcessing.TexIO.SaveVFS(vfsPath);
        }
        catch (Exception ex)
        {
            _pluginLog.Error(ex, "Failed to save VFS.");
        }
    }

    private Dictionary<string, bool> _bodyAvailabilityCache = new Dictionary<string, bool>();
    private DateTime _lastBodyAvailabilityCheck = DateTime.MinValue;

    public bool IsBodyAvailable(string targetKeyword)
    {
        try
        {
            if ((DateTime.Now - _lastBodyAvailabilityCheck).TotalSeconds > 10)
            {
                _bodyAvailabilityCache.Clear();
                _lastBodyAvailabilityCheck = DateTime.Now;
            }

            if (_bodyAvailabilityCache.TryGetValue(targetKeyword, out bool available))
            {
                return available;
            }

            string trueRaceCode = targetKeyword == "tbse" ? "c0101" : "c0201";
            string relativeTop = $"chara/equipment/e0279/model/{trueRaceCode}e0279_top.mdl";
            string foundPath = PenumbraAndGlamourerHelpers.PenumbraAndGlamourerHelperFunctions.FindMeshDiskPathInModDirectory(targetKeyword, relativeTop);

            bool isAvailable = !string.IsNullOrEmpty(foundPath);
            _bodyAvailabilityCache[targetKeyword] = isAvailable;
            return isAvailable;
        }
        catch { }
        return false;
    }

    private CancellationTokenSource _tbseMapsCts;
    private int _tbseMapsChatAnnounced;
    private int _tbseMapsFailureReported;

    private void OnTbseMapsMissing(string fileName)
    {
        try
        {
            _pluginLog?.Information($"[Drag And Drop Texturing] Cross-body transfer map '{fileName}' is missing; starting the one-time fetch.");
            if (Interlocked.Exchange(ref _tbseMapsChatAnnounced, 1) == 0)
            {
                _chat?.Print("[Drag And Drop Texturing] Fetching cross-body (Bibo+ / TBSE) transfer maps so overlays can convert between body genders. One-time download, about 25 MB.");
            }

            string modHint = null;
            try { modHint = PenumbraAndGlamourerIpcWrapper.Instance.GetModDirectory.Invoke(); } catch { }

            Task.Run(async () =>
            {
                bool ok = await LooseTextureCompilerCore.TbseTransferMaps.EnsureTbseMapsAsync(
                    log: message => _pluginLog?.Information(message),
                    cancellationToken: _tbseMapsCts?.Token ?? CancellationToken.None,
                    modDirectoryHint: modHint);
                if (ok)
                {
                    _chat?.Print("[Drag And Drop Texturing] Cross-body transfer maps installed. Re-applying overlays.");
                    try { Framework.RunOnFrameworkThread(() => DragAndDropTextures?.RebuildAllCategories()); } catch { }
                }
                else if (Interlocked.Exchange(ref _tbseMapsFailureReported, 1) == 0)
                {
                    _chat?.PrintError("[Drag And Drop Texturing] Could not fetch the cross-body transfer maps. Gender-converted overlays stay unconverted until the next rebuild retries.");
                }
            });
        }
        catch (Exception ex)
        {
            _pluginLog?.Error(ex, "Failed handling a missing cross-body transfer map.");
        }
    }

    private void OnCommand(string command, string args)
    {
        var trimmedArgs = args?.Trim().ToLowerInvariant() ?? "";
        if (trimmedArgs == "clear")
        {
            try
            {
                FFXIVLooseTextureCompiler.ImageProcessing.TexIO.VirtualFileSystem.Clear();
                FFXIVLooseTextureCompiler.ImageProcessing.ComputeSharpLayering.ClearCache();
                FFXIVLooseTextureCompiler.ImageProcessing.ComputeSharpUVTransfer.ClearCache();
                FFXIVLooseTextureCompiler.ImageProcessing.UnderlayCache.Clear();

                DragAndDropTextures?.RefreshActiveOverrides();

                _chat.Print("DragAndDropTexturing: Virtual memory cache cleared and re-export triggered.");
            }
            catch (Exception ex)
            {
                _pluginLog.Error(ex, "Failed to clear virtual cache.");
                _chat.Print("DragAndDropTexturing: Failed to clear virtual cache.");
            }
        }
        else if (trimmedArgs == "export")
        {
            try
            {
                if (DragAndDropTextures == null)
                {
                    _chat.PrintError("[Drag And Drop Texturing] Plugin not ready.");
                    return;
                }
                _chat.Print("[Drag And Drop Texturing] Re-exporting all active texture categories...");
                DragAndDropTextures.RebuildAllCategories();
            }
            catch (Exception ex)
            {
                _pluginLog.Error(ex, "Failed to trigger re-export.");
                _chat.PrintError("[Drag And Drop Texturing] Re-export failed. Check the log for details.");
            }
        }
        else
        {
            // in response to the slash command, just toggle the display status of our main ui
            ToggleMainUI();
        }
    }

    private void OnFrameworkUpdate(IFramework _)
    {
        foreach (var window in TexturePaintingWindows)
        {
            if (window.IsOpen && window.TrySuppressOverlayGameInput())
                break;
        }
    }

    private void DrawUI()
    {
        foreach (var window in TexturePaintingWindows)
        {
            if (window.IsOpen)
                window.DrawCharacterOverlayPass();
        }

        WindowSystem.Draw();

        for (int i = TexturePaintingWindows.Count - 1; i >= 0; i--)
        {
            var window = TexturePaintingWindows[i];
            if (!window.IsOpen)
            {
                WindowSystem.RemoveWindow(window);
                window.Dispose();
                TexturePaintingWindows.RemoveAt(i);
            }
        }
    }

    public void ToggleMainUI()
    {
        DragAndDropTextures?.RefreshActiveOverrides();
        MainWindow.Toggle();
    }
}
