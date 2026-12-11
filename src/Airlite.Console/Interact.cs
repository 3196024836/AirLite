using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace AirLite.Gui;

/// <summary>
/// 交互动效：开关三态（全局类处理器，所有 SwitchCheck 自动生效）和可点卡片的悬停（边框变主色 + 上浮 2px）。
/// 开关三态：关 = 暗轨道；开 = 主色轨道 + 光晕亮一下再稳住 + 一道光流过（<see cref="HeroProperty"/> 的开关开着时每 2.6 秒流一次）；
/// 锁住 = 轨道变淡、虚线描边、锁梁从上方扣下并荡开一圈。
/// 只动变换、透明度和画刷颜色；减少动效时瞬间完成（由 <see cref="Motion"/> 统一处理）。
/// </summary>
internal static class Interact
{
    /// <summary>开关圆钮滑动距离：轨道 40 − 圆钮 16 − 两边各 3。</summary>
    private const double KnobTravel = 18; // 滑动距离

    /// <summary>光带宽度（模板里 flow 的宽）：停在 −宽度 处正好整条藏在轨道左边外面。</summary>
    private const double FlowWidth = 16; // 光带宽

    /// <summary>光带走到的终点（轨道宽 40，出了右边就看不见）。</summary>
    private const double FlowEnd = 40; // 光带终点

    /// <summary>开着时光晕的稳定亮度。</summary>
    private const double GlowOn = 0.45; // 光晕稳定值

    /// <summary>刚打开那一下光晕的峰值。</summary>
    private const double GlowPeak = 0.9; // 光晕峰值

    /// <summary>锁住时轨道的透明度。</summary>
    private const double TrackLocked = 0.4; // 锁住时轨道

    /// <summary>主开关光流一圈的时长：前 900 毫秒流过，后面停着。</summary>
    private const int FlowCycle = 2600; // 一圈

    /// <summary>主开关光流的帧率：一道细光带横移，30 帧看不出卡顿。</summary>
    private const int FlowFrameRate = 30; // 帧率

    /// <summary>是不是“主开关”（例如反代总开关）：开着时光带循环流动，表示“正在通电”。普通开关只在打开那一下流一次。</summary>
    public static readonly DependencyProperty HeroProperty = DependencyProperty.RegisterAttached(
        "Hero", typeof(bool), typeof(Interact), new PropertyMetadata(false));

    /// <summary>读主开关标记。</summary>
    /// <param name="element">开关。</param>
    /// <returns>是主开关返回 true。</returns>
    public static bool GetHero(DependencyObject element) => (bool)element.GetValue(HeroProperty);

    /// <summary>标成主开关（建开关时设一次）。</summary>
    /// <param name="element">开关。</param>
    /// <param name="value">是否主开关。</param>
    public static void SetHero(DependencyObject element, bool value) => element.SetValue(HeroProperty, value);

    /// <summary>主开关各自的光流循环（只给主开关建；主开关是建一次、就地更新的长期元素）。</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<CheckBox, Loop> Flows = new(); // 开关 → 光流循环

    /// <summary>开关是否锁住（条件不满足、不能开）。只在关着时生效；开着永远能关。</summary>
    public static readonly DependencyProperty LockedProperty = DependencyProperty.RegisterAttached(
        "Locked", typeof(bool), typeof(Interact), new PropertyMetadata(false, OnLockedChanged));

    /// <summary>锁住时点一下给用户看的原因（空则不提示）。</summary>
    public static readonly DependencyProperty LockedReasonProperty = DependencyProperty.RegisterAttached(
        "LockedReason", typeof(string), typeof(Interact), new PropertyMetadata(""));

    /// <summary>读锁状态。</summary>
    /// <param name="element">开关。</param>
    /// <returns>锁住返回 true。</returns>
    public static bool GetLocked(DependencyObject element) => (bool)element.GetValue(LockedProperty);

    /// <summary>设锁状态：锁住时圆钮上落下一把锁，点击不改变状态，只抖一下并说明原因。</summary>
    /// <param name="element">开关。</param>
    /// <param name="value">是否锁住。</param>
    public static void SetLocked(DependencyObject element, bool value) => element.SetValue(LockedProperty, value);

    /// <summary>读锁住的原因。</summary>
    /// <param name="element">开关。</param>
    /// <returns>原因。</returns>
    public static string GetLockedReason(DependencyObject element) => (string)element.GetValue(LockedReasonProperty);

    /// <summary>设锁住的原因。</summary>
    /// <param name="element">开关。</param>
    /// <param name="value">原因。</param>
    public static void SetLockedReason(DependencyObject element, string value) => element.SetValue(LockedReasonProperty, value);

    /// <summary>
    /// 启动时调用一次：给所有勾选框挂类处理器（只对带 knob/trackOn 部件的开关样式起作用）。
    /// 不挂 Loaded 类处理器：WPF 只给自己挂了 Loaded 实例处理器（或样式、模板里有）的元素广播 Loaded，类处理器永远收不到；
    /// 模板还没套上时改由 <see cref="PlaceWhenLoaded"/> 挂一次性实例处理器。
    /// </summary>
    public static void Start()
    {
        EventManager.RegisterClassHandler(typeof(CheckBox), UIElement.PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler(OnPress));
        EventManager.RegisterClassHandler(typeof(CheckBox), UIElement.PreviewKeyDownEvent, new KeyEventHandler(OnKey));
        EventManager.RegisterClassHandler(typeof(CheckBox), ToggleButton.CheckedEvent, new RoutedEventHandler(OnToggled));
        EventManager.RegisterClassHandler(typeof(CheckBox), ToggleButton.UncheckedEvent, new RoutedEventHandler(OnToggled));
    }

    /// <summary>锁状态变了：锁落下或收起。</summary>
    /// <param name="d">开关。</param>
    /// <param name="e">变化。</param>
    private static void OnLockedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is CheckBox box)
        {
            if (box.IsLoaded)
            {
                PlaceLock(box, Motion.State);
            }
            else
            {
                PlaceWhenLoaded(box); // 页面先算好锁再挂上界面：模板还没套上，等加载后直接摆到位
            }
        }
    }

    /// <summary>正在等加载的开关（同一颗只挂一个一次性处理器）。</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<CheckBox, RoutedEventHandler> Waiting = new(); // 开关 → 它的一次性处理器

    /// <summary>开关还没加载（模板没套上，找不到圆钮和锁）：挂一个一次性 Loaded 实例处理器，加载后把圆钮和锁直接摆到当前状态。</summary>
    /// <param name="box">勾选框。</param>
    private static void PlaceWhenLoaded(CheckBox box)
    {
        if (Waiting.TryGetValue(box, out _))
        {
            return; // 已经在等了
        }

        RoutedEventHandler? once = null; // 一次性处理器
        once = (_, _) =>
        {
            box.Loaded -= once;
            Waiting.Remove(box);
            Place(box, 0);
        };
        Waiting.Add(box, once);
        box.Loaded += once;
    }

    /// <summary>鼠标按下：锁住的开关挡下这一击（不进入 Click）。</summary>
    /// <param name="sender">勾选框。</param>
    /// <param name="e">事件。</param>
    private static void OnPress(object sender, MouseButtonEventArgs e) => Refuse(sender as CheckBox, e);

    /// <summary>空格或回车：锁住的开关同样挡下。</summary>
    /// <param name="sender">勾选框。</param>
    /// <param name="e">事件。</param>
    private static void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Space or Key.Enter)
        {
            Refuse(sender as CheckBox, e);
        }
    }

    /// <summary>被锁挡下时：标记已处理、整颗开关抖一下、提示原因。</summary>
    /// <param name="box">勾选框。</param>
    /// <param name="e">要标记已处理的事件。</param>
    private static void Refuse(CheckBox? box, RoutedEventArgs e)
    {
        if (box is not null && Refuse(box))
        {
            e.Handled = true;
        }
    }

    /// <summary>开关锁着就挡下：整颗开关抖一下、提示原因。鼠标、键盘、读屏切换（<see cref="ActionSwitch"/>）共用。</summary>
    /// <param name="box">勾选框。</param>
    /// <returns>true = 挡下了，不能切换。</returns>
    internal static bool Refuse(CheckBox box)
    {
        if (!SwitchLogic.Blocked(box.IsChecked == true, GetLocked(box)))
        {
            return false;
        }

        if (box.ReadLocalValue(UIElement.RenderTransformProperty) is not TranslateTransform move)
        {
            move = new TranslateTransform(); // 自己持有的平移（抖动用）
            box.RenderTransform = move;
        }

        Motion.Shake(move);
        if (box.Template?.FindName("lockShackle", box) is FrameworkElement shackle)
        {
            Motion.To(Own<TranslateTransform>(shackle), TranslateTransform.YProperty, 0, Motion.State, Motion.Pop, -3); // 锁梁被拽一下又弹回：锁是扣死的
        }

        string reason = GetLockedReason(box); // 原因
        if (reason.Length > 0)
        {
            MainWindow.Current.Info(reason);
        }

        return true;
    }

    /// <summary>
    /// 把锁摆到当前状态：锁住（且关着）时轨道变淡、描上虚线，锁出现在圆钮上，锁梁从上方扣下，扣上那一刻荡开一圈；否则收起。
    /// </summary>
    /// <param name="box">勾选框。</param>
    /// <param name="ms">时长（0 = 直接摆，不播扣锁）。</param>
    private static void PlaceLock(CheckBox box, int ms)
    {
        if (box.Template?.FindName("lockMark", box) is not FrameworkElement mark || box.Template.FindName("track", box) is not UIElement track
            || box.Template.FindName("lockShackle", box) is not FrameworkElement shackle || box.Template.FindName("lockRim", box) is not UIElement rim
            || box.Template.FindName("lockWave", box) is not FrameworkElement wave)
        {
            return; // 不是开关样式，或模板还没套上
        }

        bool locked = SwitchLogic.Blocked(box.IsChecked == true, GetLocked(box)); // 现在显示锁
        bool wasLocked = box.Cursor == Cursors.No; // 摆之前是不是已经锁着（同状态重摆不重播扣锁）
        TranslateTransform drop = Own<TranslateTransform>(shackle); // 锁梁的位移
        ScaleTransform ring = Own<ScaleTransform>(wave); // 荡开那一圈的缩放
        Motion.To(mark, UIElement.OpacityProperty, locked ? 1 : 0, ms == 0 ? 0 : Motion.Fast, Motion.Out);
        Motion.To(rim, UIElement.OpacityProperty, locked ? 0.8 : 0, ms, Motion.Out);
        Motion.To(track, UIElement.OpacityProperty, locked ? TrackLocked : 1, ms, Motion.Out);
        if (locked && !wasLocked && ms > 0)
        {
            Motion.To(drop, TranslateTransform.YProperty, 0, Motion.Slam, Motion.In, -4, null, Motion.Fast); // 锁梁砸下扣住
            Motion.To(ring, ScaleTransform.ScaleXProperty, 2.2, Motion.Door, Motion.Out, 1, null, Motion.Fast + Motion.Slam);
            Motion.To(ring, ScaleTransform.ScaleYProperty, 2.2, Motion.Door, Motion.Out, 1, null, Motion.Fast + Motion.Slam);
            Motion.To(wave, UIElement.OpacityProperty, 0, Motion.Door, Motion.Out, 0.8, null, Motion.Fast + Motion.Slam);
        }
        else if (!locked || ms == 0)
        {
            Motion.Set(drop, TranslateTransform.YProperty, locked ? 0 : -4);
            Motion.Set(wave, UIElement.OpacityProperty, 0);
        }

        box.Cursor = locked ? Cursors.No : Cursors.Hand;
    }

    /// <summary>开关切换：滑过去。</summary>
    /// <param name="sender">勾选框。</param>
    /// <param name="e">事件。</param>
    private static void OnToggled(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox box)
        {
            return;
        }

        if (box.IsLoaded)
        {
            Place(box, Motion.Base);
        }
        else
        {
            PlaceWhenLoaded(box); // 没挂上界面时切换：加载后直接摆到位
        }
    }

    /// <summary>
    /// 把开关摆到勾选状态：圆钮滑过去、主色轨道淡入；打开那一下光晕亮到峰值再落到稳定值、一道光从左流到右；
    /// 主开关开着时光流循环。关掉时光晕和光流都收起。
    /// </summary>
    /// <param name="box">勾选框。</param>
    /// <param name="ms">时长（0 = 直接摆，不播光晕和光流）。</param>
    private static void Place(CheckBox? box, int ms)
    {
        if (box?.Template?.FindName("knob", box) is not FrameworkElement knob || box.Template.FindName("trackOn", box) is not UIElement on
            || box.Template.FindName("glow", box) is not UIElement glow || box.Template.FindName("flow", box) is not FrameworkElement flow)
        {
            return; // 不是开关样式，或模板还没套上
        }

        if (knob.ReadLocalValue(UIElement.RenderTransformProperty) is not TranslateTransform move)
        {
            move = new TranslateTransform(knob.RenderTransform is TranslateTransform t ? t.X : 0, 0); // 自己持有的变换（模板里那支是冻结的兜底）
            knob.RenderTransform = move;
        }

        bool isOn = box.IsChecked == true; // 开着
        bool turningOn = isOn && ms > 0 && on.Opacity < 0.5; // 这次是“由关到开”（重摆同状态不再闪）
        Motion.To(move, TranslateTransform.XProperty, isOn ? KnobTravel : 0, ms, Motion.Out);
        Motion.To(on, UIElement.OpacityProperty, isOn ? 1 : 0, ms, Motion.Out);
        Motion.To(glow, UIElement.OpacityProperty, isOn ? GlowOn : 0, turningOn ? Motion.Door : ms, Motion.Out, turningOn ? GlowPeak : null, null, turningOn ? Motion.Fast : 0);
        PlaceFlow(box, flow, isOn, turningOn);
        PlaceLock(box, ms);
    }

    /// <summary>光带：主开关开着时循环流；普通开关只在打开那一下流一次；关着时藏在轨道左边外面。</summary>
    /// <param name="box">勾选框。</param>
    /// <param name="flow">模板里的光带。</param>
    /// <param name="isOn">开着。</param>
    /// <param name="turningOn">这次是由关到开。</param>
    private static void PlaceFlow(CheckBox box, FrameworkElement flow, bool isOn, bool turningOn)
    {
        TranslateTransform slide = Own<TranslateTransform>(flow); // 光带位移
        flow.Opacity = 1;
        if (GetHero(box))
        {
            if (!Flows.TryGetValue(box, out Loop? loop))
            {
                Motion.Set(slide, TranslateTransform.XProperty, -FlowWidth);
                DoubleAnimationUsingKeyFrames sweep = new() { Duration = TimeSpan.FromMilliseconds(FlowCycle), RepeatBehavior = RepeatBehavior.Forever }; // 流一次再停一会
                sweep.KeyFrames.Add(new DiscreteDoubleKeyFrame(-FlowWidth, KeyTime.FromTimeSpan(TimeSpan.Zero)));
                sweep.KeyFrames.Add(new EasingDoubleKeyFrame(FlowEnd, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(900)), Motion.InOut));
                sweep.KeyFrames.Add(new DiscreteDoubleKeyFrame(FlowEnd, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(FlowCycle))));
                loop = new Loop(flow, slide, TranslateTransform.XProperty, sweep, "*", -FlowWidth, FlowFrameRate); // 宿主是光带：页面不可见时自动停
                Flows.Add(box, loop);
            }

            loop.Wanted = isOn;
            return;
        }

        if (turningOn)
        {
            Motion.To(slide, TranslateTransform.XProperty, FlowEnd, Motion.Door, Motion.InOut, -FlowWidth, null, Motion.Fast);
        }
        else
        {
            Motion.Set(slide, TranslateTransform.XProperty, isOn ? FlowEnd : -FlowWidth);
        }
    }

    /// <summary>元素当前的渲染变换换成自己持有的可变变换（模板里的可能是冻结共享的）。</summary>
    /// <typeparam name="T">变换类型。</typeparam>
    /// <param name="element">元素。</param>
    /// <returns>可动画的变换。</returns>
    private static T Own<T>(FrameworkElement element) where T : Transform, new()
    {
        if (element.ReadLocalValue(UIElement.RenderTransformProperty) is T mine && !mine.IsFrozen)
        {
            return mine;
        }

        T created = new(); // 新变换
        element.RenderTransform = created;
        return created;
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
            Motion.To(lift, TranslateTransform.YProperty, -2, Motion.Base, Motion.Out);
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
