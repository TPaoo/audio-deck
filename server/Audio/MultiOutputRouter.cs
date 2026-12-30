using System.Runtime.InteropServices;

namespace AudioDeck.Audio;

/// <summary>
/// Clones audio from the active primary render endpoint (via WASAPI Shared Loopback)
/// to one or more secondary render endpoints simultaneously with automatic Windows
/// sample-rate/channel conversion (AUTOCONVERTPCM) and clock-drift protection.
/// </summary>
internal sealed class MultiOutputRouter : IDisposable
{
    private readonly object _sync = new();
    private string? _primaryId;
    private string[] _secondaryIds = Array.Empty<string>();
    private CancellationTokenSource? _cts;
    private Thread? _thread;
    private volatile HashSet<string> _activeTargets = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public HashSet<string> GetActiveTargetIds() => new(_activeTargets, StringComparer.OrdinalIgnoreCase);

    public void UpdateRouting(string? primaryDeviceId, IReadOnlyCollection<string> secondaryDeviceIds)
    {
        lock (_sync)
        {
            if (_disposed) return;

            string[] normalized = secondaryDeviceIds
                .Where(id => !string.IsNullOrWhiteSpace(id) &&
                             !string.Equals(id, primaryDeviceId, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            bool samePrimary = string.Equals(_primaryId, primaryDeviceId, StringComparison.OrdinalIgnoreCase);
            bool sameSecondaries = _secondaryIds.SequenceEqual(normalized, StringComparer.OrdinalIgnoreCase);

            if (samePrimary && sameSecondaries)
            {
                // If routing is expected to run and thread is still alive, keep running
                if (normalized.Length == 0 || (_thread != null && _thread.IsAlive))
                    return;
            }

            StopLocked();

            _primaryId = primaryDeviceId;
            _secondaryIds = normalized;

            if (string.IsNullOrWhiteSpace(_primaryId) || _secondaryIds.Length == 0)
            {
                _activeTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                return;
            }

            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            string capturedPrimary = _primaryId;
            string[] capturedTargets = _secondaryIds.ToArray();

            _thread = new Thread(() => RunLoop(capturedPrimary, capturedTargets, token))
            {
                Name = "AudioDeck-MultiOut-Router",
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal
            };
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
        }
    }

    private void StopLocked()
    {
        if (_cts != null)
        {
            try { _cts.Cancel(); } catch { }
        }
        if (_thread != null && _thread.IsAlive)
        {
            _thread.Join(1000);
        }
        _cts?.Dispose();
        _cts = null;
        _thread = null;
        _activeTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    private unsafe void RunLoop(string primaryId, string[] targetIds, CancellationToken ct)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? primaryDev = null;
        IAudioClient? capClient = null;
        IAudioCaptureClient? capService = null;
        IAudioEndpointVolume? primaryVol = null;
        IntPtr mixFmtPtr = IntPtr.Zero;
        var targets = new List<RenderTarget>();

        try
        {
            var enumType = Type.GetTypeFromCLSID(CoreAudioGuids.CLSID_MMDeviceEnumerator);
            if (enumType == null) return;
            enumerator = (IMMDeviceEnumerator?)Activator.CreateInstance(enumType);
            if (enumerator == null) return;

            if (enumerator.GetDevice(primaryId, out primaryDev) != 0 || primaryDev == null) return;

            Guid iidAudioClient = CoreAudioGuids.IID_IAudioClient;
            if (primaryDev.Activate(ref iidAudioClient, CoreAudioGuids.CLSCTX_ALL, IntPtr.Zero, out object capObj) != 0 || capObj == null)
                return;
            capClient = (IAudioClient)capObj;

            if (capClient.GetMixFormat(out mixFmtPtr) != 0 || mixFmtPtr == IntPtr.Zero)
                return;

            var wf = Marshal.PtrToStructure<WaveFormatEx>(mixFmtPtr);
            int channels = Math.Max(1, (int)wf.nChannels);
            int blockAlign = Math.Max(1, (int)wf.nBlockAlign);
            int sampleRate = Math.Max(8000, (int)wf.nSamplesPerSec);
            bool isFloat32 = wf.wBitsPerSample == 32 &&
                (wf.wFormatTag == CoreAudioGuids.WAVE_FORMAT_IEEE_FLOAT ||
                 (wf.wFormatTag == CoreAudioGuids.WAVE_FORMAT_EXTENSIBLE &&
                  wf.cbSize >= 22 &&
                  Marshal.PtrToStructure<WaveFormatExtensible>(mixFmtPtr).SubFormat == CoreAudioGuids.KSDATAFORMAT_SUBTYPE_IEEE_FLOAT));

            // 40ms loopback capture buffer
            const long capBufferDuration = 400_000;
            int hrCapInit = capClient.Initialize(
                AudioClientShareMode.Shared,
                CoreAudioGuids.AUDCLNT_STREAMFLAGS_LOOPBACK,
                capBufferDuration,
                0,
                mixFmtPtr,
                IntPtr.Zero);
            if (hrCapInit != 0) return;

            Guid iidCap = CoreAudioGuids.IID_IAudioCaptureClient;
            if (capClient.GetService(ref iidCap, out object capSvcObj) != 0 || capSvcObj == null)
                return;
            capService = (IAudioCaptureClient)capSvcObj;

            // Check whether primary uses hardware volume or software volume
            bool primaryHasHwVol = true;
            Guid iidEpVol = CoreAudioGuids.IID_IAudioEndpointVolume;
            if (primaryDev.Activate(ref iidEpVol, CoreAudioGuids.CLSCTX_ALL, IntPtr.Zero, out object volObj) == 0 && volObj != null)
            {
                primaryVol = (IAudioEndpointVolume)volObj;
                if (primaryVol.QueryHardwareSupport(out uint hwMask) == 0)
                {
                    primaryHasHwVol = (hwMask & CoreAudioGuids.ENDPOINT_HARDWARE_SUPPORT_VOLUME) != 0;
                }
            }

            // Initialize each secondary render target with Windows AUTOCONVERTPCM
            const long renderBufferDuration = 800_000; // 80ms buffer
            uint maxHealthyPadding = (uint)(sampleRate * 0.055); // 55ms drift ceiling

            foreach (string tid in targetIds)
            {
                if (ct.IsCancellationRequested) break;
                var rt = TryOpenRenderTarget(enumerator, tid, mixFmtPtr, renderBufferDuration, maxHealthyPadding);
                if (rt != null)
                {
                    targets.Add(rt);
                }
            }

            if (targets.Count == 0) return;

            UpdateActiveSnapshot(targets);

            if (capClient.Start() != 0) return;
            foreach (var t in targets)
            {
                t.Client.Start();
            }

            float[] scratch = Array.Empty<float>();
            var waitHandle = ct.WaitHandle;
            long lastVolCheckTick = 0;
            float cachedCompGain = 1.0f;

            while (!ct.IsCancellationRequested && targets.Count > 0)
            {
                int hrNext = capService.GetNextPacketSize(out uint packetFrames);
                if (hrNext != 0) break;

                if (packetFrames == 0)
                {
                    waitHandle.WaitOne(4);
                    continue;
                }

                // Refresh primary software-volume compensation at ~20Hz
                if (!primaryHasHwVol && isFloat32 && primaryVol != null)
                {
                    long nowTick = Environment.TickCount64;
                    if (nowTick - lastVolCheckTick >= 50)
                    {
                        lastVolCheckTick = nowTick;
                        float g = 1.0f;
                        if (primaryVol.GetMute(out bool pMuted) == 0 && !pMuted &&
                            primaryVol.GetMasterVolumeLevel(out float pDb) == 0 &&
                            pDb < -0.5f && pDb > -24f)
                        {
                            g = Math.Clamp((float)Math.Pow(10.0, -pDb / 20.0), 1.0f, 8.0f);
                        }
                        cachedCompGain = g;
                    }
                }

                while (packetFrames > 0 && !ct.IsCancellationRequested && targets.Count > 0)
                {
                    int hrGet = capService.GetBuffer(out IntPtr srcPtr, out uint numFrames, out uint flags, out _, out _);
                    if (hrGet != 0) break;

                    try
                    {
                        bool silent = (flags & CoreAudioGuids.AUDCLNT_BUFFERFLAGS_SILENT) != 0 || srcPtr == IntPtr.Zero;
                        if (!silent && numFrames > 0)
                        {
                            bool applyGain = isFloat32 && cachedCompGain > 1.01f;
                            int totalSamples = checked((int)numFrames * channels);
                            int totalBytes = checked((int)numFrames * blockAlign);

                            if (applyGain)
                            {
                                if (scratch.Length < totalSamples)
                                {
                                    scratch = new float[totalSamples];
                                }
                                float* srcFloat = (float*)srcPtr;
                                float g = cachedCompGain;
                                for (int s = 0; s < totalSamples; s++)
                                {
                                    float v = srcFloat[s] * g;
                                    if (v > 1.0f) v = 1.0f;
                                    else if (v < -1.0f) v = -1.0f;
                                    scratch[s] = v;
                                }
                            }

                            for (int i = targets.Count - 1; i >= 0; i--)
                            {
                                var t = targets[i];
                                if (!WriteToTarget(t, srcPtr, scratch, applyGain, numFrames, channels, blockAlign, totalBytes))
                                {
                                    t.Dispose();
                                    targets.RemoveAt(i);
                                    UpdateActiveSnapshot(targets);
                                }
                            }
                        }
                    }
                    finally
                    {
                        capService.ReleaseBuffer(numFrames);
                    }

                    if (capService.GetNextPacketSize(out packetFrames) != 0)
                    {
                        packetFrames = 0;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[MultiOutputRouter] Loop ended: {ex.Message}");
        }
        finally
        {
            foreach (var t in targets)
            {
                t.Dispose();
            }
            targets.Clear();
            _activeTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (capClient != null)
            {
                try { capClient.Stop(); } catch { }
            }
            if (mixFmtPtr != IntPtr.Zero)
            {
                NativeOle.CoTaskMemFree(mixFmtPtr);
            }
            ReleaseCom(ref primaryVol);
            ReleaseCom(ref capService);
            ReleaseCom(ref capClient);
            ReleaseCom(ref primaryDev);
            ReleaseCom(ref enumerator);
        }
    }

    private static unsafe bool WriteToTarget(
        RenderTarget target,
        IntPtr srcPtr,
        float[] gainScratch,
        bool useScratch,
        uint numFrames,
        int channels,
        int blockAlign,
        int totalBytes)
    {
        if (target.Client.GetCurrentPadding(out uint padding) != 0)
            return false;

        // Clock-drift protection: if target queue builds beyond 55ms, drop this packet
        if (padding > target.MaxHealthyPadding)
            return true;

        uint available = target.BufferFrames > padding ? target.BufferFrames - padding : 0;
        uint toWrite = Math.Min(numFrames, available);
        if (toWrite == 0) return true;

        if (target.RenderClient.GetBuffer(toWrite, out IntPtr dstPtr) != 0 || dstPtr == IntPtr.Zero)
            return false;

        try
        {
            if (useScratch)
            {
                int samplesToCopy = checked((int)toWrite * channels);
                Marshal.Copy(gainScratch, 0, dstPtr, samplesToCopy);
            }
            else
            {
                long bytesToCopy = Math.Min((long)toWrite * blockAlign, totalBytes);
                Buffer.MemoryCopy((void*)srcPtr, (void*)dstPtr, bytesToCopy, bytesToCopy);
            }
        }
        finally
        {
            target.RenderClient.ReleaseBuffer(toWrite, 0);
        }

        return true;
    }

    private static RenderTarget? TryOpenRenderTarget(
        IMMDeviceEnumerator enumerator,
        string deviceId,
        IntPtr formatPtr,
        long bufferDuration100ns,
        uint maxHealthyPadding)
    {
        IMMDevice? dev = null;
        IAudioClient? client = null;
        IAudioRenderClient? render = null;

        try
        {
            if (enumerator.GetDevice(deviceId, out dev) != 0 || dev == null)
                return null;

            Guid iidClient = CoreAudioGuids.IID_IAudioClient;
            if (dev.Activate(ref iidClient, CoreAudioGuids.CLSCTX_ALL, IntPtr.Zero, out object clientObj) != 0 || clientObj == null)
                return null;
            client = (IAudioClient)clientObj;

            uint flags = CoreAudioGuids.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | CoreAudioGuids.AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
            int hr = client.Initialize(
                AudioClientShareMode.Shared,
                flags,
                bufferDuration100ns,
                0,
                formatPtr,
                IntPtr.Zero);
            if (hr != 0)
                return null;

            if (client.GetBufferSize(out uint bufFrames) != 0 || bufFrames == 0)
                return null;

            Guid iidRender = CoreAudioGuids.IID_IAudioRenderClient;
            if (client.GetService(ref iidRender, out object renderObj) != 0 || renderObj == null)
                return null;
            render = (IAudioRenderClient)renderObj;

            var target = new RenderTarget(deviceId, dev, client, render, bufFrames, Math.Min(maxHealthyPadding, bufFrames * 3 / 4));
            dev = null;
            client = null;
            render = null;
            return target;
        }
        catch
        {
            return null;
        }
        finally
        {
            ReleaseCom(ref render);
            ReleaseCom(ref client);
            ReleaseCom(ref dev);
        }
    }

    private void UpdateActiveSnapshot(List<RenderTarget> targets)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in targets) set.Add(t.DeviceId);
        _activeTargets = set;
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
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            StopLocked();
        }
    }

    private sealed class RenderTarget : IDisposable
    {
        public string DeviceId { get; }
        public IMMDevice Device;
        public IAudioClient Client;
        public IAudioRenderClient RenderClient;
        public uint BufferFrames { get; }
        public uint MaxHealthyPadding { get; }

        public RenderTarget(
            string deviceId,
            IMMDevice device,
            IAudioClient client,
            IAudioRenderClient renderClient,
            uint bufferFrames,
            uint maxHealthyPadding)
        {
            DeviceId = deviceId;
            Device = device;
            Client = client;
            RenderClient = renderClient;
            BufferFrames = bufferFrames;
            MaxHealthyPadding = maxHealthyPadding;
        }

        public void Dispose()
        {
            try { Client?.Stop(); } catch { }
            ReleaseCom(ref RenderClient!);
            ReleaseCom(ref Client!);
            ReleaseCom(ref Device!);
        }
    }
}
