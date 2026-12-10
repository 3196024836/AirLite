using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AirLite.Gui;

/// <summary>
/// 托盘图标：程序图标 + 右下角状态色点，点的颜色跟着所有工作区的状态走（灰 / 绿 / 黄 / 红），
/// 右键菜单“打开主界面 / 重新检测环境 / 开启（关闭）反代 / 全部停止 / 退出”，双击打开主窗口；系统通知也从这里弹。
/// 只在界面线程上用（读主题颜色、WinForms 消息都靠 WPF 的消息循环）。
/// </summary>
internal sealed class Tray : IDisposable
{
    /// <summary>系统托盘图标。</summary>
    private readonly NotifyIcon icon; // 托盘图标

    /// <summary>右键菜单。</summary>
    private readonly ContextMenuStrip menu; // 右键菜单

    /// <summary>已画好的四色图标（换主题时清掉重画）。</summary>
    private readonly Dictionary<TrayState, Icon> drawn = []; // 图标缓存

    /// <summary>开关反代那一项（文字跟着反代状态变）。</summary>
    private readonly ToolStripMenuItem relayItem; // 反代菜单项

    /// <summary>当前颜色状态。</summary>
    private TrayState state = TrayState.Idle; // 当前状态

    /// <summary>点“打开”或双击图标。</summary>
    public event Action? OpenRequested;

    /// <summary>点“重新检测环境”。</summary>
    public event Action? RecheckRequested;

    /// <summary>点“开启反代 / 关闭反代”。</summary>
    public event Action? RelayToggleRequested;

    /// <summary>点“全部停止”。</summary>
    public event Action? LockAllRequested;

    /// <summary>点“退出”。</summary>
    public event Action? ExitRequested;

    /// <summary>建托盘图标和菜单并显示。</summary>
    public Tray()
    {
        menu = new ContextMenuStrip { ShowImageMargin = false };
        menu.Items.Add(Item("打开主界面", () => OpenRequested?.Invoke()));
        menu.Items.Add(Item("重新检测环境", () => RecheckRequested?.Invoke()));
        relayItem = Item("开启反代", () => RelayToggleRequested?.Invoke());
        menu.Items.Add(relayItem);
        menu.Items.Add(Item("全部停止", () => LockAllRequested?.Invoke()));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Item("退出", () => ExitRequested?.Invoke()));
        icon = new NotifyIcon { Icon = IconOf(state), Text = "AirLite", ContextMenuStrip = menu, Visible = true };
        icon.MouseDoubleClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                OpenRequested?.Invoke();
            }
        };
        ThemeManager.Applied += Repaint;
    }

    /// <summary>换颜色和悬停提示。</summary>
    /// <param name="next">新状态。</param>
    /// <param name="tip">悬停文字（系统限 127 字，超出截掉）。</param>
    public void Show(TrayState next, string tip)
    {
        if (next != state)
        {
            state = next;
            icon.Icon = IconOf(state);
        }

        string text = tip.Length > 127 ? tip[..127] : tip; // 截断后的提示
        if (icon.Text != text)
        {
            icon.Text = text;
        }
    }

    /// <summary>反代菜单项跟着反代状态：开着显示“关闭反代”；关着显示“开启反代”，环境没过时不可点。</summary>
    /// <param name="enabled">反代开关是否开着。</param>
    /// <param name="usable">这一项能不能点。</param>
    public void SetRelay(bool enabled, bool usable)
    {
        string text = enabled ? "关闭反代" : "开启反代"; // 文字
        if (relayItem.Text != text)
        {
            relayItem.Text = text;
            relayItem.AccessibleName = text;
        }

        relayItem.Enabled = usable;
    }

    /// <summary>弹一条系统通知。</summary>
    /// <param name="title">标题。</param>
    /// <param name="text">正文。</param>
    /// <param name="warn">是否警告（否则是普通提示）。</param>
    public void Balloon(string title, string text, bool warn = true)
    {
        icon.ShowBalloonTip(10000, title, text.Length > 0 ? text : title, warn ? ToolTipIcon.Warning : ToolTipIcon.Info);
    }

    /// <summary>菜单项。</summary>
    /// <param name="text">文字。</param>
    /// <param name="click">点了做什么。</param>
    /// <returns>菜单项。</returns>
    private static ToolStripMenuItem Item(string text, Action click)
    {
        ToolStripMenuItem item = new(text) { AccessibleName = text }; // 菜单项
        item.Click += (_, _) => click();
        return item;
    }

    /// <summary>主题变了：颜色令牌变了，图标重画。</summary>
    private void Repaint()
    {
        Clear();
        icon.Icon = IconOf(state);
    }

    /// <summary>取某状态的图标，没画过就画。</summary>
    /// <param name="which">状态。</param>
    /// <returns>图标。</returns>
    private Icon IconOf(TrayState which)
    {
        if (!drawn.TryGetValue(which, out Icon? made))
        {
            made = Draw(ColorOf(which));
            drawn[which] = made;
        }

        return made;
    }

    /// <summary>从当前主题令牌里取状态色（和顶栏印章同色）。</summary>
    /// <param name="which">状态。</param>
    /// <returns>颜色。</returns>
    private static Color ColorOf(TrayState which)
    {
        string key = which switch // 令牌名
        {
            TrayState.Ok => Tone.Ok.Ink,
            TrayState.Warn => Tone.Warn.Ink,
            TrayState.Bad => Tone.Bad.Ink,
            _ => Tone.Idle.Ink,
        };
        System.Windows.Media.Color c = System.Windows.Application.Current?.TryFindResource(key) is System.Windows.Media.SolidColorBrush brush
            ? brush.Color
            : System.Windows.Media.Colors.Gray; // 令牌色（取不到用灰）
        return Color.FromArgb(255, c.R, c.G, c.B);
    }

    /// <summary>画图标：程序图标里和托盘尺寸一样的那一帧（小尺寸是单独画的，不是缩小）+ 右下角状态色点，点外挖一圈透明缝。</summary>
    /// <param name="color">状态色。</param>
    /// <returns>图标（句柄由 <see cref="Clear"/> 释放）。</returns>
    private static Icon Draw(Color color)
    {
        int size = SystemInformation.SmallIconSize.Width; // 托盘图标实际边长（100% 16，125% 20，150% 24，200% 32）
        using System.IO.Stream stream =typeof(Tray).Assembly.GetManifestResourceStream("AirLite.ico")
            ?? throw new InvalidOperationException("程序里缺 AirLite.ico 资源"); // 内嵌的程序图标
        using Icon brand = new(stream, size, size); // 最接近该尺寸的一帧
        using Bitmap frame = brand.ToBitmap(); // 带透明度的位图（DrawIcon 走 GDI 会丢透明度）
        using Bitmap bitmap = new(size, size); // 画布
        using (Graphics g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            g.DrawImage(frame, 0, 0, size, size);

            // 状态点：直径约 7/16，贴右下角；先挖一圈透明缝，深浅任务栏上都和图形分得开
            float dot = MathF.Round(size * 7f / 16f); // 点直径
            float gap = MathF.Max(1f, MathF.Round(size / 16f)); // 缝宽
            g.CompositingMode = CompositingMode.SourceCopy;
            using SolidBrush clear = new(Color.Transparent); // 挖缝
            g.FillEllipse(clear, size - dot - gap, size - dot - gap, dot + gap * 2, dot + gap * 2);
            g.CompositingMode = CompositingMode.SourceOver;
            using SolidBrush fill = new(color); // 状态点
            g.FillEllipse(fill, size - dot, size - dot, dot, dot);
        }

        return Icon.FromHandle(bitmap.GetHicon());
    }

    /// <summary>释放画过的图标句柄。</summary>
    private void Clear()
    {
        foreach (Icon made in drawn.Values)
        {
            DestroyIcon(made.Handle);
            made.Dispose();
        }

        drawn.Clear();
    }

    /// <summary>去掉托盘图标、释放句柄。</summary>
    public void Dispose()
    {
        ThemeManager.Applied -= Repaint;
        icon.Visible = false;
        icon.Dispose();
        menu.Dispose();
        Clear();
    }

    /// <summary>释放 GetHicon 建的图标句柄。</summary>
    /// <param name="handle">图标句柄。</param>
    /// <returns>是否成功。</returns>
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr handle);
}
