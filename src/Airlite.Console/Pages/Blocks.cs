using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace AirLite.Gui.Pages;

/// <summary>
/// 0.4 各页共用的骨架件：页面外框、卡片、卡片标题、矢量图标、状态圆点、进场错峰。
/// 只拼令牌和现成样式，不另起颜色和数字（规范见 airlite-ui 技能“页面模板”）。
/// </summary>
internal static class Blocks
{
    /// <summary>正在淡出换字的文本块 → 要换成的字（淡出途中又改回旧字时，靠它作废旧的那次，不会最后显示过期的字）。</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TextBlock, string> SwapTargets = new();

    /// <summary>页面外框：滚动 + 居中 + 页边距 32/24。</summary>
    /// <param name="body">页面内容（自上而下的卡片）。</param>
    /// <returns>滚动容器。</returns>
    public static ScrollViewer Page(StackPanel body)
    {
        body.Margin = new Thickness(32, 24, 32, 32);
        body.SetResourceReference(FrameworkElement.MaxWidthProperty, "PageWidth"); // 和 XAML 页同一个页宽
        return new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
    }

    /// <summary>卡片：Surface 底、Line 1px 描边、圆角 14、内边距 24、下间距 16。</summary>
    /// <param name="child">内容。</param>
    /// <param name="id">自动化 id。</param>
    /// <param name="name">无障碍名字（可空）。</param>
    /// <returns>卡片。</returns>
    public static Border Card(UIElement child, string id, string? name = null)
    {
        Border card = new()
        {
            Child = child, CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1), Padding = new Thickness(24),
            Margin = new Thickness(0, 0, 0, 16),
        }; // 卡片
        Ui.Ids(card, id, name);
        return card.Paint(Border.BackgroundProperty, "SurfaceBrush").Paint(Border.BorderBrushProperty, "LineBrush");
    }

    /// <summary>卡片标题行：左边标题（16 半粗）+ 可选说明（12 弱色），右边可放按钮。</summary>
    /// <param name="title">标题。</param>
    /// <param name="hint">说明（空串不显示）。</param>
    /// <param name="right">右侧元素（可空）。</param>
    /// <returns>标题行。</returns>
    public static DockPanel Head(string title, string hint = "", UIElement? right = null)
    {
        DockPanel row = new() { Margin = new Thickness(0, 0, 0, 16), LastChildFill = true }; // 一行
        if (right is not null)
        {
            DockPanel.SetDock(right, Dock.Right);
            if (right is FrameworkElement element)
            {
                element.VerticalAlignment = VerticalAlignment.Center;
            }

            row.Children.Add(right);
        }

        StackPanel words = new() { VerticalAlignment = VerticalAlignment.Center }; // 文字
        words.Children.Add(Ui.Text(title, 16, Tone.Ink_, true));
        if (hint.Length > 0)
        {
            TextBlock sub = Ui.Text(hint, 12, Tone.Muted); // 说明
            sub.TextWrapping = TextWrapping.Wrap;
            sub.Margin = new Thickness(0, 4, 0, 0);
            words.Children.Add(sub);
        }

        row.Children.Add(words);
        return row;
    }

    /// <summary>矢量图标（Icons.xaml 的 24 网格 Path 套 Viewbox），颜色走令牌。</summary>
    /// <param name="key">图标键，如 IcShieldCheck。</param>
    /// <param name="size">显示尺寸。</param>
    /// <param name="brush">画刷令牌键。</param>
    /// <returns>(外层 Viewbox, 里面的 Path)。</returns>
    public static (Viewbox Box, Path Glyph) Icon(string key, double size, string brush)
    {
        Path glyph = new() { Width = 24, Height = 24, Data = (Geometry)Application.Current.FindResource(key) }; // 图标
        glyph.Paint(Shape.FillProperty, brush);
        return (new Viewbox { Width = size, Height = size, Child = glyph }, glyph);
    }

    /// <summary>状态圆点格（28×28，圆角 10）：通过打勾、没过打叉、其它画小点。</summary>
    /// <param name="tone">色调。</param>
    /// <param name="glyph">字形（空串画实心小圆点）。</param>
    /// <returns>圆点格。</returns>
    public static Border Dot(Tone tone, string glyph)
    {
        UIElement child = glyph.Length > 0
            ? Kit.Glyph(glyph, 12, tone.Ink)
            : new Ellipse { Width = 8, Height = 8 }.Paint(Shape.FillProperty, tone.Ink); // 内容
        if (child is FrameworkElement element)
        {
            element.HorizontalAlignment = HorizontalAlignment.Center;
            element.VerticalAlignment = VerticalAlignment.Center;
        }

        return new Border { Width = 28, Height = 28, CornerRadius = new CornerRadius(10), Child = child }.Paint(Border.BackgroundProperty, tone.Soft);
    }

    /// <summary>证据文字（等宽 12，弱色）：IP、端口、URL。</summary>
    /// <param name="text">文字。</param>
    /// <returns>文本块。</returns>
    public static TextBlock Mono(string text)
    {
        TextBlock block = Ui.Text(text, 12, Tone.Muted); // 文字
        block.Paint(TextBlock.FontFamilyProperty, "FontMono");
        block.TextTrimming = TextTrimming.CharacterEllipsis;
        return block;
    }

    /// <summary>一行“标签：值”（左 120 宽标签，右值），设置类表格用。</summary>
    /// <param name="label">标签。</param>
    /// <param name="value">值元素。</param>
    /// <returns>一行。</returns>
    public static DockPanel Field(string label, UIElement value)
    {
        DockPanel row = new() { Margin = new Thickness(0, 0, 0, 12) }; // 一行
        TextBlock name = Ui.Text(label, 13, Tone.Muted); // 标签
        name.Width = 120;
        name.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(name, Dock.Left);
        row.Children.Add(name);
        row.Children.Add(value);
        return row;
    }

    /// <summary>
    /// 列表进场：每个子元素从下方 8px 淡入，相邻错开 Stagger。只动透明度和位移；减少动效时直接到位。
    /// 子元素已有自己的 RenderTransform（如悬停用的位移）时沿用它，不覆盖。
    /// </summary>
    /// <param name="panel">列表容器。</param>
    /// <param name="first">从第几个开始（前面的不动）。</param>
    public static void Stagger(Panel panel, int first = 0)
    {
        int i = 0; // 第几个
        foreach (UIElement child in panel.Children.OfType<UIElement>().Skip(first))
        {
            if (child.RenderTransform is not TranslateTransform move || move.IsFrozen)
            {
                move = new TranslateTransform();
                child.RenderTransform = move;
            }

            int delay = i * Motion.Stagger; // 错峰
            Motion.To(child, UIElement.OpacityProperty, 1, Motion.Page, Motion.Out, 0, null, delay);
            Motion.To(move, TranslateTransform.YProperty, 0, Motion.Page, Motion.Out, 8, null, delay);
            i++;
        }
    }

    /// <summary>换文字：旧字 Fast 淡出，换字后 Base 从下方 6px 上移淡入（文字没变不动）。</summary>
    /// <param name="block">文本块。</param>
    /// <param name="text">新文字。</param>
    public static void SwapText(TextBlock block, string text)
    {
        string shown = SwapTargets.TryGetValue(block, out string? pending) ? pending : block.Text; // 正在换成的字（没在换就是当前字）
        if (shown == text)
        {
            return;
        }

        if (block.Text.Length == 0 || Motion.Reduced || !block.IsVisible)
        {
            SwapTargets.Remove(block); // 作废还没换完的那次
            Motion.Set(block, UIElement.OpacityProperty, 1);
            block.Text = text;
            return;
        }

        SwapTargets.AddOrUpdate(block, text);

        if (block.RenderTransform is not TranslateTransform move || move.IsFrozen)
        {
            move = new TranslateTransform();
            block.RenderTransform = move;
        }

        Motion.To(block, UIElement.OpacityProperty, 0, Motion.Fast, Motion.Out, null, () =>
        {
            if (!SwapTargets.TryGetValue(block, out string? want) || want != text)
            {
                return; // 淡出途中又换了别的字（新那次会接着做）或已直接写好
            }

            SwapTargets.Remove(block);
            block.Text = text;
            Motion.To(block, UIElement.OpacityProperty, 1, Motion.Base, Motion.Out);
            Motion.To(move, TranslateTransform.YProperty, 0, Motion.Base, Motion.Out, 6);
        });
    }
}
