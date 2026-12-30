using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Windows.Forms;
using AudioDeck.Audio;
using AudioDeck.Tray;
using Microsoft.Extensions.FileProviders;
using Velopack;

namespace AudioDeck;

internal static class Program
{
    private const string SingleInstanceMutexName = @"Local\AudioDeck_SingleInstance_v1";
    private const string ShowFlyoutEventName = @"Local\AudioDeck_ShowFlyout_v1";

    [STAThread]
    private static void Main(string[] args)
    {
        // 0. Velopack lifecycle hooks (install, update, uninstall, Start Menu shortcuts)
        VelopackApp.Build().Run();

        bool trayOnly = args.Any(a => a.Equals("--tray-only", StringComparison.OrdinalIgnoreCase));
        bool headless = args.Any(a => a.Equals("--headless", StringComparison.OrdinalIgnoreCase));

        // 1. Single-instance check for tray mode: if already running, signal existing tray app to open its flyout
        Mutex? singleInstanceMutex = null;
        if (!headless)
        {
            singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out bool isFirstInstance);
            if (!isFirstInstance)
            {
                if (!trayOnly)
                {
                    try
                    {
                        using var existingEvent = EventWaitHandle.OpenExisting(ShowFlyoutEventName);
                        existingEvent.Set();
                    }
                    catch { }
                }
                singleInstanceMutex.Dispose();
                return;
            }
        }

        ApplicationConfiguration.Initialize();

        int preferredPort = 8792;
        if (int.TryParse(Environment.GetEnvironmentVariable("AUDIO_DECK_PORT"), out int envPort) && envPort > 0)
        {
            preferredPort = envPort;
        }
        foreach (var arg in args)
        {
            if (arg.StartsWith("--port=", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(arg["--port=".Length..], out int argPort) && argPort > 0)
            {
                preferredPort = argPort;
            }
        }

        // Persistent user data under %LOCALAPPDATA%\AudioDeck so Velopack updates never wipe presets/settings
        string dataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AudioDeck");
        Directory.CreateDirectory(dataDir);
        string runtimePortFile = Path.Combine(dataDir, "runtime-port.txt");

        string webDir = ResolveWebDir(AppContext.BaseDirectory);

        int port = FindAvailableLoopbackPort(preferredPort, 30);
        string baseUrl = $"http://127.0.0.1:{port}";

        var builder = WebApplication.CreateBuilder(args);
        builder.WebHost.UseUrls(baseUrl);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.ConfigureHttpJsonOptions(opts =>
        {
            opts.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        });

        var engine = new AudioEngine(dataDir);
        var updateService = new UpdateService();
        builder.Services.AddSingleton(engine);
        builder.Services.AddSingleton(updateService);

        var app = builder.Build();
        var lifetime = app.Lifetime;

        TrayApplicationContext? trayContext = null;

        var sseJsonOpts = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        if (Directory.Exists(webDir))
        {
            var fileProvider = new PhysicalFileProvider(webDir);
            app.UseDefaultFiles(new DefaultFilesOptions
            {
                FileProvider = fileProvider,
                DefaultFileNames = new List<string> { "index.html" }
            });
            app.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = fileProvider,
                OnPrepareResponse = ctx =>
                {
                    ctx.Context.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
                }
            });
        }

        // =====================================================================
        // API Endpoints
        // =====================================================================

        app.MapGet("/api/health", (UpdateService upd) => Results.Ok(new
        {
            ok = true,
            app = "AUDIO-DECK",
            version = upd.CurrentVersion,
            mode = headless ? "headless" : "tray",
            port,
            pid = Environment.ProcessId,
            dataDir,
            webDir
        }));

        app.MapGet("/api/update", (UpdateService upd) =>
            Results.Ok(upd.GetStatus()));

        app.MapPost("/api/update/check", async (UpdateService upd, CancellationToken ct) =>
            Results.Ok(await upd.CheckForUpdatesAsync(ct)));

        app.MapPost("/api/update/apply", (UpdateService upd) =>
        {
            var (started, status, error) = upd.StartApplyUpdate();
            return started
                ? Results.Ok(new { ok = true, update = status })
                : Results.BadRequest(new { ok = false, error, update = status });
        });

        app.MapGet("/api/state", async (AudioEngine eng) =>
            Results.Ok(await eng.GetFullStateAsync()));

        app.MapGet("/api/meters", async (AudioEngine eng) =>
            Results.Ok(await eng.GetMeterTickAsync()));

        app.MapGet("/api/stream", async (HttpContext ctx, AudioEngine eng, CancellationToken ct) =>
        {
            ctx.Response.Headers.ContentType = "text/event-stream; charset=utf-8";
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers.Connection = "keep-alive";
            ctx.Response.Headers["X-Accel-Buffering"] = "no";

            eng.RegisterSseClient();
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var tick = await eng.GetMeterTickAsync();
                    string payload = JsonSerializer.Serialize(tick, sseJsonOpts);
                    await ctx.Response.WriteAsync($"data: {payload}\n\n", ct);
                    await ctx.Response.Body.FlushAsync(ct);
                    await Task.Delay(50, ct);
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                eng.UnregisterSseClient();
            }
        });

        app.MapPost("/api/switch", async (SwitchRequest req, AudioEngine eng) =>
        {
            try
            {
                var (state, sync) = await eng.SwitchDeviceAsync(req);
                return Results.Ok(new { ok = true, state, sync });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { ok = false, error = ex.Message });
            }
        });

        app.MapPost("/api/sync", async (AudioEngine eng) =>
        {
            try
            {
                var sync = await eng.SyncAllAppsAsync();
                var state = await eng.GetFullStateAsync();
                return Results.Ok(new { ok = sync.Ok, sync, state });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { ok = false, error = ex.Message });
            }
        });

        app.MapPost("/api/master", async (MasterRequest req, AudioEngine eng) =>
        {
            try
            {
                var state = await eng.SetMasterAsync(req);
                return Results.Ok(new { ok = true, state });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { ok = false, error = ex.Message });
            }
        });

        app.MapPost("/api/mic", async (MicRequest req, AudioEngine eng) =>
        {
            try
            {
                var state = await eng.SetMicAsync(req);
                return Results.Ok(new { ok = true, state });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { ok = false, error = ex.Message });
            }
        });

        app.MapPost("/api/multi-output", async (MultiDeviceToggleRequest req, AudioEngine eng) =>
        {
            try
            {
                var state = await eng.ToggleExtraOutputAsync(req);
                return Results.Ok(new { ok = true, state });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { ok = false, error = ex.Message });
            }
        });

        app.MapPost("/api/output-device", async (DeviceChannelRequest req, AudioEngine eng) =>
        {
            try
            {
                var state = await eng.SetOutputDeviceAsync(req);
                return Results.Ok(new { ok = true, state });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { ok = false, error = ex.Message });
            }
        });

        app.MapPost("/api/multi-input", async (MultiDeviceToggleRequest req, AudioEngine eng) =>
        {
            try
            {
                var state = await eng.ToggleExtraInputAsync(req);
                return Results.Ok(new { ok = true, state });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { ok = false, error = ex.Message });
            }
        });

        app.MapPost("/api/input-device", async (DeviceChannelRequest req, AudioEngine eng) =>
        {
            try
            {
                var state = await eng.SetInputDeviceAsync(req);
                return Results.Ok(new { ok = true, state });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { ok = false, error = ex.Message });
            }
        });

        app.MapPost("/api/session", async (SessionRequest req, AudioEngine eng) =>
        {
            try
            {
                var state = await eng.SetSessionAsync(req);
                return Results.Ok(new { ok = true, state });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { ok = false, error = ex.Message });
            }
        });

        app.MapPost("/api/settings", async (SettingsRequest req, AudioEngine eng) =>
        {
            try
            {
                var state = await eng.UpdateSettingsAsync(req);
                return Results.Ok(new { ok = true, state });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { ok = false, error = ex.Message });
            }
        });

        app.MapGet("/api/presets", async (AudioEngine eng) =>
            Results.Ok(await eng.GetPresetsAsync()));

        app.MapPost("/api/presets", async (CreatePresetRequest req, AudioEngine eng) =>
        {
            try
            {
                var preset = await eng.CreatePresetAsync(req);
                var state = await eng.GetFullStateAsync();
                return Results.Ok(new { ok = true, preset, state });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { ok = false, error = ex.Message });
            }
        });

        app.MapDelete("/api/presets/{id}", async (string id, AudioEngine eng) =>
        {
            bool deleted = await eng.DeletePresetAsync(id);
            var state = await eng.GetFullStateAsync();
            return deleted
                ? Results.Ok(new { ok = true, state })
                : Results.NotFound(new { ok = false, error = "Preset not found" });
        });

        app.MapPost("/api/presets/{id}/apply", async (string id, AudioEngine eng) =>
        {
            try
            {
                var (state, message, warnings) = await eng.ApplyPresetAsync(id);
                return Results.Ok(new { ok = true, message, warnings, state });
            }
            catch (KeyNotFoundException ex)
            {
                return Results.NotFound(new { ok = false, error = ex.Message });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { ok = false, error = ex.Message });
            }
        });

        app.MapGet("/api/window", () => Results.Ok(new
        {
            tray = !headless,
            pinned = trayContext?.IsPinned ?? false,
            visible = trayContext?.IsFlyoutVisible ?? false
        }));

        app.MapPost("/api/window", (WindowControlRequest req) =>
        {
            if (trayContext != null)
            {
                if (req.Height.HasValue && req.Height.Value > 0)
                {
                    trayContext.SetDesiredHeight(req.Height.Value);
                }
                if (req.Pinned.HasValue)
                {
                    trayContext.SetPinned(req.Pinned.Value);
                }
                switch (req.Action?.Trim().ToLowerInvariant())
                {
                    case "show": trayContext.ShowFlyout(); break;
                    case "hide": trayContext.HideFlyout(); break;
                    case "toggle": trayContext.ToggleFlyout(); break;
                }
            }
            return Results.Ok(new
            {
                ok = true,
                pinned = trayContext?.IsPinned ?? false,
                visible = trayContext?.IsFlyoutVisible ?? false
            });
        });

        app.MapPost("/api/shutdown", () =>
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(100);
                if (trayContext != null)
                {
                    trayContext.RequestExit();
                }
                else
                {
                    lifetime.StopApplication();
                }
            });
            return Results.Ok(new { ok = true, message = "Shutting down AUDIO-DECK." });
        });

        lifetime.ApplicationStarted.Register(() =>
        {
            try { File.WriteAllText(runtimePortFile, port.ToString()); } catch { }
            updateService.StartBackgroundStartupCheck(TimeSpan.FromSeconds(5));
        });

        lifetime.ApplicationStopping.Register(() =>
        {
            try
            {
                if (File.Exists(runtimePortFile) && File.ReadAllText(runtimePortFile).Trim() == port.ToString())
                {
                    File.Delete(runtimePortFile);
                }
            }
            catch { }
        });

        // Start Kestrel asynchronously
        app.StartAsync().GetAwaiter().GetResult();

        using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowFlyoutEventName);
        using var exitEvent = new ManualResetEventSlim(false);

        try
        {
            if (headless)
            {
                app.WaitForShutdown();
            }
            else
            {
                trayContext = new TrayApplicationContext(
                    url: baseUrl,
                    icoSavePath: null,
                    engine: engine,
                    updateService: updateService,
                    showOnStart: !trayOnly,
                    requestShutdown: () =>
                    {
                        exitEvent.Set();
                        _ = Task.Run(() => lifetime.StopApplication());
                    });

                // Listen for second-instance launch signals to pop open the flyout
                var ipcThread = new Thread(() =>
                {
                    WaitHandle[] handles = { showEvent, exitEvent.WaitHandle };
                    while (!exitEvent.IsSet)
                    {
                        int signaled = WaitHandle.WaitAny(handles);
                        if (signaled == 0)
                        {
                            trayContext.ShowFlyout();
                        }
                        else
                        {
                            break;
                        }
                    }
                })
                {
                    Name = "AudioDeck-SingleInstance-IPC",
                    IsBackground = true
                };
                ipcThread.Start();

                Application.Run(trayContext);
            }
        }
        finally
        {
            exitEvent.Set();
            try { app.StopAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult(); } catch { }
            try
            {
                if (File.Exists(runtimePortFile) && File.ReadAllText(runtimePortFile).Trim() == port.ToString())
                {
                    File.Delete(runtimePortFile);
                }
            }
            catch { }
            updateService.Dispose();
            engine.Dispose();
            singleInstanceMutex?.Dispose();
        }
    }

    private static int FindAvailableLoopbackPort(int startPort, int maxAttempts)
    {
        for (int offset = 0; offset < maxAttempts; offset++)
        {
            int candidate = startPort + offset;
            try
            {
                using var listener = new TcpListener(IPAddress.Loopback, candidate);
                listener.Start();
                listener.Stop();
                return candidate;
            }
            catch (SocketException) { }
        }
        return startPort;
    }

    private static string ResolveWebDir(string baseDir)
    {
        // 1. Installed / published layout: <AppContext.BaseDirectory>\web
        string direct = Path.Combine(baseDir, "web");
        if (Directory.Exists(direct))
        {
            return direct;
        }

        // 2. Dev fallback: walk up parent directories
        var dir = new DirectoryInfo(baseDir);
        for (int i = 0; i < 6 && dir != null; i++)
        {
            string candidate = Path.Combine(dir.FullName, "web");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
            dir = dir.Parent;
        }

        return Path.Combine(Directory.GetCurrentDirectory(), "web");
    }
}
