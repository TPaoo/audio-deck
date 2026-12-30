using System.Runtime.InteropServices;

namespace AudioDeck.Audio;

/// <summary>
/// Direct raw-vtable WinRT interop for Windows.Media.Internal.AudioPolicyConfig
/// (IAudioPolicyConfigFactory). Works cleanly on .NET 8/10 without CsWinRT or
/// deprecated ComInterfaceType.InterfaceIsIInspectable marshaling.
/// Supports both Windows 10 21H2 / Windows 11 (ab3d4648-...) and downlevel Win10 (2a59116d-...).
/// Strictly uses documented/standard Windows Core Audio policy interfaces; never touches ASIO/USB drivers.
/// </summary>
internal sealed unsafe class AudioPolicyConfigBridge : IDisposable
{
    private const string RuntimeClassName = "Windows.Media.Internal.AudioPolicyConfig";

    private static readonly Guid IID_Variant21H2 = new("ab3d4648-e242-459f-b02f-541c70306324");
    private static readonly Guid IID_VariantDownlevel = new("2a59116d-6c4f-45e0-a74f-707e3fef9258");

    // VTable slots on IInspectable + 19 preceding methods:
    // 0..2: IUnknown (QI, AddRef, Release)
    // 3..5: IInspectable (GetIids, GetRuntimeClassName, GetTrustLevel)
    // 6..24: 19 internal methods before SetPersistedDefaultAudioEndpoint
    private const int Slot_SetPersistedDefaultAudioEndpoint = 25;
    private const int Slot_GetPersistedDefaultAudioEndpoint = 26;
    private const int Slot_ClearAllPersistedApplicationDefaultEndpoints = 27;

    private IntPtr _factoryPtr = IntPtr.Zero;
    private bool _disposed;

    public bool IsAvailable => _factoryPtr != IntPtr.Zero;
    public string Variant { get; private set; } = "Unavailable";

    public AudioPolicyConfigBridge()
    {
        TryInitialize();
    }

    private void TryInitialize()
    {
        int hrClass = WindowsCreateString(RuntimeClassName, (uint)RuntimeClassName.Length, out IntPtr hClass);
        if (hrClass != 0 || hClass == IntPtr.Zero)
        {
            Variant = $"HStringFailed(0x{hrClass:X8})";
            return;
        }

        try
        {
            Guid iid21H2 = IID_Variant21H2;
            int hr = RoGetActivationFactory(hClass, ref iid21H2, out IntPtr ptr);
            if (hr == 0 && ptr != IntPtr.Zero)
            {
                _factoryPtr = ptr;
                Variant = "Win11/21H2";
                return;
            }

            Guid iidDown = IID_VariantDownlevel;
            hr = RoGetActivationFactory(hClass, ref iidDown, out ptr);
            if (hr == 0 && ptr != IntPtr.Zero)
            {
                _factoryPtr = ptr;
                Variant = "Win10/Downlevel";
                return;
            }

            Variant = $"Unavailable(0x{hr:X8})";
        }
        finally
        {
            WindowsDeleteString(hClass);
        }
    }

    /// <summary>
    /// Clears ALL persisted per-application default audio endpoints in Windows AudioPolicyConfig
    /// so every app that follows Windows routing immediately snaps to the system default device.
    /// </summary>
    public int ClearAllPersistedApplicationDefaultEndpoints()
    {
        if (_factoryPtr == IntPtr.Zero) return unchecked((int)0x80004001); // E_NOTIMPL

        void** vtable = *(void***)_factoryPtr;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, int>)vtable[Slot_ClearAllPersistedApplicationDefaultEndpoints];
        return fn(_factoryPtr);
    }

    /// <summary>
    /// Resets a specific process ID's persisted default endpoint back to Windows System Default
    /// by passing an empty HSTRING (IntPtr.Zero).
    /// </summary>
    public int ResetProcessDefaultEndpoint(uint processId, EDataFlow flow, ERole role)
    {
        if (_factoryPtr == IntPtr.Zero) return unchecked((int)0x80004001);

        void** vtable = *(void***)_factoryPtr;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, int, int, IntPtr, int>)vtable[Slot_SetPersistedDefaultAudioEndpoint];
        return fn(_factoryPtr, processId, (int)flow, (int)role, IntPtr.Zero);
    }

    /// <summary>
    /// Reads the persisted default endpoint HSTRING for a given process ID (empty if following system default).
    /// </summary>
    public (int hr, string? deviceId) GetPersistedDefaultAudioEndpoint(uint processId, EDataFlow flow, ERole role)
    {
        if (_factoryPtr == IntPtr.Zero) return (unchecked((int)0x80004001), null);

        void** vtable = *(void***)_factoryPtr;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, int, int, IntPtr*, int>)vtable[Slot_GetPersistedDefaultAudioEndpoint];
        IntPtr hResult = IntPtr.Zero;
        int hr = fn(_factoryPtr, processId, (int)flow, (int)role, &hResult);
        if (hr != 0)
        {
            return (hr, null);
        }

        if (hResult == IntPtr.Zero)
        {
            return (0, string.Empty);
        }

        try
        {
            IntPtr rawBuf = WindowsGetStringRawBuffer(hResult, out uint len);
            string value = rawBuf != IntPtr.Zero && len > 0
                ? Marshal.PtrToStringUni(rawBuf, (int)len) ?? string.Empty
                : string.Empty;
            return (0, value);
        }
        finally
        {
            WindowsDeleteString(hResult);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_factoryPtr != IntPtr.Zero)
        {
            Marshal.Release(_factoryPtr);
            _factoryPtr = IntPtr.Zero;
        }
    }

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    [DllImport("combase.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int WindowsCreateString(string sourceString, uint length, out IntPtr hstring);

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern IntPtr WindowsGetStringRawBuffer(IntPtr hstring, out uint length);
}
