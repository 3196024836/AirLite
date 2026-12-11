using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AirLite.Gui.Pages;

/// <summary>
/// 可收起的块：标题行整块可点（右侧可另放按钮），点一下展开、再点一下收起。
/// 展开时箭头转半圈、内容从上方 6px 落下淡入；收起时内容先淡出再折叠。减少动效时直接到位。
/// </summary>
internal sealed class Fold
{
    private readonly FrameworkElement body; // 可收起的内容
    private readonly RotateTransform turn = new(); // 箭头角度
    private readonly TranslateTransform drop = new(); // 内容落下
    private const double ArrowWidth = 32; // 箭头占宽
    private const double FocusPad = 8; // 焦点框和内容的间距
    private readonly TextBlock chevron; // 箭头
    private readonly Button toggle; // 整块标题按钮
    private readonly string headId; // 标题按钮的自动化编号
    private readonly string name; // 名字（读屏用）
    private bool open; // 展开着

    /// <summary>建一个可收起的块。</summary>
    /// <param name="head">标题行内容（整块可点）。</param>
    /// <param name="body">可收起的内容。</param>
    /// <param name="id">自动化编号后缀：整块标题是 btnFoldHead_id（箭头在里面，一个焦点框）。</param>
    /// <param name="name">名字（读屏用）。</param>
    /// <param name="right">标题行右侧的按钮（不参与展开收起；可空）。</param>
    public Fold(UIElement head, FrameworkElement body, string id, string name, UIElement? right = null)
    {
        this.body = body;
        this.name = name;
        chevron = new TextBlock
        {
            Text = "", FontFamily = Ui.IconFont, FontSize = 14, Width = ArrowWidth, TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = turn,
        };
        chevron.Paint(TextBlock.ForegroundProperty, "MutedBrush");
        DockPanel line = new(); // 标题行内容：标题 + （给右侧按钮留的空）+ 箭头
        DockPanel.SetDock(chevron, Dock.Right);
        line.Children.Add(chevron);
        if (right is not null)
        {
            Border gap = new() { Margin = new Thickness(8, 0, 0, 0) }; // 右侧按钮盖在这块空上
            gap.SetBinding(FrameworkElement.WidthProperty, new System.Windows.Data.Binding(nameof(FrameworkElement.ActualWidth)) { Source = right });
            DockPanel.SetDock(gap, Dock.Right);
            line.Children.Add(gap);
        }

        line.Children.Add(head);
        toggle = new Button
        {
            Content = new Border { Child = line, Padding = new Thickness(FocusPad, 4, FocusPad, 4), Background = Brushes.Transparent },
            Margin = new Thickness(-FocusPad, -4, -FocusPad, -4), // 焦点框离内容留点空，版面位置不变
            Style = (Style)Application.Current.FindResource("CardButton"),
        }; // 整块标题（含箭头，一个焦点框）
        toggle.Click += (_, _) => Toggle();
        headId = "btnFoldHead_" + id;
        Grid bar = new(); // 标题行：整块按钮在下，右侧按钮盖在上面
        bar.Children.Add(toggle);
        if (right is not null)
        {
            if (right is FrameworkElement r)
            {
                r.HorizontalAlignment = HorizontalAlignment.Right;
                r.VerticalAlignment = VerticalAlignment.Center;
                r.Margin = new Thickness(0, 0, ArrowWidth, 0);
            }

            bar.Children.Add(right);
        }

        body.RenderTransform = drop;
        Root.Children.Add(bar);
        Root.Children.Add(body);
        Set(false, false);
    }

    /// <summary>整块（标题行 + 内容）。</summary>
    public StackPanel Root { get; } = new();

    /// <summary>展开着。</summary>
    public bool IsOpen => open;

    /// <summary>用户点了展开或收起（参数是新状态）。代码调 <see cref="Set"/> 不触发。</summary>
    public event Action<bool>? Toggled;

    /// <summary>翻转（用户点击）。</summary>
    public void Toggle()
    {
        Set(!open, true);
        Toggled?.Invoke(open);
    }

    /// <summary>设成展开或收起。</summary>
    /// <param name="value">展开。</param>
    /// <param name="animate">播动画（代码按状态摆放时不播）。</param>
    public void Set(bool value, bool animate)
    {
        bool changed = value != open || body.Visibility != (value ? Visibility.Visible : Visibility.Collapsed); // 真的要变
        open = value;
        toggle.ToolTip = (open ? "收起" : "展开") + name;
        Ui.Ids(toggle, headId, (open ? "收起" : "展开") + name);
        double angle = open ? 180 : 0; // 箭头角度
        if (!animate || Motion.Reduced || !changed)
        {
            Motion.Set(turn, RotateTransform.AngleProperty, angle);
            Motion.Set(body, UIElement.OpacityProperty, 1);
            Motion.Set(drop, TranslateTransform.YProperty, 0);
            body.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        Motion.To(turn, RotateTransform.AngleProperty, angle, Motion.Base, Motion.Out);
        if (open)
        {
            body.Visibility = Visibility.Visible;
            Motion.To(body, UIElement.OpacityProperty, 1, Motion.Base, Motion.Out, 0);
            Motion.To(drop, TranslateTransform.YProperty, 0, Motion.Base, Motion.Out, -6);
            return;
        }

        Motion.To(body, UIElement.OpacityProperty, 0, Motion.Fast, Motion.In, null, () =>
        {
            if (!open)
            {
                body.Visibility = Visibility.Collapsed; // 淡出完才折叠（中途又点开就不折）
            }
        });
    }
}
