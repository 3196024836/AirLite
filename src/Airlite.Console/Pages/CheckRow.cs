using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace AirLite.Gui.Pages;

/// <summary>
/// 一项检测：状态图标 + 名字 + 说明。常驻对象，状态变化时就地更新：
/// 检测中图标外圈转圈并亮起底色，出结果（通过、没过、无法判定）时图标弹一下，没过再抖一下；换账号或首次画出直接到位。
/// </summary>
internal sealed class CheckRow
{
    /// <summary>基础检测五步（见 <see cref="NetCheckView.BaseSteps"/>）。</summary>
    public static readonly (string Id, string Title)[] BaseSteps = NetCheckView.BaseSteps;

    /// <summary>Claude 环境七项（见 <see cref="NetCheckView.ClaudeItems"/>）。</summary>
    public static readonly (string Id, string Title)[] ClaudeItems = NetCheckView.ClaudeItems;

    /// <summary>七项没过时的修法（见 <see cref="NetCheckView.Fixes"/>）。</summary>
    public static readonly Dictionary<string, string> Fixes = NetCheckView.Fixes;

    /// <summary>状态图标的边长。</summary>
    private const double IconSize = 28;

    private readonly string title; // 名字
    private readonly Border icon = new() { Width = IconSize, Height = IconSize, CornerRadius = new CornerRadius(8) }; // 状态图标底
    private readonly TextBlock glyph = new() { FontFamily = Ui.IconFont, FontSize = 12, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }; // 图标字
    private readonly Ring ring = new() { Width = IconSize, Height = IconSize, Thickness = 2.5, Progress = 0.3, Visibility = Visibility.Collapsed, IsHitTestVisible = false }; // 检测中的转圈
    private readonly ScaleTransform pop = new(1, 1) { CenterX = IconSize / 2, CenterY = IconSize / 2 }; // 弹出缩放
    private readonly TranslateTransform shake = new(); // 没过时的抖动
    private readonly TextBlock tail = Ui.Text("", 12, Tone.Idle, true); // 右侧状态字
    private readonly TextBlock detail = Ui.Text("", 12, Tone.Muted); // 说明
    private readonly Border box = new(); // 外框
    private readonly Border glow = new() { CornerRadius = new CornerRadius(8), Opacity = 0, IsHitTestVisible = false }; // 复核扫到时亮一下的底
    private readonly Loop spin; // 转圈循环（只在检测中、可见、没开减少动效时跑）
    private readonly string idPrefix; // 自动化编号前缀
    private string state = ""; // 当前状态
    private string customWord = ""; // 右侧状态字（空用默认）

    /// <summary>创建一行。</summary>
    /// <param name="id">步骤 id。</param>
    /// <param name="title">名字。</param>
    /// <param name="group">转圈循环所属的页面组（Motion.Activate 的页面键）。</param>
    /// <param name="idPrefix">自动化编号前缀。</param>
    public CheckRow(string id, string title, string group, string idPrefix = "step_")
    {
        Id = id;
        this.idPrefix = idPrefix;
        this.title = title;
        RotateTransform rotate = new(); // 转圈用
        ring.RenderTransformOrigin = new Point(0.5, 0.5);
        ring.RenderTransform = rotate;
        ring.Paint(Ring.StrokeProperty, "WarnBrush");
        spin = new Loop(ring, rotate, RotateTransform.AngleProperty,
            new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(Motion.SpinSmall)) { RepeatBehavior = RepeatBehavior.Forever }, group, 0, Motion.SpinFrameRate);
        Grid face = new() { Width = IconSize, Height = IconSize, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center }; // 图标位
        icon.Child = glyph;
        icon.RenderTransformOrigin = new Point(0.5, 0.5);
        icon.RenderTransform = new TransformGroup { Children = { pop, shake } };
        face.Children.Add(icon);
        face.Children.Add(ring);
        DockPanel.SetDock(face, Dock.Left);
        tail.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(tail, Dock.Right);
        detail.TextWrapping = TextWrapping.Wrap;
        StackPanel words = new() { VerticalAlignment = VerticalAlignment.Center }; // 名字 + 说明
        words.Children.Add(Ui.Text(title, 14, Tone.Ink_, true));
        words.Children.Add(detail);
        DockPanel row = new() { Margin = new Thickness(0, 8, 0, 8) }; // 一行
        row.Children.Add(face);
        row.Children.Add(tail);
        row.Children.Add(words);
        glow.Paint(Border.BackgroundProperty, "AccentSoftBrush");
        Grid layers = new(); // 亮底 + 一行
        layers.Children.Add(glow);
        layers.Children.Add(row);
        box.Child = layers;
        Apply("");
    }

    /// <summary>步骤 id。</summary>
    public string Id { get; }

    /// <summary>外框（放进清单）。</summary>
    public Border Box => box;

    /// <summary>回到“等待”（换账号时调用，不播动画）。</summary>
    public void Reset()
    {
        state = "";
        Apply("");
        detail.Text = "";
        detail.Visibility = Visibility.Collapsed;
    }

    /// <summary>更新状态；和上次不同才动。首次画出（上次是空）直接到位。</summary>
    /// <param name="next">新状态（ok、running、fail、undetermined，其余算等待）。</param>
    /// <param name="note">说明文字。</param>
    /// <param name="tailWord">右侧状态字（不给用默认：通过 / 检测中 / 没过 / 无法判定 / 没测到 / 等待）。</param>
    public void Update(string next, string note, string tailWord = "")
    {
        string key = next is "ok" or "running" or "fail" or "undetermined" or NetCheckView.Skip ? next : "wait"; // 归一
        bool changed = key != state; // 状态变了
        customWord = tailWord;
        bool settled = key is "ok" or "fail" or "undetermined"; // 出了结果
        bool live = state.Length > 0 && changed; // 亲眼看到的变化（不是首次画出）
        state = key;
        Apply(key);
        Blocks.SwapText(detail, note);
        detail.Visibility = note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (live && settled && !Motion.Reduced)
        {
            Motion.To(pop, ScaleTransform.ScaleXProperty, 1, Motion.State, Motion.Pop, 0.4);
            Motion.To(pop, ScaleTransform.ScaleYProperty, 1, Motion.State, Motion.Pop, 0.4);
            if (key == "fail")
            {
                Motion.Shake(shake);
            }
        }
    }

    /// <summary>放行前复核扫到这一项：底亮一下、图标弹一下（减少动效时什么都不做）。</summary>
    /// <param name="delay">延迟毫秒（逐项错峰）。</param>
    public void Sweep(int delay)
    {
        Motion.Blip(glow, UIElement.OpacityProperty, 0, 1, Motion.Door, delay);
        Motion.Blip(pop, ScaleTransform.ScaleXProperty, 1, 1.25, Motion.State, delay);
        Motion.Blip(pop, ScaleTransform.ScaleYProperty, 1, 1.25, Motion.State, delay);
    }

    /// <summary>按状态换图标、颜色、状态字、转圈。</summary>
    /// <param name="key">归一后的状态。</param>
    private void Apply(string key)
    {
        (string mark, Tone tone, string word) = key switch
        {
            "ok" => ("\ue73e", Tone.Ok, "通过"),
            "running" => ("\ue895", Tone.Warn, "检测中"),
            "fail" => ("\ue711", Tone.Bad, "没过"),
            "undetermined" => ("\ue9ce", Tone.Warn, "无法判定"),
            NetCheckView.Skip => ("\ue738", Tone.Faint, "没测到"),
            _ => ("\ue91f", Tone.Idle, "等待"),
        };
        glyph.Text = mark;
        glyph.Paint(TextBlock.ForegroundProperty, tone.Ink);
        icon.Paint(Border.BackgroundProperty, tone.Soft);
        word = customWord.Length > 0 ? customWord : word;
        tail.Text = word;
        tail.Paint(TextBlock.ForegroundProperty, tone.Ink);
        ring.Visibility = key == "running" ? Visibility.Visible : Visibility.Collapsed;
        spin.Wanted = key == "running";
        Ui.Ids(box, idPrefix + Id, $"{title}：{word}");
    }

    /// <summary>Claude 检测项的状态（ok/fail/unknown/pending）换成检测行的状态。</summary>
    /// <param name="itemState">检测项状态。</param>
    /// <returns>检测行状态。</returns>
    public static string OfItem(string itemState) => itemState switch
    {
        "unknown" => "undetermined",
        "pending" => "wait",
        _ => itemState,
    };

    /// <summary>检测项的说明：实测 · 要求（见 <see cref="NetCheckView.Measure"/>）。</summary>
    /// <param name="evidence">实测。</param>
    /// <param name="need">要求。</param>
    /// <returns>一行说明。</returns>
    public static string Measure(string evidence, string need) => NetCheckView.Measure(evidence, need);
}
