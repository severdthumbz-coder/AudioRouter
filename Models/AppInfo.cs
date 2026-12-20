using System.Reflection;

namespace AudioRouter.Models;

/// <summary>Version stamped by build.ps1 (-p:Version=major.minor.patch.build, from version.json).</summary>
public static class AppInfo
{
    public static string Version { get; } =
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(4) ?? "1.0.0.0";

    /// <summary>GitHub repository used for the update check (owner/name).</summary>
    public const string Repo = "severdthumbz-coder/AudioRouter";

    /// <summary>e.g. "AudioRouter v1.0.0.1"</summary>
    public static string Title => $"AudioRouter v{Version}";
}
