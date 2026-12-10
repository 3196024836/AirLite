using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace AirLite.Gui;

/// <summary>
/// 交互动效：开关滑动（全局类处理器，所有 SwitchCheck 自动生效）和可点卡片的悬停（边框变主色 + 上浮 2px）。
/// 只动变换、透明度和画刷颜色；减少动效时瞬间完成（由 <see cref="Motion"/> 统一处理）。
/// </summary>
internal static class Interact
{
    /// <summary>开关圆钮滑动距离：轨道 40 − 圆钮 16 − 两边各 3。</summary>
    private const double KnobTravel = 18; // 滑动距离

    /// <summary>启动时调用一次：给所有勾选框挂类处理器（只对带 knob/trackOn 部件的开关样式起作用）。</summary>
    public static void Start()
    {
        EventManager.RegisterClassHandler(typeof(CheckBox), ToggleButton.CheckedEvent, new RoutedEventHandler(OnToggled));
        EventManager.RegisterClassHandler(typeof(CheckBox), ToggleButton.UncheckedEvent, new RoutedEventHandler(OnToggled));
        EventManager.RegisterClassHandler(typeof(CheckBox), FrameworkElement.LoadedEvent, new RoutedEventHandler(OnLoaded));
    }

    /// <summary>开关加载：接手静态兜底，摆到当前状态（不播动画）。</summary>
    /// <param name="sender">勾选框。</param>
    /// <param name="e">事件。</param>
    private static void OnLoaded(object sender, RoutedEventArgs e) => Place(sender as CheckBox, 0);

    /// <summary>开关切换：滑过去。</summary>
    /// <param name="sender">勾选框。</param>
    /// <param name="e">事件。</param>
    private static void OnToggled(object sender, RoutedEventArgs e) => Place(sender as CheckBox, Motion.Base);

    /// <summary>把圆钮和主色轨道摆到勾选状态对应的位置。</summary>
    /// <param name="box">勾选框。</param>
    /// <param name="ms">时长（0 = 直接摆）。</param>
    private static void Place(CheckBox? box, int ms)
    {
        if (box?.Template?.FindName("knob", box) is not FrameworkElement knob || box.Template.FindName("trackOn", box) is not UIElement on)
        {
            return; // 不是开关样式，或模板还没套上
        }

        if (knob.ReadLocalValue(UIElement.RenderTransformProperty) is not TranslateTransform move)
        {
            move = new TranslateTransform(knob.RenderTransform is TranslateTransform t ? t.X : 0, 0); // 自己持有的变换（模板里那支是冻结的兜底）
            knob.RenderTransform = move;
        }

        bool isOn = box.IsChecked == true; // 开着
        Motion.To(move, TranslateTransform.XProperty, isOn ? KnobTravel : 0, ms, Motion.Out);
        Motion.To(on, UIElement.OpacityProperty, isOn ? 1 : 0, ms, Motion.Out);
    }

    /// <summary>
    /// 给可点的卡片加悬停：边框过渡到主色、整卡上浮 2px；移开后退回并重新挂回令牌画刷（跟主题走）。
    /// 事件挂在卡片自己身上，卡片被丢弃时一起回收，不留静态引用。
    /// </summary>
    /// <param name="card">卡片（边框画刷来自令牌 LineBrush）。</param>
    public static void Hover(Border card)
    {
        TranslateTransform lift = new(); // 上浮
        card.RenderTransform = lift;
        int turn = 0; // 第几次进出（移开动画播完时只在没再进来时才挂回令牌）
        card.MouseEnter += (_, _) =>
        {
            turn++;
            SolidColorBrush brush = Owned(card); // 自己的画刷
            Motion.ColorTo(brush, Token(card, "AccentColor"), Motion.Fast);
            Motion.To(lift, TranslateTransform.YProperty, -4, Motion.Base, Motion.Out);
        };
        card.MouseLeave += (_, _) =>
        {
            int mine = ++turn; // 这次移开
            SolidColorBrush brush = Owned(card); // 自己的画刷
            Motion.ColorTo(brush, Token(card, "LineColor"), Motion.Fast, () =>
            {
                if (mine == turn)
                {
                    card.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
                }
            });
            Motion.To(lift, TranslateTransform.YProperty, 0, Motion.Fast, Motion.Out);
        };
        card.Cursor = Cursors.Hand;
    }

    /// <summary>卡片当前边框换成自己持有的可变画刷（从当前颜色开始过渡）。</summary>
    /// <param name="card">卡片。</param>
    /// <returns>可变画刷。</returns>
    private static SolidColorBrush Owned(Border card)
    {
        if (card.BorderBrush is SolidColorBrush { IsFrozen: false } own && card.ReadLocalValue(Border.BorderBrushProperty) == own)
        {
            return own;
        }

        SolidColorBrush brush = new((card.BorderBrush as SolidColorBrush)?.Color ?? Token(card, "LineColor")); // 新画刷
        card.BorderBrush = brush;
        return brush;
    }

    /// <summary>取令牌颜色。</summary>
    /// <param name="element">从它往上找资源。</param>
    /// <param name="key">颜色键。</param>
    /// <returns>颜色。</returns>
    private static Color Token(FrameworkElement element, string key) => element.TryFindResource(key) is Color color ? color : Colors.Transparent;
}
