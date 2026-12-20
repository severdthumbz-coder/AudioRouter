using System.Diagnostics;
using AudioRouter.Models;

namespace AudioRouter.Core.Routing;

public sealed record CommonApp(string Name, string Path);

public static class AppLauncher
{
    /// <summary>Starts the profile's exe. Routing is applied afterwards by the rule matcher as soon as it opens an audio session.</summary>
    public static Process? Launch(AppProfile p)
    {
        if (string.IsNullOrWhiteSpace(p.ExePath) || !File.Exists(p.ExePath))
            throw new FileNotFoundException("Executable not found.", p.ExePath);

        var psi = new ProcessStartInfo
        {
            FileName = p.ExePath,
            Arguments = p.Arguments ?? "",
            WorkingDirectory = Path.GetDirectoryName(p.ExePath) ?? "",
            UseShellExecute = true
        };
        return Process.Start(psi);
    }

    /// <summary>A short list of commonly useful installed apps found in standard locations.</summary>
    public static IEnumerable<CommonApp> CommonApps()
    {
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        var candidates = new (string, string)[]
        {
            ("Microsoft Edge",  Path.Combine(pf86, @"Microsoft\Edge\Application\msedge.exe")),
            ("Google Chrome",   Path.Combine(pf, @"Google\Chrome\Application\chrome.exe")),
            ("Google Chrome",   Path.Combine(pf86, @"Google\Chrome\Application\chrome.exe")),
            ("Firefox",         Path.Combine(pf, @"Mozilla Firefox\firefox.exe")),
            ("Brave",           Path.Combine(pf, @"BraveSoftware\Brave-Browser\Application\brave.exe")),
            ("VLC",             Path.Combine(pf, @"VideoLAN\VLC\vlc.exe")),
            ("Spotify",         Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Spotify\Spotify.exe")),
            ("Discord",         Path.Combine(local, @"Discord\Update.exe")),
            ("Windows Media Player", Path.Combine(pf86, @"Windows Media Player\wmplayer.exe")),
        };
        return candidates.Where(c => File.Exists(c.Item2)).Select(c => new CommonApp(c.Item1, c.Item2));
    }
}
