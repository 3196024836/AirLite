using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace AirLite.Gui;

/// <summary>CSS 一样的三次贝塞尔缓动（cubic-bezier(x1,y1,x2,y2)），和原型的曲线一一对应。</summary>
/// <param name="x1">第一个控制点 x。</param>
/// <param name="y1">第一个控制点 y。</param>
/// <param name="x2">第二个控制点 x。</param>
/// <param name="y2">第二个控制点 y。</param>
internal sealed class Bezier(double x1, double y1, double x2, double y2) : IEasingFunction
{
    /// <summary>按进度 t（0..1）算缓动后的值：先用牛顿法 + 二分解出曲线参数 u 使 x(u)=t，再取 y(u)。</summary>
    /// <param name="t">时间进度。</param>
    /// <returns>缓动后的进度。</returns>
    public double Ease(double t)
    {
        if (t <= 0 || t >= 1)
        {
            return t <= 0 ? 0 : 1;
        }

        double u = t; // 曲线参数
        for (int i = 0; i < 8; i++)
        {
            double dx = Curve(u, x1, x2) - t; // x 误差
            double slope = Slope(u, x1, x2); // 斜率
            if (Math.Abs(dx) < 1e-6)
            {
                return Curve(u, y1, y2);
            }

            if (Math.Abs(slope) < 1e-6)
            {
                break;
            }

            u -= dx / slope;
        }

        double lo = 0, hi = 1; // 二分区间
        u = t;
        for (int i = 0; i < 30; i++)
        {
            if (Curve(u, x1, x2) < t)
            {
                lo = u;
            }
            else
            {
                hi = u;
            }

            u = (lo + hi) / 2;
        }

        return Curve(u, y1, y2);
    }

    /// <summary>贝塞尔一维分量（端点 0 和 1）。</summary>
    private static double Curve(double u, double p1, double p2) => ((1 - 3 * p2 + 3 * p1) * u + (3 * p2 - 6 * p1)) * u * u + 3 * p1 * u;

    /// <summary>上面分量对 u 的导数。</summary>
    private static double Slope(double u, double p1, double p2) => 3 * (1 - 3 * p2 + 3 * p1) * u * u + 2 * (3 * p2 - 6 * p1) * u + 3 * p1;
}

/// <summary>
/// 动效：统一的时长、曲线和“减少动效”开关。只动变换和透明度（不动宽高边距，免得每帧重排）。
/// 减少动效 = 设置页手动开，或系统关了“显示动画”（SystemParameters.ClientAreaAnimation）；开了以后所有过渡瞬间完成、循环全停。
/// </summary>
internal static class Motion
{
    /// <summary>悬停按下 120ms。</summary>
    public const int Fast = 120;

    /// <summary>提示开关展开 180ms。</summary>
    public const int Base = 180;

    /// <summary>页面进出 220ms。</summary>
    public const int Page = 240;

    /// <summary>状态变化 320ms。</summary>
    public const int State = 320;

    /// <summary>放行开门 560ms。</summary>
    public const int Door = 560;

    /// <summary>熔断砸门 200ms。</summary>
    public const int Slam = 200;

    /// <summary>砸门后的红闪 900ms。</summary>
    public const int Flash = 900;

    /// <summary>用量条长到读数 640ms。</summary>
    public const int Fill = 640;

    /// <summary>列表逐行错峰 40ms。</summary>
    public const int Stagger = 40;

    /// <summary>转圈一周 1100ms。</summary>
    public const int Spin = 1100;

    /// <summary>实时防护心跳一个来回 2400ms（比转圈慢，克制）。</summary>
    public const int Heart = 2400;

    /// <summary>心跳每秒 20 帧：2.4 秒才一个来回的淡入淡出，20 帧肉眼看不出差别，实测控制台 CPU 比 60 帧少约三分之一（单核 8.7% → 5.9%）。</summary>
    public const int HeartFrameRate = 20;

    /// <summary>转圈每秒 60 帧（旋转要顺，只在进入过场的几秒里跑）。</summary>
    public const int SpinFrameRate = 60;

    /// <summary>检测项行内小转圈一周 800ms。</summary>
    public const int SpinSmall = 800;

    /// <summary>ease-out。</summary>
    public static readonly Bezier Out = new(.2, .8, .2, 1);

    /// <summary>ease-io（开门）。</summary>
    public static readonly Bezier InOut = new(.65, 0, .35, 1);

    /// <summary>ease-in（砸门）。</summary>
    public static readonly Bezier In = new(.5, 0, .75, 0);

    /// <summary>回弹（打勾、格子变绿）。</summary>
    public static readonly Bezier Pop = new(.34, 1.56, .64, 1);

    /// <summary>全部循环动画。</summary>
    private static readonly List<Loop> Loops = []; // 循环

    /// <summary>当前允许跑循环的组（同一时刻只有一组）。</summary>
    public static string ActiveGroup { get; private set; } = "";

    /// <summary>现在是不是减少动效。</summary>
    public static bool Reduced { get; private set; }

    /// <summary>减少动效开关变了。</summary>
    public static event Action? ReducedChanged;

    /// <summary>启动时调用：算一次开关，并监听系统设置和偏好变化。</summary>
    public static void Start()
    {
        Refresh();
        SystemParameters.StaticPropertyChanged += OnSystemChanged;
        UiPrefs.Changed += Refresh;
    }

    /// <summary>退出时解除监听。</summary>
    public static void Stop()
    {
        SystemParameters.StaticPropertyChanged -= OnSystemChanged;
        UiPrefs.Changed -= Refresh;
    }

    /// <summary>系统参数变了：只关心“显示动画”。</summary>
    private static void OnSystemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.ClientAreaAnimation))
        {
            Refresh();
        }
    }

    /// <summary>重算减少动效，变了就通知并刷新循环。</summary>
    private static void Refresh()
    {
        bool reduced = UiPrefs.ReduceMotion || !SystemParameters.ClientAreaAnimation; // 新值
        if (reduced == Reduced)
        {
            return;
        }

        Reduced = reduced;
        UiLog.Write($"减少动效 {(reduced ? "开" : "关")}（手动={UiPrefs.ReduceMotion} 系统动画={SystemParameters.ClientAreaAnimation}）");
        ReducedChanged?.Invoke();
        RefreshLoops();
    }

    /// <summary>切换允许跑循环的组（例如切页时）；其它组的循环立即停。</summary>
    /// <param name="group">组名。</param>
    public static void Activate(string group)
    {
        ActiveGroup = group;
        RefreshLoops();
    }

    /// <summary>登记一个循环（由 <see cref="Loop"/> 构造时调用）。</summary>
    /// <param name="loop">循环。</param>
    internal static void Register(Loop loop) => Loops.Add(loop);

    /// <summary>让所有循环按当前条件启停。</summary>
    private static void RefreshLoops()
    {
        foreach (Loop loop in Loops)
        {
            loop.Refresh();
        }
    }

    /// <summary>
    /// 把一个 double 属性动画到目标值（动画结束后保持终值）。减少动效或时长为 0 时直接设值。
    /// </summary>
    /// <param name="target">变换或元素。</param>
    /// <param name="property">属性（Opacity、TranslateTransform.X 等）。</param>
    /// <param name="to">目标值。</param>
    /// <param name="ms">时长。</param>
    /// <param name="ease">曲线。</param>
    /// <param name="from">起始值；null 从当前值开始。</param>
    /// <param name="done">播完（或直接设值后）回调；被新动画打断时不保证回调，调用方自己用代号判断。</param>
    /// <param name="delay">延迟毫秒（错峰用）；延迟期间停在 from。</param>
    public static void To(IAnimatable target, DependencyProperty property, double to, int ms, IEasingFunction ease, double? from = null, Action? done = null, int delay = 0)
    {
        if (Reduced || ms <= 0)
        {
            target.BeginAnimation(property, null);
            ((DependencyObject)target).SetValue(property, to);
            done?.Invoke();
            return;
        }

        DoubleAnimation animation = new(to, TimeSpan.FromMilliseconds(ms)) // 动画
        {
            EasingFunction = ease, From = from, BeginTime = TimeSpan.FromMilliseconds(delay),
        };
        if (from is not null && delay > 0)
        {
            // 延迟期间先停在起点，免得闪一下终值
            target.BeginAnimation(property, null);
            ((DependencyObject)target).SetValue(property, from.Value);
        }

        if (done is not null)
        {
            animation.Completed += (_, _) => done();
        }

        target.BeginAnimation(property, animation, HandoffBehavior.SnapshotAndReplace);
    }

    /// <summary>把画刷颜色过渡到目标色；减少动效时直接换色。</summary>
    /// <param name="brush">自己持有的可变画刷（不能是令牌字典里冻结的那支）。</param>
    /// <param name="to">目标颜色（从令牌取）。</param>
    /// <param name="ms">时长。</param>
    /// <param name="done">播完（或直接换色后）回调。</param>
    public static void ColorTo(SolidColorBrush brush, Color to, int ms, Action? done = null)
    {
        if (Reduced || ms <= 0)
        {
            brush.BeginAnimation(SolidColorBrush.ColorProperty, null);
            brush.Color = to;
            done?.Invoke();
            return;
        }

        ColorAnimation animation = new(to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = Out }; // 颜色动画
        if (done is not null)
        {
            animation.Completed += (_, _) => done();
        }

        brush.BeginAnimation(SolidColorBrush.ColorProperty, animation, HandoffBehavior.SnapshotAndReplace);
    }

    /// <summary>
    /// 闪一下：从静止值到峰值再回到静止值（前 35% 上去、后 65% 落回），可延迟开始（逐项错峰用）。减少动效时直接停在静止值。
    /// </summary>
    /// <param name="target">变换或元素。</param>
    /// <param name="property">属性。</param>
    /// <param name="rest">静止值（开始和结束）。</param>
    /// <param name="peak">峰值。</param>
    /// <param name="ms">时长。</param>
    /// <param name="delay">延迟毫秒。</param>
    public static void Blip(IAnimatable target, DependencyProperty property, double rest, double peak, int ms, int delay = 0)
    {
        if (Reduced || ms <= 0)
        {
            Set(target, property, rest);
            return;
        }

        DoubleAnimationUsingKeyFrames blip = new() { Duration = TimeSpan.FromMilliseconds(ms), BeginTime = TimeSpan.FromMilliseconds(delay) }; // 关键帧
        blip.KeyFrames.Add(new DiscreteDoubleKeyFrame(rest, KeyTime.FromPercent(0)));
        blip.KeyFrames.Add(new EasingDoubleKeyFrame(peak, KeyTime.FromPercent(0.35), Out));
        blip.KeyFrames.Add(new EasingDoubleKeyFrame(rest, KeyTime.FromPercent(1), InOut));
        Set(target, property, rest);
        target.BeginAnimation(property, blip, HandoffBehavior.SnapshotAndReplace);
    }

    /// <summary>水平抖动（“拒绝”手势）；减少动效时不抖。</summary>
    /// <param name="move">要抖的平移变换。</param>
    public static void Shake(TranslateTransform move)
    {
        if (Reduced)
        {
            return;
        }

        DoubleAnimationUsingKeyFrames shake = new() { Duration = TimeSpan.FromMilliseconds(260) }; // 关键帧
        double[] xs = [0, -7, 6, -4, 2, 0]; // 振幅逐次衰减
        for (int i = 0; i < xs.Length; i++)
        {
            shake.KeyFrames.Add(new LinearDoubleKeyFrame(xs[i], KeyTime.FromPercent(i / (double)(xs.Length - 1))));
        }

        move.BeginAnimation(TranslateTransform.XProperty, shake);
    }

    /// <summary>不带动画地设值（先摘掉正在跑的动画）。</summary>
    /// <param name="target">变换或元素。</param>
    /// <param name="property">属性。</param>
    /// <param name="value">值。</param>
    public static void Set(IAnimatable target, DependencyProperty property, double value)
    {
        target.BeginAnimation(property, null);
        ((DependencyObject)target).SetValue(property, value);
    }
}

/// <summary>
/// 一个循环动画（转圈、呼吸、脉冲）。只在：想要它跑、宿主元素可见、没开减少动效、所属组是当前组 时才跑，
/// 否则摘掉动画（不可见的循环不占 CPU）。宿主可见性变化靠 IsVisibleChanged 事件，不轮询。
/// 只给长期存在的元素建（工作台和外壳上的元素都是建一次、就地更新），所以登记表不会越积越多。
/// </summary>
internal sealed class Loop
{
    private readonly FrameworkElement owner; // 宿主元素
    private readonly IAnimatable target; // 动画目标
    private readonly DependencyProperty property; // 动画属性
    private readonly AnimationTimeline animation; // 循环动画
    private readonly string group; // 所属组；"*" 表示外壳常驻，任何组都算
    private readonly double rest; // 停下时的值
    private bool wanted; // 调用方想不想要
    private bool running; // 正在跑

    /// <summary>创建循环（默认不想跑，调用方设 <see cref="Wanted"/>）。</summary>
    /// <param name="owner">宿主元素（看它可不可见）。</param>
    /// <param name="target">动画目标。</param>
    /// <param name="property">属性。</param>
    /// <param name="animation">动画（RepeatBehavior=Forever）。</param>
    /// <param name="group">组名；"*" 为外壳常驻。</param>
    /// <param name="rest">停下时的值。</param>
    /// <param name="frameRate">每秒刷新几帧（WPF 默认 60）。必须写明：慢的淡入淡出用不着 60 帧，限帧直接省 CPU。</param>
    public Loop(FrameworkElement owner, IAnimatable target, DependencyProperty property, AnimationTimeline animation, string group, double rest, int frameRate)
    {
        this.owner = owner;
        this.target = target;
        this.property = property;
        this.animation = animation;
        this.group = group;
        this.rest = rest;
        Timeline.SetDesiredFrameRate(animation, frameRate);
        animation.Freeze();
        owner.IsVisibleChanged += (_, _) => Refresh();
        Motion.Register(this);
    }

    /// <summary>调用方想不想让它跑（例如只在检测中转圈）。</summary>
    public bool Wanted
    {
        get => wanted;
        set
        {
            wanted = value;
            Refresh();
        }
    }

    /// <summary>正在跑（测试和日志用）。</summary>
    public bool Running => running;

    /// <summary>按条件启停。</summary>
    public void Refresh()
    {
        bool run = wanted && owner.IsVisible && !Motion.Reduced && (group == "*" || group == Motion.ActiveGroup); // 该不该跑
        if (run == running)
        {
            return;
        }

        running = run;
        if (run)
        {
            target.BeginAnimation(property, animation);
        }
        else
        {
            Motion.Set(target, property, rest);
        }
    }
}

/// <summary>
/// 账号锁死效果：被锁（熔断、待确认）的账号头像灰化，右下角落下一把锁。只在“亲眼看到由没锁变锁”时播（灰化 State + 锁从 1.6 倍 Slam 砸到 1），
/// 页面重建、首次看到、减少动效都直接画终态。每个账号只记一个布尔，不留元素引用。
/// </summary>
internal static class LockFx
{
    /// <summary>头像灰化后的透明度。</summary>
    private const double Dimmed = 0.45;

    /// <summary>各账号上次看到的锁状态。</summary>
    private static readonly Dictionary<string, bool> Seen = []; // 上次状态

    /// <summary>给头像套上锁效果：没锁原样返回头像；锁着返回“头像 + 右下角锁”的格子（头像的外边距、停靠都交给返回值）。</summary>
    /// <param name="key">账号 id（区分不同位置时可加前缀）。</param>
    /// <param name="locked">现在锁着。</param>
    /// <param name="avatar">头像。</param>
    /// <returns>要放进页面的元素。</returns>
    public static FrameworkElement Wrap(string key, bool locked, FrameworkElement avatar)
    {
        LockPlay play = LockLogic.Plan(Seen.TryGetValue(key, out bool before) ? before : null, locked, Motion.Reduced); // 怎么播
        Seen[key] = locked;
        if (play == LockPlay.None)
        {
            return avatar;
        }

        Thickness margin = avatar.Margin; // 头像原外边距交给外层
        avatar.Margin = new Thickness(0);
        double size = Math.Max(14, avatar.Width * 0.42); // 锁徽章边长
        ScaleTransform scale = new(1, 1); // 锁的缩放
        Border badge = new()
        {
            Width = size, Height = size, CornerRadius = new CornerRadius(size / 2), BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, -size * 0.25, -size * 0.25), RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = scale,
            Child = new Viewbox
            {
                Width = size * 0.58, Height = size * 0.58,
                Child = new System.Windows.Shapes.Path { Width = 24, Height = 24, Data = (Geometry)Application.Current.FindResource("IcLock") }
                    .Paint(System.Windows.Shapes.Shape.FillProperty, "BadBrush"),
            },
            ToolTip = "已锁死：确认后才能重新检测",
        }; // 锁徽章
        badge.Paint(Border.BackgroundProperty, "BadSoftBrush").Paint(Border.BorderBrushProperty, "BadLineBrush");
        Grid cell = new() { Margin = margin, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center }; // 外层格子
        cell.Children.Add(avatar);
        cell.Children.Add(badge);
        if (play == LockPlay.Still)
        {
            avatar.Opacity = Dimmed;
            return cell;
        }

        Motion.To(avatar, UIElement.OpacityProperty, Dimmed, Motion.State, Motion.Out, 1);
        Motion.To(badge, UIElement.OpacityProperty, 1, Motion.Fast, Motion.Out, 0);
        Motion.To(scale, ScaleTransform.ScaleXProperty, 1, Motion.Slam, Motion.In, 1.6, null, Motion.Fast);
        Motion.To(scale, ScaleTransform.ScaleYProperty, 1, Motion.Slam, Motion.In, 1.6, null, Motion.Fast);
        return cell;
    }

    /// <summary>锁死遮罩盖住卡片内容的不透明度：底下的名字和额度还能隐约看到，但一眼就知道这张卡不能用。</summary>
    private const double VeilCover = 0.9;

    /// <summary>锁图标块边长。</summary>
    private const double VeilTile = 48;

    /// <summary>
    /// 整张卡的锁死状态：卡上盖一层遮罩（卡片底色 + 红色描边），中间一块红底锁、「已锁死」和一句原因。
    /// 亲眼看到由没锁变锁时播一次冲击：遮罩淡入 → 锁从 1.8 倍砸下 → 砸到的一刻整卡一震、荡开一圈冲击波、描边由亮红退到暗红 → 原因从下方滑入。
    /// 页面重建、首次看到、减少动效直接画终态。遮罩不接鼠标：点卡片照样进详情，盖在上面的「下一步」按钮照样能点。
    /// </summary>
    /// <param name="key">账号 id（加位置前缀，和 <see cref="Wrap"/> 的键分开记）。</param>
    /// <param name="locked">现在锁着。</param>
    /// <param name="reason">一句话原因。</param>
    /// <param name="cell">卡片所在的格子：遮罩插到 <paramref name="layer"/> 位置，冲击时整格震一下。</param>
    /// <param name="layer">遮罩插在格子的第几层（整卡按钮之上、下一步按钮之下）。</param>
    /// <param name="automationId">遮罩的自动化 id。</param>
    public static void Veil(string key, bool locked, string reason, Grid cell, int layer, string automationId)
    {
        LockPlay play = LockLogic.Plan(Seen.TryGetValue(key, out bool before) ? before : null, locked, Motion.Reduced); // 怎么播
        Seen[key] = locked;
        if (play == LockPlay.None)
        {
            return;
        }

        Border cover = new() { CornerRadius = new CornerRadius(14), Opacity = VeilCover }; // 盖住内容的底
        cover.Paint(Border.BackgroundProperty, "SurfaceBrush");
        Color hot = Application.Current.TryFindResource("BadColor") is Color bad ? bad : Colors.Transparent; // 描边亮红
        Color calm = Application.Current.TryFindResource("BadLineColor") is Color line ? line : hot; // 描边暗红
        SolidColorBrush edgeBrush = new(play == LockPlay.Drop ? hot : calm); // 描边（自己持有，冲击时从亮红退到暗红）
        Border edge = new() { CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(2), BorderBrush = edgeBrush }; // 红色描边 + 淡红底
        edge.Paint(Border.BackgroundProperty, "BadSoftBrush");

        ScaleTransform slam = new(1, 1); // 锁块缩放
        Border tile = new()
        {
            Width = VeilTile, Height = VeilTile, CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1),
            RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = slam,
            Child = new Viewbox
            {
                Width = 24, Height = 24,
                Child = new System.Windows.Shapes.Path { Width = 24, Height = 24, Data = (Geometry)Application.Current.FindResource("IcLock") }
                    .Paint(System.Windows.Shapes.Shape.FillProperty, "BadBrush"),
            },
        }; // 红底锁
        tile.Paint(Border.BackgroundProperty, "BadSoftBrush").Paint(Border.BorderBrushProperty, "BadLineBrush");
        ScaleTransform waveScale = new(1, 1); // 冲击波缩放
        System.Windows.Shapes.Ellipse wave = new()
        {
            Width = VeilTile, Height = VeilTile, StrokeThickness = 2, Opacity = 0, IsHitTestVisible = false,
            RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = waveScale,
        }; // 冲击波
        wave.Paint(System.Windows.Shapes.Shape.StrokeProperty, "BadBrush");
        Grid lockBox = new() { Width = VeilTile, Height = VeilTile, HorizontalAlignment = HorizontalAlignment.Center }; // 锁 + 冲击波
        lockBox.Children.Add(wave);
        lockBox.Children.Add(tile);

        TextBlock title = Ui.Text("已锁死", 16, Tone.Bad, true); // 标题
        title.HorizontalAlignment = HorizontalAlignment.Center;
        title.Margin = new Thickness(0, 12, 0, 0);
        TranslateTransform rise = new(); // 原因上滑
        TextBlock why = Ui.Text(reason, 13, Tone.Muted); // 原因
        why.HorizontalAlignment = HorizontalAlignment.Center;
        why.TextAlignment = TextAlignment.Center;
        why.TextTrimming = TextTrimming.CharacterEllipsis;
        why.Margin = new Thickness(24, 4, 24, 0);
        why.RenderTransform = rise;
        StackPanel center = new() { VerticalAlignment = VerticalAlignment.Center }; // 中间一列
        center.Children.Add(lockBox);
        center.Children.Add(title);
        center.Children.Add(why);

        Grid veil = new() { IsHitTestVisible = false }; // 遮罩
        veil.Children.Add(cover);
        veil.Children.Add(edge);
        veil.Children.Add(center);
        Ui.Ids(veil, automationId, "已锁死：" + reason);
        cell.Children.Insert(layer, veil);
        if (play == LockPlay.Still)
        {
            return;
        }

        TranslateTransform jolt = cell.RenderTransform as TranslateTransform ?? new TranslateTransform(); // 整格震动
        cell.RenderTransform = jolt;
        Motion.To(veil, UIElement.OpacityProperty, 1, Motion.Base, Motion.Out, 0);
        Motion.To(why, UIElement.OpacityProperty, 1, Motion.State, Motion.Out, 0, null, Motion.Base + Motion.Slam + Motion.Fast);
        Motion.To(rise, TranslateTransform.YProperty, 0, Motion.State, Motion.Out, 8, null, Motion.Base + Motion.Slam + Motion.Fast);
        Motion.To(tile, UIElement.OpacityProperty, 1, Motion.Fast, Motion.Out, 0, null, Motion.Base);
        Motion.To(slam, ScaleTransform.ScaleYProperty, 1, Motion.Slam, Motion.In, 1.8, null, Motion.Base);
        Motion.To(slam, ScaleTransform.ScaleXProperty, 1, Motion.Slam, Motion.In, 1.8, () =>
        {
            // 砸到的一刻：整卡一震、冲击波荡开、描边由亮红退到暗红
            Motion.Shake(jolt);
            Motion.To(waveScale, ScaleTransform.ScaleXProperty, 3.2, Motion.Door, Motion.Out, 1);
            Motion.To(waveScale, ScaleTransform.ScaleYProperty, 3.2, Motion.Door, Motion.Out, 1);
            Motion.To(wave, UIElement.OpacityProperty, 0, Motion.Door, Motion.Out, 0.8);
            Motion.ColorTo(edgeBrush, calm, Motion.Flash);
        }, Motion.Base);
    }
}

/// <summary>开发用帧率记录：设了环境变量 AIRLITE_FPS_LOG=文件路径才挂 CompositionTarget.Rendering，每秒追加一行；没设则零开销（不挂事件）。</summary>
internal static class FpsLog
{
    /// <summary>环境变量名。</summary>
    public const string Variable = "AIRLITE_FPS_LOG";

    private static readonly Stopwatch Clock = new(); // 计时
    private static string path = ""; // 输出文件
    private static TimeSpan lastFrame = TimeSpan.MinValue; // 上一个渲染时间戳（去重）
    private static int frames; // 本秒帧数
    private static long windowStart; // 本秒起点（毫秒）

    /// <summary>按环境变量决定开不开；没设直接返回。</summary>
    public static void Start()
    {
        string? file = Environment.GetEnvironmentVariable(Variable); // 目标文件
        if (string.IsNullOrWhiteSpace(file))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
            File.WriteAllText(file, "");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            UiLog.Write($"帧率记录打不开 {error.Message}");
            return;
        }

        path = file;
        Clock.Start();
        System.Windows.Media.CompositionTarget.Rendering += OnFrame;
    }

    /// <summary>每个渲染帧：按时间戳去重计数，满一秒写一行“毫秒时间戳 帧数”。</summary>
    /// <param name="sender">来源。</param>
    /// <param name="e">事件（RenderingTime）。</param>
    private static void OnFrame(object? sender, EventArgs e)
    {
        TimeSpan stamp = (e as System.Windows.Media.RenderingEventArgs)?.RenderingTime ?? Clock.Elapsed; // 本帧时间戳
        if (stamp == lastFrame)
        {
            return;
        }

        lastFrame = stamp;
        frames++;
        long now = Clock.ElapsedMilliseconds; // 当前毫秒
        if (now - windowStart < 1000)
        {
            return;
        }

        try
        {
            File.AppendAllText(path, $"{DateTime.Now:HH:mm:ss.fff} fps={frames * 1000.0 / (now - windowStart):0.0}{Environment.NewLine}");
        }
        catch (IOException)
        {
            // 文件被占用就丢这一行，不影响界面
        }

        frames = 0;
        windowStart = now;
    }
}
