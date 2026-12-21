using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace AudioRouter.UI;

/// <summary>System tray icon with quick actions.</summary>
public sealed class TrayService : IDisposable
{
    private readonly NotifyIcon _icon;
    private readonly ToolStripMenuItem _muteItem;
    private readonly ToolStripMenuItem _outputsItem = new("Output device");
    private readonly ToolStripMenuItem _scenesItem = new("Scenes");
    private bool _dark = true;

    /// <summary>Lists for the "Output device" and "Scenes" submenus, rebuilt each time the menu opens.</summary>
    public Func<IEnumerable<(string Id, string Name, bool Current)>>? Outputs { get; set; }
    public Action<string>? SelectOutput { get; set; }
    public Func<IEnumerable<(string Name, bool Active)>>? Scenes { get; set; }
    public Action<string>? SelectScene { get; set; }
    /// <summary>Left click: the quick panel (output, scene, mute). Double click opens the main window.</summary>
    public Action? QuickPanel { get; set; }

    public TrayService(Func<bool> isMuted, Action toggleMute, Action show, Action resetDefaults, Action exitAndRestore)
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add(new ToolStripMenuItem(Models.AppInfo.Title) { Enabled = false });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Show Window", null, (_, _) => show());
        _muteItem = new ToolStripMenuItem("Mute System") { CheckOnClick = false };
        _muteItem.Click += (_, _) => toggleMute();
        menu.Items.Add(_muteItem);
        menu.Items.Add(_outputsItem);
        menu.Items.Add(_scenesItem);
        _outputsItem.DropDownItems.Add("(none)");
        _scenesItem.DropDownItems.Add("(none)");
        menu.Items.Add("Reset Defaults", null, (_, _) => resetDefaults());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit && Restore", null, (_, _) => exitAndRestore());
        menu.Opening += (_, _) =>
        {
            _muteItem.Checked = isMuted();
            Rebuild(_outputsItem, Outputs?.Invoke().Select(o => (o.Id, o.Name, o.Current)), id => SelectOutput?.Invoke(id), "No output devices");
            Rebuild(_scenesItem, Scenes?.Invoke().Select(s => (s.Name, s.Name, s.Active)), n => SelectScene?.Invoke(n), "No scenes saved");
        };

        _icon = new NotifyIcon
        {
            Icon = MakeIcon(),
            Text = Models.AppInfo.Title,
            Visible = true,
            ContextMenuStrip = menu
        };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            if (QuickPanel != null) QuickPanel(); else show();
        };
        _icon.MouseDoubleClick += (_, e) => { if (e.Button == MouseButtons.Left) show(); };
    }

    private void Rebuild(ToolStripMenuItem parent, IEnumerable<(string Key, string Text, bool Check)>? items, Action<string> pick, string empty)
    {
        parent.DropDownItems.Clear();
        foreach (var (key, text, check) in items ?? Enumerable.Empty<(string, string, bool)>())
        {
            var k = key;
            var mi = new ToolStripMenuItem(text) { Checked = check };
            mi.Click += (_, _) => pick(k);
            parent.DropDownItems.Add(mi);
        }
        if (parent.DropDownItems.Count == 0) parent.DropDownItems.Add(new ToolStripMenuItem(empty) { Enabled = false });
        Paint(parent.DropDown.Items);
    }

    private void Paint(ToolStripItemCollection items)
    {
        var bg = _dark ? Color.FromArgb(0x1D, 0x26, 0x40) : Color.FromArgb(0xF4, 0xF6, 0xFB);
        var fg = _dark ? Color.FromArgb(0xEA, 0xF0, 0xFF) : Color.FromArgb(0x15, 0x1B, 0x2E);
        foreach (ToolStripItem i in items) { i.BackColor = bg; i.ForeColor = fg; }
    }

    public void ApplyTheme(bool dark)
    {
        _dark = dark;
        var bg = dark ? Color.FromArgb(0x1D, 0x26, 0x40) : Color.FromArgb(0xF4, 0xF6, 0xFB);
        var fg = dark ? Color.FromArgb(0xEA, 0xF0, 0xFF) : Color.FromArgb(0x15, 0x1B, 0x2E);
        var menu = _icon.ContextMenuStrip!;
        menu.BackColor = bg; menu.ForeColor = fg;
        foreach (ToolStripItem i in menu.Items)
        {
            i.BackColor = bg;
            i.ForeColor = i.Enabled ? fg : Color.FromArgb(0x38, 0xC8, 0xF2);   // version header in icon cyan
        }
    }

    /// <summary>Tray tooltip: app name plus the current output, e.g. "AudioRouter v1.0.0.6 - Headphones".</summary>
    public void SetTooltip(string currentOutput)
    {
        string text = string.IsNullOrEmpty(currentOutput) ? Models.AppInfo.Title : $"{Models.AppInfo.Title} - {currentOutput}";
        try { _icon.Text = text.Length > 63 ? text[..62] + "…" : text; } catch { }
    }

    public void Balloon(string text)
    {
        try { _icon.ShowBalloonTip(2500, Models.AppInfo.Title, text, ToolTipIcon.Info); } catch { }
    }

    private static Icon MakeIcon()
    {
        try
        {
            var info = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/AudioRouter.ico"));
            if (info != null)
            {
                using var s = info.Stream;
                return new Icon(s, new Size(32, 32));
            }
        }
        catch { /* fall back to the drawn glyph below */ }
        return MakeFallbackIcon();
    }

    private static Icon MakeFallbackIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var body = new SolidBrush(Color.FromArgb(235, 235, 240));
            g.FillPolygon(body, new[] { new Point(3, 12), new Point(10, 12), new Point(18, 5), new Point(18, 27), new Point(10, 20), new Point(3, 20) });
            using var pen = new Pen(Color.FromArgb(80, 200, 120), 2.5f);
            g.DrawArc(pen, 15, 9, 8, 14, -60, 120);
            g.DrawArc(pen, 14, 4, 15, 24, -60, 120);
        }
        IntPtr h = bmp.GetHicon();
        return Icon.FromHandle(h);
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}
