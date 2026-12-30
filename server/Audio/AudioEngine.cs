using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace AudioDeck.Audio;

internal sealed class PersistedSettings
{
    public bool SyncAllApps { get; set; } = true;
    public List<string> ExtraOutputIds { get; set; } = new();
    public List<string> ExtraInputIds { get; set; } = new();
}

public sealed class AudioEngine : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly Dictionary<string, string> KnownAppNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["chrome"] = "Google Chrome",
        ["msedge"] = "Microsoft Edge",
        ["firefox"] = "Firefox",
        ["brave"] = "Brave",
        ["opera"] = "Opera",
        ["discord"] = "Discord",
        ["spotify"] = "Spotify",
        ["resolve"] = "DaVinci Resolve",
        ["premiere pro"] = "Premiere Pro",
        ["adobe premiere pro"] = "Premiere Pro",
        ["afterfx"] = "After Effects",
        ["audition"] = "Adobe Audition",
        ["ableton live 11 suite"] = "Ableton Live",
        ["ableton live 12 suite"] = "Ableton Live",
        ["fl64"] = "FL Studio",
        ["reaper"] = "REAPER",
        ["obs64"] = "OBS Studio",
        ["vlc"] = "VLC Media Player",
        ["mpv"] = "mpv",
        ["telegram"] = "Telegram",
        ["zalo"] = "Zalo",
        ["zoom"] = "Zoom",
        ["ms-teams"] = "Microsoft Teams",
        ["teams"] = "Microsoft Teams",
        ["slack"] = "Slack",
        ["steamwebhelper"] = "Steam",
        ["code"] = "VS Code",
        ["potplayermini64"] = "PotPlayer",
        ["foobar2000"] = "foobar2000",
        ["musicbee"] = "MusicBee"
    };

    private readonly string _dataDir;
    private readonly string _presetsPath;
    private readonly string _settingsPath;

    private readonly BlockingCollection<Action> _queue = new();
    private readonly Thread _comThread;
    private readonly ManualResetEventSlim _ready = new(false);
    private volatile bool _disposed;

    // COM objects owned strictly by _comThread
    private IMMDeviceEnumerator? _enumerator;
    private IPolicyConfig? _policyConfig;
    private AudioPolicyConfigBridge? _policyBridge;

    // Cached active endpoint COM interfaces (on _comThread)
    private string? _cachedOutId;
    private IMMDevice? _cachedOutDev;
    private IAudioEndpointVolume? _cachedOutVol;
    private IAudioMeterInformation? _cachedOutMeter;

    private string? _cachedInId;
    private IMMDevice? _cachedInDev;
    private IAudioEndpointVolume? _cachedInVol;
    private IAudioMeterInformation? _cachedInMeter;
    private IAudioVolumeLevel? _cachedInBoostVol;
    private float _cachedInMinDb = -65f;
    private float _cachedInMaxDb;
    private float _cachedInIncDb = 1.5f;
    private float _cachedInBoostMinDb;
    private float _cachedInBoostMaxDb;
    private float _cachedInBoostStepDb = 10f;
    private string _cachedInBoostMode = "none";
    private double _cachedInMaxVolume = 100.0;
    private double _cachedInBoostStepPct = 2.0;

    // Cached multi-output & multi-input channels + loopback router
    private readonly Dictionary<string, CachedOutputChannel> _extraOutCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CachedInputChannel> _extraInCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly MultiOutputRouter _multiOutRouter = new();

    // Optional safe shared-mode WASAPI mic probe (off by default, released on disconnect/switch)
    private IAudioClient? _micProbeClient;
    private string? _micProbeDeviceId;
    private bool _micProbeActive;

    // Cached process display names
    private readonly Dictionary<uint, (string Name, string Exe, long SeenTick)> _procNameCache = new();

    // State & persistence (on _comThread)
    private PersistedSettings _settings = new();
    private List<PresetDto> _presets = new();
    private bool _dimmed;
    private float _preDimScalar;
    private string? _dimmedDeviceId;
    private string? _lastSyncMessage;
    private string? _lastSyncAt;
    private long _stateVersion = 1;
    private string _lastTopologyFingerprint = string.Empty;
    private long _lastFingerprintCheckMs;

    private int _sseClientCount;

    public AudioEngine(string dataDir)
    {
        _dataDir = dataDir;
        Directory.CreateDirectory(_dataDir);
        _presetsPath = Path.Combine(_dataDir, "presets.json");
        _settingsPath = Path.Combine(_dataDir, "settings.json");

        LoadPersistence();

        _comThread = new Thread(ComThreadLoop)
        {
            Name = "AudioDeck-COM-MTA",
            IsBackground = true
        };
        _comThread.SetApartmentState(ApartmentState.MTA);
        _comThread.Start();
        _ready.Wait();
    }

    public void RegisterSseClient()
    {
        Interlocked.Increment(ref _sseClientCount);
    }

    public void UnregisterSseClient()
    {
        int remaining = Interlocked.Decrement(ref _sseClientCount);
        if (remaining <= 0)
        {
            Interlocked.Exchange(ref _sseClientCount, 0);
            // Automatically release mic probe when no UI window is open
            if (_micProbeActive && !_disposed)
            {
                _ = InvokeAsync(() => { StopMicProbeInternal(); return true; });
            }
        }
    }

    private void ComThreadLoop()
    {
        try
        {
            var enumType = Type.GetTypeFromCLSID(CoreAudioGuids.CLSID_MMDeviceEnumerator)
                ?? throw new InvalidOperationException("Cannot resolve MMDeviceEnumerator CLSID.");
            _enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(enumType)!;

            var policyType = Type.GetTypeFromCLSID(CoreAudioGuids.CLSID_PolicyConfigClient);
            if (policyType != null)
            {
                _policyConfig = (IPolicyConfig?)Activator.CreateInstance(policyType);
            }

            _policyBridge = new AudioPolicyConfigBridge();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[AudioEngine] COM init warning: {ex.Message}");
        }
        finally
        {
            _ready.Set();
        }

        foreach (var action in _queue.GetConsumingEnumerable())
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[AudioEngine] Worker error: {ex.Message}");
            }
        }

        // Cleanup COM resources on owner thread
        _multiOutRouter.Dispose();
        StopMicProbeInternal();
        ReleaseAllExtraCaches();
        ReleaseCachedOut();
        ReleaseCachedIn();
        _policyBridge?.Dispose();
        ReleaseCom(ref _policyConfig);
        ReleaseCom(ref _enumerator);
    }

    private Task<T> InvokeAsync<T>(Func<T> func)
    {
        if (_disposed)
            return Task.FromException<T>(new ObjectDisposedException(nameof(AudioEngine)));

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _queue.Add(() =>
            {
                try
                {
                    tcs.SetResult(func());
                }
                catch (Exception ex)
                {
                    tcs.SetException(ex);
                }
            });
        }
        catch (InvalidOperationException)
        {
            tcs.SetException(new ObjectDisposedException(nameof(AudioEngine)));
        }
        return tcs.Task;
    }

    // =========================================================================
    // Public Async API
    // =========================================================================

    public Task<FullStateDto> GetFullStateAsync() => InvokeAsync(GetFullStateInternal);

    public Task<MeterTickDto> GetMeterTickAsync() => InvokeAsync(GetMeterTickInternal);

    public Task<(FullStateDto State, SyncResultDto? Sync)> SwitchDeviceAsync(SwitchRequest req) =>
        InvokeAsync(() => SwitchDeviceInternal(req));

    public Task<SyncResultDto> SyncAllAppsAsync() =>
        InvokeAsync(() => SyncAllAppsInternal("Manual Sync"));

    public Task<FullStateDto> SetMasterAsync(MasterRequest req) =>
        InvokeAsync(() =>
        {
            SetMasterInternal(req);
            return GetFullStateInternal();
        });

    public Task<FullStateDto> SetMicAsync(MicRequest req) =>
        InvokeAsync(() =>
        {
            SetMicInternal(req);
            return GetFullStateInternal();
        });

    public Task<FullStateDto> ToggleExtraOutputAsync(MultiDeviceToggleRequest req) =>
        InvokeAsync(() =>
        {
            ToggleExtraOutputInternal(req);
            return GetFullStateInternal();
        });

    public Task<FullStateDto> SetOutputDeviceAsync(DeviceChannelRequest req) =>
        InvokeAsync(() =>
        {
            SetOutputDeviceInternal(req);
            return GetFullStateInternal();
        });

    public Task<FullStateDto> ToggleExtraInputAsync(MultiDeviceToggleRequest req) =>
        InvokeAsync(() =>
        {
            ToggleExtraInputInternal(req);
            return GetFullStateInternal();
        });

    public Task<FullStateDto> SetInputDeviceAsync(DeviceChannelRequest req) =>
        InvokeAsync(() =>
        {
            SetInputDeviceInternal(req);
            return GetFullStateInternal();
        });

    public Task<FullStateDto> SetSessionAsync(SessionRequest req) =>
        InvokeAsync(() =>
        {
            SetSessionInternal(req);
            return GetFullStateInternal();
        });

    public Task<FullStateDto> UpdateSettingsAsync(SettingsRequest req) =>
        InvokeAsync(() =>
        {
            if (req.SyncAllApps.HasValue)
            {
                _settings.SyncAllApps = req.SyncAllApps.Value;
                SaveSettings();
                BumpStateVersion();
            }
            return GetFullStateInternal();
        });

    public Task<List<PresetDto>> GetPresetsAsync() =>
        InvokeAsync(() => _presets.ToList());

    public Task<PresetDto> CreatePresetAsync(CreatePresetRequest req) =>
        InvokeAsync(() => CreatePresetInternal(req));

    public Task<bool> DeletePresetAsync(string id) =>
        InvokeAsync(() => DeletePresetInternal(id));

    public Task<(FullStateDto State, string Message, List<string> Warnings)> ApplyPresetAsync(string id) =>
        InvokeAsync(() => ApplyPresetInternal(id));

    // =========================================================================
    // Core Audio Operations (COM Thread Only)
    // =========================================================================

    private FullStateDto GetFullStateInternal()
    {
        var outputs = EnumerateDevices(EDataFlow.eRender);
        var inputs = EnumerateDevices(EDataFlow.eCapture);

        string? defOutId = outputs.FirstOrDefault(d => d.IsDefaultConsole)?.Id
            ?? outputs.FirstOrDefault(d => d.IsDefaultMultimedia)?.Id
            ?? outputs.FirstOrDefault()?.Id;

        string? defInId = inputs.FirstOrDefault(d => d.IsDefaultConsole)?.Id
            ?? inputs.FirstOrDefault(d => d.IsDefaultMultimedia)?.Id
            ?? inputs.FirstOrDefault()?.Id;

        EnsureOutCache(defOutId);
        EnsureInCache(defInId);

        var extraOutputs = SyncAndReadExtraOutputs(outputs, defOutId);
        var extraInputs = SyncAndReadExtraInputs(inputs, defInId);

        var master = ReadMasterState(defOutId, outputs.FirstOrDefault(d => d.Id == defOutId)?.Name ?? "No Output Device");
        var mic = ReadMicState(defInId, inputs.FirstOrDefault(d => d.Id == defInId)?.Name ?? "No Input Device");
        var sessions = EnumerateAudioSessions(outputs, defOutId);

        UpdateTopologyFingerprint(outputs, inputs, sessions);

        var syncInfo = new PolicySyncInfoDto(
            Available: _policyBridge?.IsAvailable ?? false,
            Variant: _policyBridge?.Variant ?? "Unavailable",
            SyncAllApps: _settings.SyncAllApps,
            LastSyncMessage: _lastSyncMessage,
            LastSyncAt: _lastSyncAt
        );

        return new FullStateDto(
            Outputs: outputs,
            Inputs: inputs,
            Master: master,
            Mic: mic,
            ExtraOutputs: extraOutputs,
            ExtraInputs: extraInputs,
            Sessions: sessions,
            Presets: _presets.ToList(),
            PolicySync: syncInfo,
            StateVersion: _stateVersion,
            Timestamp: DateTimeOffset.Now.ToString("HH:mm:ss")
        );
    }

    private MeterTickDto GetMeterTickInternal()
    {
        string? defOutId = GetDefaultDeviceId(EDataFlow.eRender, ERole.eConsole)
            ?? GetDefaultDeviceId(EDataFlow.eRender, ERole.eMultimedia);
        string? defInId = GetDefaultDeviceId(EDataFlow.eCapture, ERole.eConsole)
            ?? GetDefaultDeviceId(EDataFlow.eCapture, ERole.eMultimedia);

        if (defOutId != _cachedOutId || defInId != _cachedInId)
        {
            BumpStateVersion();
        }

        EnsureOutCache(defOutId);
        EnsureInCache(defInId);

        // Read Master peak (stereo if available)
        double mPeak = 0, mL = 0, mR = 0;
        double mVol = 0, mDb = -65;
        bool mMuted = false;

        if (_cachedOutMeter != null)
        {
            ReadMeterPeaks(_cachedOutMeter, out mPeak, out mL, out mR);
        }
        if (_cachedOutVol != null)
        {
            if (_cachedOutVol.GetMasterVolumeLevelScalar(out float sc) == 0) mVol = Math.Round(sc * 100.0, 1);
            if (_cachedOutVol.GetMasterVolumeLevel(out float db) == 0) mDb = Math.Round(db, 1);
            if (_cachedOutVol.GetMute(out bool mu) == 0) mMuted = mu;
        }
        if (mMuted)
        {
            mPeak = mL = mR = 0;
        }

        // Read Mic peak & state
        double inPeak = 0, inVol = 0, inDb = -65;
        bool inMuted = false;
        if (_cachedInMeter != null)
        {
            ReadMeterPeaks(_cachedInMeter, out inPeak, out _, out _);
        }
        if (_cachedInVol != null)
        {
            ReadMicVolumeAndDb(out inVol, out inDb);
            if (_cachedInVol.GetMute(out bool mu) == 0) inMuted = mu;
        }
        if (inMuted)
        {
            inPeak = 0;
        }

        // Read active extra output & extra input ticks
        var extraOutputTicks = ReadExtraOutputTicks(defOutId);
        var extraInputTicks = ReadExtraInputTicks(defInId);

        // Read active session peaks on default render device
        var sessionPeaks = ReadDefaultSessionPeaks(defOutId);

        // Periodically check topology (every 750ms) so newly plugged devices / newly opened apps auto-refresh UI
        long nowMs = Environment.TickCount64;
        if (nowMs - _lastFingerprintCheckMs >= 750)
        {
            _lastFingerprintCheckMs = nowMs;
            var outputs = EnumerateDevices(EDataFlow.eRender);
            var inputs = EnumerateDevices(EDataFlow.eCapture);
            var sessions = EnumerateAudioSessions(outputs, defOutId);
            SyncExtraOutRouting(outputs, defOutId);
            UpdateTopologyFingerprint(outputs, inputs, sessions);
        }

        return new MeterTickDto(
            MasterPeak: mPeak,
            MasterPeakL: mL,
            MasterPeakR: mR,
            MicPeak: inPeak,
            MasterVolume: mVol,
            MasterVolumeDb: mDb,
            MasterMuted: mMuted,
            MasterDimmed: _dimmed,
            MicVolume: inVol,
            MicVolumeDb: inDb,
            MicMaxVolume: _cachedInMaxVolume,
            MicBoostStepPct: _cachedInBoostStepPct,
            MicBoostMode: _cachedInBoostMode,
            MicMuted: inMuted,
            MicProbeActive: _micProbeActive,
            ExtraOutputTicks: extraOutputTicks,
            ExtraInputTicks: extraInputTicks,
            SessionPeaks: sessionPeaks,
            StateVersion: _stateVersion
        );
    }

    private (FullStateDto State, SyncResultDto? Sync) SwitchDeviceInternal(SwitchRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.DeviceId))
            throw new ArgumentException("deviceId is required.");

        string flow = (req.Flow ?? "output").Trim().ToLowerInvariant();
        if (flow != "output" && flow != "input")
            throw new ArgumentException("flow must be 'output' or 'input'.");

        if (_policyConfig == null)
            throw new InvalidOperationException("IPolicyConfig COM interface is unavailable.");

        // If switching input while mic probe is active, release probe cleanly first
        if (flow == "input" && _micProbeActive)
        {
            StopMicProbeInternal();
        }

        // If switching output while dimmed, reset dim tracking cleanly
        if (flow == "output" && _dimmed)
        {
            _dimmed = false;
            _dimmedDeviceId = null;
        }

        // Set ALL 3 Windows roles: eConsole (0), eMultimedia (1), eCommunications (2)
        int hrConsole = _policyConfig.SetDefaultEndpoint(req.DeviceId, ERole.eConsole);
        int hrMulti = _policyConfig.SetDefaultEndpoint(req.DeviceId, ERole.eMultimedia);
        int hrComm = _policyConfig.SetDefaultEndpoint(req.DeviceId, ERole.eCommunications);

        if (hrConsole != 0 && hrMulti != 0 && hrComm != 0)
        {
            throw new COMException($"SetDefaultEndpoint failed (HR=0x{hrConsole:X8}).", hrConsole);
        }

        bool shouldSync = req.SyncAllApps ?? _settings.SyncAllApps;
        SyncResultDto? syncResult = null;
        if (shouldSync)
        {
            syncResult = SyncAllAppsInternal($"Auto-sync ({flow.ToUpperInvariant()})");
        }

        // Invalidate caches so next read grabs the newly active endpoint
        if (flow == "output")
        {
            if (_settings.ExtraOutputIds.RemoveAll(id => string.Equals(id, req.DeviceId, StringComparison.OrdinalIgnoreCase)) > 0)
            {
                SaveSettings();
            }
            ReleaseCachedOut();
        }
        else
        {
            if (_settings.ExtraInputIds.RemoveAll(id => string.Equals(id, req.DeviceId, StringComparison.OrdinalIgnoreCase)) > 0)
            {
                SaveSettings();
            }
            ReleaseCachedIn();
        }

        BumpStateVersion();
        return (GetFullStateInternal(), syncResult);
    }

    private SyncResultDto SyncAllAppsInternal(string trigger)
    {
        int resetCount = 0;
        string method = _policyBridge?.Variant ?? "Unavailable";

        // 1. Re-assert current default Output & Input across all 3 Windows roles
        if (_policyConfig != null)
        {
            string? defOut = GetDefaultDeviceId(EDataFlow.eRender, ERole.eConsole);
            if (!string.IsNullOrEmpty(defOut))
            {
                _policyConfig.SetDefaultEndpoint(defOut, ERole.eConsole);
                _policyConfig.SetDefaultEndpoint(defOut, ERole.eMultimedia);
                _policyConfig.SetDefaultEndpoint(defOut, ERole.eCommunications);
            }

            string? defIn = GetDefaultDeviceId(EDataFlow.eCapture, ERole.eConsole);
            if (!string.IsNullOrEmpty(defIn))
            {
                _policyConfig.SetDefaultEndpoint(defIn, ERole.eConsole);
                _policyConfig.SetDefaultEndpoint(defIn, ERole.eMultimedia);
                _policyConfig.SetDefaultEndpoint(defIn, ERole.eCommunications);
            }
        }

        if (_policyBridge == null || !_policyBridge.IsAvailable)
        {
            _lastSyncMessage = "IPolicyConfig applied (AudioPolicyConfig unavailable on this OS build)";
            _lastSyncAt = DateTimeOffset.Now.ToString("HH:mm:ss");
            BumpStateVersion();
            return new SyncResultDto(false, 0, method, _lastSyncMessage);
        }

        // 2. Clear ALL persisted per-app default endpoints in Windows AudioPolicyConfig
        int hrClear = _policyBridge.ClearAllPersistedApplicationDefaultEndpoints();

        // 3. Also explicitly clear per-PID persisted overrides for active audio sessions
        var activePids = CollectActiveSessionPids();
        foreach (uint pid in activePids)
        {
            if (pid == 0) continue;
            int hr1 = _policyBridge.ResetProcessDefaultEndpoint(pid, EDataFlow.eRender, ERole.eConsole);
            _policyBridge.ResetProcessDefaultEndpoint(pid, EDataFlow.eRender, ERole.eMultimedia);
            _policyBridge.ResetProcessDefaultEndpoint(pid, EDataFlow.eRender, ERole.eCommunications);
            _policyBridge.ResetProcessDefaultEndpoint(pid, EDataFlow.eCapture, ERole.eConsole);
            _policyBridge.ResetProcessDefaultEndpoint(pid, EDataFlow.eCapture, ERole.eMultimedia);
            _policyBridge.ResetProcessDefaultEndpoint(pid, EDataFlow.eCapture, ERole.eCommunications);
            if (hr1 == 0) resetCount++;
        }

        bool ok = hrClear == 0;
        _lastSyncAt = DateTimeOffset.Now.ToString("HH:mm:ss");
        _lastSyncMessage = ok
            ? $"{trigger}: cleared per-app pins ({resetCount} active PIDs synced via {method})"
            : $"{trigger}: ClearAll HR=0x{hrClear:X8} ({resetCount} PIDs nudged)";

        BumpStateVersion();
        return new SyncResultDto(ok, resetCount, method, _lastSyncMessage);
    }

    private void SetMasterInternal(MasterRequest req)
    {
        string? defOutId = GetDefaultDeviceId(EDataFlow.eRender, ERole.eConsole)
            ?? GetDefaultDeviceId(EDataFlow.eRender, ERole.eMultimedia);
        EnsureOutCache(defOutId);
        if (_cachedOutVol == null) return;

        Guid ctx = Guid.Empty;

        if (req.Muted.HasValue)
        {
            _cachedOutVol.SetMute(req.Muted.Value, ref ctx);
        }

        if (req.Dimmed.HasValue)
        {
            ApplyDimInternal(req.Dimmed.Value, defOutId);
        }

        if (req.Volume.HasValue)
        {
            // Manual fader movement disengages DIM cleanly
            if (_dimmed)
            {
                _dimmed = false;
                _dimmedDeviceId = null;
            }
            float scalar = Math.Clamp((float)(req.Volume.Value / 100.0), 0f, 1f);
            _cachedOutVol.SetMasterVolumeLevelScalar(scalar, ref ctx);
        }

        BumpStateVersion();
    }

    private void ApplyDimInternal(bool enableDim, string? defOutId)
    {
        if (_cachedOutVol == null) return;
        Guid ctx = Guid.Empty;

        if (enableDim)
        {
            if (_dimmed && _dimmedDeviceId == defOutId) return;

            _cachedOutVol.GetMasterVolumeLevelScalar(out float curScalar);
            _cachedOutVol.GetMasterVolumeLevel(out float curDb);
            int hrRange = _cachedOutVol.GetVolumeRange(out float minDb, out float maxDb, out _);

            _preDimScalar = curScalar;
            _dimmedDeviceId = defOutId;
            _dimmed = true;

            if (hrRange == 0 && (maxDb - minDb) >= 15f)
            {
                float targetDb = Math.Clamp(curDb - 20.0f, minDb, maxDb);
                _cachedOutVol.SetMasterVolumeLevel(targetDb, ref ctx);
            }
            else
            {
                float targetScalar = Math.Clamp(curScalar * 0.25f, 0f, 1f);
                _cachedOutVol.SetMasterVolumeLevelScalar(targetScalar, ref ctx);
            }
        }
        else
        {
            if (!_dimmed) return;
            if (_dimmedDeviceId == defOutId)
            {
                _cachedOutVol.SetMasterVolumeLevelScalar(Math.Clamp(_preDimScalar, 0f, 1f), ref ctx);
            }
            _dimmed = false;
            _dimmedDeviceId = null;
        }
    }

    private void SetMicInternal(MicRequest req)
    {
        string? defInId = GetDefaultDeviceId(EDataFlow.eCapture, ERole.eConsole)
            ?? GetDefaultDeviceId(EDataFlow.eCapture, ERole.eMultimedia);
        EnsureInCache(defInId);

        if (_cachedInVol != null)
        {
            Guid ctx = Guid.Empty;
            if (req.Muted.HasValue)
            {
                _cachedInVol.SetMute(req.Muted.Value, ref ctx);
            }
            if (req.Volume.HasValue)
            {
                ApplyMicVolume(req.Volume.Value, ref ctx);
            }
        }

        if (req.Probe.HasValue)
        {
            if (req.Probe.Value) StartMicProbeInternal(defInId);
            else StopMicProbeInternal();
        }

        BumpStateVersion();
    }

    private void ToggleExtraOutputInternal(MultiDeviceToggleRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.DeviceId)) return;

        string? defOutId = GetDefaultDeviceId(EDataFlow.eRender, ERole.eConsole)
            ?? GetDefaultDeviceId(EDataFlow.eRender, ERole.eMultimedia);

        if (req.Enabled)
        {
            if (string.Equals(req.DeviceId, defOutId, StringComparison.OrdinalIgnoreCase))
                return;

            if (!_settings.ExtraOutputIds.Any(id => string.Equals(id, req.DeviceId, StringComparison.OrdinalIgnoreCase)))
            {
                _settings.ExtraOutputIds.Add(req.DeviceId);
                SaveSettings();
            }
        }
        else
        {
            if (_settings.ExtraOutputIds.RemoveAll(id => string.Equals(id, req.DeviceId, StringComparison.OrdinalIgnoreCase)) > 0)
            {
                SaveSettings();
            }
        }

        var outputs = EnumerateDevices(EDataFlow.eRender);
        SyncExtraOutRouting(outputs, defOutId);
        BumpStateVersion();
    }

    private void SetOutputDeviceInternal(DeviceChannelRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.DeviceId)) return;
        var ch = EnsureExtraOutChannel(req.DeviceId);
        if (ch?.Volume == null) return;

        Guid ctx = Guid.Empty;
        if (req.Muted.HasValue)
        {
            ch.Volume.SetMute(req.Muted.Value, ref ctx);
        }
        if (req.Volume.HasValue)
        {
            float scalar = Math.Clamp((float)(req.Volume.Value / 100.0), 0f, 1f);
            ch.Volume.SetMasterVolumeLevelScalar(scalar, ref ctx);
        }
        BumpStateVersion();
    }

    private void ToggleExtraInputInternal(MultiDeviceToggleRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.DeviceId)) return;

        string? defInId = GetDefaultDeviceId(EDataFlow.eCapture, ERole.eConsole)
            ?? GetDefaultDeviceId(EDataFlow.eCapture, ERole.eMultimedia);

        if (req.Enabled)
        {
            if (string.Equals(req.DeviceId, defInId, StringComparison.OrdinalIgnoreCase))
                return;

            if (!_settings.ExtraInputIds.Any(id => string.Equals(id, req.DeviceId, StringComparison.OrdinalIgnoreCase)))
            {
                _settings.ExtraInputIds.Add(req.DeviceId);
                SaveSettings();
            }
        }
        else
        {
            if (_settings.ExtraInputIds.RemoveAll(id => string.Equals(id, req.DeviceId, StringComparison.OrdinalIgnoreCase)) > 0)
            {
                SaveSettings();
            }
        }

        BumpStateVersion();
    }

    private void SetInputDeviceInternal(DeviceChannelRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.DeviceId)) return;
        var ch = EnsureExtraInChannel(req.DeviceId);
        if (ch?.Volume == null) return;

        Guid ctx = Guid.Empty;
        if (req.Muted.HasValue)
        {
            ch.Volume.SetMute(req.Muted.Value, ref ctx);
        }
        if (req.Volume.HasValue)
        {
            ApplyInputChannelVolume(ch, req.Volume.Value, ref ctx);
        }
        BumpStateVersion();
    }

    private void StartMicProbeInternal(string? deviceId)
    {
        if (string.IsNullOrEmpty(deviceId) || _enumerator == null) return;
        if (_micProbeActive && _micProbeDeviceId == deviceId) return;

        StopMicProbeInternal();

        IMMDevice? dev = null;
        IntPtr formatPtr = IntPtr.Zero;
        try
        {
            if (_enumerator.GetDevice(deviceId, out dev) != 0 || dev == null) return;
            Guid iid = CoreAudioGuids.IID_IAudioClient;
            if (dev.Activate(ref iid, CoreAudioGuids.CLSCTX_ALL, IntPtr.Zero, out object obj) != 0 || obj == null) return;

            var client = (IAudioClient)obj;
            if (client.GetMixFormat(out formatPtr) != 0 || formatPtr == IntPtr.Zero)
            {
                ReleaseCom(ref client);
                return;
            }

            // Strictly Shared Mode (non-exclusive, zero ASIO interference)
            const long bufferDuration100ns = 1_000_000; // 100ms
            int hrInit = client.Initialize(
                AudioClientShareMode.Shared,
                0,
                bufferDuration100ns,
                0,
                formatPtr,
                IntPtr.Zero);

            if (hrInit != 0)
            {
                ReleaseCom(ref client);
                return;
            }

            if (client.Start() != 0)
            {
                ReleaseCom(ref client);
                return;
            }

            _micProbeClient = client;
            _micProbeDeviceId = deviceId;
            _micProbeActive = true;
        }
        catch
        {
            StopMicProbeInternal();
        }
        finally
        {
            if (formatPtr != IntPtr.Zero) NativeOle.CoTaskMemFree(formatPtr);
            ReleaseCom(ref dev);
        }
    }

    private void StopMicProbeInternal()
    {
        if (_micProbeClient != null)
        {
            try { _micProbeClient.Stop(); } catch { }
            ReleaseCom(ref _micProbeClient);
        }
        _micProbeDeviceId = null;
        _micProbeActive = false;
    }

    private void SetSessionInternal(SessionRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Key) || _enumerator == null) return;

        var outputs = EnumerateDevices(EDataFlow.eRender);
        Guid ctx = Guid.Empty;

        foreach (var outDev in outputs)
        {
            IMMDevice? dev = null;
            IAudioSessionManager2? mgr = null;
            IAudioSessionEnumerator? se = null;
            try
            {
                if (_enumerator.GetDevice(outDev.Id, out dev) != 0 || dev == null) continue;
                Guid iidMgr = CoreAudioGuids.IID_IAudioSessionManager2;
                if (dev.Activate(ref iidMgr, CoreAudioGuids.CLSCTX_ALL, IntPtr.Zero, out object mgrObj) != 0 || mgrObj == null) continue;
                mgr = (IAudioSessionManager2)mgrObj;
                if (mgr.GetSessionEnumerator(out se) != 0 || se == null) continue;
                if (se.GetCount(out int count) != 0) continue;

                for (int i = 0; i < count; i++)
                {
                    IAudioSessionControl? ctl = null;
                    try
                    {
                        if (se.GetSession(i, out ctl) != 0 || ctl == null) continue;
                        if (ctl is not IAudioSessionControl2 ctl2) continue;

                        string key = BuildSessionGroupKey(ctl2, outDev.Id, out _, out _, out _);
                        if (!string.Equals(key, req.Key, StringComparison.OrdinalIgnoreCase)) continue;

                        if (ctl is ISimpleAudioVolume vol)
                        {
                            if (req.Volume.HasValue)
                            {
                                float scalar = Math.Clamp((float)(req.Volume.Value / 100.0), 0f, 1f);
                                vol.SetMasterVolume(scalar, ref ctx);
                            }
                            if (req.Muted.HasValue)
                            {
                                vol.SetMute(req.Muted.Value, ref ctx);
                            }
                        }
                    }
                    finally
                    {
                        ReleaseCom(ref ctl);
                    }
                }
            }
            finally
            {
                ReleaseCom(ref se);
                ReleaseCom(ref mgr);
                ReleaseCom(ref dev);
            }
        }

        BumpStateVersion();
    }

    // =========================================================================
    // Presets
    // =========================================================================

    private PresetDto CreatePresetInternal(CreatePresetRequest req)
    {
        string name = (req.Name ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Preset name is required.");
        if (name.Length > 36) name = name[..36].Trim();

        var outputs = EnumerateDevices(EDataFlow.eRender);
        var inputs = EnumerateDevices(EDataFlow.eCapture);

        string? outId = !string.IsNullOrWhiteSpace(req.OutputId)
            ? req.OutputId
            : outputs.FirstOrDefault(d => d.IsDefaultConsole)?.Id ?? outputs.FirstOrDefault()?.Id;
        string? inId = !string.IsNullOrWhiteSpace(req.InputId)
            ? req.InputId
            : inputs.FirstOrDefault(d => d.IsDefaultConsole)?.Id ?? inputs.FirstOrDefault()?.Id;

        string? outName = outputs.FirstOrDefault(d => d.Id == outId)?.ShortName;
        string? inName = inputs.FirstOrDefault(d => d.Id == inId)?.ShortName;

        var preset = new PresetDto(
            Id: Guid.NewGuid().ToString("N")[..8],
            Name: name,
            OutputId: outId,
            OutputName: outName,
            InputId: inId,
            InputName: inName,
            CreatedAt: DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm")
        );

        _presets.Add(preset);
        SavePresets();
        BumpStateVersion();
        return preset;
    }

    private bool DeletePresetInternal(string id)
    {
        int removed = _presets.RemoveAll(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
        if (removed > 0)
        {
            SavePresets();
            BumpStateVersion();
            return true;
        }
        return false;
    }

    private (FullStateDto State, string Message, List<string> Warnings) ApplyPresetInternal(string id)
    {
        var preset = _presets.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException($"Preset '{id}' not found.");

        var outputs = EnumerateDevices(EDataFlow.eRender);
        var inputs = EnumerateDevices(EDataFlow.eCapture);
        var warnings = new List<string>();
        bool switchedAny = false;

        if (!string.IsNullOrWhiteSpace(preset.OutputId))
        {
            var matchOut = outputs.FirstOrDefault(d => d.Id == preset.OutputId);
            if (matchOut != null && _policyConfig != null)
            {
                if (_dimmed) { _dimmed = false; _dimmedDeviceId = null; }
                _policyConfig.SetDefaultEndpoint(matchOut.Id, ERole.eConsole);
                _policyConfig.SetDefaultEndpoint(matchOut.Id, ERole.eMultimedia);
                _policyConfig.SetDefaultEndpoint(matchOut.Id, ERole.eCommunications);
                ReleaseCachedOut();
                switchedAny = true;
            }
            else
            {
                warnings.Add($"Output '{preset.OutputName ?? preset.OutputId}' is currently disconnected.");
            }
        }

        if (!string.IsNullOrWhiteSpace(preset.InputId))
        {
            var matchIn = inputs.FirstOrDefault(d => d.Id == preset.InputId);
            if (matchIn != null && _policyConfig != null)
            {
                if (_micProbeActive) StopMicProbeInternal();
                _policyConfig.SetDefaultEndpoint(matchIn.Id, ERole.eConsole);
                _policyConfig.SetDefaultEndpoint(matchIn.Id, ERole.eMultimedia);
                _policyConfig.SetDefaultEndpoint(matchIn.Id, ERole.eCommunications);
                ReleaseCachedIn();
                switchedAny = true;
            }
            else
            {
                warnings.Add($"Input '{preset.InputName ?? preset.InputId}' is currently disconnected.");
            }
        }

        if (switchedAny && _settings.SyncAllApps)
        {
            SyncAllAppsInternal($"Preset [{preset.Name}]");
        }

        BumpStateVersion();
        string msg = warnings.Count == 0
            ? $"Preset [{preset.Name}] applied."
            : $"Preset [{preset.Name}] partially applied: {string.Join(" ", warnings)}";
        return (GetFullStateInternal(), msg, warnings);
    }

    // =========================================================================
    // Enumeration & Helpers
    // =========================================================================

    private List<AudioDeviceDto> EnumerateDevices(EDataFlow flow)
    {
        var list = new List<AudioDeviceDto>();
        if (_enumerator == null) return list;

        string? defConsole = GetDefaultDeviceId(flow, ERole.eConsole);
        string? defMulti = GetDefaultDeviceId(flow, ERole.eMultimedia);
        string? defComm = GetDefaultDeviceId(flow, ERole.eCommunications);

        IMMDeviceCollection? col = null;
        try
        {
            if (_enumerator.EnumAudioEndpoints(flow, DeviceState.Active, out col) != 0 || col == null)
                return list;

            if (col.GetCount(out uint count) != 0) return list;

            for (uint i = 0; i < count; i++)
            {
                IMMDevice? dev = null;
                try
                {
                    if (col.Item(i, out dev) != 0 || dev == null) continue;
                    if (dev.GetId(out string id) != 0 || string.IsNullOrEmpty(id)) continue;

                    string friendly = ReadDeviceFriendlyName(dev);
                    string shortName = MakeShortDeviceName(friendly);

                    bool isConsole = string.Equals(id, defConsole, StringComparison.OrdinalIgnoreCase);
                    bool isMulti = string.Equals(id, defMulti, StringComparison.OrdinalIgnoreCase);
                    bool isComm = string.Equals(id, defComm, StringComparison.OrdinalIgnoreCase);

                    list.Add(new AudioDeviceDto(
                        Id: id,
                        Name: friendly,
                        ShortName: shortName,
                        Flow: flow == EDataFlow.eRender ? "output" : "input",
                        IsDefaultConsole: isConsole,
                        IsDefaultMultimedia: isMulti,
                        IsDefaultCommunications: isComm,
                        IsDefault: isConsole || isMulti
                    ));
                }
                finally
                {
                    ReleaseCom(ref dev);
                }
            }
        }
        finally
        {
            ReleaseCom(ref col);
        }

        return list
            .OrderByDescending(d => d.IsDefaultConsole)
            .ThenByDescending(d => d.IsDefault)
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private string? GetDefaultDeviceId(EDataFlow flow, ERole role)
    {
        if (_enumerator == null) return null;
        IMMDevice? dev = null;
        try
        {
            if (_enumerator.GetDefaultAudioEndpoint(flow, role, out dev) != 0 || dev == null)
                return null;
            return dev.GetId(out string id) == 0 ? id : null;
        }
        finally
        {
            ReleaseCom(ref dev);
        }
    }

    private static string ReadDeviceFriendlyName(IMMDevice dev)
    {
        IPropertyStore? store = null;
        try
        {
            if (dev.OpenPropertyStore(CoreAudioGuids.STGM_READ, out store) != 0 || store == null)
                return "Unknown Audio Device";

            string? name = ReadStringProperty(store, CoreAudioGuids.PKEY_Device_FriendlyName);
            if (!string.IsNullOrWhiteSpace(name)) return name;

            name = ReadStringProperty(store, CoreAudioGuids.PKEY_Device_DeviceDesc);
            if (!string.IsNullOrWhiteSpace(name)) return name;

            return "Unknown Audio Device";
        }
        finally
        {
            ReleaseCom(ref store);
        }
    }

    private static string? ReadStringProperty(IPropertyStore store, PropertyKey key)
    {
        var prop = new PropVariant();
        try
        {
            var k = key;
            if (store.GetValue(ref k, out prop) != 0) return null;
            if (prop.vt == CoreAudioGuids.VT_LPWSTR && prop.ptrVal != IntPtr.Zero)
            {
                return Marshal.PtrToStringUni(prop.ptrVal);
            }
            return null;
        }
        finally
        {
            NativeOle.PropVariantClear(ref prop);
        }
    }

    private static string MakeShortDeviceName(string fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName)) return "Unknown";
        return fullName.Length <= 42 ? fullName : fullName[..39] + "...";
    }

    private void EnsureOutCache(string? deviceId)
    {
        if (string.Equals(_cachedOutId, deviceId, StringComparison.OrdinalIgnoreCase) && _cachedOutVol != null)
            return;

        ReleaseCachedOut();
        if (string.IsNullOrEmpty(deviceId) || _enumerator == null) return;

        if (_enumerator.GetDevice(deviceId, out IMMDevice? dev) != 0 || dev == null) return;
        _cachedOutDev = dev;
        _cachedOutId = deviceId;

        Guid iidVol = CoreAudioGuids.IID_IAudioEndpointVolume;
        if (dev.Activate(ref iidVol, CoreAudioGuids.CLSCTX_ALL, IntPtr.Zero, out object volObj) == 0 && volObj != null)
            _cachedOutVol = (IAudioEndpointVolume)volObj;

        Guid iidMeter = CoreAudioGuids.IID_IAudioMeterInformation;
        if (dev.Activate(ref iidMeter, CoreAudioGuids.CLSCTX_ALL, IntPtr.Zero, out object meterObj) == 0 && meterObj != null)
            _cachedOutMeter = (IAudioMeterInformation)meterObj;
    }

    private void EnsureInCache(string? deviceId)
    {
        if (string.Equals(_cachedInId, deviceId, StringComparison.OrdinalIgnoreCase) && _cachedInVol != null)
            return;

        ReleaseCachedIn();
        if (string.IsNullOrEmpty(deviceId) || _enumerator == null) return;

        if (_enumerator.GetDevice(deviceId, out IMMDevice? dev) != 0 || dev == null) return;
        _cachedInDev = dev;
        _cachedInId = deviceId;

        Guid iidVol = CoreAudioGuids.IID_IAudioEndpointVolume;
        if (dev.Activate(ref iidVol, CoreAudioGuids.CLSCTX_ALL, IntPtr.Zero, out object volObj) == 0 && volObj != null)
        {
            _cachedInVol = (IAudioEndpointVolume)volObj;
            if (_cachedInVol.GetVolumeRange(out float minDb, out float maxDb, out float incDb) == 0)
            {
                _cachedInMinDb = minDb;
                _cachedInMaxDb = maxDb;
                _cachedInIncDb = incDb > 0f ? incDb : 1.5f;
            }
        }

        Guid iidMeter = CoreAudioGuids.IID_IAudioMeterInformation;
        if (dev.Activate(ref iidMeter, CoreAudioGuids.CLSCTX_ALL, IntPtr.Zero, out object meterObj) == 0 && meterObj != null)
            _cachedInMeter = (IAudioMeterInformation)meterObj;

        ProbeMicBoostTopology(dev);
    }

    private void ProbeMicBoostTopology(IMMDevice dev)
    {
        _cachedInBoostMode = "none";
        _cachedInMaxVolume = 100.0;
        _cachedInBoostStepPct = 2.0;

        IDeviceTopology? epTopo = null;
        IConnector? epConn = null;
        IConnector? hwConn = null;
        IDeviceTopology? hwTopo = null;

        try
        {
            Guid iidTopo = CoreAudioGuids.IID_IDeviceTopology;
            if (dev.Activate(ref iidTopo, CoreAudioGuids.CLSCTX_ALL, IntPtr.Zero, out object topoObj) == 0 && topoObj is IDeviceTopology t)
            {
                epTopo = t;
                if (epTopo.GetConnector(0, out epConn) == 0 && epConn != null &&
                    epConn.GetConnectedTo(out hwConn) == 0 && hwConn is IPart hwPart &&
                    hwPart.GetTopologyObject(out hwTopo) == 0 && hwTopo != null &&
                    hwTopo.GetSubunitCount(out uint subCount) == 0)
                {
                    Guid iidAvl = CoreAudioGuids.IID_IAudioVolumeLevel;
                    for (uint i = 0; i < subCount; i++)
                    {
                        if (hwTopo.GetSubunit(i, out object subObj) != 0 || subObj == null) continue;
                        try
                        {
                            if (subObj is not IPart subPart) continue;
                            subPart.GetName(out string subName);
                            if (subPart.Activate(CoreAudioGuids.CLSCTX_ALL, ref iidAvl, out object avlObj) == 0 &&
                                avlObj is IAudioVolumeLevel avl)
                            {
                                bool keep = false;
                                if (avl.GetLevelRange(0, out float bMin, out float bMax, out float bStep) == 0 &&
                                    bMax > 0.5f && (bMax - bMin) >= 1f)
                                {
                                    bool looksLikeBoost =
                                        (!string.IsNullOrEmpty(subName) &&
                                         (subName.Contains("boost", StringComparison.OrdinalIgnoreCase) ||
                                          subName.Contains("gain", StringComparison.OrdinalIgnoreCase))) ||
                                        bMin >= -0.5f;
                                    if (looksLikeBoost)
                                    {
                                        _cachedInBoostVol = avl;
                                        _cachedInBoostMinDb = bMin;
                                        _cachedInBoostMaxDb = bMax;
                                        _cachedInBoostStepDb = bStep > 0f ? bStep : 10f;
                                        _cachedInBoostMode = "topology-boost";
                                        _cachedInMaxVolume = 200.0;
                                        double span = Math.Max(1.0, bMax - bMin);
                                        _cachedInBoostStepPct = Math.Clamp(Math.Ceiling((_cachedInBoostStepDb / span) * 100.0), 2.0, 50.0);
                                        keep = true;
                                    }
                                }
                                if (!keep)
                                {
                                    IAudioVolumeLevel? toRel = avl;
                                    ReleaseCom(ref toRel);
                                }
                                if (keep) break;
                            }
                        }
                        finally
                        {
                            try { Marshal.ReleaseComObject(subObj); } catch { }
                        }
                    }
                }
            }
        }
        catch { }
        finally
        {
            ReleaseCom(ref hwTopo);
            ReleaseCom(ref hwConn);
            ReleaseCom(ref epConn);
            ReleaseCom(ref epTopo);
        }

        if (_cachedInBoostMode == "none" && _cachedInMaxDb > 0.5f)
        {
            _cachedInBoostMode = "endpoint-db";
            _cachedInMaxVolume = 200.0;
            _cachedInBoostStepPct = Math.Clamp(Math.Ceiling((_cachedInIncDb / _cachedInMaxDb) * 100.0), 2.0, 25.0);
        }
    }

    private void ReadMicVolumeAndDb(out double volumePct, out double totalDb)
    {
        volumePct = 0;
        totalDb = _cachedInMinDb;
        if (_cachedInVol == null) return;

        if (_cachedInBoostMode == "topology-boost" && _cachedInBoostVol != null)
        {
            float sc = 0f, epDb = _cachedInMinDb, bDb = _cachedInBoostMinDb;
            _cachedInVol.GetMasterVolumeLevelScalar(out sc);
            _cachedInVol.GetMasterVolumeLevel(out epDb);
            _cachedInBoostVol.GetLevel(0, out bDb);

            double boostSpan = Math.Max(1.0, _cachedInBoostMaxDb - _cachedInBoostMinDb);
            double boostAboveMin = Math.Max(0.0, bDb - _cachedInBoostMinDb);
            if (boostAboveMin > 0.1 && sc >= 0.98f)
            {
                volumePct = 100.0 + (boostAboveMin / boostSpan) * 100.0;
            }
            else
            {
                volumePct = sc * 100.0;
            }
            totalDb = epDb + boostAboveMin;
        }
        else if (_cachedInBoostMode == "endpoint-db")
        {
            float curDb = 0f;
            _cachedInVol.GetMasterVolumeLevel(out curDb);
            totalDb = curDb;
            if (curDb >= -0.05f)
            {
                double maxGain = Math.Max(1.0, _cachedInMaxDb);
                volumePct = 100.0 + (Math.Max(0.0, curDb) / maxGain) * 100.0;
            }
            else
            {
                double negSpan = Math.Max(1.0, -_cachedInMinDb);
                double ratio = Math.Clamp(-curDb / negSpan, 0.0, 1.0);
                volumePct = (1.0 - ratio) * 100.0;
            }
        }
        else
        {
            if (_cachedInVol.GetMasterVolumeLevelScalar(out float sc) == 0) volumePct = sc * 100.0;
            if (_cachedInVol.GetMasterVolumeLevel(out float d) == 0) totalDb = d;
        }

        volumePct = Math.Round(Math.Clamp(volumePct, 0.0, _cachedInMaxVolume), 1);
        totalDb = Math.Round(totalDb, 1);
    }

    private void ApplyMicVolume(double requestedPct, ref Guid ctx)
    {
        if (_cachedInVol == null) return;
        double pct = Math.Clamp(requestedPct, 0.0, _cachedInMaxVolume);

        if (_cachedInBoostMode == "topology-boost" && _cachedInBoostVol != null)
        {
            if (pct <= 100.0)
            {
                _cachedInBoostVol.SetLevelUniform(_cachedInBoostMinDb, ref ctx);
                _cachedInVol.SetMasterVolumeLevelScalar((float)(pct / 100.0), ref ctx);
            }
            else
            {
                _cachedInVol.SetMasterVolumeLevelScalar(1.0f, ref ctx);
                float targetBoost = _cachedInBoostMinDb + (float)((pct - 100.0) / 100.0) * (_cachedInBoostMaxDb - _cachedInBoostMinDb);
                _cachedInBoostVol.SetLevelUniform(Math.Clamp(targetBoost, _cachedInBoostMinDb, _cachedInBoostMaxDb), ref ctx);
            }
        }
        else if (_cachedInBoostMode == "endpoint-db")
        {
            if (pct <= 100.0)
            {
                double t = Math.Clamp(pct / 100.0, 0.0, 1.0);
                float targetDb = (float)(_cachedInMinDb * (1.0 - t));
                _cachedInVol.SetMasterVolumeLevel(Math.Clamp(targetDb, _cachedInMinDb, 0f), ref ctx);
            }
            else
            {
                float targetDb = (float)(((pct - 100.0) / 100.0) * _cachedInMaxDb);
                _cachedInVol.SetMasterVolumeLevel(Math.Clamp(targetDb, 0f, _cachedInMaxDb), ref ctx);
            }
        }
        else
        {
            float scalar = Math.Clamp((float)(pct / 100.0), 0f, 1f);
            _cachedInVol.SetMasterVolumeLevelScalar(scalar, ref ctx);
        }
    }

    private List<ExtraOutputDto> SyncAndReadExtraOutputs(List<AudioDeviceDto> outputs, string? defOutId)
    {
        var activeIds = SyncExtraOutRouting(outputs, defOutId);
        var routingSet = _multiOutRouter.GetActiveTargetIds();
        var list = new List<ExtraOutputDto>();

        foreach (string id in activeIds)
        {
            var devDto = outputs.FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase));
            if (devDto == null) continue;

            var ch = EnsureExtraOutChannel(id);
            double vol = 0, db = -65, peak = 0;
            bool muted = false;

            if (ch?.Volume != null)
            {
                if (ch.Volume.GetMasterVolumeLevelScalar(out float sc) == 0) vol = Math.Round(sc * 100.0, 1);
                if (ch.Volume.GetMasterVolumeLevel(out float d) == 0) db = Math.Round(d, 1);
                if (ch.Volume.GetMute(out bool m) == 0) muted = m;
            }
            if (ch?.Meter != null && !muted)
            {
                ReadMeterPeaks(ch.Meter, out peak, out _, out _);
            }

            list.Add(new ExtraOutputDto(
                DeviceId: devDto.Id,
                Name: devDto.Name,
                ShortName: devDto.ShortName,
                Volume: vol,
                VolumeDb: db,
                Muted: muted,
                Peak: peak,
                RoutingActive: routingSet.Contains(devDto.Id)
            ));
        }

        return list;
    }

    private List<string> SyncExtraOutRouting(List<AudioDeviceDto> outputs, string? defOutId)
    {
        var availableIds = new HashSet<string>(outputs.Select(d => d.Id), StringComparer.OrdinalIgnoreCase);
        var activeIds = _settings.ExtraOutputIds
            .Where(id => availableIds.Contains(id) && !string.Equals(id, defOutId, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Release stale cache entries
        foreach (string cachedId in _extraOutCache.Keys.ToList())
        {
            if (!activeIds.Contains(cachedId, StringComparer.OrdinalIgnoreCase))
            {
                _extraOutCache[cachedId].Dispose();
                _extraOutCache.Remove(cachedId);
            }
        }

        _multiOutRouter.UpdateRouting(defOutId, activeIds);
        return activeIds;
    }

    private Dictionary<string, ExtraChannelTickDto> ReadExtraOutputTicks(string? defOutId)
    {
        var dict = new Dictionary<string, ExtraChannelTickDto>(StringComparer.OrdinalIgnoreCase);
        var routingSet = _multiOutRouter.GetActiveTargetIds();

        foreach (string id in _settings.ExtraOutputIds)
        {
            if (string.Equals(id, defOutId, StringComparison.OrdinalIgnoreCase)) continue;
            var ch = EnsureExtraOutChannel(id);
            if (ch == null) continue;

            double vol = 0, db = -65, peak = 0;
            bool muted = false;
            if (ch.Volume != null)
            {
                if (ch.Volume.GetMasterVolumeLevelScalar(out float sc) == 0) vol = Math.Round(sc * 100.0, 1);
                if (ch.Volume.GetMasterVolumeLevel(out float d) == 0) db = Math.Round(d, 1);
                if (ch.Volume.GetMute(out bool m) == 0) muted = m;
            }
            if (ch.Meter != null && !muted)
            {
                ReadMeterPeaks(ch.Meter, out peak, out _, out _);
            }

            dict[id] = new ExtraChannelTickDto(vol, db, muted, peak, routingSet.Contains(id));
        }

        return dict;
    }

    private List<ExtraInputDto> SyncAndReadExtraInputs(List<AudioDeviceDto> inputs, string? defInId)
    {
        var availableIds = new HashSet<string>(inputs.Select(d => d.Id), StringComparer.OrdinalIgnoreCase);
        var activeIds = _settings.ExtraInputIds
            .Where(id => availableIds.Contains(id) && !string.Equals(id, defInId, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (string cachedId in _extraInCache.Keys.ToList())
        {
            if (!activeIds.Contains(cachedId, StringComparer.OrdinalIgnoreCase))
            {
                _extraInCache[cachedId].Dispose();
                _extraInCache.Remove(cachedId);
            }
        }

        var list = new List<ExtraInputDto>();
        foreach (string id in activeIds)
        {
            var devDto = inputs.FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase));
            if (devDto == null) continue;

            var ch = EnsureExtraInChannel(id);
            double vol = 0, db = -65, peak = 0;
            bool muted = false;
            if (ch != null)
            {
                ReadInputChannelVolumeAndDb(ch, out vol, out db);
                if (ch.Volume != null && ch.Volume.GetMute(out bool m) == 0) muted = m;
                if (ch.Meter != null && !muted) ReadMeterPeaks(ch.Meter, out peak, out _, out _);
            }

            list.Add(new ExtraInputDto(
                DeviceId: devDto.Id,
                Name: devDto.Name,
                ShortName: devDto.ShortName,
                Volume: vol,
                VolumeDb: db,
                MaxVolume: ch?.MaxVolume ?? 100.0,
                BoostStepPct: ch?.BoostStepPct ?? 2.0,
                BoostMode: ch?.BoostMode ?? "none",
                Muted: muted,
                Peak: peak
            ));
        }

        return list;
    }

    private Dictionary<string, ExtraChannelTickDto> ReadExtraInputTicks(string? defInId)
    {
        var dict = new Dictionary<string, ExtraChannelTickDto>(StringComparer.OrdinalIgnoreCase);
        foreach (string id in _settings.ExtraInputIds)
        {
            if (string.Equals(id, defInId, StringComparison.OrdinalIgnoreCase)) continue;
            var ch = EnsureExtraInChannel(id);
            if (ch == null) continue;

            ReadInputChannelVolumeAndDb(ch, out double vol, out double db);
            bool muted = false;
            double peak = 0;
            if (ch.Volume != null && ch.Volume.GetMute(out bool m) == 0) muted = m;
            if (ch.Meter != null && !muted) ReadMeterPeaks(ch.Meter, out peak, out _, out _);

            dict[id] = new ExtraChannelTickDto(vol, db, muted, peak, true);
        }
        return dict;
    }

    private CachedOutputChannel? EnsureExtraOutChannel(string deviceId)
    {
        if (_extraOutCache.TryGetValue(deviceId, out var existing)) return existing;
        if (_enumerator == null) return null;

        if (_enumerator.GetDevice(deviceId, out IMMDevice? dev) != 0 || dev == null) return null;

        IAudioEndpointVolume? vol = null;
        IAudioMeterInformation? meter = null;

        Guid iidVol = CoreAudioGuids.IID_IAudioEndpointVolume;
        if (dev.Activate(ref iidVol, CoreAudioGuids.CLSCTX_ALL, IntPtr.Zero, out object volObj) == 0 && volObj != null)
            vol = (IAudioEndpointVolume)volObj;

        Guid iidMeter = CoreAudioGuids.IID_IAudioMeterInformation;
        if (dev.Activate(ref iidMeter, CoreAudioGuids.CLSCTX_ALL, IntPtr.Zero, out object meterObj) == 0 && meterObj != null)
            meter = (IAudioMeterInformation)meterObj;

        var ch = new CachedOutputChannel { Device = dev, Volume = vol, Meter = meter };
        _extraOutCache[deviceId] = ch;
        return ch;
    }

    private CachedInputChannel? EnsureExtraInChannel(string deviceId)
    {
        if (_extraInCache.TryGetValue(deviceId, out var existing)) return existing;
        if (_enumerator == null) return null;

        if (_enumerator.GetDevice(deviceId, out IMMDevice? dev) != 0 || dev == null) return null;

        var ch = new CachedInputChannel { Device = dev };

        Guid iidVol = CoreAudioGuids.IID_IAudioEndpointVolume;
        if (dev.Activate(ref iidVol, CoreAudioGuids.CLSCTX_ALL, IntPtr.Zero, out object volObj) == 0 && volObj != null)
        {
            ch.Volume = (IAudioEndpointVolume)volObj;
            if (ch.Volume.GetVolumeRange(out float minDb, out float maxDb, out float incDb) == 0)
            {
                ch.MinDb = minDb;
                ch.MaxDb = maxDb;
                ch.IncDb = incDb > 0f ? incDb : 1.5f;
            }
        }

        Guid iidMeter = CoreAudioGuids.IID_IAudioMeterInformation;
        if (dev.Activate(ref iidMeter, CoreAudioGuids.CLSCTX_ALL, IntPtr.Zero, out object meterObj) == 0 && meterObj != null)
            ch.Meter = (IAudioMeterInformation)meterObj;

        ProbeInputChannelBoost(dev, ch);
        _extraInCache[deviceId] = ch;
        return ch;
    }

    private static void ProbeInputChannelBoost(IMMDevice dev, CachedInputChannel ch)
    {
        ch.BoostMode = "none";
        ch.MaxVolume = 100.0;
        ch.BoostStepPct = 2.0;

        IDeviceTopology? epTopo = null;
        IConnector? epConn = null;
        IConnector? hwConn = null;
        IDeviceTopology? hwTopo = null;

        try
        {
            Guid iidTopo = CoreAudioGuids.IID_IDeviceTopology;
            if (dev.Activate(ref iidTopo, CoreAudioGuids.CLSCTX_ALL, IntPtr.Zero, out object topoObj) == 0 && topoObj is IDeviceTopology t)
            {
                epTopo = t;
                if (epTopo.GetConnector(0, out epConn) == 0 && epConn != null &&
                    epConn.GetConnectedTo(out hwConn) == 0 && hwConn is IPart hwPart &&
                    hwPart.GetTopologyObject(out hwTopo) == 0 && hwTopo != null &&
                    hwTopo.GetSubunitCount(out uint subCount) == 0)
                {
                    Guid iidAvl = CoreAudioGuids.IID_IAudioVolumeLevel;
                    for (uint i = 0; i < subCount; i++)
                    {
                        if (hwTopo.GetSubunit(i, out object subObj) != 0 || subObj == null) continue;
                        try
                        {
                            if (subObj is not IPart subPart) continue;
                            subPart.GetName(out string subName);
                            if (subPart.Activate(CoreAudioGuids.CLSCTX_ALL, ref iidAvl, out object avlObj) == 0 &&
                                avlObj is IAudioVolumeLevel avl)
                            {
                                bool keep = false;
                                if (avl.GetLevelRange(0, out float bMin, out float bMax, out float bStep) == 0 &&
                                    bMax > 0.5f && (bMax - bMin) >= 1f)
                                {
                                    bool looksLikeBoost =
                                        (!string.IsNullOrEmpty(subName) &&
                                         (subName.Contains("boost", StringComparison.OrdinalIgnoreCase) ||
                                          subName.Contains("gain", StringComparison.OrdinalIgnoreCase))) ||
                                        bMin >= -0.5f;
                                    if (looksLikeBoost)
                                    {
                                        ch.BoostVol = avl;
                                        ch.BoostMinDb = bMin;
                                        ch.BoostMaxDb = bMax;
                                        ch.BoostStepDb = bStep > 0f ? bStep : 10f;
                                        ch.BoostMode = "topology-boost";
                                        ch.MaxVolume = 200.0;
                                        double span = Math.Max(1.0, bMax - bMin);
                                        ch.BoostStepPct = Math.Clamp(Math.Ceiling((ch.BoostStepDb / span) * 100.0), 2.0, 50.0);
                                        keep = true;
                                    }
                                }
                                if (!keep)
                                {
                                    IAudioVolumeLevel? toRel = avl;
                                    ReleaseCom(ref toRel);
                                }
                                if (keep) break;
                            }
                        }
                        finally
                        {
                            try { Marshal.ReleaseComObject(subObj); } catch { }
                        }
                    }
                }
            }
        }
        catch { }
        finally
        {
            ReleaseCom(ref hwTopo);
            ReleaseCom(ref hwConn);
            ReleaseCom(ref epConn);
            ReleaseCom(ref epTopo);
        }

        if (ch.BoostMode == "none" && ch.MaxDb > 0.5f)
        {
            ch.BoostMode = "endpoint-db";
            ch.MaxVolume = 200.0;
            ch.BoostStepPct = Math.Clamp(Math.Ceiling((ch.IncDb / ch.MaxDb) * 100.0), 2.0, 25.0);
        }
    }

    private static void ReadInputChannelVolumeAndDb(CachedInputChannel ch, out double volumePct, out double totalDb)
    {
        volumePct = 0;
        totalDb = ch.MinDb;
        if (ch.Volume == null) return;

        if (ch.BoostMode == "topology-boost" && ch.BoostVol != null)
        {
            float sc = 0f, epDb = ch.MinDb, bDb = ch.BoostMinDb;
            ch.Volume.GetMasterVolumeLevelScalar(out sc);
            ch.Volume.GetMasterVolumeLevel(out epDb);
            ch.BoostVol.GetLevel(0, out bDb);

            double boostSpan = Math.Max(1.0, ch.BoostMaxDb - ch.BoostMinDb);
            double boostAboveMin = Math.Max(0.0, bDb - ch.BoostMinDb);
            volumePct = (boostAboveMin > 0.1 && sc >= 0.98f)
                ? 100.0 + (boostAboveMin / boostSpan) * 100.0
                : sc * 100.0;
            totalDb = epDb + boostAboveMin;
        }
        else if (ch.BoostMode == "endpoint-db")
        {
            float curDb = 0f;
            ch.Volume.GetMasterVolumeLevel(out curDb);
            totalDb = curDb;
            if (curDb >= -0.05f)
            {
                double maxGain = Math.Max(1.0, ch.MaxDb);
                volumePct = 100.0 + (Math.Max(0.0, curDb) / maxGain) * 100.0;
            }
            else
            {
                double negSpan = Math.Max(1.0, -ch.MinDb);
                double ratio = Math.Clamp(-curDb / negSpan, 0.0, 1.0);
                volumePct = (1.0 - ratio) * 100.0;
            }
        }
        else
        {
            if (ch.Volume.GetMasterVolumeLevelScalar(out float sc) == 0) volumePct = sc * 100.0;
            if (ch.Volume.GetMasterVolumeLevel(out float d) == 0) totalDb = d;
        }

        volumePct = Math.Round(Math.Clamp(volumePct, 0.0, ch.MaxVolume), 1);
        totalDb = Math.Round(totalDb, 1);
    }

    private static void ApplyInputChannelVolume(CachedInputChannel ch, double requestedPct, ref Guid ctx)
    {
        if (ch.Volume == null) return;
        double pct = Math.Clamp(requestedPct, 0.0, ch.MaxVolume);

        if (ch.BoostMode == "topology-boost" && ch.BoostVol != null)
        {
            if (pct <= 100.0)
            {
                ch.BoostVol.SetLevelUniform(ch.BoostMinDb, ref ctx);
                ch.Volume.SetMasterVolumeLevelScalar((float)(pct / 100.0), ref ctx);
            }
            else
            {
                ch.Volume.SetMasterVolumeLevelScalar(1.0f, ref ctx);
                float targetBoost = ch.BoostMinDb + (float)((pct - 100.0) / 100.0) * (ch.BoostMaxDb - ch.BoostMinDb);
                ch.BoostVol.SetLevelUniform(Math.Clamp(targetBoost, ch.BoostMinDb, ch.BoostMaxDb), ref ctx);
            }
        }
        else if (ch.BoostMode == "endpoint-db")
        {
            if (pct <= 100.0)
            {
                double t = Math.Clamp(pct / 100.0, 0.0, 1.0);
                float targetDb = (float)(ch.MinDb * (1.0 - t));
                ch.Volume.SetMasterVolumeLevel(Math.Clamp(targetDb, ch.MinDb, 0f), ref ctx);
            }
            else
            {
                float targetDb = (float)(((pct - 100.0) / 100.0) * ch.MaxDb);
                ch.Volume.SetMasterVolumeLevel(Math.Clamp(targetDb, 0f, ch.MaxDb), ref ctx);
            }
        }
        else
        {
            float scalar = Math.Clamp((float)(pct / 100.0), 0f, 1f);
            ch.Volume.SetMasterVolumeLevelScalar(scalar, ref ctx);
        }
    }

    private void ReleaseAllExtraCaches()
    {
        foreach (var ch in _extraOutCache.Values) ch.Dispose();
        _extraOutCache.Clear();
        foreach (var ch in _extraInCache.Values) ch.Dispose();
        _extraInCache.Clear();
    }

    private void ReleaseCachedOut()
    {
        ReleaseCom(ref _cachedOutMeter);
        ReleaseCom(ref _cachedOutVol);
        ReleaseCom(ref _cachedOutDev);
        _cachedOutId = null;
    }

    private void ReleaseCachedIn()
    {
        ReleaseCom(ref _cachedInBoostVol);
        ReleaseCom(ref _cachedInMeter);
        ReleaseCom(ref _cachedInVol);
        ReleaseCom(ref _cachedInDev);
        _cachedInId = null;
        _cachedInMinDb = -65f;
        _cachedInMaxDb = 0f;
        _cachedInIncDb = 1.5f;
        _cachedInBoostMinDb = 0f;
        _cachedInBoostMaxDb = 0f;
        _cachedInBoostStepDb = 10f;
        _cachedInBoostMode = "none";
        _cachedInMaxVolume = 100.0;
        _cachedInBoostStepPct = 2.0;
    }

    private MasterStateDto ReadMasterState(string? deviceId, string deviceName)
    {
        double vol = 0, db = -65, minDb = -65, maxDb = 0;
        bool muted = false;
        double peak = 0, peakL = 0, peakR = 0;

        if (_cachedOutVol != null)
        {
            if (_cachedOutVol.GetMasterVolumeLevelScalar(out float sc) == 0) vol = Math.Round(sc * 100.0, 1);
            if (_cachedOutVol.GetMasterVolumeLevel(out float d) == 0) db = Math.Round(d, 1);
            if (_cachedOutVol.GetVolumeRange(out float min, out float max, out _) == 0)
            {
                minDb = Math.Round(min, 1);
                maxDb = Math.Round(max, 1);
            }
            if (_cachedOutVol.GetMute(out bool m) == 0) muted = m;
        }

        if (_cachedOutMeter != null && !muted)
        {
            ReadMeterPeaks(_cachedOutMeter, out peak, out peakL, out peakR);
        }

        return new MasterStateDto(
            DeviceId: deviceId,
            DeviceName: deviceName,
            Volume: vol,
            VolumeDb: db,
            MinDb: minDb,
            MaxDb: maxDb,
            Muted: muted,
            Dimmed: _dimmed && _dimmedDeviceId == deviceId,
            PreDimVolume: _dimmed ? Math.Round(_preDimScalar * 100.0, 1) : null,
            Peak: peak,
            PeakL: peakL,
            PeakR: peakR
        );
    }

    private MicStateDto ReadMicState(string? deviceId, string deviceName)
    {
        double vol = 0, db = -65;
        bool muted = false;
        double peak = 0;

        if (_cachedInVol != null)
        {
            ReadMicVolumeAndDb(out vol, out db);
            if (_cachedInVol.GetMute(out bool m) == 0) muted = m;
        }

        if (_cachedInMeter != null && !muted)
        {
            ReadMeterPeaks(_cachedInMeter, out peak, out _, out _);
        }

        double maxDb = _cachedInBoostMode == "topology-boost"
            ? Math.Round(_cachedInMaxDb + (_cachedInBoostMaxDb - _cachedInBoostMinDb), 1)
            : Math.Round(_cachedInMaxDb, 1);

        return new MicStateDto(
            DeviceId: deviceId,
            DeviceName: deviceName,
            Volume: vol,
            VolumeDb: db,
            MinDb: Math.Round(_cachedInMinDb, 1),
            MaxDb: maxDb,
            MaxVolume: _cachedInMaxVolume,
            BoostStepPct: _cachedInBoostStepPct,
            BoostMode: _cachedInBoostMode,
            Muted: muted,
            Peak: peak,
            ProbeActive: _micProbeActive
        );
    }

    private static void ReadMeterPeaks(IAudioMeterInformation meter, out double peak, out double left, out double right)
    {
        peak = left = right = 0;
        if (meter.GetPeakValue(out float p) == 0)
        {
            peak = Math.Clamp(p, 0f, 1f);
        }

        if (meter.GetMeteringChannelCount(out uint ch) == 0 && ch >= 2 && ch <= 32)
        {
            float[] arr = new float[ch];
            if (meter.GetChannelsPeakValues(ch, arr) == 0)
            {
                left = Math.Clamp(arr[0], 0f, 1f);
                right = Math.Clamp(arr[1], 0f, 1f);
                return;
            }
        }

        left = peak;
        right = peak;
    }

    private List<AudioSessionDto> EnumerateAudioSessions(List<AudioDeviceDto> outputs, string? defaultOutId)
    {
        var grouped = new Dictionary<string, SessionGroupAccum>(StringComparer.OrdinalIgnoreCase);
        if (_enumerator == null) return new List<AudioSessionDto>();

        foreach (var outDev in outputs)
        {
            bool isDef = string.Equals(outDev.Id, defaultOutId, StringComparison.OrdinalIgnoreCase);
            IMMDevice? dev = null;
            IAudioSessionManager2? mgr = null;
            IAudioSessionEnumerator? se = null;
            try
            {
                if (_enumerator.GetDevice(outDev.Id, out dev) != 0 || dev == null) continue;
                Guid iidMgr = CoreAudioGuids.IID_IAudioSessionManager2;
                if (dev.Activate(ref iidMgr, CoreAudioGuids.CLSCTX_ALL, IntPtr.Zero, out object mgrObj) != 0 || mgrObj == null) continue;
                mgr = (IAudioSessionManager2)mgrObj;
                if (mgr.GetSessionEnumerator(out se) != 0 || se == null) continue;
                if (se.GetCount(out int count) != 0) continue;

                for (int i = 0; i < count; i++)
                {
                    IAudioSessionControl? ctl = null;
                    try
                    {
                        if (se.GetSession(i, out ctl) != 0 || ctl == null) continue;
                        if (ctl is not IAudioSessionControl2 ctl2) continue;

                        if (ctl2.GetState(out AudioSessionState state) != 0) continue;
                        if (state == AudioSessionState.Expired) continue;

                        string key = BuildSessionGroupKey(ctl2, outDev.Id, out uint pid, out string displayName, out string exeName);
                        bool isSys = ctl2.IsSystemSoundsSession() == 0;

                        // Never list AudioDeck's own internal loopback/multi-output WASAPI streams in the APPS mixer
                        if (!isSys && pid == (uint)Environment.ProcessId) continue;

                        // On non-default devices, only show truly Active (stranded) apps, skip idle System Sounds duplicates
                        if (!isDef && (isSys || state != AudioSessionState.Active)) continue;

                        // Skip dead processes
                        if (!isSys && pid != 0 && !IsProcessAlive(pid)) continue;

                        float vol = 1f;
                        bool muted = false;
                        if (ctl is ISimpleAudioVolume sav)
                        {
                            sav.GetMasterVolume(out vol);
                            sav.GetMute(out muted);
                        }

                        float peak = 0f;
                        if (!muted && ctl is IAudioMeterInformation meter)
                        {
                            meter.GetPeakValue(out peak);
                        }

                        if (!grouped.TryGetValue(key, out var acc))
                        {
                            acc = new SessionGroupAccum
                            {
                                Key = key,
                                Name = displayName,
                                Executable = exeName,
                                IsSystemSounds = isSys,
                                DeviceId = outDev.Id,
                                DeviceName = outDev.ShortName,
                                IsOnDefaultDevice = isDef,
                                Volume = Math.Round(vol * 100.0, 1),
                                Muted = muted,
                                Peak = Math.Clamp(peak, 0f, 1f),
                                IsActive = state == AudioSessionState.Active
                            };
                            if (pid != 0) acc.Pids.Add(pid);
                            grouped[key] = acc;
                        }
                        else
                        {
                            if (pid != 0) acc.Pids.Add(pid);
                            if (peak > acc.Peak) acc.Peak = Math.Clamp(peak, 0f, 1f);
                            if (state == AudioSessionState.Active) acc.IsActive = true;
                            // If any instance is unmuted, reflect unmuted
                            if (!muted) acc.Muted = false;
                        }
                    }
                    finally
                    {
                        ReleaseCom(ref ctl);
                    }
                }
            }
            finally
            {
                ReleaseCom(ref se);
                ReleaseCom(ref mgr);
                ReleaseCom(ref dev);
            }
        }

        return grouped.Values
            .OrderBy(s => s.IsSystemSounds ? 1 : 0)
            .ThenByDescending(s => s.IsActive)
            .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .Select(s => new AudioSessionDto(
                Key: s.Key,
                ProcessId: s.Pids.FirstOrDefault(),
                ProcessIds: s.Pids.ToArray(),
                Name: s.Name,
                Executable: s.Executable,
                Volume: s.Volume,
                Muted: s.Muted,
                Peak: s.Peak,
                State: s.IsActive ? "active" : "inactive",
                IsSystemSounds: s.IsSystemSounds,
                DeviceId: s.DeviceId,
                DeviceName: s.DeviceName,
                IsOnDefaultDevice: s.IsOnDefaultDevice
            ))
            .ToList();
    }

    private Dictionary<string, double> ReadDefaultSessionPeaks(string? defaultOutId)
    {
        var peaks = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (_enumerator == null || string.IsNullOrEmpty(defaultOutId)) return peaks;

        IMMDevice? dev = null;
        IAudioSessionManager2? mgr = null;
        IAudioSessionEnumerator? se = null;
        try
        {
            if (_enumerator.GetDevice(defaultOutId, out dev) != 0 || dev == null) return peaks;
            Guid iidMgr = CoreAudioGuids.IID_IAudioSessionManager2;
            if (dev.Activate(ref iidMgr, CoreAudioGuids.CLSCTX_ALL, IntPtr.Zero, out object mgrObj) != 0 || mgrObj == null) return peaks;
            mgr = (IAudioSessionManager2)mgrObj;
            if (mgr.GetSessionEnumerator(out se) != 0 || se == null) return peaks;
            if (se.GetCount(out int count) != 0) return peaks;

            for (int i = 0; i < count; i++)
            {
                IAudioSessionControl? ctl = null;
                try
                {
                    if (se.GetSession(i, out ctl) != 0 || ctl == null) continue;
                    if (ctl is not IAudioSessionControl2 ctl2) continue;
                    if (ctl2.GetState(out AudioSessionState st) != 0 || st == AudioSessionState.Expired) continue;

                    string key = BuildSessionGroupKey(ctl2, defaultOutId, out _, out _, out _);
                    bool muted = false;
                    if (ctl is ISimpleAudioVolume sav) sav.GetMute(out muted);

                    double peak = 0;
                    if (!muted && ctl is IAudioMeterInformation meter && meter.GetPeakValue(out float p) == 0)
                    {
                        peak = Math.Clamp(p, 0f, 1f);
                    }

                    if (!peaks.TryGetValue(key, out double existing) || peak > existing)
                    {
                        peaks[key] = peak;
                    }
                }
                finally
                {
                    ReleaseCom(ref ctl);
                }
            }
        }
        finally
        {
            ReleaseCom(ref se);
            ReleaseCom(ref mgr);
            ReleaseCom(ref dev);
        }

        return peaks;
    }

    private HashSet<uint> CollectActiveSessionPids()
    {
        var pids = new HashSet<uint>();
        if (_enumerator == null) return pids;

        foreach (var flow in new[] { EDataFlow.eRender, EDataFlow.eCapture })
        {
            var devices = EnumerateDevices(flow);
            foreach (var d in devices)
            {
                IMMDevice? dev = null;
                IAudioSessionManager2? mgr = null;
                IAudioSessionEnumerator? se = null;
                try
                {
                    if (_enumerator.GetDevice(d.Id, out dev) != 0 || dev == null) continue;
                    Guid iidMgr = CoreAudioGuids.IID_IAudioSessionManager2;
                    if (dev.Activate(ref iidMgr, CoreAudioGuids.CLSCTX_ALL, IntPtr.Zero, out object mgrObj) != 0 || mgrObj == null) continue;
                    mgr = (IAudioSessionManager2)mgrObj;
                    if (mgr.GetSessionEnumerator(out se) != 0 || se == null) continue;
                    if (se.GetCount(out int count) != 0) continue;

                    for (int i = 0; i < count; i++)
                    {
                        IAudioSessionControl? ctl = null;
                        try
                        {
                            if (se.GetSession(i, out ctl) != 0 || ctl == null) continue;
                            if (ctl is IAudioSessionControl2 ctl2 &&
                                ctl2.IsSystemSoundsSession() != 0 &&
                                ctl2.GetProcessId(out uint pid) == 0 &&
                                pid != 0 &&
                                pid != (uint)Environment.ProcessId)
                            {
                                pids.Add(pid);
                            }
                        }
                        finally
                        {
                            ReleaseCom(ref ctl);
                        }
                    }
                }
                finally
                {
                    ReleaseCom(ref se);
                    ReleaseCom(ref mgr);
                    ReleaseCom(ref dev);
                }
            }
        }

        return pids;
    }

    private string BuildSessionGroupKey(
        IAudioSessionControl2 ctl2,
        string deviceId,
        out uint pid,
        out string displayName,
        out string exeName)
    {
        pid = 0;
        if (ctl2.IsSystemSoundsSession() == 0)
        {
            displayName = "System Sounds";
            exeName = "system";
            return $"system|{deviceId}";
        }

        ctl2.GetProcessId(out pid);
        (displayName, exeName) = ResolveProcessName(pid, ctl2);
        string normExe = string.IsNullOrWhiteSpace(exeName) ? $"pid-{pid}" : exeName.ToLowerInvariant();
        return $"{normExe}|{deviceId}";
    }

    private (string DisplayName, string ExeName) ResolveProcessName(uint pid, IAudioSessionControl2 ctl2)
    {
        long now = Environment.TickCount64;
        if (pid != 0 && _procNameCache.TryGetValue(pid, out var cached) && now - cached.SeenTick < 15_000)
        {
            return (cached.Name, cached.Exe);
        }

        string exe = string.Empty;
        string name = string.Empty;

        if (pid != 0)
        {
            try
            {
                using var p = Process.GetProcessById((int)pid);
                exe = p.ProcessName;
                if (KnownAppNames.TryGetValue(exe, out string? friendly))
                {
                    name = friendly;
                }
                else
                {
                    try
                    {
                        string? desc = p.MainModule?.FileVersionInfo?.FileDescription;
                        if (!string.IsNullOrWhiteSpace(desc) && desc.Length <= 40)
                        {
                            name = desc.Trim();
                        }
                    }
                    catch { }
                }

                if (string.IsNullOrWhiteSpace(name))
                {
                    name = char.ToUpperInvariant(exe[0]) + exe[1..];
                }
            }
            catch
            {
                exe = $"pid-{pid}";
            }
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            if (ctl2.GetDisplayName(out string dn) == 0 && !string.IsNullOrWhiteSpace(dn) && !dn.StartsWith("@"))
            {
                name = dn.Trim();
            }
            else
            {
                name = $"Audio App ({pid})";
            }
        }

        if (pid != 0)
        {
            _procNameCache[pid] = (name, exe, now);
            if (_procNameCache.Count > 256)
            {
                _procNameCache.Clear();
            }
        }

        return (name, exe);
    }

    private static bool IsProcessAlive(uint pid)
    {
        try
        {
            using var p = Process.GetProcessById((int)pid);
            return !p.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private void UpdateTopologyFingerprint(
        List<AudioDeviceDto> outputs,
        List<AudioDeviceDto> inputs,
        List<AudioSessionDto> sessions)
    {
        string fp = string.Join(";",
            outputs.Select(o => $"{o.Id}:{(o.IsDefaultConsole ? 1 : 0)}{(o.IsDefaultCommunications ? 1 : 0)}"))
            + "|" +
            string.Join(";",
            inputs.Select(i => $"{i.Id}:{(i.IsDefaultConsole ? 1 : 0)}{(i.IsDefaultCommunications ? 1 : 0)}"))
            + "|" +
            string.Join(";",
            sessions.Select(s => $"{s.Key}:{s.State}:{s.Volume}:{s.Muted}"));

        if (!string.Equals(fp, _lastTopologyFingerprint, StringComparison.Ordinal))
        {
            _lastTopologyFingerprint = fp;
            BumpStateVersion();
        }
    }

    private void BumpStateVersion() => Interlocked.Increment(ref _stateVersion);

    // =========================================================================
    // Persistence
    // =========================================================================

    private void LoadPersistence()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                var loaded = JsonSerializer.Deserialize<PersistedSettings>(File.ReadAllText(_settingsPath), JsonOpts);
                if (loaded != null) _settings = loaded;
            }
            else
            {
                SaveSettings();
            }
        }
        catch
        {
            _settings = new PersistedSettings { SyncAllApps = true };
        }

        try
        {
            if (File.Exists(_presetsPath))
            {
                var loaded = JsonSerializer.Deserialize<List<PresetDto>>(File.ReadAllText(_presetsPath), JsonOpts);
                if (loaded != null) _presets = loaded;
            }
            else
            {
                SavePresets();
            }
        }
        catch
        {
            _presets = new List<PresetDto>();
        }
    }

    private void SaveSettings()
    {
        File.WriteAllText(_settingsPath, JsonSerializer.Serialize(_settings, JsonOpts));
    }

    private void SavePresets()
    {
        File.WriteAllText(_presetsPath, JsonSerializer.Serialize(_presets, JsonOpts));
    }

    private static void ReleaseCom<T>(ref T? obj) where T : class
    {
        if (obj != null)
        {
            try { Marshal.ReleaseComObject(obj); } catch { }
            obj = null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _queue.CompleteAdding();
        _comThread.Join(1500);
        _queue.Dispose();
        _ready.Dispose();
    }

    private sealed class CachedOutputChannel : IDisposable
    {
        public IMMDevice? Device;
        public IAudioEndpointVolume? Volume;
        public IAudioMeterInformation? Meter;

        public void Dispose()
        {
            ReleaseCom(ref Meter);
            ReleaseCom(ref Volume);
            ReleaseCom(ref Device);
        }
    }

    private sealed class CachedInputChannel : IDisposable
    {
        public IMMDevice? Device;
        public IAudioEndpointVolume? Volume;
        public IAudioMeterInformation? Meter;
        public IAudioVolumeLevel? BoostVol;
        public float MinDb = -65f;
        public float MaxDb;
        public float IncDb = 1.5f;
        public float BoostMinDb;
        public float BoostMaxDb;
        public float BoostStepDb = 10f;
        public string BoostMode = "none";
        public double MaxVolume = 100.0;
        public double BoostStepPct = 2.0;

        public void Dispose()
        {
            ReleaseCom(ref BoostVol);
            ReleaseCom(ref Meter);
            ReleaseCom(ref Volume);
            ReleaseCom(ref Device);
        }
    }

    private sealed class SessionGroupAccum
    {
        public string Key { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Executable { get; set; } = string.Empty;
        public bool IsSystemSounds { get; set; }
        public string DeviceId { get; set; } = string.Empty;
        public string DeviceName { get; set; } = string.Empty;
        public bool IsOnDefaultDevice { get; set; }
        public double Volume { get; set; }
        public bool Muted { get; set; }
        public double Peak { get; set; }
        public bool IsActive { get; set; }
        public HashSet<uint> Pids { get; } = new();
    }
}
