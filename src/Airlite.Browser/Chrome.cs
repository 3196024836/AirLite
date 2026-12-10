using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace Airlite.Browser;

/// <summary>工具栏外观：配色、图标字体、圆角路径。</summary>
internal static class Chrome
{
    private static IReadOnlyDictionary<string, uint> tokens = Palette.Light; // 当前这套颜色

    /// <summary>当前是不是深色。</summary>
    public static bool IsDark { get; private set; }

    /// <summary>换一套颜色（调用方负责重画）。</summary>
    /// <param name="dark">是否深色。</param>
    public static void Use(bool dark)
    {
        IsDark = dark;
        tokens = Palette.Of(dark);
    }

    /// <summary>按令牌名取色。</summary>
    /// <param name="name">令牌名（同 tokens.css，去掉 --）。</param>
    /// <returns>颜色。</returns>
    public static Color Tok(string name) => Color.FromArgb(unchecked((int)tokens[name]));

    /// <summary>工具栏底色（chrome）。</summary>
    public static Color Bar => Tok("Chrome");

    /// <summary>选中标签底色（surface）。</summary>
    public static Color Surface => Tok("Surface");

    /// <summary>分隔线（line）。</summary>
    public static Color Line => Tok("Line");

    /// <summary>主要文字（ink）。</summary>
    public static Color Ink => Tok("Ink");

    /// <summary>次要文字（muted）。</summary>
    public static Color Sub => Tok("Muted");

    /// <summary>禁用文字（faint）。</summary>
    public static Color Faint => Tok("Faint");

    /// <summary>悬停底色（soft）。</summary>
    public static Color Hover => Tok("Soft");

    /// <summary>按下底色（selected）。</summary>
    public static Color Press => Tok("Selected");

    /// <summary>地址栏底色（soft）。</summary>
    public static Color Field => Tok("Soft");

    /// <summary>强调色（accent，地址栏获得焦点时的描边）。</summary>
    public static Color Blue => Tok("Accent");

    /// <summary>图标字体（Win11 用 Fluent，Win10 退回 MDL2）。</summary>
    public static readonly string IconFamily = FontFamily.Families.Any(f => f.Name == "Segoe Fluent Icons")
        ? "Segoe Fluent Icons"
        : "Segoe MDL2 Assets";

    /// <summary>圆角矩形路径。</summary>
    /// <param name="r">矩形。</param>
    /// <param name="radius">圆角半径。</param>
    /// <returns>路径（用完要释放）。</returns>
    public static GraphicsPath Round(RectangleF r, float radius)
    {
        float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height)); // 直径
        GraphicsPath path = new(); // 路径
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}

/// <summary>图标按钮：圆角、悬停 / 按下变色、禁用变淡；读屏名用中文说明。</summary>
internal sealed class IconButton : Button
{
    private readonly ToolTip tip = new(); // 悬停提示
    private bool hover; // 鼠标在上面
    private bool down; // 按下中

    /// <summary>创建图标按钮。</summary>
    /// <param name="glyph">图标字符。</param>
    /// <param name="name">中文名（提示和读屏）。</param>
    public IconButton(string glyph, string name)
    {
        Text = glyph;
        AccessibleName = name;
        Width = 34;
        Dock = DockStyle.Left;
        Margin = Padding.Empty;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        TabStop = false;
        Cursor = Cursors.Hand;
        Font = new Font(Chrome.IconFamily, 10.5f);
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
        tip.SetToolTip(this, name);
    }

    /// <inheritdoc />
    protected override void OnMouseEnter(EventArgs e)
    {
        hover = true;
        Invalidate();
        base.OnMouseEnter(e);
    }

    /// <inheritdoc />
    protected override void OnMouseLeave(EventArgs e)
    {
        hover = false;
        down = false;
        Invalidate();
        base.OnMouseLeave(e);
    }

    /// <inheritdoc />
    protected override void OnMouseDown(MouseEventArgs mevent)
    {
        down = true;
        Invalidate();
        base.OnMouseDown(mevent);
    }

    /// <inheritdoc />
    protected override void OnMouseUp(MouseEventArgs mevent)
    {
        down = false;
        Invalidate();
        base.OnMouseUp(mevent);
    }

    /// <inheritdoc />
    protected override void OnEnabledChanged(EventArgs e)
    {
        Invalidate();
        base.OnEnabledChanged(e);
    }

    /// <inheritdoc />
    protected override void OnPaint(PaintEventArgs pevent)
    {
        Graphics g = pevent.Graphics; // 画布
        g.Clear(Parent?.BackColor ?? Chrome.Bar);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        if (Enabled && (hover || down))
        {
            using GraphicsPath path = Chrome.Round(new RectangleF(2, 3, Width - 4, Height - 6), 6);
            using SolidBrush fill = new(down ? Chrome.Press : Chrome.Hover);
            g.FillPath(fill, path);
        }

        TextRenderer.DrawText(g, Text, Font, ClientRectangle, Enabled ? Chrome.Ink : Chrome.Faint,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            tip.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary>圆角地址栏：左边一个小图标，里面是无边框输入框；获得焦点时蓝色描边。</summary>
internal sealed class AddressBar : Panel
{
    private string glyph = "\uE774"; // 左侧图标（默认地球）

    /// <summary>输入框。</summary>
    public TextBox Box { get; } = new()
    {
        BorderStyle = BorderStyle.None, BackColor = Chrome.Field, ForeColor = Chrome.Ink, AccessibleName = "地址栏",
    };

    /// <summary>创建地址栏。</summary>
    public AddressBar()
    {
        Dock = DockStyle.Fill;
        BackColor = Chrome.Bar;
        Padding = new Padding(30, 0, 12, 0);
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
        Box.Font = new Font("Microsoft YaHei UI", 9.5f);
        Controls.Add(Box);
        Box.GotFocus += (_, _) => Invalidate();
        Box.LostFocus += (_, _) => Invalidate();
    }

    /// <summary>换主题后刷新颜色（输入框是系统控件，底色要显式设）。</summary>
    public void ApplyTheme()
    {
        BackColor = Chrome.Bar;
        Box.BackColor = Chrome.Field;
        Box.ForeColor = Chrome.Ink;
        Invalidate();
    }

    /// <summary>左侧图标（https 显示锁，其它显示地球）。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string Glyph
    {
        get => glyph;
        set
        {
            if (glyph != value)
            {
                glyph = value;
                Invalidate();
            }
        }
    }

    /// <inheritdoc />
    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        Box.SetBounds(Padding.Left, (Height - Box.PreferredHeight) / 2 + 1, Math.Max(0, Width - Padding.Horizontal), Box.PreferredHeight);
    }

    /// <inheritdoc />
    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics; // 画布
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        RectangleF pill = new(1, 5, Width - 3, Height - 11); // 圆角框
        using (GraphicsPath path = Chrome.Round(pill, pill.Height / 2))
        {
            using SolidBrush fill = new(Chrome.Field);
            g.FillPath(fill, path);
            if (Box.Focused)
            {
                using Pen pen = new(Chrome.Blue, 1.5f);
                g.DrawPath(pen, path);
            }
        }

        using Font icon = new(Chrome.IconFamily, 9f);
        TextRenderer.DrawText(g, glyph, icon, new Rectangle(8, 0, 20, Height), Chrome.Sub,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }
}

/// <summary>
/// 状态胶囊：圆点（或图标）+ 文字，底色是状态的浅色、文字是状态色；宽度随文字（有上限）。
/// 颜色在画的时候按令牌名现取，换主题后只要重画。
/// </summary>
internal sealed class Badge : Control
{
    private string glyph = string.Empty; // 图标；空 = 画圆点
    private string status = "Idle"; // 状态令牌名：Idle / Warn / Ok / Bad；Neutral = 中性（soft 底、ink 字）

    /// <summary>创建徽章。</summary>
    /// <param name="name">读屏名。</param>
    public Badge(string name)
    {
        AccessibleName = name;
        AccessibleRole = AccessibleRole.StaticText;
        Dock = DockStyle.Right;
        Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
    }

    /// <summary>最大宽度。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int MaxWidth { get; set; } = 420;

    /// <summary>当前状态令牌名（测试和读屏用）。</summary>
    public string Status => status;

    /// <summary>设置内容；文字为空时隐藏。</summary>
    /// <param name="icon">图标字符；空串画圆点。</param>
    /// <param name="text">文字。</param>
    /// <param name="state">状态令牌名：Idle / Warn / Ok / Bad / Neutral。</param>
    public void Set(string icon, string text, string state)
    {
        glyph = icon;
        status = state;
        Text = text;
        AccessibleDescription = text;
        Visible = text.Length > 0;
        int need = TextRenderer.MeasureText(text, Font).Width + 44; // 圆点 + 文字 + 内边距
        Width = Math.Min(MaxWidth, need);
        Invalidate();
    }

    /// <inheritdoc />
    protected override void OnPaint(PaintEventArgs e)
    {
        bool neutral = status == "Neutral"; // 中性（出口信息）
        Color back = neutral ? Chrome.Field : Chrome.Tok(status + "Soft"); // 底色
        Color fore = neutral ? Chrome.Ink : Chrome.Tok(status); // 文字色
        Color dot = neutral ? Chrome.Sub : fore; // 圆点 / 图标色
        Graphics g = e.Graphics; // 画布
        g.Clear(Parent?.BackColor ?? Chrome.Bar);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        RectangleF pill = new(4, 7, Width - 8, Height - 14); // 胶囊
        using (GraphicsPath path = Chrome.Round(pill, pill.Height / 2))
        using (SolidBrush brush = new(back))
        {
            g.FillPath(brush, path);
        }

        if (glyph.Length == 0)
        {
            using SolidBrush brush = new(dot);
            g.FillEllipse(brush, 15, Height / 2f - 3.5f, 7, 7);
        }
        else
        {
            using Font icon = new(Chrome.IconFamily, 9f);
            TextRenderer.DrawText(g, glyph, icon, new Rectangle(10, 0, 18, Height), dot,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        TextRenderer.DrawText(g, Text, Font, new Rectangle(30, 0, Width - 42, Height), fore,
            TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
    }
}
