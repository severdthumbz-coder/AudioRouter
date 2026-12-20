using System.Text.Json;

namespace AudioRouter.Models;

/// <summary>One numbered build (version.json), newest first in changelog.json.</summary>
public sealed class ChangelogBuild
{
    public string Version { get; set; } = "";
    public string Date { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>True when the entry was reconstructed after the fact rather than recorded at build time.</summary>
    public bool Inferred { get; set; }
    public List<ChangelogRevision> Revisions { get; set; } = new();

    public bool IsCurrent => Version == AppInfo.Version;
}

/// <summary>A set of changes made within one build number.</summary>
public sealed class ChangelogRevision
{
    public string Name { get; set; } = "";
    public string Summary { get; set; } = "";
    public bool Inferred { get; set; }
    public List<string> Features { get; set; } = new();
}

/// <summary>Build history for the About tab, read from the embedded changelog.json.</summary>
public static class Changelog
{
    private const string ResourceName = "AudioRouter.changelog.json";

    private sealed class Root { public List<ChangelogBuild> Builds { get; set; } = new(); }

    public static IReadOnlyList<ChangelogBuild> Load()
    {
        try
        {
            using var s = typeof(Changelog).Assembly.GetManifestResourceStream(ResourceName);
            if (s == null) return Array.Empty<ChangelogBuild>();
            var root = JsonSerializer.Deserialize<Root>(s, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });
            return root?.Builds ?? new List<ChangelogBuild>();
        }
        catch { return Array.Empty<ChangelogBuild>(); }   // a broken changelog must never stop the app
    }
}
