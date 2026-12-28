using System.ComponentModel;
using System.Windows.Threading;
using AudioRouter.Core.AudioEngine;
using AudioRouter.Core.BrowserBridge;
using AudioRouter.Core.Routing;
using AudioRouter.Models;

namespace AudioRouter.UI.ViewModels;

/// <summary>App launch profiles: start an exe and route it when it opens audio.</summary>
public sealed partial class MainViewModel
{
    // ---- launcher ------------------------------------------------------------------------------------

    private string ResolveProfileTarget(AppProfile p) => ResolveDevice(p.TargetDeviceId, p.TargetDeviceName);

    private void LaunchProfile(AppProfile? p)
    {
        if (p == null) return;
        if (string.IsNullOrWhiteSpace(p.ExePath) || !File.Exists(p.ExePath))
        {
            StatusText = string.IsNullOrWhiteSpace(p.ExePath)
                ? $"{p.Name}: choose a program first (Browse...)."
                : $"{p.Name}: the program wasn't found at {p.ExePath}. It may have been moved or uninstalled.";
            return;
        }
        string target = ResolveProfileTarget(p);
        p.TargetDeviceName = NameOfDevice(target);
        var extras = p.ExtraDeviceIds.Where(id => DeviceList.Any(d => d.Id == id)).ToList();
        Routing.AddRule(new RoutingRule(p.ExePath, target, extras, p.AlsoMirror, p.BufferMs));

        // If the app is already producing audio, apply immediately.
        var running = Sessions.Where(x => ProcessUtil.SamePath(x.ExePath, p.ExePath)).ToList();
        foreach (var s in running) Routing.UnmarkRuleRouted(s.Pid);
        foreach (var s in running) ApplyRule(s, Routing.MatchRule(p.ExePath)!);

        AppLauncher.Launch(p);
        if (running.Count == 0) StatusText = $"Launched {p.Name}; it will be routed to {NameOfDevice(target)} when it opens an audio session.";
        SaveNow();
    }

    private void RebuildProfileExtras()
    {
        ProfileExtras.Clear();
        if (SelectedProfile == null) return;
        foreach (var d in DeviceList)
        {
            var x = new ProfileExtra { Id = d.Id, Name = d.Name };
            x.SetSilently(SelectedProfile.ExtraDeviceIds.Contains(d.Id));
            x.Toggled += e =>
            {
                if (SelectedProfile == null) return;
                SelectedProfile.ExtraDeviceIds.RemoveAll(i => i == e.Id);
                if (e.IsChecked) SelectedProfile.ExtraDeviceIds.Add(e.Id);
                ScheduleSave();
            };
            ProfileExtras.Add(x);
        }
    }

    private void HookProfile(AppProfile p) => p.PropertyChanged += (_, _) => ScheduleSave();
}
