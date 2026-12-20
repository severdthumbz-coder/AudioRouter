# AudioRouter (portable, .NET 8 / WPF)

Granular Windows audio control: master + per-device mute/volume/balance, microphones, per-app output routing
(remembered per app), multi-device mirroring with per-device delay, multi-device surround, scenes, global hotkeys,
app launch profiles, channel tests, browser-tab control, and guaranteed restore on exit.

## Build / publish (Windows 10/11, .NET 8 SDK)

```powershell
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish
```

Output: `publish\AudioRouter.exe` plus the `publish\BrowserExtension\` folder. Keep them together.
`config.json`, `routing-restore.json` and `crash.log` are written next to the exe (never %AppData%). No admin rights needed.
Do not enable trimming (COM interop + WPF binding use reflection). Optional switch: `--tray` starts hidden.

## Project layout

```
Core/AudioEngine   DeviceService (enumerate, vol/mute, hot-plug), SessionService (IAudioSessionManager2 + meters),
                   LoopbackMirror (capture-and-forward), TestPlayer + ChimeProvider, OutputChain, ProcessUtil
Core/Routing       PolicyConfigInterop (IPolicyConfig: system default), PerAppRouting (IAudioPolicyConfigFactory),
                   RoutingManager (originals, journal, launch rules, ResetAll), AppLauncher
Core/BrowserBridge BrowserBridgeServer (loopback WebSocket), MediaSessionReader (SMTC)
Models             DeviceItem, SessionItem, AppConfig/AppProfile, BrowserModels
UI/Views           MainWindow.xaml(.cs)      UI/ViewModels MainViewModel, RelayCommand      UI/TrayService
BrowserExtension   MV3 extension (background, offscreen, popup, options)
Onboarding         Onboarding kit: guided tour, hint markers, legend (tour text in UI/OnboardingContent.cs)
```

NuGet: `NAudio` 2.2.1, `WPF-UI` 3.0.5 (dark Fluent theme through its resource dictionaries only).
Tray icon uses WinForms `NotifyIcon` (`UseWindowsForms`), nothing else from WinForms.

## How the hard parts work

* **Per-app routing**: hidden WinRT factory `Windows.Media.Internal.AudioPolicyConfig` (`IAudioPolicyConfigFactory`,
  `Set/GetPersistedDefaultAudioEndpoint`) - the same mechanism as Settings > Volume mixer. Undocumented, so the vtable
  layout depends on the Windows build: IID `ab3d4648-...` (Win10 21H2 / Win11) first, then `2a59116d-...` (older Win10).
  .NET 8 has no HSTRING marshalling, so HSTRINGs go through `combase.dll` by hand and the interface is declared as
  IUnknown with the three IInspectable slots spelled out. If neither binds, the UI says so and the rest keeps working.
* **System default switching**: `IPolicyConfig.SetDefaultEndpoint` (all three roles).
* **Multi-device output**: Core Audio gives a stream one endpoint, so a source endpoint is captured with WASAPI loopback
  and replayed into extra endpoints (resampled/channel-mapped to each mix format). The buffer selector (20/50/100/200 ms)
  sets target latency; backlog beyond ~3x is dropped to bound drift. Loopback is per DEVICE: to mirror one app, route that
  app to a spare device/virtual cable and mirror that device. Feedback loops (a device that is both source and target) are refused.
* **Restore**: originals of every default and every per-app endpoint are recorded before the first change, restored on
  Exit & Restore, tray exit, "Reset all", logoff, `DispatcherUnhandledException`, `AppDomain.UnhandledException`
  and `ProcessExit`. A `routing-restore.json` journal is replayed at next start if the process was killed hard.
  Mute/volume changes are NOT auto-reverted (they are deliberate user actions).
* **Browser tabs**: Windows only shows per-process sessions, so tabs often share one row. Tab titles come from SMTC and,
  precisely, from the extension. Extension: `chrome.tabs` reports audible tabs; mute is `tabs.update({muted})`;
  routing = `tabCapture` -> offscreen document -> `<audio>.setSinkId()`. Chrome requires the user to click the extension
  on the tab once to capture it, and device names appear only after "Grant device names" in Options.
  The WebSocket (127.0.0.1 only) accepts only `chrome-extension://` origins that present the token from the app.

## Extension setup

`edge://extensions` or `chrome://extensions` > Developer mode > Load unpacked > the `BrowserExtension` folder.
Open its Options, paste the token shown on the app's Browser tab, Save.

## Known limits

* Undocumented APIs can change between Windows builds. Elevated apps cannot be re-routed from a non-elevated AudioRouter.
* Some apps only honour a new endpoint after they re-open their audio stream (pause/play).
* Mirror latency is about the buffer size plus device latency (Bluetooth adds its own delay).
