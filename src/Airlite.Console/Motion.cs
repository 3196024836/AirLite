using System.ComponentModel;
using System.Windows;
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
    public const int Page = 220;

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

    /// <summary>ease-out。</summary>
    public static readonly Bezier Out = new(.2, .7, .2, 1);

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
    public Loop(FrameworkElement owner, IAnimatable target, DependencyProperty property, AnimationTimeline animation, string group, double rest)
    {
        this.owner = owner;
        this.target = target;
        this.property = property;
        this.animation = animation;
        this.group = group;
        this.rest = rest;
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
