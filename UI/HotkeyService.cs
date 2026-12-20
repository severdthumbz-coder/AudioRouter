using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;

namespace AudioRouter.UI;

/// <summary>System-wide hotkeys (RegisterHotKey) that work while AudioRouter is hidden in the tray.</summary>
public sealed class HotkeyService : IDisposable
{
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_ALT = 1, MOD_CONTROL = 2, MOD_SHIFT = 4, MOD_WIN = 8, MOD_NOREPEAT = 0x4000;

    private readonly HwndSource _source;
    private readonly Dictionary<int, string> _ids = new();
    private int _next = 0x5A00;

    /// <summary>Raised on the UI thread with the action name that was registered.</summary>
    public event Action<string>? Pressed;

    public HotkeyService(IntPtr hwnd)
    {
        _source = HwndSource.FromHwnd(hwnd);
        _source.AddHook(Hook);
    }

    /// <summary>Replaces all hotkeys. Returns a message for each one that could not be registered.</summary>
    public IReadOnlyList<string> Apply(IEnumerable<(string Action, string Gesture)> keys)
    {
        Clear();
        var problems = new List<string>();
        foreach (var (action, gesture) in keys)
        {
            if (string.IsNullOrWhiteSpace(gesture)) continue;
            if (!TryParse(gesture, out uint mods, out uint vk)) { problems.Add($"\"{gesture}\" isn't a valid shortcut"); continue; }
            int id = _next++;
            if (RegisterHotKey(_source.Handle, id, mods | MOD_NOREPEAT, vk)) _ids[id] = action;
            else problems.Add($"{gesture} is already used by another app");
        }
        return problems;
    }

    public void Clear()
    {
        foreach (var id in _ids.Keys) UnregisterHotKey(_source.Handle, id);
        _ids.Clear();
    }

    /// <summary>"Ctrl+Alt+M" style text. Needs at least one of Ctrl/Alt/Win (Shift alone is too easy to hit).</summary>
    public static bool TryParse(string text, out uint mods, out uint vk)
    {
        mods = 0; vk = 0;
        Key key = Key.None;
        foreach (var raw in text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            switch (raw.ToLowerInvariant())
            {
                case "ctrl": case "control": mods |= MOD_CONTROL; break;
                case "alt": mods |= MOD_ALT; break;
                case "shift": mods |= MOD_SHIFT; break;
                case "win": case "windows": mods |= MOD_WIN; break;
                default:
                    var name = raw.Length == 1 && char.IsDigit(raw[0]) ? "D" + raw : raw;
                    if (!Enum.TryParse(name, true, out key)) return false;
                    break;
            }
        }
        if (key == Key.None || (mods & (MOD_CONTROL | MOD_ALT | MOD_WIN)) == 0) return false;
        vk = (uint)KeyInterop.VirtualKeyFromKey(key);
        return vk != 0;
    }

    /// <summary>Text for a key press in a shortcut box, e.g. "Ctrl+Alt+M"; null while only modifiers are down.</summary>
    public static string? Describe(ModifierKeys mods, Key key)
    {
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift
            or Key.LWin or Key.RWin or Key.System or Key.None) return null;
        var parts = new List<string>();
        if (mods.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (mods.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (mods.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (mods.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        string k = key >= Key.D0 && key <= Key.D9 ? ((int)(key - Key.D0)).ToString() : key.ToString();
        parts.Add(k);
        return string.Join("+", parts);
    }

    private IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && _ids.TryGetValue(wParam.ToInt32(), out var action))
        {
            handled = true;
            Pressed?.Invoke(action);
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        Clear();
        try { _source.RemoveHook(Hook); } catch { }
    }
}

/// <summary>A TextBox that records the shortcut you press (Ctrl+Alt+M) instead of typing text. Backspace/Delete clears it.</summary>
public sealed class HotkeyBox : System.Windows.Controls.TextBox
{
    public HotkeyBox()
    {
        IsReadOnly = true;
        IsReadOnlyCaretVisible = false;
        ToolTip = "Click, then press the shortcut (Backspace clears it)";
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        e.Handled = true;
        if (key is Key.Back or Key.Delete && Keyboard.Modifiers == ModifierKeys.None) { SetText(""); return; }
        if (key == Key.Tab) { e.Handled = false; return; }
        var text = HotkeyService.Describe(Keyboard.Modifiers, key);
        if (text != null) SetText(text);
    }

    private void SetText(string t)
    {
        Text = t;
        GetBindingExpression(TextProperty)?.UpdateSource();
    }
}
