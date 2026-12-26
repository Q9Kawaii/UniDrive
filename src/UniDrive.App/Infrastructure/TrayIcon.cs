using System.Drawing;
using WinForms = System.Windows.Forms;

namespace UniDrive.App.Infrastructure;

internal sealed class TrayIcon : IDisposable
{
    private readonly WinForms.NotifyIcon _icon;
    private readonly Icon _glyph;
    private readonly WinForms.ContextMenuStrip _menu;
    private readonly WinForms.ToolStripItem _openDrive;
    private Action? _balloonClick;
    private bool _disposed;

    public event Action? OpenWindowRequested;
    public event Action? OpenDriveRequested;
    public event Action? AddAccountRequested;
    public event Action? SettingsRequested;
    public event Action? CheckForUpdatesRequested;
    public event Action? QuitRequested;

    public TrayIcon()
    {
        _menu = new WinForms.ContextMenuStrip
        {
            Renderer = new DarkRenderer(),
            ShowImageMargin = false,
            Font = new Font("Segoe UI", 10f),
        };
        Add(AppVersion.Title, () => { }).Enabled = false;
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        _openDrive = Add("Open drive", () => OpenDriveRequested?.Invoke());
        Add("Add account…", () => AddAccountRequested?.Invoke());
        Add("Settings", () => SettingsRequested?.Invoke());
        Add("Check for updates…", () => CheckForUpdatesRequested?.Invoke());
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        Add("Quit", () => QuitRequested?.Invoke());

        _glyph = AppIcon.Create(32);
        _icon = new WinForms.NotifyIcon
        {
            Icon = _glyph,
            Text = AppVersion.Title,
            ContextMenuStrip = _menu,
            Visible = true,
        };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == WinForms.MouseButtons.Left) OpenWindowRequested?.Invoke();
        };
        _icon.BalloonTipClicked += (_, _) =>
        {
            if (_balloonClick is { } action) action();
            else OpenWindowRequested?.Invoke();
        };
    }

    public void Update(string status, bool canOpenDrive)
    {
        if (_disposed) return;
        // Windows limits the length of a tray tooltip.
        var text = status.Length > 127 ? status[..126] + "…" : status;
        if (_icon.Text != text) _icon.Text = text;
        _openDrive.Enabled = canOpenDrive;
    }

    /// <summary>Show a balloon. Clicking it runs <paramref name="onClick"/>, or else opens the window.</summary>
    public void Notify(string title, string message, bool isError, Action? onClick = null)
    {
        if (_disposed) return;
        _balloonClick = onClick;
        _icon.ShowBalloonTip(5000, title, message, isError ? WinForms.ToolTipIcon.Warning : WinForms.ToolTipIcon.Info);
    }

    private WinForms.ToolStripItem Add(string text, Action action)
    {
        var item = _menu.Items.Add(text, null, (_, _) => action());
        item.ForeColor = Color.FromArgb(0xF2, 0xF2, 0xF2);
        item.Padding = new WinForms.Padding(4, 5, 4, 5);
        return item;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _icon.Visible = false;
        _icon.Dispose();
        _menu.Dispose();
        _glyph.Dispose();
    }

    private sealed class DarkRenderer : WinForms.ToolStripProfessionalRenderer
    {
        public DarkRenderer() : base(new DarkColors()) => RoundedEdges = false;

        protected override void OnRenderItemText(WinForms.ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? Color.FromArgb(0xF2, 0xF2, 0xF2) : Color.FromArgb(0x90, 0x90, 0x90);
            base.OnRenderItemText(e);
        }
    }

    private sealed class DarkColors : WinForms.ProfessionalColorTable
    {
        private static readonly Color Panel = Color.FromArgb(0x25, 0x25, 0x26);
        private static readonly Color Hover = Color.FromArgb(0x45, 0x45, 0x4A);
        private static readonly Color Line = Color.FromArgb(0x4A, 0x4A, 0x50);

        public override Color ToolStripDropDownBackground => Panel;
        public override Color MenuBorder => Line;
        public override Color MenuItemBorder => Hover;
        public override Color MenuItemSelected => Hover;
        public override Color SeparatorDark => Line;
        public override Color SeparatorLight => Panel;
    }
}
