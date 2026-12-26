using System;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace DragAndDropTexturing;

/// <summary>Localhost-only HTTP surface so an external harness can drive the live plugin.</summary>
public sealed class TestApi : IDisposable
{
    private readonly Plugin _plugin;
    private readonly HttpListener _listener = new HttpListener();
    private readonly string _prefix;
    private Thread _loopThread;
    private volatile bool _running;

    public TestApi(Plugin plugin)
    {
        _plugin = plugin;
        _prefix = "http://127.0.0.1:" + plugin.Configuration.TestApiPort + "/ddt/";
        _listener.Prefixes.Add(_prefix);
    }

    public void Start()
    {
        try
        {
            _listener.Start();
            _running = true;
            _loopThread = new Thread(Loop) { IsBackground = true, Name = "DDT-TestApi" };
            _loopThread.Start();
            _plugin.PluginLog.Information("[DDT TestApi] Listening on " + _prefix);
        }
        catch (Exception ex)
        {
            _running = false;
            _plugin.PluginLog.Error(ex, "[DDT TestApi] Listener failed to start.");
        }
    }

    public void Dispose()
    {
        _running = false;
        try { _listener.Close(); } catch { }
    }

    private void Loop()
    {
        while (_running)
        {
            HttpListenerContext ctx;
            try { ctx = _listener.GetContext(); }
            catch { break; }
            try { Handle(ctx); }
            catch (Exception ex)
            {
                try { _plugin.PluginLog.Error(ex, "[DDT TestApi] Handler failed."); } catch { }
                try { WriteJson(ctx.Response, 500, "{\"ok\":false,\"error\":\"handler\"}"); } catch { }
            }
        }
    }

    private void Handle(HttpListenerContext ctx)
    {
        string path = ctx.Request.Url.AbsolutePath.TrimEnd('/').ToLowerInvariant();
        string method = ctx.Request.HttpMethod;

        if (method == "GET" && path == "/ddt/health")
        {
            WriteJson(ctx.Response, 200, "{\"ok\":true}");
            return;
        }
        if (method == "GET" && path == "/ddt/status")
        {
            WriteJson(ctx.Response, 200, JsonSerializer.Serialize(Snapshot()));
            return;
        }
        if (method == "GET" && path == "/ddt/results")
        {
            string name = ctx.Request.QueryString["name"] ?? "export";
            int lines = int.TryParse(ctx.Request.QueryString["lines"], out var n) ? n : 40;
            string file = name == "gpu" ? "GPU_Benchmark.txt" : "Export_Benchmark.txt";
            WriteJson(ctx.Response, 200, JsonSerializer.Serialize(new { ok = true, tail = TailFile(Path.Combine(Path.GetTempPath(), file), lines) }));
            return;
        }
        if (method == "GET" && path == "/ddt/config")
        {
            WriteJson(ctx.Response, 200, JsonSerializer.Serialize(new { ok = true, useD3D11 = _plugin.Configuration.UseD3D11Layering, useDecodeCache = _plugin.Configuration.UseDecodeCache }));
            return;
        }
        if (method == "GET" && path == "/ddt/diag")
        {
            WriteJson(ctx.Response, 200, JsonSerializer.Serialize(DiagSnapshot()));
            return;
        }
        if (method == "POST" && path == "/ddt/export")
        {
            Plugin.Framework.RunOnFrameworkThread(() =>
            {
                try { _plugin.DragAndDropTextures?.RebuildAllCategories(); }
                catch (Exception ex) { _plugin.PluginLog.Error(ex, "[DDT TestApi] Export failed."); }
            });
            WriteJson(ctx.Response, 200, "{\"ok\":true,\"queued\":true}");
            return;
        }
        if (method == "POST" && path == "/ddt/clear")
        {
            Plugin.Framework.RunOnFrameworkThread(() =>
            {
                try
                {
                    FFXIVLooseTextureCompiler.ImageProcessing.TexIO.VirtualFileSystem.Clear();
                    FFXIVLooseTextureCompiler.ImageProcessing.ComputeSharpLayering.ClearCache();
                    FFXIVLooseTextureCompiler.ImageProcessing.ComputeSharpUVTransfer.ClearCache();
                    FFXIVLooseTextureCompiler.ImageProcessing.UnderlayCache.Clear();
                    _plugin.DragAndDropTextures?.RefreshActiveOverrides();
                }
                catch (Exception ex) { _plugin.PluginLog.Error(ex, "[DDT TestApi] Clear failed."); }
            });
            WriteJson(ctx.Response, 200, "{\"ok\":true,\"cleared\":true}");
            return;
        }
        if (method == "POST" && path == "/ddt/config")
        {
            string body;
            using (var reader = new StreamReader(ctx.Request.InputStream)) { body = reader.ReadToEnd(); }
            ApplyConfig(body, ctx.Response);
            return;
        }
        WriteJson(ctx.Response, 404, "{\"ok\":false,\"error\":\"unknown endpoint\"}");
    }

    private void ApplyConfig(string body, HttpListenerResponse resp)
    {
        bool ok = true;
        string error = null;
        bool useD3D11 = _plugin.Configuration.UseD3D11Layering;
        bool useDecodeCache = _plugin.Configuration.UseDecodeCache;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrEmpty(body) ? "{}" : body);
            var root = doc.RootElement;
            if (root.TryGetProperty("useD3D11", out var d3d)) useD3D11 = d3d.GetBoolean();
            if (root.TryGetProperty("useDecodeCache", out var dc)) useDecodeCache = dc.GetBoolean();
        }
        catch (Exception ex)
        {
            ok = false;
            error = ex.Message;
        }
        if (ok)
        {
            Plugin.Framework.RunOnFrameworkThread(() =>
            {
                try
                {
                    _plugin.Configuration.UseD3D11Layering = useD3D11;
                    FFXIVLooseTextureCompiler.ImageProcessing.D3D11Backend.Enabled = useD3D11;
                    _plugin.Configuration.UseDecodeCache = useDecodeCache;
                    FFXIVLooseTextureCompiler.ImageProcessing.DecodeCache.Enabled = useDecodeCache;
                    _plugin.Configuration.Save();
                    _plugin.DragAndDropTextures?.RebuildAllCategories();
                }
                catch (Exception ex) { _plugin.PluginLog.Error(ex, "[DDT TestApi] Config apply failed."); }
            });
        }
        WriteJson(resp, ok ? 200 : 400, ok ? "{\"ok\":true}" : JsonSerializer.Serialize(new { ok, error }));
    }

    private object Snapshot()
    {
        var win = _plugin.DragAndDropTextures;
        var (completion, max, bulk) = win != null ? win.GetExportStatusSnapshot() : (0, 0, false);
        string modPath = null;
        try { modPath = PenumbraAndGlamourerIpcWrapper.Instance.GetModDirectory.Invoke(); } catch { }
        bool playerLoaded = false;
        try { playerLoaded = _plugin.SafeGameObjectManager?.LocalPlayer != null; } catch { }
        return new { ok = true, completion, max, bulkRebuild = bulk, playerLoaded, modPath };
    }

    // Live cache and backend counters so the harness can assert tier behaviour without a second build.
    private object DiagSnapshot()
    {
        var layer = FFXIVLooseTextureCompiler.ImageProcessing.D3D11Backend.LayerCache;
        var underlay = FFXIVLooseTextureCompiler.ImageProcessing.UnderlayCache.ResidentStats();
        var vfs = FFXIVLooseTextureCompiler.ImageProcessing.TexIO.VirtualFileSystem;
        return new
        {
            ok = true,
            d3d11Enabled = FFXIVLooseTextureCompiler.ImageProcessing.D3D11Backend.Enabled,
            vfs = new
            {
                count = vfs.Count,
                totalBytes = vfs.TotalBytes,
                maxBytes = vfs.MaxBytes,
                hits = vfs.HitCount,
                misses = vfs.MissCount,
                evictions = vfs.EvictionCount,
                diskHits = vfs.DiskHitCount,
                spills = vfs.SpillCount,
                diskMirrors = vfs.DiskMirrorCount,
                diskTierEnabled = FFXIVLooseTextureCompiler.ImageProcessing.VirtualFileSystemStore.DiskTierEnabled,
            },
            layerCache = layer == null ? null : new
            {
                count = layer.Count,
                residentBytes = layer.ResidentBytes,
                budgetBytes = layer.BudgetBytes,
                hits = layer.HitCount,
                misses = layer.MissCount,
            },
            cpuPixels = new
            {
                bytes = FFXIVLooseTextureCompiler.ImageProcessing.ComputeSharpLayering.CpuPixelBytes,
                budgetBytes = FFXIVLooseTextureCompiler.ImageProcessing.ComputeSharpLayering.CpuPixelBudget,
            },
            underlayCache = new { count = underlay.Count, bytes = underlay.Bytes },
            underlayHits = FFXIVLooseTextureCompiler.ImageProcessing.UnderlayCache.HitCount,
            underlayMisses = FFXIVLooseTextureCompiler.ImageProcessing.UnderlayCache.MissCount,
            decodeCacheEnabled = FFXIVLooseTextureCompiler.ImageProcessing.DecodeCache.Enabled,
            decodeHits = FFXIVLooseTextureCompiler.ImageProcessing.DecodeCache.HitCount,
            decodeMisses = FFXIVLooseTextureCompiler.ImageProcessing.DecodeCache.MissCount,
            decodeStores = FFXIVLooseTextureCompiler.ImageProcessing.DecodeCache.StoreCount,
            cacheEntryLimit = FFXIVLooseTextureCompiler.ImageProcessing.ComputeSharpLayering.CacheEntryLimit,
        };
    }

    private static string TailFile(string path, int lines)
    {
        try
        {
            if (!File.Exists(path)) return "";
            string[] all = File.ReadAllLines(path);
            int start = Math.Max(0, all.Length - lines);
            return string.Join("\n", all, start, all.Length - start);
        }
        catch { return ""; }
    }

    private static void WriteJson(HttpListenerResponse resp, int status, string json)
    {
        resp.StatusCode = status;
        resp.ContentType = "application/json";
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        resp.ContentLength64 = bytes.Length;
        resp.OutputStream.Write(bytes, 0, bytes.Length);
        resp.OutputStream.Close();
    }
}
