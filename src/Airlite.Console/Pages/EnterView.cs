using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace AirLite.Gui.Pages;

/// <summary>
/// 打开浏览器前的检测页，常驻在内容区（浏览器容器挂在 <see cref="Frame"/> 里）。
/// 流程：点账号的「打开浏览器」→ Guard 逐项检测（规则、网卡、线路、出口、Claude）→ 全部通过后「进入浏览器」才能点 →
/// 点了才露出浏览器画面。没过显示原因和「去修复」。任何时候状态离开已放行，画面立刻藏起（同步，先于界面其它变化）。
/// </summary>
internal sealed class EnterView : UserControl, IPage
{
    /// <summary>浏览器框圆角（容器窗口区域也按它裁）。</summary>
    public const double InnerRadius = 10;

    /// <summary>五步：id、名字。</summary>
    private static readonly (string Id, string Title)[] Steps =
    [
        ("rules", "隔离规则"), ("nic", "物理网卡"), ("line", "专属线路"), ("exit", "出口核对"), ("claude", "Claude 环境检测"),
    ]; // 五步

    /// <summary>Claude 检测各项没过时的一句修法。</summary>
    private static readonly Dictionary<string, string> Fixes = new()
    {
        ["ip"] = "检测站看到的 IP 不是这个账号的出口，说明有流量没走专属线路",
        ["score"] = "IP 纯净度不够，换更干净的节点（原生/住宅 IP）",
        ["region"] = "出口地区 Claude 不支持，换支持地区的节点",
        ["dns"] = "DNS 没走专属线路，换节点或到「检测与修复」修复规则",
        ["webrtc"] = "WebRTC 暴露了别的地址",
        ["claude"] = "Claude 拒绝这个 IP，换节点",
        ["timezone"] = "时区和出口国家对不上",
    }; // 修法

    private readonly EnterGate enterGate = new(); // 放行开关（点过进入才显示画面）
    private readonly Grid checkLayer = new(); // 检测卡那一层
    private readonly DockPanel browserLayer = new() { Visibility = Visibility.Hidden }; // 浏览器那一层
    private readonly TextBlock title = new() { FontSize = 20, FontWeight = FontWeights.SemiBold }; // 标题
    private readonly TextBlock sub = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) }; // 副标题
    private readonly ScaleTransform progressFill = new(0, 1); // 进度条长度（只动变换，不动宽度）
    private readonly Border progressBar = new() { Height = 3, CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 16, 0, 0), RenderTransformOrigin = new Point(0, 0.5) }; // 检测进度细条（已出结果的项数 / 总数）
    private readonly StackPanel stepList = new() { Margin = new Thickness(0, 8, 0, 0) }; // 检测项
    private readonly StackPanel extra = new() { Margin = new Thickness(0, 16, 0, 0) }; // 按状态变化的内容
    private readonly WrapPanel actions = new() { Margin = new Thickness(0, 24, 0, 0) }; // 按钮行
    private readonly TextBlock claudeCount = new() { FontSize = 12, Margin = new Thickness(0, 8, 0, 0) }; // Claude 通过数
    private readonly TextBlock cardRelay = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) }; // 检测卡：这个账号的反代
    private readonly TextBlock barName = new() { FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center }; // 浏览器顶条：账号
    private readonly TextBlock barExit = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) }; // 浏览器顶条：出口
    private readonly TextBlock barRelay = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) }; // 浏览器顶条：这个账号的反代
    private readonly Button btnEnter; // 进入浏览器
    private readonly Button btnStart; // 开始检测
    private readonly Button btnBusy; // 检测中
    private readonly Button btnBind; // 确认出口
    private readonly Button btnReverify; // 重新检测
    private readonly Button btnRepair; // 去修复
    private readonly Button btnAckStop; // 我已确认
    private readonly Button btnClose; // 关闭浏览器
    private readonly Button btnBack; // 返回账号
    private readonly StepRow[] rows = Steps.Select(step => new StepRow(step.Id, step.Title)).ToArray(); // 五个常驻检测行（就地更新，不每秒重建，动画才连得上）
    private string rowsFor = ""; // 检测行现在属于哪个账号
    private bool rowsShown; // 检测行已在眼前
    private bool shown; // 进入页在眼前
    private Snapshot? last; // 最近快照
    private readonly Grid scanHost = new() { ClipToBounds = true }; // 检测项 + 扫描光线
    private readonly TranslateTransform beamMove = new(); // 扫描光线的位置
    private readonly Grid beam = new() { Height = ScanBeam, VerticalAlignment = VerticalAlignment.Top, Opacity = 0, IsHitTestVisible = false }; // 扫描光线（一条主色细线 + 上方渐隐的拖尾）
    private int scanTurn; // 第几次扫描（扫描途中状态变了或又点了一次，旧的那次作废）

    /// <summary>放行前复核：每一项的间隔。</summary>
    private const int ScanStep = 140;

    /// <summary>扫描光线（含拖尾）的高度。</summary>
    private const double ScanBeam = 24;

    /// <summary>浏览器框：容器挂在这里；只在放行且点过进入时显示。</summary>
    public Grid Frame { get; } = new() { Visibility = Visibility.Hidden };

    /// <summary>建页面。</summary>
    public EnterView()
    {
        btnEnter = Kit.Button("\ue8a7", "进入浏览器", "btnEnter", (_, _) => Reveal(), "LargePrimaryButton");
        btnStart = Kit.Button("\ue768", "开始检测", "btnStartCheck", async (_, _) => await MainWindow.Current.EnterAsync(MainWindow.Current.SelectedId), "LargePrimaryButton");
        btnBusy = Kit.Button("\ue895", "检测中…", "btnBusy", (_, _) => { }, "LargeButton");
        btnBind = Kit.Button("\ue73e", "确认这个出口", "btnBind", async (_, _) => await Ack(), "LargePrimaryButton");
        btnReverify = Kit.Button("\ue72c", "重新检测", "btnReverify", async (_, _) => await Reverify(), "LargePrimaryButton");
        btnRepair = Kit.Button("\ue90f", "去修复", "btnRepair", (_, _) => MainWindow.Current.Navigate("env"), "LargeButton");
        btnAckStop = Kit.Button("\ue73e", "我已确认", "btnAckStop", async (_, _) => await Ack(), "LargePrimaryButton");
        btnClose = Kit.Button("\ue711", "关闭浏览器", "btnCloseBrowser", async (_, _) => await MainWindow.Current.CloseBrowserAsync(MainWindow.Current.SelectedId), "LargeButton");
        btnBack = Kit.Button("\ue72b", "回到账号详情", "btnBackAccount", (_, _) => MainWindow.Current.Navigate("account"), "LargeButton");

        // 检测卡
        StackPanel card = new() { MaxWidth = 620, Margin = new Thickness(32) }; // 卡片内容
        card.Children.Add(title);
        card.Children.Add(sub.Paint(TextBlock.ForegroundProperty, "MutedBrush"));
        progressBar.RenderTransform = progressFill;
        card.Children.Add(progressBar);
        foreach (StepRow row in rows)
        {
            stepList.Children.Add(row.Box);
        }

        BuildBeam();
        scanHost.Children.Add(stepList);
        scanHost.Children.Add(beam);
        card.Children.Add(scanHost);
        card.Children.Add(claudeCount.Paint(TextBlock.ForegroundProperty, "MutedBrush"));
        card.Children.Add(cardRelay.Paint(TextBlock.ForegroundProperty, "MutedBrush"));
        Ui.Ids(cardRelay, "txtCardRelay", "这个账号的反代");
        card.Children.Add(extra);
        card.Children.Add(actions);
        Ui.Ids(claudeCount, "txtClaudeCount", "Claude 检测通过数");
        Border cardBox = new()
        {
            Child = card, CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1), Margin = new Thickness(24),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, MinWidth = 520,
        }; // 卡片
        Ui.Ids(cardBox, "gateCard", "检测卡");
        checkLayer.Children.Add(new ScrollViewer { Content = cardBox.Paint(Border.BackgroundProperty, "SurfaceBrush").Paint(Border.BorderBrushProperty, "LineBrush"), VerticalScrollBarVisibility = ScrollBarVisibility.Auto });

        // 浏览器层：顶条（账号、出口、提醒、关闭）+ 浏览器框
        DockPanel bar = new() { Margin = new Thickness(16, 8, 16, 8) }; // 顶条
        StackPanel right = new() { Orientation = Orientation.Horizontal }; // 右侧按钮
        DockPanel.SetDock(right, Dock.Right);
        right.Children.Add(Kit.Button("\ue72b", "回到账号详情", "btnBrowserBack", (_, _) => MainWindow.Current.Navigate("account")));
        Button close = Kit.Button("\ue711", "用完了，关闭浏览器", "btnBrowserClose", async (_, _) => await MainWindow.Current.CloseBrowserAsync(MainWindow.Current.SelectedId), "DangerButton"); // 关闭
        close.Margin = new Thickness(8, 0, 0, 0);
        right.Children.Add(close);
        bar.Children.Add(right);
        bar.Children.Add(new Ellipse { Width = 8, Height = 8, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center }.Paint(Shape.FillProperty, "OkBrush"));
        bar.Children.Add(barName);
        bar.Children.Add(barExit.Paint(TextBlock.ForegroundProperty, "MutedBrush"));
        bar.Children.Add(barRelay.Paint(TextBlock.ForegroundProperty, "MutedBrush"));
        Ui.Ids(barRelay, "txtBarRelay", "这个账号的反代");
        bar.Children.Add(new TextBlock { Text = "用完记得关掉", FontSize = 12, Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center }.Paint(TextBlock.ForegroundProperty, "WarnBrush"));
        DockPanel.SetDock(bar, Dock.Top);
        browserLayer.Children.Add(bar);
        Border frameBox = new()
        {
            Child = Frame, CornerRadius = new CornerRadius(InnerRadius), Margin = new Thickness(16, 0, 16, 16), BorderThickness = new Thickness(1), ClipToBounds = true,
        }; // 浏览器框外框
        Ui.Ids(Frame, "browserFrame", "浏览器");
        browserLayer.Children.Add(frameBox.Paint(Border.BorderBrushProperty, "OkBrush"));

        Grid root = new(); // 两层叠放
        root.Children.Add(checkLayer);
        root.Children.Add(browserLayer);
        Content = root;
        Render(new Snapshot(new JsonObject(), []));
    }

    /// <summary>进入页是否在眼前（主窗口切页时设置；不在眼前浏览器画面一律藏起来）。</summary>
    public bool Shown
    {
        get => shown;
        set
        {
            shown = value;
            Render(last ?? new Snapshot(new JsonObject(), []));
        }
    }

    /// <summary>显示时重画。</summary>
    public void OnShown()
    {
        if (last is not null)
        {
            Render(last);
        }
    }

    /// <summary>快照变了就重画（不在眼前也要处理：浏览器画面的安全规则不依赖页面）。</summary>
    /// <param name="snapshot">快照。</param>
    public void OnSnapshot(Snapshot snapshot)
    {
        last = snapshot;
        Render(snapshot);
    }

    /// <summary>当前账号的闸门状态。</summary>
    /// <returns>状态。</returns>
    private Gate CurrentGate()
    {
        string id = MainWindow.Current.SelectedId; // 当前账号
        return GateLogic.Decide(last?.Status, id, last?.Config(id) is not null);
    }

    /// <summary>
    /// 点「进入浏览器」：先放一遍复核过场——一道光线从上往下扫过五项，扫到哪项哪项亮一下、图标弹一下，
    /// 扫完再看一次闸门，仍是放行才真的显示浏览器（扫描途中状态变了就不放）。减少动效时不扫，直接按闸门放行。
    /// </summary>
    private void Reveal()
    {
        string id = MainWindow.Current.SelectedId; // 点的是哪个账号
        int turn = ++scanTurn; // 这次扫描
        if (Motion.Reduced || CurrentGate() != Gate.Open)
        {
            Release(id);
            return;
        }

        UiLog.Write($"放行前复核扫描 开始 账号={id}");
        btnEnter.IsEnabled = false;
        double travel = Math.Max(stepList.ActualHeight, ScanBeam); // 光线要走的距离
        int total = ScanStep * rows.Length; // 扫完要多久
        for (int i = 0; i < rows.Length; i++)
        {
            rows[i].Sweep(ScanStep * i);
        }

        Motion.Blip(beam, UIElement.OpacityProperty, 0, 1, total + ScanStep);
        Motion.To(beamMove, TranslateTransform.YProperty, travel, total + ScanStep, Motion.InOut, -ScanBeam, () =>
        {
            if (turn != scanTurn)
            {
                return; // 又点了一次或换了账号：这次作废
            }

            btnEnter.IsEnabled = true;
            bool still = MainWindow.Current.SelectedId == id && CurrentGate() == Gate.Open; // 扫完仍是放行
            UiLog.Write($"放行前复核扫描 结束 账号={id} 仍放行={still}");
            if (still)
            {
                Release(id);
            }
        });
    }

    /// <summary>按闸门放行并重画。</summary>
    /// <param name="id">账号。</param>
    private void Release(string id)
    {
        enterGate.Reveal(id, CurrentGate());
        if (last is not null)
        {
            Render(last);
        }
    }

    /// <summary>建扫描光线：底部一条 2px 主色线，上方 22px 主色拖尾由实到虚。</summary>
    private void BuildBeam()
    {
        System.Windows.Shapes.Rectangle trail = new()
        {
            Opacity = 0.35,
            OpacityMask = new LinearGradientBrush(Colors.Transparent, Colors.Black, 90),
        }; // 拖尾
        trail.Paint(System.Windows.Shapes.Shape.FillProperty, "AccentBrush");
        System.Windows.Shapes.Rectangle line = new() { Height = 2, VerticalAlignment = VerticalAlignment.Bottom }; // 光线
        line.Paint(System.Windows.Shapes.Shape.FillProperty, "AccentBrush");
        beam.Children.Add(trail);
        beam.Children.Add(line);
        beam.RenderTransform = beamMove;
        Ui.Ids(beam, "enterScan", "放行前复核扫描");
    }

    /// <summary>
    /// 重画：第一件事是决定浏览器画面显不显示（不该显示就同步藏起），然后才更新卡片。
    /// </summary>
    /// <param name="snapshot">快照。</param>
    private void Render(Snapshot snapshot)
    {
        string id = MainWindow.Current.SelectedId; // 当前账号
        JsonObject? config = snapshot.Config(id); // 配置
        Gate gate = GateLogic.Decide(snapshot.Status, id, config is not null); // 闸门状态
        bool visible = enterGate.Update(id, gate, shown); // 画面该不该显示
        if (!visible && Frame.Visibility == Visibility.Visible)
        {
            Frame.Visibility = Visibility.Hidden;
            browserLayer.Visibility = Visibility.Hidden;
            UiLog.Write($"浏览器画面 隐藏 状态={gate} 在眼前={shown} 账号={id}");
            MainWindow.Current.OnFrameChanged();
        }

        checkLayer.Visibility = visible ? Visibility.Hidden : Visibility.Visible;
        JsonObject? session = snapshot.Session(id); // 会话
        JsonObject? stop = snapshot.Status.O("lastStops").O(id); // 上次断开
        JsonObject? exit = session.O("exit"); // 出口
        barName.Text = config.S("name");
        barExit.Text = exit is null || exit.S("ip").Length == 0 ? "出口 —" : $"出口 {exit.S("ip")} · {exit.S("country")}";
        barRelay.Text = "· " + RelayLine(snapshot, id, config, session);
        cardRelay.Text = "反代：" + RelayLine(snapshot, id, config, session);
        cardRelay.Visibility = config is null ? Visibility.Collapsed : Visibility.Visible;
        FillCard(snapshot, gate, id, config, session, stop);

        if (visible && Frame.Visibility != Visibility.Visible)
        {
            browserLayer.Visibility = Visibility.Visible;
            Frame.Visibility = Visibility.Visible;
            UiLog.Write($"浏览器画面 显示 账号={id}");
            MainWindow.Current.OnFrameChanged();
        }
    }

    /// <summary>顶条上这个账号的反代情况：开没开、几个 Claude 账号、这次浏览器带没带反代入口。</summary>
    /// <param name="snapshot">快照。</param>
    /// <param name="id">账号 id。</param>
    /// <param name="config">账号配置。</param>
    /// <param name="session">会话。</param>
    /// <returns>一句话。</returns>
    private static string RelayLine(Snapshot snapshot, string id, JsonObject? config, JsonObject? session)
    {
        if (!config.O("relay").B("enabled"))
        {
            return "没开（在账号详情里开）";
        }

        int count = snapshot.Relay.Arr("accounts").Count(a => a.S("workspace") == id); // Claude 账号数
        string who = count > 0 ? $"{count} 个 Claude 账号" : "还没登录 Claude"; // 账号
        return session.B("relay") ? $"已开 · {who}" : $"已开 · {who} · 这次浏览器没带反代入口，重开后生效";
    }

    /// <summary>按状态填检测卡：标题、副标题、五步、附加内容、按钮。</summary>
    private void FillCard(Snapshot snapshot, Gate gate, string id, JsonObject? config, JsonObject? session, JsonObject? stop)
    {
        List<JsonObject> items = session.Arr("claudeItems"); // Claude 检测项
        int ok = items.Count(i => i.S("state") == "ok"); // 通过数
        bool claudeFail = gate == Gate.Fail && session.S("kind") == "claude-check"; // Claude 检测没过
        string name = config.S("name"); // 账号名
        (title.Text, sub.Text) = gate switch
        {
            Gate.Empty when MainWindow.Current.Latest is null => ("正在连接 Guard", "连上后才能检测"),
            Gate.Empty => ("还没选账号", "到「账号」点一个账号，再点「打开浏览器」"),
            Gate.Locked => ($"{name}：还没检测", "打开浏览器前会先检测网络和环境，全部通过才能进入"),
            Gate.Checking => ($"{name}：正在检测", "任何一项不过都不放行"),
            Gate.Claude => ($"{name}：Claude 环境检测中", "最后一项：在专属线路里跑 Claude 环境检测"),
            Gate.Bind => ($"{name}：确认这个出口", "第一次使用这个账号，确认后出口一变就自动断开"),
            Gate.Open => ($"{name}：全部通过", "可以进入浏览器了。用完记得关掉"),
            Gate.Line => ($"{name}：只开着反代线路", "没开浏览器，反代经这个账号的专属线路照常服务。要用浏览器点「检测并打开浏览器」"),
            Gate.Fail when claudeFail => ($"{name}：Claude 环境检测没过", $"已通过 {ok}/{Math.Max(items.Count, 7)}，网络保持断开"),
            Gate.Fail => ($"{name}：没通过", session.S("reason").Length > 0 ? session.S("reason") : "网络保持断开"),
            _ => ($"{name}：已自动断开", stop.S("reason").Length > 0 ? stop.S("reason") : "所有连接已切断"),
        };
        title.Paint(TextBlock.ForegroundProperty, "InkBrush");

        // 五步清单：常驻五行就地更新；换账号或刚出现时逐行错峰进场，状态变化时逐项弹出结果
        bool showSteps = gate is not Gate.Empty and not Gate.Fused; // 显示五步
        Dictionary<string, JsonObject> steps = session.Arr("steps").GroupBy(s => s.S("id")).ToDictionary(g => g.Key, g => g.First()); // 各步
        if (rowsFor != id)
        {
            rowsFor = id;
            rowsShown = false;
            foreach (StepRow row in rows)
            {
                row.Reset();
            }
        }

        int done = 0; // 已出结果的项数
        foreach (StepRow row in rows)
        {
            JsonObject? step = steps.GetValueOrDefault(row.Id); // 这一步
            string state = step.S("state"); // 状态
            if (gate is Gate.Open or Gate.Line)
            {
                state = "ok";
            }

            done += state is "ok" or "fail" or "undetermined" ? 1 : 0;
            row.Update(state, step.S("detail"));
        }

        stepList.Visibility = showSteps ? Visibility.Visible : Visibility.Collapsed;
        progressBar.Visibility = showSteps ? Visibility.Visible : Visibility.Collapsed;
        progressBar.Paint(Border.BackgroundProperty, gate == Gate.Fail ? "BadBrush" : done == rows.Length ? "OkBrush" : "WarnBrush");
        Motion.To(progressFill, ScaleTransform.ScaleXProperty, showSteps ? done / (double)rows.Length : 0, Motion.State, Motion.Out);
        if (showSteps && !rowsShown)
        {
            Blocks.Stagger(stepList); // 刚出现：逐行从下方淡入
        }

        rowsShown = showSteps;

        claudeCount.Text = $"Claude 环境检测：已通过 {ok}/{items.Count}";
        claudeCount.Visibility = items.Count > 0 && gate is Gate.Claude or Gate.Fail ? Visibility.Visible : Visibility.Collapsed;

        // 附加内容
        extra.Children.Clear();
        switch (gate)
        {
            case Gate.Bind:
                JsonObject? pending = session.O("pendingBind"); // 待确认出口
                extra.Children.Add(Note("pendingBind", "\ue774", $"出口 {pending.S("ip")} · {pending.S("country")} · {pending.S("asn")}　节点 {MainWindow.Current.NodeName(config.S("nodeId"))}", Tone.Warn));
                break;
            case Gate.Fail when claudeFail:
                foreach (JsonObject item in items.Where(i => i.S("state") != "ok"))
                {
                    bool unknown = item.S("state") == "unknown"; // 无法判定
                    string fix = unknown ? "页面没读出这一项，按无法判定处理" : Fixes.GetValueOrDefault(item.S("id"), ""); // 修法
                    extra.Children.Add(Note("claude_" + item.S("id"), unknown ? "\ue9ce" : "\ue711",
                        $"{item.S("title")}　{item.S("evidence")}{(fix.Length > 0 ? "\n" + fix : "")}", unknown ? Tone.Warn : Tone.Bad));
                }

                break;
            case Gate.Fail:
                extra.Children.Add(Note("lockReason", "\ue783", session.S("hint").Length > 0 ? session.S("hint") : "可以先去「检测与修复」修一下，再重新检测", Tone.Bad));
                break;
            case Gate.Fused:
                extra.Children.Add(Note("lastStop", "\ue7ba", $"{Ui.ShortTime(stop.S("at"))} 自动断开：{stop.S("reason")}。专属线路、浏览器都已关闭；确认后可以重新检测。", Tone.Bad));
                break;
            case Gate.Locked when stop is not null:
                extra.Children.Add(Note("lastStopInfo", "\ue946", $"上次断开 · {Ui.ShortTime(stop.S("at"))} · {stop.S("reason")}", Tone.Idle));
                break;
        }

        extra.Visibility = extra.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        // 按钮：每个状态一个主按钮
        actions.Children.Clear();
        foreach (Button button in gate switch
        {
            Gate.Empty => [btnBack],
            Gate.Locked => [btnStart, btnBack],
            Gate.Checking or Gate.Claude => [btnBusy, btnClose],
            Gate.Bind => [btnBind, btnClose],
            Gate.Open => [btnEnter, btnClose],
            Gate.Line => [btnStart, btnBack],
            Gate.Fail when session.B("lineOnly") => [btnStart, btnRepair, btnBack], // 只开线路没过：走浏览器模式重新检测
            Gate.Fail => [btnReverify, btnRepair, btnClose],
            _ => new[] { btnAckStop, btnRepair },
        })
        {
            button.Margin = new Thickness(0, 0, 8, 8);
            actions.Children.Add(button);
        }

        btnBusy.IsEnabled = false;
        btnStart.IsEnabled = MainWindow.Current.Latest is not null && !(stop?.B("needsAck") ?? false);
        btnReverify.IsEnabled = session.O("pendingBind") is null;
    }

    /// <summary>
    /// 一项检测：状态图标 + 名字 + 说明。常驻对象，状态变化时就地更新：
    /// 检测中图标外圈转圈并亮起底色，出结果（通过、没过、无法判定）时图标弹一下，没过再抖一下；换账号或首次画出直接到位。
    /// </summary>
    private sealed class StepRow
    {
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
        private string state = ""; // 当前状态

        /// <summary>创建一行。</summary>
        /// <param name="id">步骤 id。</param>
        /// <param name="title">名字。</param>
        public StepRow(string id, string title)
        {
            Id = id;
            this.title = title;
            RotateTransform rotate = new(); // 转圈用
            ring.RenderTransformOrigin = new Point(0.5, 0.5);
            ring.RenderTransform = rotate;
            ring.Paint(Ring.StrokeProperty, "WarnBrush");
            spin = new Loop(ring, rotate, RotateTransform.AngleProperty,
                new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(Motion.SpinSmall)) { RepeatBehavior = RepeatBehavior.Forever }, "enter", 0, Motion.SpinFrameRate);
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
        public void Update(string next, string note)
        {
            string key = next is "ok" or "running" or "fail" or "undetermined" ? next : "wait"; // 归一
            bool changed = key != state; // 状态变了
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
                _ => ("\ue91f", Tone.Idle, "等待"),
            };
            glyph.Text = mark;
            glyph.Paint(TextBlock.ForegroundProperty, tone.Ink);
            icon.Paint(Border.BackgroundProperty, tone.Soft);
            tail.Text = word;
            tail.Paint(TextBlock.ForegroundProperty, tone.Ink);
            ring.Visibility = key == "running" ? Visibility.Visible : Visibility.Collapsed;
            spin.Wanted = key == "running";
            Ui.Ids(box, "step_" + Id, $"{title}：{word}");
        }
    }

    /// <summary>一条说明（原因、出口、上次断开）。</summary>
    private static Border Note(string id, string glyph, string text, Tone tone)
    {
        DockPanel dock = new(); // 布局
        TextBlock icon = Kit.Glyph(glyph, 15, tone.Ink); // 图标
        icon.Margin = new Thickness(0, 1, 8, 0);
        icon.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(icon, Dock.Left);
        dock.Children.Add(icon);
        TextBlock words = Ui.Text(text, 13, Tone.Ink_); // 文字
        words.TextWrapping = TextWrapping.Wrap;
        dock.Children.Add(words);
        Border note = new() { CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 8, 16, 8), Margin = new Thickness(0, 0, 0, 8), Child = dock }; // 说明条
        Ui.Ids(note, "card_" + id, text);
        return note.Paint(Border.BackgroundProperty, tone.Soft);
    }

    /// <summary>确认（首次出口、断开后确认都是 workspace.ack）。</summary>
    /// <returns>异步任务。</returns>
    private static Task Ack() => MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "workspace.ack", ["id"] = MainWindow.Current.SelectedId });

    /// <summary>重新检测：会话还在就 workspace.verify，否则重新打开。</summary>
    /// <returns>异步任务。</returns>
    private static async Task Reverify()
    {
        string id = MainWindow.Current.SelectedId; // 当前账号
        if (MainWindow.Current.Latest?.Session(id) is null)
        {
            await MainWindow.Current.EnterAsync(id);
            return;
        }

        await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "workspace.verify", ["id"] = id });
    }
}
