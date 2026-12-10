using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace Airlite.Browser;

/// <summary>
/// 标签栏 + 页面区（代替 WinForms TabControl：它的标签条底色和 3D 边框由系统画，深色主题下盖不掉）。
/// 标签条自己画：圆角 10，选中项用 surface 底色，选中项右侧有关闭叉；页面区一次只显示选中的那一页。
/// </summary>
internal sealed class TabStrip : Control
{
    private const int TabMax = 200; // 单个标签最宽
    private const int TabMin = 96; // 单个标签最窄
    private const int Gap = 4; // 标签间距
    private const int Close = 22; // 关闭叉的点击区宽
    private readonly List<BrowserTab> pages = []; // 全部标签
    private readonly ToolTip tip = new(); // 悬停提示（标题太长时看全名）
    private int hover = -1; // 鼠标所在标签
    private bool hoverClose; // 鼠标在关闭叉上
    private bool hoverAdd; // 鼠标在新建按钮上

    /// <summary>创建标签栏。</summary>
    /// <param name="host">页面区（BrowserTab 放在这里）。</param>
    public TabStrip(Control host)
    {
        Host = host;
        Dock = DockStyle.Top;
        Height = 38;
        AccessibleName = "标签页";
        AccessibleRole = AccessibleRole.PageTabList;
        Font = new Font("Microsoft YaHei UI", 9f);
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
    }

    /// <summary>选中的标签变了。</summary>
    public event EventHandler? SelectedChanged;

    /// <summary>点了“新标签”。</summary>
    public event EventHandler? AddRequested;

    /// <summary>点了某个标签的关闭叉。</summary>
    public event EventHandler<BrowserTab>? CloseRequested;

    /// <summary>页面区。</summary>
    public Control Host { get; }

    /// <summary>全部标签（只读）。</summary>
    public IReadOnlyList<BrowserTab> Pages => pages;

    /// <summary>选中的标签。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public BrowserTab? Selected { get; private set; }

    /// <summary>加一个标签并选中它。</summary>
    /// <param name="tab">标签。</param>
    public void Add(BrowserTab tab)
    {
        pages.Add(tab);
        tab.Visible = false;
        tab.Dock = DockStyle.Fill;
        tab.TextChanged += OnPageText;
        Host.Controls.Add(tab);
        Select(tab);
    }

    /// <summary>移除一个标签；移除的是选中项时选中它右边（没有就左边）的那个。</summary>
    /// <param name="tab">标签。</param>
    public void Remove(BrowserTab tab)
    {
        int index = pages.IndexOf(tab); // 位置
        if (index < 0)
        {
            return;
        }

        pages.RemoveAt(index);
        tab.TextChanged -= OnPageText;
        Host.Controls.Remove(tab);
        if (Selected == tab)
        {
            Selected = null;
            if (pages.Count > 0)
            {
                Select(pages[Math.Min(index, pages.Count - 1)]);
                return;
            }
        }

        Invalidate();
    }

    /// <summary>选中一个标签：先显示新页再藏旧页，避免中间闪出空白。</summary>
    /// <param name="tab">标签。</param>
    public void Select(BrowserTab tab)
    {
        if (Selected == tab)
        {
            return;
        }

        BrowserTab? old = Selected; // 原选中
        Selected = tab;
        tab.Visible = true;
        tab.BringToFront();
        if (old is not null)
        {
            old.Visible = false;
        }

        Invalidate();
        SelectedChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>标签标题变了：重画。</summary>
    /// <param name="sender">标签。</param>
    /// <param name="e">参数。</param>
    private void OnPageText(object? sender, EventArgs e) => Invalidate();

    /// <summary>每个标签的宽度：放得下就 TabMax，放不下平均分，最窄 TabMin。</summary>
    /// <returns>宽度。</returns>
    private int TabWidth()
    {
        int room = Width - 8 - AddWidth - 8; // 可用宽度
        int each = pages.Count == 0 ? TabMax : room / pages.Count - Gap; // 平均宽度
        return Math.Clamp(each, TabMin, TabMax);
    }

    private const int AddWidth = 30; // 新建按钮宽

    /// <summary>第 i 个标签的区域。</summary>
    /// <param name="i">序号。</param>
    /// <returns>区域。</returns>
    private Rectangle TabRect(int i)
    {
        int w = TabWidth(); // 宽
        return new Rectangle(8 + i * (w + Gap), 6, w, Height - 10);
    }

    /// <summary>新建按钮的区域（紧跟最后一个标签）。</summary>
    /// <returns>区域。</returns>
    private Rectangle AddRect()
    {
        int x = pages.Count == 0 ? 8 : TabRect(pages.Count - 1).Right + Gap; // 左边
        return new Rectangle(x, 7, AddWidth, Height - 12);
    }

    /// <summary>关闭叉的区域（只在选中或悬停的标签上显示；只剩一个标签时不显示）。</summary>
    /// <param name="tab">标签区域。</param>
    /// <returns>区域。</returns>
    private static Rectangle CloseRect(Rectangle tab) => new(tab.Right - Close - 4, tab.Y + (tab.Height - 20) / 2, Close, 20);

    /// <summary>这个标签上要不要画关闭叉。</summary>
    /// <param name="i">序号。</param>
    /// <returns>是否。</returns>
    private bool ShowsClose(int i) => pages.Count > 1 && (pages[i] == Selected || i == hover);

    /// <inheritdoc />
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int over = -1; // 鼠标下的标签
        for (int i = 0; i < pages.Count; i++)
        {
            if (TabRect(i).Contains(e.Location))
            {
                over = i;
            }
        }

        bool overClose = over >= 0 && ShowsClose(over) && CloseRect(TabRect(over)).Contains(e.Location); // 在关闭叉上
        bool overAdd = AddRect().Contains(e.Location); // 在新建按钮上
        if (over != hover || overClose != hoverClose || overAdd != hoverAdd)
        {
            if (over != hover)
            {
                tip.SetToolTip(this, over >= 0 ? pages[over].Text : overAdd ? "新标签" : string.Empty);
            }

            hover = over;
            hoverClose = overClose;
            hoverAdd = overAdd;
            Cursor = over >= 0 || overAdd ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }
    }

    /// <inheritdoc />
    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        hover = -1;
        hoverClose = false;
        hoverAdd = false;
        Invalidate();
    }

    /// <inheritdoc />
    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (AddRect().Contains(e.Location) && e.Button == MouseButtons.Left)
        {
            AddRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        for (int i = 0; i < pages.Count; i++)
        {
            Rectangle r = TabRect(i); // 区域
            if (!r.Contains(e.Location))
            {
                continue;
            }

            bool close = e.Button == MouseButtons.Middle || (e.Button == MouseButtons.Left && ShowsClose(i) && CloseRect(r).Contains(e.Location)); // 关闭
            if (close)
            {
                if (pages.Count > 1)
                {
                    CloseRequested?.Invoke(this, pages[i]);
                }
            }
            else if (e.Button == MouseButtons.Left)
            {
                Select(pages[i]);
            }

            return;
        }
    }

    /// <inheritdoc />
    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics; // 画布
        g.Clear(Chrome.Bar);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using Font icon = new(Chrome.IconFamily, 8.5f);
        for (int i = 0; i < pages.Count; i++)
        {
            Rectangle r = TabRect(i); // 区域
            bool selected = pages[i] == Selected; // 选中
            if (selected || i == hover)
            {
                using GraphicsPath path = Chrome.Round(r, 10);
                using SolidBrush fill = new(selected ? Chrome.Surface : Chrome.Hover);
                g.FillPath(fill, path);
                if (selected)
                {
                    using Pen line = new(Chrome.Line);
                    g.DrawPath(line, path);
                }
            }

            Color ink = selected ? Chrome.Ink : Chrome.Sub; // 文字色
            TextRenderer.DrawText(g, pages[i].Glyph, icon, new Rectangle(r.X + 10, r.Y, 16, r.Height), ink,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            int right = ShowsClose(i) ? Close + 6 : 10; // 右侧留白
            TextRenderer.DrawText(g, pages[i].Text, Font, new Rectangle(r.X + 32, r.Y, r.Width - 32 - right, r.Height), ink,
                TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            if (ShowsClose(i))
            {
                Rectangle c = CloseRect(r); // 关闭叉
                if (i == hover && hoverClose)
                {
                    using GraphicsPath dot = Chrome.Round(c, 6);
                    using SolidBrush fill = new(Chrome.Press);
                    g.FillPath(fill, dot);
                }

                TextRenderer.DrawText(g, "\uE711", icon, c, Chrome.Sub,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }
        }

        Rectangle add = AddRect(); // 新建按钮
        if (hoverAdd)
        {
            using GraphicsPath path = Chrome.Round(add, 6);
            using SolidBrush fill = new(Chrome.Hover);
            g.FillPath(fill, path);
        }

        using Font plus = new(Chrome.IconFamily, 9.5f);
        TextRenderer.DrawText(g, "\uE710", plus, add, Chrome.Sub,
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
