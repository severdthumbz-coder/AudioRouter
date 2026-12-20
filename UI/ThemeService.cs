using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using Wpf.Ui.Appearance;

namespace AudioRouter.UI;

/// <summary>
/// Dark / Light / System theming using the app icon's palette (navy glass, cyan, violet, coral).
/// WPF-UI supplies the control templates; we override its brush keys at Application level, which wins over
/// its merged dictionaries and lets us swap palettes at runtime without touching XAML.
/// </summary>
public static class ThemeService
{
    public static readonly string[] Modes = { "Dark", "Light", "System" };

    public static string Mode { get; private set; } = "Dark";
    public static bool IsDark { get; private set; } = true;
    public static event Action? Changed;

    private static bool _hooked;

    // Icon palette
    private const string Cyan = "#38C8F2", Violet = "#A56BFF", Coral = "#FF7A59";

    public static void Apply(string? mode)
    {
        Mode = Modes.Contains(mode) ? mode! : "Dark";
        IsDark = Mode switch { "Light" => false, "System" => !SystemUsesLightApps(), _ => true };

        try
        {
            ApplicationThemeManager.Apply(IsDark ? ApplicationTheme.Dark : ApplicationTheme.Light,
                                          Wpf.Ui.Controls.WindowBackdropType.None, false);
        }
        catch { /* palette below still applies */ }

        var r = Application.Current.Resources;
        void B(string key, string hex) { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); b.Freeze(); r[key] = b; }

        if (IsDark)
        {
            B("ApplicationBackgroundBrush", "#131A2B");
            B("CardBackgroundFillColorDefaultBrush", "#1D2640");
            B("CardStrokeColorDefaultBrush", "#323E66");
            B("ControlFillColorDefaultBrush", "#28345A");
            B("ControlFillColorSecondaryBrush", "#323F68");
            B("ControlFillColorTertiaryBrush", "#243051");
            B("ControlStrokeColorDefaultBrush", "#3B4876");
            B("TextFillColorPrimaryBrush", "#EAF0FF");
            B("TextFillColorSecondaryBrush", "#A7B4D6");
            B("AccentFillColorDefaultBrush", Cyan);
            B("AccentFillColorSecondaryBrush", "#5AD3F6");
            B("AccentFillColorTertiaryBrush", "#2AA6CC");
            B("TextOnAccentFillColorPrimaryBrush", "#0A1222");
            B("AR.Orange", Coral);
            B("AR.Violet", Violet);
            B("AR.MeterBrush", Cyan);
            B("AR.MeterTrack", "#2B365C");
            B("AR.DotOff", "#3A4570");
            // Onboarding kit (tour card, legend, hints)
            B("OnbSurfaceBrush", "#1D2640");
            B("OnbForegroundBrush", "#EAF0FF");
            B("OnbMutedBrush", "#A7B4D6");
            B("OnbBorderBrush", "#323E66");
            B("OnbAccentBrush", Cyan);
            B("OnbOnAccentBrush", "#0A1222");
            B("OnbScrimBrush", "#B0000000");
        }
        else
        {
            B("ApplicationBackgroundBrush", "#EDF1F9");
            B("CardBackgroundFillColorDefaultBrush", "#FFFFFF");
            B("CardStrokeColorDefaultBrush", "#CED6EA");
            B("ControlFillColorDefaultBrush", "#E6EBF6");
            B("ControlFillColorSecondaryBrush", "#DCE3F2");
            B("ControlFillColorTertiaryBrush", "#D0D9EC");
            B("ControlStrokeColorDefaultBrush", "#C3CCE3");
            B("TextFillColorPrimaryBrush", "#151B2E");
            B("TextFillColorSecondaryBrush", "#566083");
            B("AccentFillColorDefaultBrush", "#0F8DB5");
            B("AccentFillColorSecondaryBrush", "#0B7899");
            B("AccentFillColorTertiaryBrush", "#0A6A87");
            B("TextOnAccentFillColorPrimaryBrush", "#FFFFFF");
            B("AR.Orange", "#E2512A");
            B("AR.Violet", "#7C3FE0");
            B("AR.MeterBrush", "#0F8DB5");
            B("AR.MeterTrack", "#D3DAEC");
            B("AR.DotOff", "#BCC5DD");
            B("OnbSurfaceBrush", "#FFFFFF");
            B("OnbForegroundBrush", "#151B2E");
            B("OnbMutedBrush", "#566083");
            B("OnbBorderBrush", "#CED6EA");
            B("OnbAccentBrush", "#0F8DB5");
            B("OnbOnAccentBrush", "#FFFFFF");
            B("OnbScrimBrush", "#80101828");
        }
        // keep every accent-consuming WPF-UI control in sync
        r["SystemAccentColorPrimaryBrush"] = r["AccentFillColorDefaultBrush"];
        r["SystemAccentColorSecondaryBrush"] = r["AccentFillColorSecondaryBrush"];
        r["SystemAccentColorTertiaryBrush"] = r["AccentFillColorTertiaryBrush"];
        r["AR.LiveBrush"] = r["AR.MeterBrush"];

        if (!_hooked)
        {
            _hooked = true;
            SystemEvents.UserPreferenceChanged += (_, e) =>
            {
                if (Mode == "System" && e.Category == UserPreferenceCategory.General)
                    Application.Current.Dispatcher.InvokeAsync(() => Apply("System"));
            };
        }

        foreach (Window w in Application.Current.Windows) ApplyTitleBar(w);
        Changed?.Invoke();
    }

    private static bool SystemUsesLightApps()
    {
        try
        {
            return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                                     "AppsUseLightTheme", 1) is int v && v != 0;
        }
        catch { return false; }
    }

    // ---- native title bar (dark mode + caption colour on Windows 11; harmless elsewhere) ------------------

    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    [StructLayout(LayoutKind.Sequential)] private struct WtaOptions { public uint Flags; public uint Mask; }
    [DllImport("uxtheme.dll")] private static extern int SetWindowThemeAttribute(IntPtr hwnd, int attr, ref WtaOptions o, uint size);
    private const int WTA_NONCLIENT = 1;
    private const uint WTNCA_NODRAWCAPTION = 1, WTNCA_NODRAWICON = 2, WTNCA_NOSYSMENU = 4;

    public static void ApplyTitleBar(Window w)
    {
        var hwnd = new WindowInteropHelper(w).Handle;
        if (hwnd == IntPtr.Zero) return;
        int dark = IsDark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));                       // immersive dark mode
        int caption = IsDark ? 0x2B1A13 : 0xF9F1ED;                                    // COLORREF 0x00BBGGRR of the background
        DwmSetWindowAttribute(hwnd, 35, ref caption, sizeof(int));                    // caption colour (Win11)
        int text = IsDark ? 0xFFF0EA : 0x2E1B15;
        DwmSetWindowAttribute(hwnd, 36, ref text, sizeof(int));                       // caption text colour (Win11)

        // WPF-UI's theme/backdrop code can switch off the native caption text and icon (WTNCA_NODRAWCAPTION);
        // switch them back on so the title bar shows "AudioRouter v<version>".
        try
        {
            var o = new WtaOptions { Flags = 0, Mask = WTNCA_NODRAWCAPTION | WTNCA_NODRAWICON | WTNCA_NOSYSMENU };
            SetWindowThemeAttribute(hwnd, WTA_NONCLIENT, ref o, (uint)Marshal.SizeOf<WtaOptions>());
        }
        catch { }
        if (w.Title != Models.AppInfo.Title && w is Views.MainWindow) w.Title = Models.AppInfo.Title;
    }
}
