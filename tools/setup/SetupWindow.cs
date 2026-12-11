using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

using Microsoft.Win32;

/// <summary>安装过程向界面汇报的接口：步骤、日志、进度、错误、完成。所有方法可在任意线程调用。</summary>
interface IReporter
{
    /// <summary>声明步骤列表（界面据此画出带状态的步骤清单）。</summary>
    /// <param name="names">步骤名，下标即 <see cref="Step"/> 的序号。</param>
    void Plan(IReadOnlyList<string> names);

    /// <summary>切换到第 index 步：之前的步骤标为完成，这一步标为进行中。</summary>
    /// <param name="index">步骤序号。</param>
    /// <param name="headline">大标题上显示的说明（同时写入日志）。</param>
    void Step(int index, string headline);

    /// <summary>设置进度条下方的小字说明（如"正在解压……"）。</summary>
    /// <param name="text">说明文字。</param>
    void Detail(string text);

    /// <summary>追加一行日志。</summary>
    /// <param name="line">日志内容。</param>
    void Log(string line);

    /// <summary>汇报进度。</summary>
    /// <param name="done">已完成字节数。</param>
    /// <param name="total">总字节数；不确定时 &lt;= 0，进度条显示流动效果。</param>
    void Progress(long done, long total);

    /// <summary>汇报错误：写入日志，并作为失败时显示的那句人话。</summary>
    /// <param name="message">错误说明。</param>
    void Error(string message);

    /// <summary>汇报全部成功。</summary>
    /// <param name="message">成功时显示的一句话。</param>
    void Done(string message);
}

/// <summary>什么都不做的汇报器（无界面命令用）。</summary>
sealed class NullReporter : IReporter
{
    /// <summary>唯一实例。</summary>
    public static readonly NullReporter Instance = new(); // 共享实例

    /// <inheritdoc />
    public void Plan(IReadOnlyList<string> names) { }

    /// <inheritdoc />
    public void Step(int index, string headline) { }

    /// <inheritdoc />
    public void Detail(string text) { }

    /// <inheritdoc />
    public void Log(string line) { }

    /// <inheritdoc />
    public void Progress(long done, long total) { }

    /// <inheritdoc />
    public void Error(string message) { }

    /// <inheritdoc />
    public void Done(string message) { }
}

/// <summary>步骤状态。</summary>
enum StepState { Waiting, Running, Done, Failed }

/// <summary>步骤清单中的一行。</summary>
sealed class StepRow
{
    /// <summary>步骤名。</summary>
    public string Name = ""; // 显示的名字

    /// <summary>当前状态。</summary>
    public StepState State; // 状态

    /// <summary>状态变化的时刻（毫秒），用来算过渡动画。</summary>
    public long ChangedAt; // 变化时刻
}

/// <summary>颜色表：数值抄自 src\Airlite.Console\Themes\Tokens.Dark/Light.xaml（不引用主程序工程）。</summary>
/// <param name="Bg">窗口底色。</param>
/// <param name="Surface">卡片底色。</param>
/// <param name="Soft">次级底（日志框、运行中行高亮）。</param>
/// <param name="Line">描边。</param>
/// <param name="Ink">正文。</param>
/// <param name="Muted">次要文字。</param>
/// <param name="Faint">更淡的文字。</param>
/// <param name="Accent">强调色。</param>
/// <param name="AccentInk">强调色浅端（进度条渐变起点）。</param>
/// <param name="Ok">成功色。</param>
/// <param name="Bad">失败色。</param>
/// <param name="Dark">是否深色。</param>
sealed record Palette(Color Bg, Color Surface, Color Soft, Color Line, Color Ink, Color Muted, Color Faint,
    Color Accent, Color AccentInk, Color Ok, Color Bad, bool Dark)
{
    /// <summary>深色主题。</summary>
    public static readonly Palette DarkTheme = new(
        Hex("#0B0F17"), Hex("#161D2B"), Hex("#1C2536"), Hex("#243047"), Hex("#E6EBF5"), Hex("#8A96AD"), Hex("#5B6780"),
        Hex("#4D8BFF"), Hex("#8DB4FF"), Hex("#2FD27A"), Hex("#F04461"), true); // 深色

    /// <summary>浅色主题。</summary>
    public static readonly Palette LightTheme = new(
        Hex("#EDF0F5"), Hex("#FFFFFF"), Hex("#F1F4F9"), Hex("#E1E6EE"), Hex("#0F172A"), Hex("#586379"), Hex("#8E97A8"),
        Hex("#2563EB"), Hex("#60A5FA"), Hex("#15803D"), Hex("#D92D4A"), false); // 浅色

    /// <summary>按名字或系统设置选主题。</summary>
    /// <param name="name">"dark"、"light"；其它值跟随系统。</param>
    /// <returns>颜色表。</returns>
    public static Palette Pick(string? name)
    {
        if (name == "dark")
        {
            return DarkTheme;
        }
        if (name == "light")
        {
            return LightTheme;
        }
        object? value = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize")
            ?.GetValue("AppsUseLightTheme"); // 系统的应用主题
        return value is int light && light == 1 ? LightTheme : DarkTheme;
    }

    /// <summary>把 #RRGGBB 转成颜色。</summary>
    /// <param name="text">十六进制色值。</param>
    /// <returns>颜色。</returns>
    private static Color Hex(string text) => ColorTranslator.FromHtml(text);
}

/// <summary>圆角按钮：主按钮用强调色填充，次按钮只有描边；有悬停和按下反馈。</summary>
sealed class PillButton : Control
{
    private readonly Palette _pal; // 颜色表
    private readonly bool _primary; // 是否主按钮
    private bool _hover; // 鼠标是否悬停
    private bool _down; // 是否按下

    /// <summary>创建按钮。</summary>
    /// <param name="pal">颜色表。</param>
    /// <param name="text">按钮文字。</param>
    /// <param name="primary">是否主按钮。</param>
    /// <param name="font">字体。</param>
    public PillButton(Palette pal, string text, bool primary, Font font)
    {
        _pal = pal;
        _primary = primary;
        Text = text;
        Font = font;
        Size = new Size(text.Length * 14 + 44, 36);
        Cursor = Cursors.Hand;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint
            | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
    }

    /// <inheritdoc />
    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }

    /// <inheritdoc />
    protected override void OnMouseLeave(EventArgs e) { _hover = false; _down = false; Invalidate(); base.OnMouseLeave(e); }

    /// <inheritdoc />
    protected override void OnMouseDown(MouseEventArgs e) { _down = true; Invalidate(); base.OnMouseDown(e); }

    /// <inheritdoc />
    protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }

    /// <inheritdoc />
    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics; // 画布
        g.Clear(Parent?.BackColor ?? _pal.Bg);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        var rect = new RectangleF(0.5f, 0.5f, Width - 1, Height - 1); // 按钮范围
        using GraphicsPath path = Rounded(rect, 8); // 圆角路径
        Color fill = _primary ? _pal.Accent : _pal.Surface; // 填充色
        if (_down)
        {
            fill = Blend(fill, _pal.Dark ? Color.Black : Color.Black, 0.18f);
        }
        else if (_hover)
        {
            fill = _primary ? Blend(fill, Color.White, 0.14f) : _pal.Soft;
        }
        using var brush = new SolidBrush(fill); // 填充画刷
        g.FillPath(brush, path);
        if (!_primary)
        {
            using var pen = new Pen(_pal.Line); // 描边
            g.DrawPath(pen, path);
        }
        using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center }; // 居中
        using var text = new SolidBrush(_primary ? Color.White : _pal.Ink); // 文字画刷
        g.DrawString(Text, Font, text, new RectangleF(0, 0, Width, Height), format);
    }

    /// <summary>圆角矩形路径。</summary>
    /// <param name="rect">矩形。</param>
    /// <param name="radius">圆角半径。</param>
    /// <returns>路径。</returns>
    public static GraphicsPath Rounded(RectangleF rect, float radius)
    {
        float d = radius * 2; // 直径
        var path = new GraphicsPath(); // 路径
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    /// <summary>两种颜色按比例混合。</summary>
    /// <param name="a">底色。</param>
    /// <param name="b">叠加色。</param>
    /// <param name="t">叠加比例 0..1。</param>
    /// <returns>混合后的颜色。</returns>
    public static Color Blend(Color a, Color b, float t)
    {
        return Color.FromArgb(a.A, (int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
    }
}

/// <summary>安装窗口：大标题 + 平滑进度条 + 带状态的步骤清单 + 可展开的详细日志；结束时显示结果和按钮。</summary>
sealed class SetupWindow : Form, IReporter
{
    private const int W = 600; // 窗口内容宽度
    private const int Pad = 28; // 左右边距
    private const int RowHeight = 40; // 步骤行高
    private const int LogHeight = 150; // 日志框高度

    private readonly Palette _pal; // 颜色表
    private readonly Font _fontTitle; // 大标题字体
    private readonly Font _fontBody; // 正文字体
    private readonly Font _fontSmall; // 小字字体
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 15 }; // 动画时钟
    private readonly List<StepRow> _rows = []; // 步骤清单
    private readonly StringBuilder _all = new(); // 完整日志文本
    private readonly TextBox _logBox; // 日志框
    private readonly PillButton _close; // 关闭按钮
    private readonly PillButton _copy; // 复制错误信息按钮
    private readonly bool _animate = SystemInformation.UIEffectsEnabled; // 系统是否允许动画（减少动态效果时为 false）
    private string _headline = "正在准备……"; // 大标题
    private string _oldHeadline = ""; // 上一个大标题（过渡动画用）
    private long _headlineAt; // 大标题切换时刻
    private string _detail = ""; // 小字说明
    private string _lastError = ""; // 最近一次错误
    private double _target; // 进度目标 0..1
    private double _shown; // 当前显示的进度（缓动追随目标）
    private bool _indeterminate = true; // 是否不确定进度
    private bool _running = true; // 安装是否还在进行
    private int _result; // 0 进行中，1 成功，2 失败
    private bool _logOpen; // 日志是否展开
    private long _lastProgressTick; // 上次刷新进度文字的时间
    private Rectangle _linkRect; // "详细日志"链接的位置
    private readonly System.Diagnostics.Stopwatch _clock = new(); // 动画计时

    /// <summary>创建窗口。</summary>
    /// <param name="theme">"dark"/"light"，null 跟随系统。</param>
    public SetupWindow(string? theme)
    {
        _pal = Palette.Pick(theme);
        string family = FontFamily.Families.Any(f => f.Name == "Segoe UI Variable Text") ? "Segoe UI Variable Text" : "Segoe UI"; // 字体族
        _fontTitle = new Font(family, 17f, FontStyle.Bold, GraphicsUnit.Point);
        _fontBody = new Font(family, 10.5f, GraphicsUnit.Point);
        _fontSmall = new Font(family, 9.5f, GraphicsUnit.Point);
        Text = "AirLite 安装";
        BackColor = _pal.Bg;
        ForeColor = _pal.Ink;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
        try
        {
            Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        }
        catch (Exception)
        {
            // 取不到图标不影响安装
        }
        _logBox = new TextBox
        {
            Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None,
            BackColor = _pal.Soft, ForeColor = _pal.Muted, Font = new Font("Cascadia Mono", 9f), Visible = false,
        }; // 日志框
        _close = new PillButton(_pal, "关闭", true, _fontBody) { Enabled = false };
        _copy = new PillButton(_pal, "复制错误信息", false, _fontBody) { Visible = false };
        _close.Click += (_, _) => Close();
        _copy.Click += (_, _) =>
        {
            string text; // 要复制的文本
            lock (_all)
            {
                text = (_lastError.Length > 0 ? _lastError + Environment.NewLine + Environment.NewLine : "") + _all;
            }
            Clipboard.SetText(text);
            _copy.Text = "已复制";
            _copy.Invalidate();
        };
        Controls.AddRange([_logBox, _close, _copy]);
        FormClosing += (_, e) => e.Cancel = _running; // 安装中不让关，免得装一半
        MouseClick += (_, e) =>
        {
            if (_linkRect.Contains(e.Location))
            {
                SetLogOpen(!_logOpen);
            }
        };
        MouseMove += (_, e) => Cursor = _linkRect.Contains(e.Location) ? Cursors.Hand : Cursors.Default;
        _clock.Start();
        _timer.Tick += (_, _) => Tick();
        Relayout();
        _timer.Start();
    }

    /// <inheritdoc />
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int dark = _pal.Dark ? 1 : 0; // 标题栏深色开关
        DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>按当前状态重新排布按钮、日志框，并调整窗口高度。</summary>
    private void Relayout()
    {
        int cardBottom = CardTop + _rows.Count * RowHeight + 16; // 步骤卡片下沿
        int rowY = cardBottom + 14; // 链接/按钮行
        int height = rowY + 36 + 24 + (_logOpen ? LogHeight + 12 : 0); // 窗口内容高度
        ClientSize = new Size(W, height);
        _close.Location = new Point(W - Pad - _close.Width, rowY);
        _copy.Location = new Point(_close.Left - 12 - _copy.Width, rowY);
        _logBox.Visible = _logOpen;
        _logBox.Bounds = new Rectangle(Pad + 12, rowY + 36 + 12 + 8, W - 2 * Pad - 24, LogHeight - 16);
        _linkRect = new Rectangle(Pad, rowY, 130, 36);
        Invalidate();
    }

    /// <summary>步骤卡片的上沿。</summary>
    private static int CardTop => 140;

    /// <summary>展开或收起日志。</summary>
    /// <param name="open">是否展开。</param>
    private void SetLogOpen(bool open)
    {
        _logOpen = open;
        Relayout();
    }

    /// <summary>动画时钟：进度缓动、流动条、转圈、过渡；没有动画要播时也照常刷新（窗口很小，开销可忽略）。</summary>
    private void Tick()
    {
        double goal = _indeterminate ? _shown : _target; // 缓动目标
        _shown = _animate ? _shown + (goal - _shown) * 0.16 : goal;
        if (Math.Abs(goal - _shown) < 0.0005)
        {
            _shown = goal;
        }
        Invalidate();
    }

    /// <summary>当前动画时刻（毫秒）。</summary>
    private long Now => _clock.ElapsedMilliseconds;

    /// <summary>三次缓出。</summary>
    /// <param name="t">0..1。</param>
    /// <returns>缓动后的值。</returns>
    private static float Ease(float t) => 1 - (float)Math.Pow(1 - Math.Clamp(t, 0f, 1f), 3);

    /// <summary>过渡进度：从某时刻起经过 duration 毫秒从 0 到 1（系统关闭动画时直接 1）。</summary>
    /// <param name="since">起点时刻。</param>
    /// <param name="duration">时长（毫秒）。</param>
    /// <returns>0..1 的缓动值。</returns>
    private float Progress01(long since, int duration) => _animate ? Ease((Now - since) / (float)duration) : 1f;

    /// <inheritdoc />
    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics; // 画布
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.Clear(_pal.Bg);

        // 大标题：新标题从下方 10px 滑入并淡入，旧标题向上滑出并淡出（260ms）
        float t = Progress01(_headlineAt, 260); // 过渡进度
        Color titleColor = _result == 1 ? _pal.Ok : _result == 2 ? _pal.Bad : _pal.Ink; // 标题颜色
        if (t < 1 && _oldHeadline.Length > 0)
        {
            DrawText(g, _oldHeadline, _fontTitle, Color.FromArgb((int)(255 * (1 - t)), titleColor), Pad, 24 - 10 * t, W - 2 * Pad, 34);
        }
        DrawText(g, _headline, _fontTitle, Color.FromArgb((int)(255 * t), titleColor), Pad, 24 + 10 * (1 - t), W - 2 * Pad, 34);

        // 小字说明（失败时可能是一整句人话，允许两行）
        DrawText(g, _detail, _fontBody, _pal.Muted, Pad, 62, W - 2 * Pad, 44);

        // 进度条
        DrawBar(g, new RectangleF(Pad, 112, W - 2 * Pad, 8));

        // 步骤卡片
        var card = new RectangleF(Pad + 0.5f, CardTop + 0.5f, W - 2 * Pad - 1, _rows.Count * RowHeight + 16 - 1); // 卡片范围
        using (GraphicsPath path = PillButton.Rounded(card, 10))
        using (var fill = new SolidBrush(_pal.Surface))
        using (var pen = new Pen(_pal.Line))
        {
            g.FillPath(fill, path);
            g.DrawPath(pen, path);
        }
        for (int i = 0; i < _rows.Count; i++)
        {
            DrawRow(g, _rows[i], new RectangleF(Pad + 8, CardTop + 8 + i * RowHeight, W - 2 * Pad - 16, RowHeight));
        }

        // 详细日志链接和日志框背景
        DrawText(g, _logOpen ? "收起详细日志 ▴" : "查看详细日志 ▾", _fontSmall, _pal.Accent, _linkRect.X, _linkRect.Y + 8, _linkRect.Width, 22);
        if (_logOpen)
        {
            var box = new RectangleF(Pad + 0.5f, _logBox.Top - 8 + 0.5f, W - 2 * Pad - 1, LogHeight - 1); // 日志卡片
            using GraphicsPath path = PillButton.Rounded(box, 10);
            using var fill = new SolidBrush(_pal.Soft);
            using var pen = new Pen(_pal.Line);
            g.FillPath(fill, path);
            g.DrawPath(pen, path);
        }
    }

    /// <summary>画一段单行文字（支持透明度，超出宽度自动换行）。</summary>
    /// <param name="g">画布。</param>
    /// <param name="text">文字。</param>
    /// <param name="font">字体。</param>
    /// <param name="color">颜色（含透明度）。</param>
    /// <param name="x">左。</param>
    /// <param name="y">上。</param>
    /// <param name="w">宽。</param>
    /// <param name="h">高。</param>
    private static void DrawText(Graphics g, string text, Font font, Color color, float x, float y, float w, float h)
    {
        using var brush = new SolidBrush(color); // 文字画刷
        using var format = new StringFormat { Trimming = StringTrimming.EllipsisCharacter }; // 超长省略
        g.DrawString(text, font, brush, new RectangleF(x, y, w, h), format);
    }

    /// <summary>画进度条：圆角轨道 + 渐变填充；不确定进度时是来回流动的一段。</summary>
    /// <param name="g">画布。</param>
    /// <param name="r">条的范围。</param>
    private void DrawBar(Graphics g, RectangleF r)
    {
        using (GraphicsPath track = PillButton.Rounded(r, r.Height / 2))
        using (var brush = new SolidBrush(_pal.Line))
        {
            g.FillPath(brush, track);
        }
        RectangleF fillRect; // 填充范围
        if (_result == 2 && !_indeterminate)
        {
            fillRect = new RectangleF(r.X, r.Y, (float)(r.Width * Math.Max(_shown, 0.02)), r.Height);
        }
        else if (_indeterminate && _result == 0)
        {
            float seg = r.Width * 0.32f; // 流动段宽
            float phase = (Now % 1400) / 1400f; // 0..1 往复相位
            float pos = (float)(0.5 - 0.5 * Math.Cos(phase * 2 * Math.PI)); // 平滑往复
            fillRect = new RectangleF(r.X + (r.Width - seg) * pos, r.Y, seg, r.Height);
        }
        else
        {
            fillRect = new RectangleF(r.X, r.Y, (float)(r.Width * (_result == 1 ? 1 : _shown)), r.Height);
        }
        if (fillRect.Width < r.Height)
        {
            fillRect.Width = r.Height; // 至少一个圆头
        }
        Color a = _result == 2 ? _pal.Bad : _result == 1 ? _pal.Ok : _pal.AccentInk; // 渐变起点
        Color b = _result == 2 ? _pal.Bad : _result == 1 ? _pal.Ok : _pal.Accent; // 渐变终点
        using GraphicsPath fillPath = PillButton.Rounded(fillRect, r.Height / 2);
        using var gradient = new LinearGradientBrush(fillRect, a, b, LinearGradientMode.Horizontal); // 渐变画刷
        g.FillPath(gradient, fillPath);
    }

    /// <summary>画一行步骤：图标 + 名字 + 右侧状态文字；进行中的行有淡入的高亮底。</summary>
    /// <param name="g">画布。</param>
    /// <param name="row">步骤。</param>
    /// <param name="r">行范围。</param>
    private void DrawRow(Graphics g, StepRow row, RectangleF r)
    {
        float t = row.ChangedAt == 0 ? 1f : Progress01(row.ChangedAt, 300); // 状态过渡进度
        float runningMix = row.State == StepState.Running ? t : 0f; // 高亮强度
        if (runningMix > 0)
        {
            using GraphicsPath path = PillButton.Rounded(new RectangleF(r.X, r.Y + 2, r.Width, r.Height - 4), 8);
            using var brush = new SolidBrush(Color.FromArgb((int)(255 * runningMix), _pal.Soft));
            g.FillPath(brush, path);
        }
        var icon = new RectangleF(r.X + 12, r.Y + (r.Height - 20) / 2, 20, 20); // 图标范围
        Color nameColor = row.State == StepState.Waiting ? _pal.Faint : _pal.Ink; // 名字颜色
        string status; // 右侧状态
        Color statusColor; // 状态颜色
        switch (row.State)
        {
            case StepState.Running:
                status = "进行中"; statusColor = _pal.Accent;
                DrawSpinner(g, icon);
                break;
            case StepState.Done:
                status = "完成"; statusColor = _pal.Ok;
                float pop = 0.6f + 0.4f * t; // 完成图标弹出缩放
                var scaled = new RectangleF(icon.X + icon.Width * (1 - pop) / 2, icon.Y + icon.Height * (1 - pop) / 2, icon.Width * pop, icon.Height * pop); // 缩放后范围
                using (var fill = new SolidBrush(_pal.Ok))
                {
                    g.FillEllipse(fill, scaled);
                }
                using (var pen = new Pen(Color.White, 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                {
                    float cx = scaled.X, cy = scaled.Y, s = scaled.Width; // 对勾坐标基准
                    g.DrawLines(pen, [new PointF(cx + s * 0.28f, cy + s * 0.52f), new PointF(cx + s * 0.44f, cy + s * 0.68f), new PointF(cx + s * 0.74f, cy + s * 0.34f)]);
                }
                break;
            case StepState.Failed:
                status = "失败"; statusColor = _pal.Bad;
                using (var fill = new SolidBrush(_pal.Bad))
                {
                    g.FillEllipse(fill, icon);
                }
                using (var pen = new Pen(Color.White, 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    float cx = icon.X, cy = icon.Y, s = icon.Width; // 叉号坐标基准
                    g.DrawLine(pen, cx + s * 0.32f, cy + s * 0.32f, cx + s * 0.68f, cy + s * 0.68f);
                    g.DrawLine(pen, cx + s * 0.68f, cy + s * 0.32f, cx + s * 0.32f, cy + s * 0.68f);
                }
                break;
            default:
                status = "等待"; statusColor = _pal.Faint;
                using (var pen = new Pen(_pal.Faint, 1.6f))
                {
                    g.DrawEllipse(pen, icon.X + 1, icon.Y + 1, icon.Width - 2, icon.Height - 2);
                }
                break;
        }
        DrawText(g, row.Name, _fontBody, nameColor, r.X + 44, r.Y + 9, r.Width - 44 - 80, 24);
        using var format = new StringFormat { Alignment = StringAlignment.Far }; // 右对齐
        using var brushStatus = new SolidBrush(statusColor); // 状态文字画刷
        g.DrawString(status, _fontSmall, brushStatus, new RectangleF(r.Right - 80, r.Y + 11, 68, 22), format);
    }

    /// <summary>画转圈图标（系统关闭动画时画静止的 3/4 圆环）。</summary>
    /// <param name="g">画布。</param>
    /// <param name="r">图标范围。</param>
    private void DrawSpinner(Graphics g, RectangleF r)
    {
        float angle = _animate ? (Now % 900) / 900f * 360f : 0f; // 旋转角度
        using var pen = new Pen(_pal.Accent, 2.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawArc(pen, r.X + 2, r.Y + 2, r.Width - 4, r.Height - 4, angle, 270);
    }

    // ---------------- IReporter：任意线程调用，统一切到界面线程 ----------------

    /// <inheritdoc />
    public void Plan(IReadOnlyList<string> names)
    {
        OnUi(() =>
        {
            _rows.Clear();
            foreach (string name in names) // 步骤名
            {
                _rows.Add(new StepRow { Name = name });
            }
            Relayout();
        });
    }

    /// <inheritdoc />
    public void Step(int index, string headline)
    {
        OnUi(() =>
        {
            for (int i = 0; i < _rows.Count; i++)
            {
                StepState wanted = i < index ? StepState.Done : i == index ? StepState.Running : StepState.Waiting; // 应有状态
                if (_rows[i].State != wanted)
                {
                    _rows[i].State = wanted;
                    _rows[i].ChangedAt = Now;
                }
            }
            SetHeadline(headline);
            _detail = "";
            _indeterminate = true;
            _target = 0;
            _shown = 0;
        });
        Log($"== {headline}");
    }

    /// <summary>切换大标题并启动过渡动画。</summary>
    /// <param name="text">新标题。</param>
    private void SetHeadline(string text)
    {
        _oldHeadline = _headline;
        _headline = text;
        _headlineAt = Now;
    }

    /// <inheritdoc />
    public void Detail(string text) => OnUi(() => _detail = text);

    /// <inheritdoc />
    public void Log(string line)
    {
        string stamped = $"[{DateTime.Now:HH:mm:ss}] {line}"; // 带时间的日志行
        lock (_all)
        {
            _all.AppendLine(stamped);
        }
        OnUi(() => _logBox.AppendText(stamped + Environment.NewLine));
    }

    /// <inheritdoc />
    public void Progress(long done, long total)
    {
        long now = Environment.TickCount64; // 当前时间
        bool last = total > 0 && done >= total; // 是否最后一次
        if (!last && now - Interlocked.Read(ref _lastProgressTick) < 80)
        {
            return; // 刷新太密就跳过
        }
        Interlocked.Exchange(ref _lastProgressTick, now);
        OnUi(() =>
        {
            if (total <= 0)
            {
                _indeterminate = true;
                return;
            }
            _indeterminate = false;
            _target = Math.Min(1.0, done / (double)total);
            _detail = $"{done / 1048576.0:F1} / {total / 1048576.0:F1} MB（{done * 100 / total}%）";
        });
    }

    /// <inheritdoc />
    public void Error(string message)
    {
        lock (_all)
        {
            _lastError = message;
        }
        Log($"[错误] {message}");
    }

    /// <inheritdoc />
    public void Done(string message)
    {
        OnUi(() =>
        {
            foreach (StepRow row in _rows) // 全部标完成
            {
                if (row.State != StepState.Done)
                {
                    row.State = StepState.Done;
                    row.ChangedAt = Now;
                }
            }
            _indeterminate = false;
            _target = 1;
            _detail = "";
            SetHeadline(message);
        });
        Log(message);
    }

    /// <summary>安装结束：定格结果，开放关闭按钮，失败时展开日志并显示复制按钮。</summary>
    /// <param name="code">退出码。</param>
    /// <param name="autoClose">成功时是否自动关闭窗口。</param>
    public void Finish(int code, bool autoClose)
    {
        OnUi(() =>
        {
            _running = false;
            _result = code == 0 ? 1 : 2;
            _close.Enabled = true;
            _close.Text = code == 0 ? "完成" : "关闭";
            if (code == 0)
            {
                _detail = "可以关闭本窗口了。";
                if (autoClose)
                {
                    Close();
                }
                return;
            }
            _indeterminate = false;
            foreach (StepRow row in _rows) // 进行中的那一步标失败
            {
                if (row.State == StepState.Running)
                {
                    row.State = StepState.Failed;
                    row.ChangedAt = Now;
                }
            }
            SetHeadline("没有成功");
            _detail = _lastError.Length > 0 ? _lastError : $"退出码 {code}，详见日志。";
            _copy.Visible = true;
            SetLogOpen(true);
        });
    }

    /// <summary>把动作切到界面线程执行；窗口已销毁时忽略。</summary>
    /// <param name="action">要执行的动作。</param>
    private void OnUi(Action action)
    {
        if (IsDisposed || !IsHandleCreated)
        {
            return;
        }
        try
        {
            BeginInvoke(action);
        }
        catch (InvalidOperationException)
        {
            // 窗口正在关闭
        }
    }
}
