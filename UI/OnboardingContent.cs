using OnboardingKit;

namespace AudioRouter.UI;

/// <summary>AudioRouter's guided tour and legend for the Onboarding kit (Onboarding/ folder).</summary>
public static class OnboardingContent
{
    // Tab indexes in MainWindow.xaml: 0 Devices, 1 Applications, 2 Mirror / Multi-Out,
    // 3 App Profiles / Launch, 4 Browser tabs, 5 About.
    public static readonly TourStep[] TourSteps =
    {
        new("Welcome to AudioRouter",
            "A one-minute tour of where everything is. Press \u2192 or Enter for next, \u2190 to go back, Esc to skip."),
        new("Devices",
            "Every output on this PC, with live meters, volume, mute, a test sound and \"Set default\". Master mute in the toolbar mutes the Windows default output.",
            TabIndex: 0),
        new("Applications",
            "Each app that is playing audio gets a row. Pick a device in its list to send just that app there; some apps need a pause and play before they move.",
            TabIndex: 1),
        new("Mirror / Multi-Out",
            "Play one device on several outputs at once. Choose a source, tick the extra devices, then press Start. A smaller buffer means tighter sync but more risk of dropouts.",
            TabIndex: 2),
        new("App Profiles / Launch",
            "Save an app with its output device (and optional extra devices). Launch it from here and its audio is routed automatically as soon as it starts.",
            TabIndex: 3),
        new("Browser tabs",
            "Windows groups browser tabs into one row per browser. Install the companion extension from this tab for per-tab mute and routing.",
            TabIndex: 4),
        new("About & help",
            "Version, build history and this tour's Replay button live here. You can also turn off the onboarding helpers (this tour, the \u24D8 hints and the \u2754 legend) on this tab.",
            TabIndex: 5),
        new("You're all set",
            "Hover any \u24D8 for details, and use \u2754 in the toolbar for what the colours mean. \"Reset all to default\" or \"Exit & restore\" always puts your audio back. Replay this tour any time from the About tab."),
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
