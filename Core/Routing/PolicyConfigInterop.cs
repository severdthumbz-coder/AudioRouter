using System.Runtime.InteropServices;

namespace AudioRouter.Core.Routing;

/// <summary>
/// COM interop for the UNDOCUMENTED but long-stable <c>IPolicyConfig</c> (system-wide default endpoint switching)
/// - the same interface the Windows Sound control panel uses.
/// </summary>
[ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPolicyConfig
{
    [PreserveSig] int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string deviceName, IntPtr ppFormat);
    [PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string deviceName, [MarshalAs(UnmanagedType.Bool)] bool bDefault, IntPtr ppFormat);
    [PreserveSig] int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string deviceName);
    [PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string deviceName, IntPtr endpointFormat, IntPtr mixFormat);
    [PreserveSig] int GetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string deviceName, [MarshalAs(UnmanagedType.Bool)] bool bDefault, IntPtr defaultPeriod, IntPtr minimumPeriod);
    [PreserveSig] int SetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string deviceName, IntPtr period);
    [PreserveSig] int GetShareMode([MarshalAs(UnmanagedType.LPWStr)] string deviceName, IntPtr mode);
    [PreserveSig] int SetShareMode([MarshalAs(UnmanagedType.LPWStr)] string deviceName, IntPtr mode);
    [PreserveSig] int GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string deviceName, [MarshalAs(UnmanagedType.Bool)] bool bFx, IntPtr key, IntPtr value);
    [PreserveSig] int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string deviceName, [MarshalAs(UnmanagedType.Bool)] bool bFx, IntPtr key, IntPtr value);
    [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string deviceName, int role);
    [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string deviceName, [MarshalAs(UnmanagedType.Bool)] bool visible);
}

/// <summary>Switches the Windows default playback device for all three roles.</summary>
public sealed class SystemDefaultSwitcher
{
    private static readonly Guid CLSID_PolicyConfigClient = new("870af99c-171d-4f9e-af0d-e63df40c2bc9");
    private readonly IPolicyConfig? _policy;

    public bool Available => _policy != null;

    public SystemDefaultSwitcher()
    {
        try
        {
            var t = Type.GetTypeFromCLSID(CLSID_PolicyConfigClient);
            if (t != null) _policy = (IPolicyConfig?)Activator.CreateInstance(t);
        }
        catch { _policy = null; }
    }

    /// <summary>role: 0 = Console, 1 = Multimedia, 2 = Communications.</summary>
    public bool SetDefault(string deviceId, int role)
    {
        if (_policy == null || string.IsNullOrEmpty(deviceId)) return false;
        try { return _policy.SetDefaultEndpoint(deviceId, role) >= 0; }
        catch { return false; }
    }

    /// <summary>
    /// False for an output that hasn't been the default yet, or not since it was last connected (Bluetooth). Windows
    /// accepts such a device for a single app but keeps playing that app on the default output. It records
    /// "Level:0/1" under the device when it becomes the default. Unknown counts as true.
    /// </summary>
    public static bool HasBeenDefault(string deviceId)
    {
        try
        {
            string guid = deviceId[(deviceId.LastIndexOf('.') + 1)..];
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render\" + guid);
            return key == null || (key.GetValue("Level:0") != null && key.GetValue("Level:1") != null);
        }
        catch { return true; }
    }

    /// <summary>Makes a device the default for a moment and switches straight back, so Windows will honour it per app.</summary>
    public bool Introduce(string deviceId, Func<int, string> currentDefault)
    {
        bool ok = true;
        for (int role = 0; role < 2; role++)   // console and multimedia, the two roles apps are routed with
        {
            string original = currentDefault(role);
            if (original.Length == 0 || original == deviceId) continue;
            try { ok &= SetDefault(deviceId, role); }
            finally { ok &= SetDefault(original, role) || SetDefault(original, role); }
        }
        return ok;
    }

    public bool SetDefaultAllRoles(string deviceId)
    {
        bool ok = true;
        for (int r = 0; r < 3; r++) ok &= SetDefault(deviceId, r);
        return ok;
    }
}
