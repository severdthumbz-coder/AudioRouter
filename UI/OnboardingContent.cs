using AudioRouter.UI.ViewModels;
using OnboardingKit;

namespace AudioRouter.UI;

/// <summary>AudioRouter's guided tour and legend for the Onboarding kit (Onboarding/ folder).</summary>
public static class OnboardingContent
{
    // Tab indexes come from MainViewModel.Tab* (keep them in sync with MainWindow.xaml).
    public static readonly TourStep[] TourSteps =
    {
        new("Welcome to AudioRouter",
            "A one-minute tour of where everything is. Press \u2192 or Enter for next, \u2190 to go back, Esc to skip."),
        new("Devices and microphones",
            "Every output with live meters, volume, left/right balance, a test sound and \"Set default\". The Microphones tab does the same for recording devices.",
            TabIndex: MainViewModel.TabDevices),
        new("Apps",
            "Each app playing audio gets a row. Pick a device to send just that app there; AudioRouter remembers it for next time. If an app keeps playing on the old device, pause and play it; the status bar tells you when that's needed.",
            TabIndex: MainViewModel.TabApps),
        new("Mirror",
            "Plays one device on several outputs at once. Tick the extra devices, then press \"Start / update mirror\"; a delay per device keeps them in sync.",
            TabIndex: MainViewModel.TabMirror),
        new("Surround",
            "Turns several separate speakers into one surround setup, even from stereo. Pick a device for each position, then press \"Start / update surround\".",
            TabIndex: MainViewModel.TabSurround),
        new("Channel test",
            "Check every speaker: play Left, Right, Center or any mix of channels together, or one by one to confirm each speaker is in the right place.",
            TabIndex: MainViewModel.TabChannel),
        new("Profiles",
            "Save an app with its output device, then press Launch to start it there. If the app is already running, Launch moves it.",
            TabIndex: MainViewModel.TabProfiles),
        new("Scenes",
            "Save your whole setup (default devices, app devices, mirrors) and switch with one click, from the tray, or with a hotkey.",
            TabIndex: MainViewModel.TabScenes),
        new("Browser",
            "Windows groups browser tabs into one row per browser. Install the companion extension from this tab for per-tab mute and routing.",
            TabIndex: MainViewModel.TabBrowser),
        new("Settings",
            "Start with Windows, update checks and global hotkeys live here. \"Clear all app device overrides\" sends every app back to the default output, and Export / Import moves your settings to another PC. You can also turn off these onboarding helpers.",
            TabIndex: MainViewModel.TabSettings),
        new("Tray icon",
            "Left-click the AudioRouter icon by the clock for a quick panel with mute, output devices and scenes. Double-click it to open this window."),
        new("You're all set",
            "Hover any \u24D8 for details, and use \u2754 in the toolbar for what the colours mean. \"Reset all to default\" or \"Exit & restore\" always puts your audio back. Replay this tour from Settings or the About tab.",
            TabIndex: MainViewModel.TabAbout),
    };

    // Swatches use the dark theme's colours; the light theme uses deeper shades of the same hues.
    public static readonly LegendItem[] LegendItems =
    {
        new("", "Lit dot and meter: producing sound right now", Swatch: "#38C8F2"),
        new("", "Dim dot: the app has an audio session but is silent", Swatch: "#3A4570"),
        new("", "Orange buttons put things back: Reset all to default, Exit & restore", Swatch: "#FF7A59"),
        new("", "Violet: Mirror... (send an app's device to more outputs) and \"inferred\" history on the About tab", Swatch: "#A56BFF"),
        new("\u24D8", "Hover for a short explanation of that tab or section"),
    };
}
