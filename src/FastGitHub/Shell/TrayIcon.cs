using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace FastGitHub.Shell;

/// <summary>系统托盘图标与右键菜单（常驻，不占任务栏）。</summary>
public sealed class TrayIcon : IDisposable
{
    private static readonly Color OnColor = Color.FromArgb(46, 168, 79);
    private static readonly Color OffColor = Color.FromArgb(150, 158, 168);

    private readonly NotifyIcon _notify;
    private readonly ToolStripMenuItem _enableItem;
    private readonly ToolStripMenuItem _disableItem;
    private readonly Icon _onIcon;
    private readonly Icon _offIcon;

    public TrayIcon()
    {
        // 两种状态的图标只各建一次：Icon.FromHandle 不拥有 HICON，
        // 每次 Update 重画会泄漏句柄（Win11 托盘常驻进程尤其要防）。
        _onIcon = CreateIcon(OnColor);
        _offIcon = CreateIcon(OffColor);

        _notify = new NotifyIcon
        {
            Icon = _offIcon,
            Text = "FastGitHub",
            Visible = true,
        };

        _enableItem = new ToolStripMenuItem("开启加速") { ForeColor = OnColor };
        _disableItem = new ToolStripMenuItem("关闭加速");
        _enableItem.Click += (_, _) => ToggleRequested?.Invoke();
        _disableItem.Click += (_, _) => ToggleRequested?.Invoke();

        var settingsItem = new ToolStripMenuItem("设置");
        settingsItem.Click += (_, _) => ShowWindowRequested?.Invoke();

        var exitItem = new ToolStripMenuItem("退出");
        exitItem.Click += (_, _) => ExitRequested?.Invoke();

        _notify.ContextMenuStrip = new ContextMenuStrip
        {
            Items =
            {
                _enableItem,
                _disableItem,
                new ToolStripSeparator(),
                settingsItem,
                new ToolStripSeparator(),
                exitItem,
            },
        };

        _notify.DoubleClick += (_, _) => ShowWindowRequested?.Invoke();
    }

    public event Action? ToggleRequested;

    public event Action? ShowWindowRequested;

    public event Action? ExitRequested;

    public void Update(bool accelerating)
    {
        _notify.Icon = accelerating ? _onIcon : _offIcon;
        _notify.Text = accelerating ? "FastGitHub（已加速）" : "FastGitHub";
        _enableItem.Enabled = !accelerating;
        _disableItem.Enabled = accelerating;
    }

    public void Dispose()
    {
        _notify.Visible = false;
        _notify.ContextMenuStrip?.Dispose();
        _onIcon.Dispose();
        _offIcon.Dispose();
        _notify.Dispose();
    }

    /// <summary>没有随包图标资源，这里用代码画一个 16x16 的简单图标。</summary>
    public static Icon CreateIcon(Color color)
    {
        using var bitmap = new Bitmap(16, 16);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.Clear(Color.Transparent);
            using var brush = new SolidBrush(color);
            g.FillRectangle(brush, 0, 0, 16, 16);
            using var pen = new Pen(Color.White, 2f);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            Point[] arrow = [new Point(3, 12), new Point(8, 4), new Point(13, 12)];
            g.DrawLines(pen, arrow);
        }

        // Icon.FromHandle 不拥有 HICON：Dispose 不会销毁它，主窗口每次重建都会泄漏一个句柄。
        // 先克隆出拥有自有句柄的 Icon，再销毁原始 HICON，杜绝泄漏。
        IntPtr hicon = bitmap.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hicon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hicon);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
