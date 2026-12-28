using System.Runtime.InteropServices;

namespace AudioRouter.Core.Routing;

/*
 * Per-application output routing.
 *
 * This is the engine behind Settings > Sound > Volume mixer > "Output device" per app. It is exposed through the
 * hidden WinRT activation factory "Windows.Media.Internal.AudioPolicyConfig" (IAudioPolicyConfigFactory). It is
 * undocumented, so the vtable layout differs by Windows build:
 *    - Windows 10 21H2 / Windows 11 / current builds : IID ab3d4648-e242-459f-b02f-541c70306324 (19 leading methods)
 *    - Older Windows 10 (1803 .. 21H1)               : IID 2a59116d-6c4f-45e0-a74f-707e3fef9258 (17 leading methods)
 * .NET (Core) has no built-in WinRT/HSTRING marshalling, so HSTRINGs are marshalled by hand and the interface is
 * declared as IUnknown with the three IInspectable methods spelled out.
 */

[ComImport, Guid("ab3d4648-e242-459f-b02f-541c70306324"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioPolicyConfigFactoryNew
{
    // IInspectable
    [PreserveSig] int GetIids(out uint count, out IntPtr iids);
    [PreserveSig] int GetRuntimeClassName(out IntPtr className);
    [PreserveSig] int GetTrustLevel(out int level);
    // 19 methods we never call, but whose vtable slots we must skip
    [PreserveSig] int M00(); [PreserveSig] int M01(); [PreserveSig] int M02(); [PreserveSig] int M03();
    [PreserveSig] int M04(); [PreserveSig] int M05(); [PreserveSig] int M06(); [PreserveSig] int M07();
    [PreserveSig] int M08(); [PreserveSig] int M09(); [PreserveSig] int M10(); [PreserveSig] int M11();
    [PreserveSig] int M12(); [PreserveSig] int M13(); [PreserveSig] int M14(); [PreserveSig] int M15();
    [PreserveSig] int M16(); [PreserveSig] int M17(); [PreserveSig] int M18();
    [PreserveSig] int SetPersistedDefaultAudioEndpoint(uint processId, int flow, int role, IntPtr hstrDeviceId);
    [PreserveSig] int GetPersistedDefaultAudioEndpoint(uint processId, int flow, int role, out IntPtr hstrDeviceId);
    [PreserveSig] int ClearAllPersistedApplicationDefaultEndpoints();
}

[ComImport, Guid("2a59116d-6c4f-45e0-a74f-707e3fef9258"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioPolicyConfigFactoryLegacy
{
    [PreserveSig] int GetIids(out uint count, out IntPtr iids);
    [PreserveSig] int GetRuntimeClassName(out IntPtr className);
    [PreserveSig] int GetTrustLevel(out int level);
    [PreserveSig] int M00(); [PreserveSig] int M01(); [PreserveSig] int M02(); [PreserveSig] int M03();
    [PreserveSig] int M04(); [PreserveSig] int M05(); [PreserveSig] int M06(); [PreserveSig] int M07();
    [PreserveSig] int M08(); [PreserveSig] int M09(); [PreserveSig] int M10(); [PreserveSig] int M11();
    [PreserveSig] int M12(); [PreserveSig] int M13(); [PreserveSig] int M14(); [PreserveSig] int M15();
    [PreserveSig] int M16();
    [PreserveSig] int SetPersistedDefaultAudioEndpoint(uint processId, int flow, int role, IntPtr hstrDeviceId);
    [PreserveSig] int GetPersistedDefaultAudioEndpoint(uint processId, int flow, int role, out IntPtr hstrDeviceId);
    [PreserveSig] int ClearAllPersistedApplicationDefaultEndpoints();
}

public sealed class PerAppRouting
{
    private const string ClassId = "Windows.Media.Internal.AudioPolicyConfig";
    private const string Prefix = @"\\?\SWD#MMDEVAPI#";
    private const string Suffix = "#{e6327cad-dcec-4949-ae8a-991e976a79d2}";   // DEVINTERFACE_AUDIO_RENDER
    private const int Render = 0;

    [DllImport("combase.dll")] private static extern int RoGetActivationFactory(IntPtr classId, ref Guid iid, out IntPtr factory);
    [DllImport("combase.dll", CharSet = CharSet.Unicode)] private static extern int WindowsCreateString(string src, int length, out IntPtr hstring);
    [DllImport("combase.dll")] private static extern int WindowsDeleteString(IntPtr hstring);
    [DllImport("combase.dll")] private static extern IntPtr WindowsGetStringRawBuffer(IntPtr hstring, out uint length);

    private delegate int SetFn(uint pid, int flow, int role, IntPtr h);
    private delegate int GetFn(uint pid, int flow, int role, out IntPtr h);

    private delegate int ClearFn();

    private SetFn? _set;
    private GetFn? _get;
    private ClearFn? _clear;
    private object? _keepAlive;

    public bool Available => _set != null && _get != null;
    public string Variant { get; private set; } = "unavailable";

    public PerAppRouting()
    {
        TryBind(typeof(IAudioPolicyConfigFactoryNew).GUID, "21H2+/Windows 11", obj =>
        {
            var f = (IAudioPolicyConfigFactoryNew)obj;
            _set = f.SetPersistedDefaultAudioEndpoint; _get = f.GetPersistedDefaultAudioEndpoint;
            _clear = f.ClearAllPersistedApplicationDefaultEndpoints;
        });
        if (!Available)
            TryBind(typeof(IAudioPolicyConfigFactoryLegacy).GUID, "Windows 10 1803-21H1", obj =>
            {
                var f = (IAudioPolicyConfigFactoryLegacy)obj;
                _set = f.SetPersistedDefaultAudioEndpoint; _get = f.GetPersistedDefaultAudioEndpoint;
                _clear = f.ClearAllPersistedApplicationDefaultEndpoints;
            });
    }

    private void TryBind(Guid iid, string label, Action<object> bind)
    {
        IntPtr hClass = IntPtr.Zero, factory = IntPtr.Zero;
        try
        {
            if (WindowsCreateString(ClassId, ClassId.Length, out hClass) < 0) return;
            if (RoGetActivationFactory(hClass, ref iid, out factory) < 0 || factory == IntPtr.Zero) return;
            object obj = Marshal.GetObjectForIUnknown(factory);
            bind(obj);
            _keepAlive = obj;
            Variant = label;
        }
        catch { _set = null; _get = null; _clear = null; }
        finally
        {
            if (factory != IntPtr.Zero) Marshal.Release(factory);
            if (hClass != IntPtr.Zero) WindowsDeleteString(hClass);
        }
    }

    // ---- id formats ------------------------------------------------------------------------------

    public static string ToPersistedId(string mmDeviceId) =>
        string.IsNullOrEmpty(mmDeviceId) ? "" : Prefix + FromPersistedId(mmDeviceId) + Suffix;   // tolerate ids saved with the suffix still on (1.0.0.8 and earlier)

    public static string FromPersistedId(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        if (s.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) s = s[Prefix.Length..];
        if (s.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase)) s = s[..^Suffix.Length];
        return s;
    }

    // ---- API ---------------------------------------------------------------------------------------

    /// <summary>Returns the MMDevice id this process is pinned to, "" when it follows the default, null if unsupported/failed.</summary>
    public string? Get(uint pid)
    {
        if (_get == null) return null;
        IntPtr h = IntPtr.Zero;
        try
        {
            if (_get(pid, Render, 1 /*eMultimedia*/, out h) < 0) return null;
            if (h == IntPtr.Zero) return "";
            IntPtr buf = WindowsGetStringRawBuffer(h, out uint len);
            return FromPersistedId(Marshal.PtrToStringUni(buf, (int)len) ?? "");
        }
        catch { return null; }
        finally { if (h != IntPtr.Zero) WindowsDeleteString(h); }
    }

    /// <summary>Pins <paramref name="pid"/> to a device. Pass "" to clear the override (follow the default).</summary>
    public bool Set(uint pid, string mmDeviceId)
    {
        LastError = 0;
        if (_set == null) { LastError = unchecked((int)0x80004001); return false; }   // E_NOTIMPL
        string persisted = ToPersistedId(mmDeviceId);
        IntPtr h = IntPtr.Zero;
        try
        {
            if (persisted.Length > 0)
            {
                int hrs = WindowsCreateString(persisted, persisted.Length, out h);
                if (hrs < 0) { LastError = hrs; return false; }
            }
            // The Windows mixer writes eConsole and eMultimedia; communications is left alone on purpose.
            int hr1 = _set(pid, Render, 0, h);
            int hr2 = _set(pid, Render, 1, h);
            if (hr1 < 0) LastError = hr1; else if (hr2 < 0) LastError = hr2;
            return hr1 >= 0 && hr2 >= 0;
        }
        catch (Exception ex) { LastError = ex.HResult; return false; }
        finally { if (h != IntPtr.Zero) WindowsDeleteString(h); }
    }

    /// <summary>HRESULT of the last failed <see cref="Set"/> (0 after a success).</summary>
    public int LastError { get; private set; }

    /// <summary>Removes every app's device override, running or not (same as Windows' "reset all apps" button).</summary>
    public bool ClearAll()
    {
        if (_clear == null) return false;
        try { return _clear() >= 0; }
        catch { return false; }
    }
}
