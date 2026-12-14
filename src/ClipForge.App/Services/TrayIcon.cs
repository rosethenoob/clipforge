using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace ClipForge.App.Services;

/// <summary>
/// Notification-area icon with quick actions, so ClipForge can live in the
/// tray during a session. Uses WinForms NotifyIcon because WPF has none.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private readonly NotifyIcon _icon;
    private readonly ToolStripMenuItem _replayItem;
    private readonly Icon _liveIcon;
    private readonly Icon _idleIcon;

    public event Action? OpenRequested;
    public event Action? SaveRequested;
    public event Action? ToggleReplayRequested;
    public event Action? ExitRequested;

    public TrayIcon()
    {
        _liveIcon = DrawIcon(Token("Accent"));
        _idleIcon = DrawIcon(Token("TextMuted"));
        _replayItem = new ToolStripMenuItem("Turn instant replay on", null, (_, _) => ToggleReplayRequested?.Invoke());

        var menu = new ContextMenuStrip();
        menu.Items.Add(new ToolStripMenuItem("Open ClipForge", null, (_, _) => OpenRequested?.Invoke()) { Font = new Font(menu.Font, FontStyle.Bold) });
        menu.Items.Add(new ToolStripMenuItem("Save clip", null, (_, _) => SaveRequested?.Invoke()));
        menu.Items.Add(_replayItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Quit ClipForge", null, (_, _) => ExitRequested?.Invoke()));

        _icon = new NotifyIcon { Icon = _idleIcon, Text = "ClipForge", ContextMenuStrip = menu, Visible = true };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                OpenRequested?.Invoke();
        };
    }

    public void SetReplayState(bool active, string tooltip)
    {
        _icon.Icon = active ? _liveIcon : _idleIcon;
        _replayItem.Text = active ? "Turn instant replay off" : "Turn instant replay on";
        // NotifyIcon.Text is limited to 127 characters.
        _icon.Text = tooltip.Length > 120 ? tooltip[..120] : tooltip;
    }

    public void ShowBalloon(string title, string text, ToolTipIcon kind = ToolTipIcon.Info) =>
        _icon.ShowBalloonTip(3000, title, text, kind);

    /// <summary>A design token as a WinForms color. The theme's own colors aren't used: the taskbar isn't part of the app, and the icons are drawn once.</summary>
    private static Color Token(string name)
    {
        var color = Themes.Palette.DefaultColor(name);
        return Color.FromArgb(color.R, color.G, color.B);
    }

    /// <summary>Draws the tray glyph (a record dot) at runtime so no binary asset is required.</summary>
    private static Icon DrawIcon(Color dot)
    {
        using var bitmap = new Bitmap(32, 32);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.Clear(Color.Transparent);
            using var ring = new Pen(Color.White, 3);
            graphics.DrawEllipse(ring, 3, 3, 26, 26);
            using var fill = new SolidBrush(dot);
            graphics.FillEllipse(fill, 9, 9, 14, 14);
        }
        return Icon.FromHandle(bitmap.GetHicon());
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _liveIcon.Dispose();
        _idleIcon.Dispose();
    }
}
