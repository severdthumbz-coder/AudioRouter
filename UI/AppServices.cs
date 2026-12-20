using System.Net.Http;
using System.Text.Json;
using AudioRouter.Models;
using Microsoft.Win32;

namespace AudioRouter.UI;

/// <summary>"Start with Windows": a per-user Run entry (no admin rights) that starts the portable exe hidden in the tray.</summary>
public static class StartupService
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "AudioRouter";

    public static bool IsEnabled
    {
        get
        {
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(RunKey);
                return k?.GetValue(Name) is string v && v.Contains(Environment.ProcessPath ?? "\\0", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }
    }

    public static bool Set(bool enabled)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            if (enabled) k.SetValue(Name, $"\"{Environment.ProcessPath}\" --tray");
            else k.DeleteValue(Name, false);
            return true;
        }
        catch { return false; }
    }
}

/// <summary>Compares this build with the newest GitHub Release of <see cref="AppInfo.Repo"/>.</summary>
public static class UpdateChecker
{
    public sealed record Result(bool Ok, bool Newer, string Latest, string Url, string Message);

    public static async Task<Result> CheckAsync()
    {
        string page = $"https://github.com/{AppInfo.Repo}/releases";
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("AudioRouter-update-check");
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            using var resp = await http.GetAsync($"https://api.github.com/repos/{AppInfo.Repo}/releases/latest");
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return new(true, false, "", page, "No releases published yet.");
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            string tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "";
            string url = doc.RootElement.TryGetProperty("html_url", out var u) ? u.GetString() ?? page : page;
            string latest = tag.TrimStart('v', 'V');
            bool newer = Version.TryParse(latest, out var lv) && Version.TryParse(AppInfo.Version, out var cv) && lv > cv;
            return new(true, newer, latest, url,
                newer ? $"Version {latest} is available (you have {AppInfo.Version})." : $"You're up to date ({AppInfo.Version}).");
        }
        catch (Exception ex) { return new(false, false, "", page, "Couldn't check for updates: " + ex.Message); }
    }
}
