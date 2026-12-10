using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace AirLite.Gui.Pages;

/// <summary>
/// 首页：一屏回答“能不能开反代、差哪一步”。
/// 结论区（圆环 k/N + 盾牌 + 一句结论 + 反代总开关）→ 准备清单（Guard 就绪五步，没过的能一键去处理）→ 本机环境明细 → 运行日志。
/// 结论只翻译 Guard 的裁决（<see cref="HealthLogic"/>），没全部就绪绝不说“正常”；总开关没就绪时灰着，关永远可以。
/// </summary>
internal sealed class EnvPage : UserControl, IPage
{
    /// <summary>圆环直径。</summary>
    private const double RingSize = 112; // 圆环

    /// <summary>进度弧。</summary>
    private readonly Ring ring = new() { Width = RingSize, Height = RingSize, Thickness = 8 }; // 进度弧

    /// <summary>进度弧颜色（自己持有，颜色能过渡）。</summary>
    private readonly SolidColorBrush ringBrush = new(); // 弧色

    /// <summary>进度弧旋转（检测中转圈）。</summary>
    private readonly RotateTransform ringTurn = new(0, RingSize / 2, RingSize / 2); // 旋转

    /// <summary>检测中的转圈循环（页面常驻，只建一次）。</summary>
    private readonly Loop spin; // 转圈

    /// <summary>就绪时的涟漪圈（两圈错开，第二圈晚 Stagger×4）。</summary>
    private readonly Ellipse ripple = new() { Width = RingSize, Height = RingSize, StrokeThickness = 2, Opacity = 0 }; // 涟漪

    /// <summary>涟漪缩放。</summary>
    private readonly ScaleTransform rippleScale = new(1, 1, RingSize / 2, RingSize / 2); // 涟漪缩放

    /// <summary>第二圈涟漪。</summary>
    private readonly Ellipse ripple2 = new() { Width = RingSize, Height = RingSize, StrokeThickness = 2, Opacity = 0 }; // 涟漪 2

    /// <summary>第二圈涟漪缩放。</summary>
    private readonly ScaleTransform ripple2Scale = new(1, 1, RingSize / 2, RingSize / 2); // 涟漪 2 缩放

    /// <summary>圆环里的底光（弧色的淡圆盘）：检测中呼吸，就绪后亮一下再停在淡光，没就绪时熄掉。</summary>
    private readonly Ellipse halo = new() { Width = RingSize - 24, Height = RingSize - 24, Opacity = 0 }; // 底光

    /// <summary>检测中底光呼吸（页面常驻，只建一次）。</summary>
    private readonly Loop breathe; // 呼吸

    /// <summary>就绪后底光停留的透明度。</summary>
    private const double HaloRest = 0.12; // 就绪底光

    /// <summary>中心图标的外框（换图标时换里面的 Path）。</summary>
    private readonly Grid iconHost = new() { Width = 44, Height = 44, RenderTransformOrigin = new Point(0.5, 0.5) }; // 图标位

    /// <summary>中心图标缩放（回弹、砸下）。</summary>
    private readonly ScaleTransform iconScale = new(1, 1); // 图标缩放

    /// <summary>结论卡（锁死时抖动、描边红闪）。</summary>
    private readonly Border hero; // 结论卡

    /// <summary>结论卡位移（抖动）。</summary>
    private readonly TranslateTransform heroShake = new(); // 抖动

    /// <summary>结论标题。</summary>
    private readonly TextBlock heroTitle = new() { FontSize = 28, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap }; // 标题

    /// <summary>结论说明。</summary>
    private readonly TextBlock heroSub = new() { FontSize = 14, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) }; // 说明

    /// <summary>检测时间、倒计时。</summary>
    private readonly TextBlock heroMeta = new() { FontSize = 12, Margin = new Thickness(0, 8, 0, 0) }; // 时间行

    /// <summary>反代总开关。</summary>
    private readonly CheckBox master = new(); // 总开关

    /// <summary>总开关旁的说明。</summary>
    private readonly TextBlock masterHint = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) }; // 开关说明

    /// <summary>锁住了什么（锁死时显示）。</summary>
    private readonly Border lockNote = new() { CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 12, 16, 12), Margin = new Thickness(0, 16, 0, 0) }; // 锁定说明

    /// <summary>准备清单。</summary>
    private readonly StackPanel stepList = new(); // 五步

    /// <summary>环境检测项。</summary>
    private readonly StackPanel itemList = new(); // 检测项

    /// <summary>环境明细卡（“去处理”本机环境时滚到这里）。</summary>
    private readonly Border itemsCard; // 明细卡

    /// <summary>按钮：重新检测。</summary>
    private readonly Button btnRecheck; // 重新检测

    /// <summary>按钮：修复规则。</summary>
    private readonly Button btnRepair; // 修复规则

    /// <summary>按钮：确认警报（有全局警报才显示）。</summary>
    private readonly Button btnAck; // 确认警报

    /// <summary>日志文本。</summary>
    private readonly TextBox logBox = new()
    {
        IsReadOnly = true, FontSize = 12, Height = 220, TextWrapping = TextWrapping.NoWrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
    }; // 日志

    /// <summary>每秒刷新倒计时文字（只读最新快照，不发命令）。</summary>
    private readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromSeconds(1) }; // 倒计时

    /// <summary>上次画的结论（变了才播结果动画）；null = 还没画过。</summary>
    private Health? shown; // 上次结论

    /// <summary>上次画的图标键。</summary>
    private string iconKey = ""; // 图标键

    /// <summary>正在跑手动检测或开关反代。</summary>
    private bool busy; // 忙

    /// <summary>建页面。</summary>
    public EnvPage()
    {
        btnRecheck = Kit.Button("\ue72c", "重新检测", "btnRecheck", async (_, _) => await RecheckAsync(), "LargeButton");
        btnRepair = Kit.Button("\ue90f", "修复规则", "btnRepair", async (_, _) => await RepairAsync(), "LargeButton");
        btnAck = Kit.Button("\ue8fb", "确认警报", "btnAckEnv", async (_, _) => await AckAsync(), "LargeButton");

        // 圆环：底槽 + 进度弧 + 涟漪 + 中心图标
        Grid dial = new() { Width = RingSize, Height = RingSize, VerticalAlignment = VerticalAlignment.Top }; // 圆环
        dial.Children.Add(new Ellipse { StrokeThickness = 8 }.Paint(Shape.StrokeProperty, "SoftBrush"));
        halo.Fill = ringBrush;
        halo.HorizontalAlignment = HorizontalAlignment.Center;
        halo.VerticalAlignment = VerticalAlignment.Center;
        dial.Children.Add(halo);
        ring.Stroke = ringBrush;
        ring.RenderTransform = ringTurn;
        dial.Children.Add(ring);
        ripple.Stroke = ringBrush;
        ripple.RenderTransform = rippleScale;
        dial.Children.Add(ripple);
        ripple2.Stroke = ringBrush;
        ripple2.RenderTransform = ripple2Scale;
        dial.Children.Add(ripple2);
        iconHost.RenderTransform = iconScale;
        iconHost.HorizontalAlignment = HorizontalAlignment.Center;
        iconHost.VerticalAlignment = VerticalAlignment.Center;
        dial.Children.Add(iconHost);
        Ui.Ids(dial, "ringEnv", "就绪圆环");
        spin = new Loop(dial, ringTurn, RotateTransform.AngleProperty,
            new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(Motion.Spin)) { RepeatBehavior = RepeatBehavior.Forever }, "env", 0);
        breathe = new Loop(dial, halo, OpacityProperty,
            new DoubleAnimation(0.04, 0.2, TimeSpan.FromMilliseconds(Motion.Spin))
            {
                AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = Motion.InOut,
            }, "env", 0);

        // 结论文字 + 总开关
        StackPanel words = new() { Margin = new Thickness(32, 0, 0, 0) }; // 文字列
        words.Children.Add(heroTitle.Paint(TextBlock.ForegroundProperty, "InkBrush"));
        words.Children.Add(heroSub.Paint(TextBlock.ForegroundProperty, "MutedBrush"));
        words.Children.Add(heroMeta.Paint(TextBlock.ForegroundProperty, "FaintBrush"));
        words.Children.Add(MasterRow());
        Ui.Ids(heroTitle, "txtEnvState", "首页结论");
        Ui.Ids(heroSub, "txtEnvReason", "结论说明");
        Ui.Ids(heroMeta, "txtEnvMeta", "检测时间");

        Grid top = new(); // 圆环 + 文字
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition());
        top.Children.Add(dial);
        Grid.SetColumn(words, 1);
        top.Children.Add(words);

        WrapPanel actions = new() { Margin = new Thickness(RingSize + 32, 16, 0, 0) }; // 按钮行
        foreach (Button button in new[] { btnRecheck, btnRepair, btnAck })
        {
            button.Margin = new Thickness(0, 0, 8, 0);
            actions.Children.Add(button);
        }

        StackPanel heroBody = new(); // 结论卡内容
        heroBody.Children.Add(top);
        heroBody.Children.Add(lockNote.Paint(Border.BackgroundProperty, "BadSoftBrush"));
        heroBody.Children.Add(actions);
        TextBlock lockText = Ui.Text("浏览器、专属线路、反代已全部关闭，内部网络已锁死。环境恢复后自动解锁、反代自动恢复；浏览器要你重新打开。", 13, Tone.Ink_); // 锁定说明
        lockText.TextWrapping = TextWrapping.Wrap;
        lockNote.Child = lockText;
        lockNote.Visibility = Visibility.Collapsed;
        Ui.Ids(lockNote, "noteEnvLocked", "已锁死");
        hero = Blocks.Card(heroBody, "cardEnvHero", "首页结论");
        hero.Padding = new Thickness(32, 24, 32, 24);
        hero.RenderTransform = heroShake;

        // 准备清单
        StackPanel steps = new(); // 清单卡内容
        steps.Children.Add(Blocks.Head("准备清单", "每一步都过了才能开反代。没过的点「去处理」，处理完会自动重新判断。"));
        steps.Children.Add(stepList);

        // 本机环境明细
        StackPanel list = new(); // 明细卡内容
        list.Children.Add(Blocks.Head("本机环境明细", "标「必过」的有一项没过就锁死；其余只提示，不影响使用。电脑网络一变会自动重新检测。"));
        list.Children.Add(itemList);
        itemsCard = Blocks.Card(list, "cardEnvItems", "本机环境明细");

        // 运行日志（折叠）
        Expander logs = new() { Header = "运行日志（排查问题时看）", Content = logBox }; // 日志
        logs.Expanded += async (_, _) => await LoadLogsAsync();
        Ui.Ids(logs, "expLogs", "运行日志");

        StackPanel page = new(); // 页面
        page.Children.Add(hero);
        page.Children.Add(Blocks.Card(steps, "cardReady", "准备清单"));
        page.Children.Add(itemsCard);
        page.Children.Add(Blocks.Card(logs, "cardEnvLogs", "运行日志"));
        Content = Blocks.Page(page);
        clock.Tick += (_, _) => PaintMeta();
        Loaded += (_, _) => clock.Start();
        Unloaded += (_, _) => clock.Stop();
        Render(null);
    }

    /// <summary>切到本页：卡片错峰进场。</summary>
    public void OnShown()
    {
        Render(MainWindow.Current.Latest);
        if (Content is ScrollViewer { Content: StackPanel page })
        {
            Blocks.Stagger(page);
        }

        Blocks.Stagger(stepList);
    }

    /// <summary>快照变了。</summary>
    /// <param name="snapshot">最新快照。</param>
    public void OnSnapshot(Snapshot snapshot) => Render(snapshot);

    /// <summary>总开关一行：左边名字和说明，右边开关。</summary>
    /// <returns>一块浅底条。</returns>
    private Border MasterRow()
    {
        master.Style = (Style)FindResource("SwitchCheck");
        master.VerticalAlignment = VerticalAlignment.Center;
        master.Margin = new Thickness(16, 0, 0, 0);
        master.Click += async (_, _) => await ToggleAsync();
        Ui.Ids(master, "swRelayMaster", "反代总开关");
        DockPanel row = new(); // 一行
        DockPanel.SetDock(master, Dock.Right);
        row.Children.Add(master);
        StackPanel words = new() { VerticalAlignment = VerticalAlignment.Center }; // 文字
        words.Children.Add(Ui.Text("反代总开关", 14, Tone.Ink_, true));
        words.Children.Add(masterHint.Paint(TextBlock.ForegroundProperty, "MutedBrush"));
        Ui.Ids(masterHint, "txtRelayState", "反代状态");
        row.Children.Add(words);
        return new Border
        {
            Child = row, CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 12, 16, 12), Margin = new Thickness(0, 16, 0, 0),
        }.Paint(Border.BackgroundProperty, "SoftBrush");
    }

    /// <summary>按快照画整页。</summary>
    /// <param name="snapshot">快照；没连上为 null。</param>
    private void Render(Snapshot? snapshot)
    {
        Health health = snapshot is null ? Health.Connecting : MainWindow.Current.Health; // 结论
        JsonObject? env = snapshot?.Status.O("env"); // 环境闸门
        JsonObject? relay = snapshot?.Relay; // 反代
        List<JsonObject> steps = relay.O("ready").Arr("steps"); // 就绪五步
        int passed = steps.Count(s => s.B("ok")); // 过了几步
        Tone tone = MainWindow.ToneOf(health); // 色调
        Blocks.SwapText(heroTitle, HealthLogic.Headline(health, steps.Count - passed));
        heroSub.Text = health switch
        {
            Health.Connecting => "连上 Guard 后自动检测",
            Health.Checking => env.S("reason").Length > 0 ? env.S("reason") : "正在检测本机网络、防护规则和程序文件，稍等几秒",
            Health.Locked => env.S("reason"),
            Health.NotReady => FirstMissing(steps),
            Health.Ready => "每一步都通过了。打开下面的总开关就能用反代。",
            _ => "每一步都通过了，反代在运行。电脑网络一变会自动重新检测，异常时自动关掉。",
        };

        PaintDial(health, tone, steps.Count == 0 ? 0 : (double)passed / steps.Count);
        PaintMaster(health, relay);
        bool locked = health == Health.Locked; // 锁死
        if (locked && lockNote.Visibility != Visibility.Visible)
        {
            lockNote.Visibility = Visibility.Visible;
            lockNote.RenderTransform = new TranslateTransform();
            Motion.To(lockNote, OpacityProperty, 1, Motion.Base, Motion.Out, 0, null, 200);
            Motion.To((TranslateTransform)lockNote.RenderTransform, TranslateTransform.YProperty, 0, Motion.Base, Motion.Out, -8, null, 200);
        }
        else if (!locked)
        {
            lockNote.Visibility = Visibility.Collapsed;
        }

        btnRecheck.IsEnabled = snapshot is not null && !busy;
        btnRepair.IsEnabled = snapshot is not null && !busy;
        btnAck.Visibility = snapshot?.Alert is null ? Visibility.Collapsed : Visibility.Visible;

        stepList.Children.Clear();
        if (steps.Count == 0)
        {
            stepList.Children.Add(Ui.Text(snapshot is null ? "连上 Guard 后显示" : "正在汇总…", 13, Tone.Muted));
        }

        for (int i = 0; i < steps.Count; i++)
        {
            stepList.Children.Add(StepRow(steps[i], i, i == steps.Count - 1, snapshot));
        }

        itemList.Children.Clear();
        List<JsonObject> items = env.Arr("items"); // 检测项
        if (items.Count == 0)
        {
            itemList.Children.Add(Ui.Text(snapshot is null ? "—" : "第一次检测还没出结果", 13, Tone.Muted));
        }

        List<JsonObject> ordered = items.OrderBy(i => i.B("ok")).ThenByDescending(i => i.B("blocking")).ToList(); // 没过的在前
        for (int i = 0; i < ordered.Count; i++)
        {
            itemList.Children.Add(ItemRow(ordered[i], i == ordered.Count - 1));
        }

        PaintMeta();
        shown = health;
    }

    /// <summary>没就绪时的说明：第一个没过的步骤和修法。</summary>
    /// <param name="steps">就绪五步。</param>
    /// <returns>说明。</returns>
    private static string FirstMissing(List<JsonObject> steps)
    {
        JsonObject? first = steps.FirstOrDefault(s => !s.B("ok")); // 第一个没过的
        return first is null ? "正在汇总各步结果" : $"先处理「{first.S("name")}」：{first.S("detail")}";
    }

    /// <summary>
    /// 画圆环：进度、颜色、中心图标、底光。检测中：弧转圈 + 底光呼吸。
    /// 结论变了播一次结果动画：就绪 = 弧从 0 扫满一圈 + 图标回弹 + 两圈涟漪 + 底光亮起后停在淡光；
    /// 没就绪 = 弧从 0 长到过了的比例；锁死 = 图标砸下 + 抖动 + 红闪。
    /// </summary>
    /// <param name="health">结论。</param>
    /// <param name="tone">色调。</param>
    /// <param name="progress">过了的比例。</param>
    private void PaintDial(Health health, Tone tone, double progress)
    {
        bool waiting = health is Health.Connecting or Health.Checking; // 检测中：弧转圈
        bool first = shown is null; // 第一次画
        Color color = TryFindResource(tone.Ink.Replace("Brush", "Color")) is Color c ? c : ringBrush.Color; // 目标色
        Motion.ColorTo(ringBrush, color, first ? 0 : Motion.State);
        bool sweep = !first && shown != health && !waiting; // 出结论：弧从 0 重新扫到读数
        double target = waiting ? 0.25 : Math.Max(progress, 0.02); // 弧长
        Motion.To(ring, Ring.ProgressProperty, target, first ? 0 : sweep ? Motion.Door : Motion.State, Motion.Out, sweep ? 0 : null);
        spin.Wanted = waiting;
        breathe.Wanted = waiting;
        if (!waiting)
        {
            bool ready = HealthLogic.IsReady(health); // 就绪
            bool lit = ready && !first && shown != health && !HealthLogic.IsReady(shown!.Value); // 刚就绪：先亮一下
            Motion.To(halo, OpacityProperty, ready ? HaloRest : 0, first ? 0 : lit ? Motion.Door : Motion.State, Motion.Out, lit ? 0.4 : null);
        }

        string key = health switch
        {
            Health.Connecting => "IcPlug",
            Health.Checking => "IcShield",
            Health.Locked => "IcLock",
            Health.NotReady => "IcShieldError",
            _ => "IcShieldCheck",
        }; // 图标
        if (key != iconKey)
        {
            iconKey = key;
            iconHost.Children.Clear();
            iconHost.Children.Add(Blocks.Icon(key, 44, tone.Ink).Box);
        }
        else if (iconHost.Children.Count > 0 && iconHost.Children[0] is Viewbox { Child: Path glyph })
        {
            glyph.Paint(Shape.FillProperty, tone.Ink);
        }

        if (first || shown == health)
        {
            return;
        }

        if (HealthLogic.IsReady(health) && !HealthLogic.IsReady(shown!.Value))
        {
            Motion.To(iconScale, ScaleTransform.ScaleXProperty, 1, Motion.State, Motion.Pop, 0.55);
            Motion.To(iconScale, ScaleTransform.ScaleYProperty, 1, Motion.State, Motion.Pop, 0.55);
            Motion.To(rippleScale, ScaleTransform.ScaleXProperty, 1.25, Motion.Door, Motion.Out, 0.9);
            Motion.To(rippleScale, ScaleTransform.ScaleYProperty, 1.25, Motion.Door, Motion.Out, 0.9);
            Motion.To(ripple, OpacityProperty, 0, Motion.Door, Motion.Out, 0.5);
            int late = Motion.Stagger * 4; // 第二圈晚一点
            Motion.To(ripple2Scale, ScaleTransform.ScaleXProperty, 1.45, Motion.Door, Motion.Out, 0.95, delay: late);
            Motion.To(ripple2Scale, ScaleTransform.ScaleYProperty, 1.45, Motion.Door, Motion.Out, 0.95, delay: late);
            Motion.To(ripple2, OpacityProperty, 0, Motion.Door, Motion.Out, 0.35, delay: late);
        }
        else if (health == Health.Locked)
        {
            Motion.To(iconScale, ScaleTransform.ScaleXProperty, 1, Motion.Slam, Motion.In, 1.45);
            Motion.To(iconScale, ScaleTransform.ScaleYProperty, 1, Motion.Slam, Motion.In, 1.45);
            Motion.Shake(heroShake);
            if (TryFindResource("BadColor") is Color bad && TryFindResource("LineColor") is Color line)
            {
                SolidColorBrush edge = new(bad); // 红闪描边
                hero.BorderBrush = edge;
                Motion.ColorTo(edge, line, Motion.Flash, () => hero.Paint(Border.BorderBrushProperty, "LineBrush"));
            }
        }
        else
        {
            Motion.To(iconHost, OpacityProperty, 1, Motion.Base, Motion.Out, 0);
        }
    }

    /// <summary>总开关：开着就显示开；没就绪时只能关不能开。</summary>
    /// <param name="health">结论。</param>
    /// <param name="relay">relay.status。</param>
    private void PaintMaster(Health health, JsonObject? relay)
    {
        bool on = relay?.B("enabled") == true; // 开着
        master.IsChecked = on;
        master.IsEnabled = HealthLogic.CanToggle(health, on, busy, relay is not null);
        masterHint.Text = relay is null
            ? "连上 Guard 后可用"
            : !relay.B("configured")
                ? "没有反代程序：" + relay.S("missing")
                : on
                    ? relay.B("running") ? $"运行中 · 端口 {relay.I("port")} · 客户端怎么接见「反代」页" : "已开 · 等账号线路连上"
                    : HealthLogic.IsReady(health) ? "已关 · 打开后自动生成 key" : "全部就绪后才能打开";
    }

    /// <summary>准备清单的一行：状态圆点、名字、说明、修法，没过时右边「去处理」。</summary>
    /// <param name="step">一步。</param>
    /// <param name="index">第几步（从 0 起）。</param>
    /// <param name="last">最后一行（不画分隔线）。</param>
    /// <param name="snapshot">快照（找要处理的账号）。</param>
    /// <returns>一行。</returns>
    private Border StepRow(JsonObject step, int index, bool last, Snapshot? snapshot)
    {
        bool ok = step.B("ok"); // 过了
        bool waiting = step.S("key") == "env" && MainWindow.Current.Health == Health.Checking
            || step.S("key") == "claude" && step.I("checking") > 0; // 环境检测中 / Claude 检测中
        Tone tone = ok ? Tone.Ok : waiting ? Tone.Warn : Tone.Bad; // 色调
        DockPanel row = new(); // 一行
        Border dot = Blocks.Dot(tone, ok ? "\ue73e" : waiting ? "" : "\ue711"); // 圆点
        dot.Margin = new Thickness(0, 0, 16, 0);
        dot.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(dot, Dock.Left);
        row.Children.Add(dot);
        string key = step.S("key"); // 步骤键
        if (!ok && !waiting && key != "program")
        {
            Button fix = Kit.Button("\ue76c", "去处理", "btnFix_" + key, (_, _) => Fix(key, snapshot), "GhostButton"); // 去处理
            fix.VerticalAlignment = VerticalAlignment.Top;
            fix.Margin = new Thickness(16, 0, 0, 0);
            DockPanel.SetDock(fix, Dock.Right);
            row.Children.Add(fix);
        }

        StackPanel words = new(); // 文字
        StackPanel head = new() { Orientation = Orientation.Horizontal }; // 序号 + 名字
        head.Children.Add(Ui.Text($"{index + 1}", 13, Tone.Faint));
        TextBlock name = Ui.Text(step.S("name"), 14, Tone.Ink_, true); // 名字
        name.Margin = new Thickness(8, 0, 0, 0);
        head.Children.Add(name);
        words.Children.Add(head);
        TextBlock detail = Ui.Text(step.S("detail"), 12, Tone.Muted); // 说明
        detail.TextWrapping = TextWrapping.Wrap;
        detail.Margin = new Thickness(0, 4, 0, 0);
        words.Children.Add(detail);
        if (!ok && !waiting && step.S("fix").Length > 0)
        {
            TextBlock how = Ui.Text("怎么修：" + step.S("fix"), 12, Tone.Ink_); // 修法
            how.TextWrapping = TextWrapping.Wrap;
            how.Margin = new Thickness(0, 4, 0, 0);
            words.Children.Add(how);
        }

        if (key == "claude")
        {
            words.Children.Add(ClaudeItems(step));
        }

        row.Children.Add(words);
        Border box = new() { Child = row, Padding = new Thickness(0, 12, 0, 12), BorderThickness = new Thickness(0, 0, 0, last ? 0 : 1) }; // 外框
        Ui.Ids(box, "ready_" + key, $"{step.S("name")}：{(ok ? "通过" : "没过")}");
        return box.Paint(Border.BorderBrushProperty, "LineBrush");
    }

    /// <summary>Claude 检测的各子项（首页直接展开）：最近一次检测的结论和读数；没测过时逐项列“还没检测”，检测中逐项转黄。</summary>
    /// <param name="step">就绪的 claude 步（Guard 附了 last / pending / checking）。</param>
    /// <returns>浅底块。</returns>
    private static Border ClaudeItems(JsonObject step)
    {
        JsonObject? last = step.O("last"); // 最近一次检测
        int checking = step.I("checking"); // 正在检测的账号数
        List<JsonObject> items = last?.Arr("items") is { Count: > 0 } got ? got : step.Arr("pending"); // 要列的子项
        StackPanel list = new(); // 内容
        string ip = last.S("ip").Length > 0 ? last.S("ip") : "没核对到"; // 出口
        string head = checking > 0 ? $"正在检测 {checking} 个账号：走各自的订阅线路，在后台进行，不开浏览器窗口…"
            : last is null ? "还没检测过：点上面的「重新检测」，直接在这里做"
            : $"最近一次：{last.S("account")} · {When(last.S("at"))} · 出口 {ip}"; // 标题
        TextBlock caption = Ui.Text(head, 12, checking > 0 ? Tone.Warn : Tone.Muted); // 标题
        caption.TextWrapping = TextWrapping.Wrap;
        Ui.Ids(caption, "txtClaudeLast", "Claude 检测最近一次");
        list.Children.Add(caption);
        if (checking == 0 && last is not null && last.Arr("items").Count == 0)
        {
            TextBlock why = Ui.Text(last.S("summary"), 12, Tone.Bad); // 没读到检测页的原因
            why.TextWrapping = TextWrapping.Wrap;
            why.Margin = new Thickness(0, 4, 0, 0);
            list.Children.Add(why);
        }

        Grid grid = new() { Margin = new Thickness(0, 8, 0, 0) }; // 子项表：圆点 | 名字 | 读数
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        for (int i = 0; i < items.Count; i++)
        {
            JsonObject item = items[i]; // 子项
            string state = checking > 0 ? "running" : item.S("state"); // 状态
            Tone tone = state switch { "ok" => Tone.Ok, "fail" => Tone.Bad, "unknown" or "running" => Tone.Warn, _ => Tone.Idle }; // 色调
            double top = i == 0 ? 0 : 8; // 行距
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Ellipse dot = new Ellipse { Width = 8, Height = 8, Margin = new Thickness(0, top + 4, 12, 0), VerticalAlignment = VerticalAlignment.Top }
                .Paint(Shape.FillProperty, tone.Ink); // 圆点
            TextBlock title = Ui.Text(item.S("title"), 13, Tone.Ink_); // 名字
            title.Margin = new Thickness(0, top, 24, 0);
            string value = state switch { "running" => "检测中…", "pending" => "还没检测", _ => item.S("evidence") }; // 读数
            TextBlock evidence = Ui.Text(value, 13, state == "fail" ? Tone.Bad : Tone.Muted); // 读数
            evidence.TextWrapping = TextWrapping.Wrap;
            evidence.Margin = new Thickness(0, top, 0, 0);
            Ui.Ids(evidence, "txtClaude_" + item.S("id"), $"{item.S("title")}：{value}");
            Grid.SetRow(dot, i);
            Grid.SetRow(title, i);
            Grid.SetColumn(title, 1);
            Grid.SetRow(evidence, i);
            Grid.SetColumn(evidence, 2);
            grid.Children.Add(dot);
            grid.Children.Add(title);
            grid.Children.Add(evidence);
        }

        list.Children.Add(grid);
        Border box = new() { Child = list, CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 12, 16, 12), Margin = new Thickness(0, 8, 0, 0) }; // 浅底块
        Ui.Ids(box, "panelClaudeItems", "Claude 检测各项");
        return box.Paint(Border.BackgroundProperty, "SoftBrush");
    }

    /// <summary>检测时间：今天只写时分，其它日子带日期。</summary>
    /// <param name="at">ISO 时间。</param>
    /// <returns>人话时间。</returns>
    private static string When(string at) => !DateTime.TryParse(at, out DateTime time) ? "时间不明"
        : time.Date == DateTime.Today ? time.ToString("HH:mm") : time.ToString("M月d日 HH:mm");

    /// <summary>「去处理」：跳到处理这一步的页面；账号类的直接打开第一个要处理的账号；Claude 检测有可测的账号就直接在首页做。</summary>
    /// <param name="key">步骤键。</param>
    /// <param name="snapshot">快照。</param>
    private void Fix(string key, Snapshot? snapshot)
    {
        if (key == "env")
        {
            itemsCard.BringIntoView();
            return;
        }

        if (key == "claude" && snapshot?.Relay.O("ready").Arr("accounts").Any(a => a.B("exitBound")) == true)
        {
            _ = MainWindow.Current.ClaudeRecheckAsync(); // 有确认过出口的账号：首页直接测，不开浏览器
            return;
        }

        if (key == "subscription")
        {
            MainWindow.Current.Navigate("subs");
            return;
        }

        List<JsonObject> accounts = snapshot?.Relay.O("ready").Arr("accounts") ?? []; // 各账号就绪情况
        if (accounts.Count == 0)
        {
            MainWindow.Current.Navigate("new");
            return;
        }

        JsonObject? target = key switch
        {
            "claude" => accounts.FirstOrDefault(a => !a.B("claudePassed")),
            "login" => accounts.FirstOrDefault(a => !a.B("loggedIn")),
            _ => accounts.FirstOrDefault(a => a.B("loggedIn") && a.B("relayOn") && a.Texts("problems").Count > 0)
                ?? accounts.FirstOrDefault(a => a.B("loggedIn") && !a.B("relayOn"))
                ?? accounts.FirstOrDefault(a => !a.B("relayOn")),
        }; // 要处理的账号
        if (target is null)
        {
            MainWindow.Current.Navigate("accounts");
            return;
        }

        MainWindow.Current.OpenAccount(target.S("id"));
    }

    /// <summary>环境检测项一行：状态圆点、名字、必过标记、说明、修法。</summary>
    /// <param name="item">检测项。</param>
    /// <param name="last">最后一行。</param>
    /// <returns>一行。</returns>
    private static Border ItemRow(JsonObject item, bool last)
    {
        bool ok = item.B("ok"); // 通过
        bool blocking = item.B("blocking"); // 必过
        Tone tone = ok ? Tone.Ok : blocking ? Tone.Bad : Tone.Warn; // 色调
        DockPanel row = new(); // 一行
        Border dot = Blocks.Dot(tone, ok ? "\ue73e" : blocking ? "\ue711" : "\ue7ba"); // 状态
        dot.Margin = new Thickness(0, 0, 16, 0);
        dot.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(dot, Dock.Left);
        row.Children.Add(dot);
        TextBlock verdict = Ui.Text(ok ? "通过" : blocking ? "没过" : "提示", 12, tone, true); // 结论
        verdict.Margin = new Thickness(16, 8, 0, 0);
        verdict.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(verdict, Dock.Right);
        row.Children.Add(verdict);
        StackPanel words = new(); // 文字
        StackPanel head = new() { Orientation = Orientation.Horizontal }; // 名字 + 必过
        head.Children.Add(Ui.Text(item.S("name"), 14, Tone.Ink_, true));
        if (blocking)
        {
            Border must = Kit.Tag("必过"); // 必过标记
            must.VerticalAlignment = VerticalAlignment.Center;
            head.Children.Add(must);
        }

        words.Children.Add(head);
        if (item.S("detail").Length > 0)
        {
            TextBlock detail = Ui.Text(item.S("detail"), 12, Tone.Muted); // 说明
            detail.TextWrapping = TextWrapping.Wrap;
            detail.Margin = new Thickness(0, 4, 0, 0);
            words.Children.Add(detail);
        }

        if (!ok && item.S("fix").Length > 0)
        {
            TextBlock fix = Ui.Text("怎么修：" + item.S("fix"), 12, Tone.Ink_); // 修法
            fix.TextWrapping = TextWrapping.Wrap;
            fix.Margin = new Thickness(0, 4, 0, 0);
            words.Children.Add(fix);
        }

        row.Children.Add(words);
        Border box = new() { Child = row, Padding = new Thickness(0, 12, 0, 12), BorderThickness = new Thickness(0, 0, 0, last ? 0 : 1) }; // 外框
        Ui.Ids(box, "env_" + item.S("name"), $"{item.S("name")}：{(ok ? "通过" : "没过")}");
        return box.Paint(Border.BorderBrushProperty, "LineBrush");
    }

    /// <summary>时间行：上次检测、连续失败次数、自动重检倒计时（读最新快照，每秒刷新）。</summary>
    private void PaintMeta()
    {
        JsonObject? env = MainWindow.Current.Latest?.Status.O("env"); // 环境闸门
        if (env is null)
        {
            heroMeta.Text = "";
            return;
        }

        List<string> parts = []; // 各段
        if (DateTime.TryParse(env.S("at"), out DateTime at))
        {
            parts.Add($"环境上次结论 {at:HH:mm:ss}");
        }

        int failures = env.I("failures"); // 连续失败
        if (failures > 0)
        {
            parts.Add($"连续没过 {failures} 次");
        }

        if (env["nextCheckInMs"] is JsonValue next && next.TryGetValue(out long ms))
        {
            parts.Add($"{Math.Max(1, (ms + 999) / 1000)} 秒后自动重检");
        }

        heroMeta.Text = string.Join(" · ", parts);
    }

    /// <summary>点总开关：开要 Guard 裁决就绪（没就绪会被拒绝并说差哪步），关随时可以。结果以下一轮快照为准。</summary>
    /// <returns>异步任务。</returns>
    private async Task ToggleAsync()
    {
        bool on = master.IsChecked == true; // 用户要的状态
        busy = true;
        master.IsEnabled = false;
        try
        {
            if (await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "relay.set", ["enabled"] = on }) is not null)
            {
                MainWindow.Current.Info(on ? "反代已开启" : "反代已关闭");
            }
        }
        finally
        {
            busy = false;
            Render(MainWindow.Current.Latest); // 失败时开关退回真实状态
        }
    }

    /// <summary>重新检测。</summary>
    /// <returns>异步任务。</returns>
    private async Task RecheckAsync()
    {
        busy = true;
        btnRecheck.IsEnabled = false;
        heroMeta.Text = "正在检测…";
        try
        {
            await MainWindow.Current.RecheckAsync();
        }
        finally
        {
            busy = false;
            Render(MainWindow.Current.Latest);
        }
    }

    /// <summary>修复规则：叫 Guard 重新核对并补齐隔离规则，然后重新检测。</summary>
    /// <returns>异步任务。</returns>
    private async Task RepairAsync()
    {
        busy = true;
        btnRepair.IsEnabled = false;
        try
        {
            if (await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "repair" }) is not null)
            {
                MainWindow.Current.Info("规则已核对修复，正在重新检测");
                await MainWindow.Current.RecheckAsync();
            }
        }
        finally
        {
            busy = false;
            Render(MainWindow.Current.Latest);
        }
    }

    /// <summary>确认全局警报。</summary>
    /// <returns>异步任务。</returns>
    private static async Task AckAsync()
    {
        if (await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "ack" }) is not null)
        {
            MainWindow.Current.Info("已确认警报");
        }
    }

    /// <summary>拉运行日志。</summary>
    /// <returns>异步任务。</returns>
    private async Task LoadLogsAsync()
    {
        JsonNode? log = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "log.tail", ["limit"] = 200 }); // 日志
        if (log is not null)
        {
            logBox.Text = string.Join(Environment.NewLine, (log["items"] as JsonArray)?.Select(n => n?.ToString() ?? "") ?? []);
            logBox.ScrollToEnd();
        }
    }
}
