using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;

namespace AirLite.Gui.Pages;

/// <summary>
/// 账号详情（从账号卡点进来）：头部（名字、节点、浏览器状态、要处理的事）→ 浏览器条（打开 / 展开 / 收起 / 关闭）→ 网络检测
/// → 开始使用三步（① 登录 Claude、② 授权反代、③ 启用）
/// → 额度（每个 Claude 账号的 5 小时 / 7 天、移除、导入、停用线）→ 设置（节点、续费日、放弃账号）。
/// 反代的 key、地址、SDK 接法不在这里，统一放「反代」页。
/// </summary>
internal sealed class AccountPage : UserControl, IPage
{
    /// <summary>页面内容。</summary>
    private readonly StackPanel page = new(); // 页面

    /// <summary>网络检测卡（跨快照复用，状态变了才动）。</summary>
    private readonly NetCheckCard netCheck = new(); // 网络检测

    /// <summary>额度刷新定时器（页面可见时 60 秒一次）。</summary>
    private readonly DispatcherTimer usageTimer = new() { Interval = TimeSpan.FromSeconds(60) }; // 额度定时

    /// <summary>放弃账号的二次确认。</summary>
    private readonly TwiceGate discardGate; // 放弃确认

    /// <summary>放弃按钮（二次确认时改文字）。</summary>
    private Button? discardButton; // 放弃按钮

    /// <summary>用户正在输入时到来的快照，等焦点离开再画（不打断输入）。</summary>
    private Snapshot? pending; // 待画快照

    /// <summary>节点列表（进页时拉一次）。</summary>
    private List<JsonObject>? nodes; // 节点

    /// <summary>可选节点的延迟文字（节点 id → 文字）；页面每次快照重画时带上。</summary>
    private Dictionary<string, string> latency = []; // 节点延迟

    /// <summary>正在走登录流程（按钮置灰，防重复点）。</summary>
    private bool loggingIn; // 登录中

    /// <summary>上次画的账号（换账号时整页错峰进场）。</summary>
    private readonly Expander diagnostics = new() { Header = "账号网络检测", Margin = new Thickness(0, 0, 0, 16) };
    private readonly Expander options = new() { Header = "节点与账号设置", Margin = new Thickness(0, 0, 0, 16) };
    private string shownId = ""; // 上次的账号

    /// <summary>建页面。</summary>
    public AccountPage()
    {
        discardGate = new TwiceGate(text =>
        {
            if (discardButton is not null)
            {
                discardButton.Content = Kit.Label("\ue74d", text ?? "放弃这个账号");
            }
        });
        diagnostics.Paint(Control.ForegroundProperty, "InkBrush");
        options.Paint(Control.ForegroundProperty, "InkBrush");
        options.Expanded += async (_, _) => await LoadOptionsAsync();
        Content = Blocks.Page(page);
        usageTimer.Tick += async (_, _) => await RefreshUsageAsync();
        Loaded += (_, _) => usageTimer.Start();
        Unloaded += (_, _) => usageTimer.Stop();
        LostKeyboardFocus += (_, _) => FlushPending();
    }

    /// <summary>切到本页：画一次、卡片错峰进场，再拉节点和额度。</summary>
    public async void OnShown()
    {
        ++optionsRevision;
        nodes = null;
        latency = [];
        shownId = "";
        pending = null;
        options.IsExpanded = false;
        if (MainWindow.Current.Latest is Snapshot snapshot)
        {
            Render(snapshot);
        }

        await RefreshUsageAsync();
    }

    // 只在用户展开设置时取最新节点，切账号、切模式回来不会复用旧结果。
    private int optionsRevision;
    private async Task LoadOptionsAsync()
    {
        int request = ++optionsRevision;
        if (MainWindow.Current.Latest is Snapshot initial) Render(initial);
        var loaded = await NodeChoices.LoadAsync();
        if (request != optionsRevision || loaded is null || !options.IsExpanded) return;
        nodes = loaded;
        if (MainWindow.Current.Latest is Snapshot snapshot) OnSnapshot(snapshot);
        var measured = await NodeChoices.LatencyAsync(loaded);
        if (request != optionsRevision || !options.IsExpanded) return;
        latency = measured;
        if (MainWindow.Current.Latest is Snapshot updated) OnSnapshot(updated);
    }

    /// <summary>快照变了（正在输入时先挂起）。</summary>
    /// <param name="snapshot">最新快照。</param>
    public void OnSnapshot(Snapshot snapshot)
    {
        if (IsKeyboardFocusWithin && Keyboard.FocusedElement is TextBox or ComboBox)
        {
            pending = snapshot;
            return;
        }

        Render(snapshot);
    }

    /// <summary>焦点离开后补画挂起的快照。</summary>
    private void FlushPending()
    {
        if (pending is not null && !IsKeyboardFocusWithin)
        {
            Snapshot snapshot = pending; // 待画
            pending = null;
            Render(snapshot);
        }
    }

    /// <summary>拉额度，拿到就重画（正在输入时不重画）。</summary>
    /// <returns>异步任务。</returns>
    private async Task RefreshUsageAsync()
    {
        if (await Quota.RefreshAsync() && MainWindow.Current.Latest is Snapshot snapshot)
        {
            OnSnapshot(snapshot);
        }
    }

    /// <summary>画整页。</summary>
    /// <param name="snapshot">快照。</param>
    private void Render(Snapshot snapshot)
    {
        string id = MainWindow.Current.SelectedId; // 账号 id
        JsonObject? config = snapshot.Configs.FirstOrDefault(c => c.S("id") == id && !Snapshot.IsDiscarded(c)); // 账号配置
        page.Children.Clear();
        if (config is null)
        {
            page.Children.Add(Kit.Button("\ue72b", "全部账号", "btnBackAccounts", (_, _) => MainWindow.Current.Navigate("accounts"), "GhostButton"));
            page.Children.Add(Blocks.Card(Ui.Text("这个账号已经不在了（可能已放弃）。回到「全部账号」重新选。", 14, Tone.Muted), "cardAccountGone"));
            return;
        }

        JsonObject? ready = snapshot.Relay.O("ready").Arr("accounts").FirstOrDefault(a => a.S("id") == id); // 就绪情况
        JsonObject? session = snapshot.Session(id); // 会话
        List<JsonObject> bound = snapshot.Relay.Arr("accounts").Where(a => a.S("workspace") == id).ToList(); // 绑定的 Claude 账号
        List<string> problems = ready.Texts("problems"); // 要处理的事
        problems.AddRange(Expiry.Collect([config], MainWindow.Current.RenewWarnDays).Select(e => e.Text));

        bool fused = GateLogic.Decide(snapshot.Status, id, true) == Gate.Fused;
        page.Children.Add(Header(config, session, problems, ready, fused));
        page.Children.Add(Steps(config, ready, session, bound));
        page.Children.Add(QuotaCard(config, bound));
        diagnostics.Content = netCheck.Update(config, ready, session);
        page.Children.Add(diagnostics);
        if (options.IsExpanded)
        {
            Button import = Kit.Button("\ue8b5", "导入授权文件", "btnImport_" + id, async (_, _) => await ImportAsync(id), "GhostButton"); // 登录的另一条路
            import.HorizontalAlignment = HorizontalAlignment.Left;
            import.Margin = new Thickness(0, 8, 0, 12);
            import.ToolTip = "手上已有 CPA 授权文件（.json）时，不用在浏览器里登录，直接导进来";
            options.Content = new StackPanel { Children = { import, Settings(config, session), Danger(config, session, bound) } };
        }
        else options.Content = null;
        page.Children.Add(options);
        if (shownId != id)
        {
            diagnostics.IsExpanded = fused || session.S("state") == "Locked";
            options.IsExpanded = false;
            shownId = id;
            Blocks.Stagger(page, 1);
        }
    }

    /// <summary>头部卡：头像、名字、节点和浏览器状态、要处理的事。</summary>
    /// <param name="config">账号配置。</param>
    /// <param name="session">会话（没开为 null）。</param>
    /// <param name="problems">要处理的事。</param>
    /// <param name="ready">Guard 对这个账号的裁决（灯和下一步）；没有为 null。</param>
    /// <param name="locked">账号被锁死（熔断，等确认）。</param>
    /// <returns>卡片。</returns>
    private static Border Header(JsonObject config, JsonObject? session, List<string> problems, JsonObject? ready, bool locked)
    {
        string id = config.S("id"); // 账号 id
        StackPanel body = new(); // 内容
        DockPanel head = new(); // 头像 + 名字 + 状态
        bool open = Snapshot.HasBrowser(session);
        Button browser = Ui.Button(open ? session.S("state") == "Open" ? "进入浏览器" : "查看检测" : "打开浏览器", (open ? "btnShow_" : "btnOpen_") + id,
            async (_, _) => await MainWindow.Current.EnterAsync(id), "PrimaryButton");
        browser.IsEnabled = open || Protected && MainWindow.Current.CanOpenBrowser(id);
        browser.Margin = new Thickness(12, 0, 0, 0);
        DockPanel.SetDock(browser, Dock.Right);
        head.Children.Add(browser);
        (string stateText, Tone stateTone) = session.B("lineOnly") && session.S("state") == "Open" && !session.B("probe")
            ? ("反代线路开着", Tone.Ok) : Snapshot.Describe(session); // 浏览器状态
        Border pill = Kit.Pill(session is null ? "浏览器没开" : stateText, stateTone); // 状态
        pill.VerticalAlignment = VerticalAlignment.Center;
        Ui.Ids(pill, "pillSession_" + id, stateText);
        DockPanel.SetDock(pill, Dock.Right);
        head.Children.Add(pill);
        string light = ReadyLogic.LightOf(ready); // 状态灯
        Border lightPill = Kit.Pill(ReadyLogic.LightWord(light), light switch { ReadyLogic.Green => Tone.Ok, ReadyLogic.Red => Tone.Bad, _ => Tone.Warn }); // 灯胶囊
        lightPill.Margin = new Thickness(8, 0, 0, 0);
        Ui.Ids(lightPill, "pillLight_" + id, $"状态：{ReadyLogic.LightWord(light)}");
        DockPanel.SetDock(lightPill, Dock.Right);
        head.Children.Add(lightPill);
        Border avatar = Kit.Avatar(config.S("name"), config.S("color"), 48); // 头像
        avatar.Margin = new Thickness(0, 0, 16, 0);
        FrameworkElement face = LockFx.Wrap("page_" + id, locked, avatar); // 头像（锁死时灰化 + 落锁）
        DockPanel.SetDock(face, Dock.Left);
        head.Children.Add(face);
        StackPanel words = new() { VerticalAlignment = VerticalAlignment.Center }; // 文字
        TextBlock name = Ui.Text(config.S("name"), 20, Tone.Ink_, true); // 名字
        name.ToolTip = name.Text;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        Ui.Ids(name, "txtAccountName", config.S("name"));
        words.Children.Add(name);
        string node = config.S("nodeId"); // 节点
        JsonObject? exit = session.O("exit") ?? config.O("expectedExit"); // 出口
        string sub = (node.Length > 0 ? "节点 " + MainWindow.Current.NodeName(node) : "还没选节点")
            + (exit.S("ip").Length > 0 ? $" · 出口 {exit.S("ip")} {exit.S("country")}" : ""); // 节点 + 出口
        TextBlock subLine = Ui.Text(sub, 13, Tone.Muted); // 副标题
        subLine.TextTrimming = TextTrimming.CharacterEllipsis;
        subLine.Margin = new Thickness(0, 4, 0, 0);
        Ui.Ids(subLine, "txtAccountSub", sub);
        words.Children.Add(subLine);
        head.Children.Add(words);
        body.Children.Add(head);

        if (problems.Count > 0)
        {
            StackPanel list = new(); // 问题
            list.Children.Add(Ui.Text("要处理", 13, Tone.Bad, true));
            foreach (string problem in problems)
            {
                TextBlock line = Ui.Text("· " + problem, 13, Tone.Ink_); // 一条
                line.TextWrapping = TextWrapping.Wrap;
                line.Margin = new Thickness(0, 4, 0, 0);
                list.Children.Add(line);
            }

            Border note = new() { Child = list, CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 12, 16, 12), Margin = new Thickness(0, 16, 0, 0) }; // 问题框
            Ui.Ids(note, "noteProblems", "要处理：" + string.Join("；", problems));
            body.Children.Add(note.Paint(Border.BackgroundProperty, Tone.Bad.Soft));
        }

        return Blocks.Card(body, "cardAccountHead", config.S("name"));
    }

    /// <summary>
    /// 开始使用：① 登录 Claude（另一条路：导入授权文件）、② 授权反代、③ 启用开关；下面一排并排：登录、授权反代、打开浏览器。
    /// 实心主按钮只给 Guard 说的下一步（next.key）；有问题时顶上给修法。启用开关只把请求发给 Guard，能不能开、要不要先检测都由 Guard 说了算。
    /// </summary>
    /// <param name="config">账号配置。</param>
    /// <param name="ready">Guard 给的就绪情况（可空）。</param>
    /// <param name="session">会话（可空）。</param>
    /// <param name="bound">绑定的 Claude 账号。</param>
    /// <returns>卡片。</returns>
    private Border Steps(JsonObject config, JsonObject? ready, JsonObject? session, List<JsonObject> bound)
    {
        string id = config.S("id"); // 账号 id
        bool loggedIn = ready?.B("loggedIn") ?? bound.Count > 0; // ① 完成
        bool relayOn = config.O("relay").B("enabled"); // ② 完成
        bool enabled = ready.B("enabled"); // ③ 完成（账号开关开着）
        bool passed = Protected; // 首页环境防护开着且通过
        int focus = ReadyLogic.HighlightStep(ReadyLogic.AccountKey(ready)); // 现在该做第几步
        StackPanel body = new(); // 内容
        body.Children.Add(Blocks.Head("反代设置", "只用网页可直接打开浏览器，无需关联反代。"));
        string guidance = ReadyLogic.AccountKey(ready) is "protection" or "login" or "authorize" ? "" : ReadyLogic.Guidance(ready); // 修法（环境问题只在首页说，这里不重复）
        if (guidance.Length > 0)
        {
            bool red = ReadyLogic.LightOf(ready) == ReadyLogic.Red; // 红灯
            TextBlock help = Ui.Text(guidance, 13, Tone.Ink_); // 修法文字
            help.TextWrapping = TextWrapping.Wrap;
            Border note = new() { Child = help, CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 12, 16, 12), Margin = new Thickness(0, 0, 0, 8) }; // 提示框
            Ui.Ids(note, "noteGuidance", guidance);
            body.Children.Add(note.Paint(Border.BackgroundProperty, red ? Tone.Bad.Soft : Tone.Warn.Soft));
        }

        Button login = Kit.Button("\ue77b", loggedIn ? "再关联一个" : loggingIn ? "正在准备…" : "关联反代账号", "btnLogin_" + id,
            async (_, _) => await LoginAsync(id), focus == 1 ? "PrimaryButton" : "GhostButton"); // 登录
        login.IsEnabled = passed && !loggingIn && GateLogic.Decide(MainWindow.Current.Latest?.Status, id, true) != Gate.Fused;
        login.ToolTip = passed ? null : "首页「环境防护」打开并全部通过后才能登录";
        Button relay = Kit.Button("\ue71b", relayOn ? "取消授权" : "授权反代", "btnAccountRelay_" + id,
            async (_, _) => await SetAccountRelayAsync(id, !relayOn), focus == 2 ? "PrimaryButton" : relayOn ? "GhostButton" : null); // 授权反代
        relay.IsEnabled = relayOn || loggedIn && passed;
        string who = string.Join("、", bound.Select(a => a.S("email").Length > 0 ? a.S("email") : a.S("name"))); // 已登录的
        string loginText = loggedIn ? "已关联：" + who
            : "仅供反代使用，不影响普通网页浏览。"; // 说明
        body.Children.Add(StepLine(1, "关联反代账号", loginText, loggedIn ? "done" : focus == 1 ? "active" : "todo", login, "step_login"));
        string relayText = !loggedIn ? "待授权 · 请先关联反代账号。" : relayOn
            ? "已允许反代使用这个账号的额度。"
            : "确认后，反代才能使用这个账号的额度。"; // 说明
        body.Children.Add(StepLine(2, "授权反代", relayText, loggedIn && relayOn ? "done" : focus == 2 ? "active" : "todo", relay, "step_relay"));

        ActionSwitch enable = new() { IsChecked = enabled }; // 启用开关（读屏切换也走 Click 和锁）
        enable.Style = (Style)FindResource("SwitchCheck");
        enable.Click += async (_, _) => await SetEnabledAsync(id, enable);
        Ui.Ids(enable, "swEnable_" + id, "启用开关");
        string enableLock = ReadyLogic.EnableLock(ready, passed, MainWindow.Current.Latest is Snapshot s && GateLogic.Decide(s.Status, id, true) == Gate.Fused); // 开不了的原因
        Interact.SetLocked(enable, enableLock.Length > 0);
        Interact.SetLockedReason(enable, enableLock);
        string enableText = enabled ? "已启用：反代会用这个账号的额度。"
            : ready.B("claudeChecking") ? "正在检测网络和 Claude 检测项，通过后自动启用。"
            : "关联账号并授权后，打开开关即可使用反代。"; // 说明
        body.Children.Add(StepLine(3, "启用账号", enableText, enabled ? "done" : focus == 3 ? "active" : "todo", enable, "step_enable"));

        return Blocks.Card(body, "cardSteps", "开始使用");
    }

    /// <summary>首页环境防护开着且全部通过（登录、打开浏览器、启用账号都要它）。</summary>
    private static bool Protected => ReadyLogic.ProtectionOn(UiPrefs.Protection, MainWindow.Current.Latest?.Relay.O("ready"));

    /// <summary>一步：序号圈 + 名字 + 说明，右侧是这一步的操作；步与步之间一条细线。</summary>
    /// <param name="number">序号。</param>
    /// <param name="title">名字。</param>
    /// <param name="detail">说明。</param>
    /// <param name="mark">done / active / todo。</param>
    /// <param name="extra">说明下面的次要操作（可空）。</param>
    /// <param name="id">自动化 id。</param>
    /// <returns>一行。</returns>
    private static Border StepLine(int number, string title, string detail, string mark, UIElement? extra, string id)
    {
        DockPanel row = new(); // 一行
        Border circle = Kit.StepCircle(number, mark); // 序号
        circle.VerticalAlignment = VerticalAlignment.Top;
        circle.Margin = new Thickness(0, 0, 16, 0);
        DockPanel.SetDock(circle, Dock.Left);
        row.Children.Add(circle);
        StackPanel words = new() { VerticalAlignment = VerticalAlignment.Center }; // 文字
        words.Children.Add(Ui.Text(title, 14, Tone.Ink_, true));
        TextBlock sub = Ui.Text(detail, 12, mark == "done" ? Tone.Muted : Tone.Ink_); // 说明
        sub.TextWrapping = TextWrapping.Wrap;
        sub.Margin = new Thickness(0, 4, 0, 0);
        words.Children.Add(sub);
        if (extra is not null)
        {
            DockPanel.SetDock(extra, Dock.Right);
            row.Children.Add(extra);
        }

        row.Children.Add(words);
        Border box = new() { Child = row, Padding = new Thickness(0, 12, 0, 12), BorderThickness = new Thickness(0, 0, 0, 1) }; // 外框
        Ui.Ids(box, id, $"{title}：{(mark == "done" ? "完成" : "没做")}");
        return box.Paint(Border.BorderBrushProperty, "LineBrush");
    }

    /// <summary>额度卡：每个 Claude 账号的用量，自动停用线（导入在「节点与账号设置」，移除在「危险操作」）。</summary>
    /// <param name="config">账号配置。</param>
    /// <param name="bound">绑定的 Claude 账号。</param>
    /// <returns>卡片。</returns>
    private Border QuotaCard(JsonObject config, List<JsonObject> bound)
    {
        string id = config.S("id"); // 账号 id
        StackPanel body = new(); // 内容
        if (bound.Count == 0)
        {
            return Blocks.Card(Ui.Text("关联反代账号后，这里会显示 5 小时和 7 天的额度用量。", 13, Tone.Muted), "cardQuota", "额度");
        }

        body.Children.Add(Blocks.Head("额度", "达到停用线后暂停供给，额度重置后自动恢复。"));

        foreach (JsonObject account in bound)
        {
            FrameworkElement block = Quota.Block(account, Quota.Of(id, account.S("name")), true); // 一个账号的用量
            block.Margin = new Thickness(0, 0, 0, 16);
            body.Children.Add(block);
        }

        JsonObject? relay = config.O("relay"); // 反代设置
        TextBox stop5h = Number(relay.I("stop5h", 90), "txtStop5h_" + id); // 5 小时线
        TextBox stop7d = Number(relay.I("stop7d", 95), "txtStop7d_" + id); // 7 天线
        WrapPanel limits = new(); // 停用线
        limits.Children.Add(Caption("5 小时用到"));
        limits.Children.Add(stop5h);
        limits.Children.Add(Caption("%，或 7 天用到"));
        limits.Children.Add(stop7d);
        limits.Children.Add(Caption("% 时自动停用"));
        Button save = Kit.Button("\ue74e", "保存", "btnSaveRelay_" + id, async (_, _) => await SaveLimitsAsync(id, stop5h.Text, stop7d.Text)); // 保存
        save.Margin = new Thickness(8, 0, 0, 0);
        limits.Children.Add(save);
        Border line = new() { Child = limits, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(0, 16, 0, 0) }; // 分隔
        body.Children.Add(line.Paint(Border.BorderBrushProperty, "LineBrush"));
        return Blocks.Card(body, "cardQuota", "额度");
    }

    /// <summary>设置卡：节点、续费日。</summary>
    /// <param name="config">账号配置。</param>
    /// <param name="session">会话（可空）。</param>
    /// <returns>卡片。</returns>
    private Border Settings(JsonObject config, JsonObject? session)
    {
        string id = config.S("id"); // 账号 id
        bool open = session is not null; // 浏览器或线路开着
        StackPanel body = new(); // 内容
        body.Children.Add(Blocks.Head("账号设置", "第一次选节点直接保存；换节点要二次确认，因为出口 IP 一变可能触发 Claude 风控。"));

        ComboBox combo = new() { MinWidth = 260 }; // 节点
        Ui.Ids(combo, "cmbNode_" + id, "节点");
        if (nodes is not null)
        {
            NodeChoices.Fill(combo, nodes, config.S("nodeId"), latency);
        }
        else
        {
            combo.Items.Add(new ComboBoxItem { Content = MainWindow.Current.NodeName(config.S("nodeId")), Tag = config.S("nodeId"), IsSelected = true });
        }

        Button saveNode = Kit.Button("\ue74e", "保存", "btnSaveNode_" + id, async (_, _) =>
        {
            string nodeId = NodeChoices.Selected(combo); // 选中
            string oldNode = config.S("nodeId"); // 原节点
            if (nodeId.Length == 0 || nodeId == oldNode)
            {
                return;
            }

            JsonObject changes = new() { ["nodeId"] = nodeId }; // 改动
            if (ReadyLogic.NodeChangeNeedsConfirm(oldNode, nodeId))
            {
                string question = ReadyLogic.NodeChangeWarning(MainWindow.Current.NodeName(oldNode), MainWindow.Current.NodeName(nodeId)); // 风险说明
                if (MessageBox.Show(question, "换节点", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
                {
                    return;
                }

                changes["confirmNodeChange"] = true; // 用户确认过了
            }

            if (await UpdateAsync(id, changes))
            {
                MainWindow.Current.Info("节点已保存，正在用新节点重新检测");
                await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "claude.recheck", ["id"] = id }); // 换了节点：自动测一次新出口
            }
        }); // 保存节点
        saveNode.IsEnabled = !open;
        saveNode.ToolTip = open ? "先关闭浏览器（和这个账号的反代）再改节点" : null;
        saveNode.Margin = new Thickness(8, 0, 0, 0);
        StackPanel nodeRow = new() { Orientation = Orientation.Horizontal }; // 节点行
        nodeRow.Children.Add(combo);
        nodeRow.Children.Add(saveNode);
        body.Children.Add(Blocks.Field("节点", nodeRow));

        string renewAt = config.O("billing").S("renewAt"); // 续费日
        StackPanel renewRow = new() { Orientation = Orientation.Horizontal }; // 续费行
        TextBlock renewText = Ui.Text(renewAt.Length > 0 ? renewAt : "没填", 13, renewAt.Length > 0 ? Tone.Ink_ : Tone.Faint); // 日期
        renewText.VerticalAlignment = VerticalAlignment.Center;
        Ui.Ids(renewText, "txtRenewAt_" + id, renewAt);
        renewRow.Children.Add(renewText);
        if (renewAt.Length > 0)
        {
            Button renewed = Kit.Button("\ue73e", "已续费", "btnRenewed_" + id, async (_, _) =>
            {
                string next = Expiry.NextRenew(renewAt); // 下个月
                if (await UpdateAsync(id, new JsonObject { ["billing"] = new JsonObject { ["renewAt"] = next } }))
                {
                    MainWindow.Current.Info($"续费日已改到 {next}");
                }
            }, "GhostButton"); // 已续费
            renewed.ToolTip = "续费日往后推一个月";
            renewed.Margin = new Thickness(12, 0, 0, 0);
            renewRow.Children.Add(renewed);
        }

        body.Children.Add(Blocks.Field("续费日", renewRow));
        return Blocks.Card(body, "cardAccountSet", "账号设置");
    }

    /// <summary>危险操作（页面最底下）：逐个移除 Claude 账号、放弃整个账号。每行一句后果说明 + 右边按钮。</summary>
    /// <param name="config">账号配置。</param>
    /// <param name="session">会话（可空）。</param>
    /// <param name="bound">绑定的 Claude 账号。</param>
    /// <returns>卡片。</returns>
    private Border Danger(JsonObject config, JsonObject? session, List<JsonObject> bound)
    {
        string id = config.S("id"); // 账号 id
        bool open = session is not null; // 浏览器或线路开着
        StackPanel body = new(); // 内容
        body.Children.Add(Blocks.Head("危险操作", "删掉的授权要重新登录才能回来，点之前想清楚。"));
        foreach (JsonObject account in bound)
        {
            string name = account.S("name"); // 账号名
            string shown = account.S("email").Length > 0 ? account.S("email") : name; // 显示名
            Button remove = Kit.Button("\ue74d", "移除", "btnRemove_" + name, async (_, _) => await RemoveAsync(name), "DangerButton"); // 移除
            body.Children.Add(DangerRow("移除 Claude 账号 " + shown, "删掉加密保存的授权，反代不再用它的额度。", remove));
        }

        discardButton = Kit.Button("\ue74d", "放弃这个账号", "btnDiscard_" + id, async (_, _) => await DiscardAsync(id), "DangerButton");
        discardButton.IsEnabled = !open;
        discardButton.ToolTip = open ? "先关闭浏览器再放弃" : null;
        body.Children.Add(DangerRow("放弃这个账号", "不再显示、不再供额度；数据保留，可以在 Guard 里恢复。", discardButton));
        return Blocks.Card(body, "cardDanger", "危险操作");
    }

    /// <summary>危险操作的一行：名字 + 后果说明，右边按钮；行间细线。</summary>
    /// <param name="title">名字。</param>
    /// <param name="detail">后果。</param>
    /// <param name="action">按钮。</param>
    /// <returns>一行。</returns>
    private static Border DangerRow(string title, string detail, Button action)
    {
        DockPanel row = new(); // 一行
        action.VerticalAlignment = VerticalAlignment.Center;
        action.Margin = new Thickness(16, 0, 0, 0);
        DockPanel.SetDock(action, Dock.Right);
        row.Children.Add(action);
        StackPanel words = new() { VerticalAlignment = VerticalAlignment.Center }; // 文字
        TextBlock name = Ui.Text(title, 14, Tone.Ink_, true); // 名字
        name.ToolTip = name.Text;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        words.Children.Add(name);
        TextBlock sub = Ui.Text(detail, 12, Tone.Muted); // 后果
        sub.TextWrapping = TextWrapping.Wrap;
        sub.Margin = new Thickness(0, 4, 0, 0);
        words.Children.Add(sub);
        row.Children.Add(words);
        Border box = new() { Child = row, Padding = new Thickness(0, 12, 0, 12), BorderThickness = new Thickness(0, 1, 0, 0) }; // 外框
        return box.Paint(Border.BorderBrushProperty, "LineBrush");
    }

    /// <summary>
    /// 登录 Claude：确保这个账号开了反代 → 浏览器带反代入口打开（检测全由 Guard 做）→ 等放行 → 在浏览器里开授权页。
    /// 浏览器开着但没带反代入口（开反代之前打开的）时，先关再开。
    /// </summary>
    /// <param name="id">账号 id。</param>
    /// <returns>异步任务。</returns>
    private async Task LoginAsync(string id)
    {
        if (!ConfirmRelay(id, true)) return;
        loggingIn = true;
        Rerender();
        try
        {
            Snapshot? snapshot = MainWindow.Current.Latest; // 快照
            JsonObject? config = snapshot?.Configs.FirstOrDefault(c => c.S("id") == id); // 配置
            if (snapshot is null || config is null)
            {
                return;
            }

            if (!config.O("relay").B("enabled") && !await UpdateAsync(id, new JsonObject { ["relay"] = new JsonObject { ["enabled"] = true } }))
            {
                return;
            }

            JsonObject? session = snapshot.Session(id); // 会话
            bool browser = Snapshot.HasBrowser(session); // 浏览器开着
            if (browser && !session.B("relay"))
            {
                if (await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "workspace.close", ["id"] = id }) is null
                    || await MainWindow.Current.WaitSnapshotAsync(s => s.Session(id) is null, TimeSpan.FromSeconds(20)) is null)
                {
                    MainWindow.Current.ReportError("旧浏览器没关掉，没开始登录");
                    return;
                }

                browser = false;
            }

            if (!browser && await MainWindow.Current.EnterAsync(id) is null)
            {
                return;
            }

            if (!browser)
            {
                Snapshot? opened = await MainWindow.Current.WaitSnapshotAsync(
                    s => s.Session(id) is JsonObject x && x.S("state") == "Open" && !x.B("lineOnly") && x.B("relay"), TimeSpan.FromMinutes(3)); // 放行后的快照
                if (opened is null)
                {
                    MainWindow.Current.ReportError("浏览器没放行（检测没过或超时），没开始登录。看浏览器页上的检测结果。");
                    return;
                }
            }

            if (await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "relay.authorize", ["workspace"] = id }) is not null)
            {
                MainWindow.Current.ShowBrowser(id);
                MainWindow.Current.Info("已在浏览器里打开 Claude 授权页：登录后点授权");
            }
        }
        finally
        {
            loggingIn = false;
            Rerender();
        }
    }

    /// <summary>用最新快照重画（在详情页时）。</summary>
    private void Rerender()
    {
        if (IsVisible && MainWindow.Current.Latest is Snapshot snapshot)
        {
            Render(snapshot);
        }
    }

    private static bool ConfirmRelay(string id, bool login)
    {
        var snapshot = MainWindow.Current.Latest;
        string name = snapshot?.Config(id).S("name") ?? "";
        if (name.Length == 0) return false;
        string prompt = login
            ? "将打开 Claude 授权页面，可能需要重新打开该账号的浏览器。完成关联后，反代可使用这个账号的额度。"
            : "开启后，反代可使用这个账号的额度。";
        return MainWindow.Current.Confirm("授权反代", $"「{name}」{prompt}是否继续？", login ? "继续关联" : "确认授权")
            && MainWindow.Current.Latest?.Config(id).S("name") == name;
    }

    /// <summary>开关这个账号的反代。</summary>
    /// <param name="id">账号 id。</param>
    /// <param name="on">开还是关。</param>
    /// <returns>异步任务。</returns>
    private static async Task SetAccountRelayAsync(string id, bool on)
    {
        if (on && !ConfirmRelay(id, false)) return;
        if (await UpdateAsync(id, new JsonObject { ["relay"] = new JsonObject { ["enabled"] = on } }))
        {
            MainWindow.Current.Info(on ? "这个账号的反代已开" : "这个账号的反代已关");
        }
    }

    /// <summary>账号启用开关：只把用户想要的状态发给 Guard，结果（含「正在检测」）和错误都照 Guard 说的显示；不在界面里判断能不能开。</summary>
    /// <param name="id">账号 id。</param>
    /// <param name="box">开关（靠重画退回真实状态）。</param>
    /// <returns>异步任务。</returns>
    private async Task SetEnabledAsync(string id, CheckBox box)
    {
        bool want = box.IsChecked == true; // 用户想要的状态
        box.IsEnabled = false;
        JsonNode? result = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "workspace.enable", ["id"] = id, ["enabled"] = want }); // Guard 的结果
        if (result is not null)
        {
            MainWindow.Current.Info(ReadyLogic.EnableNote(result as JsonObject));
        }

        Rerender();
    }

    /// <summary>保存自动停用线。</summary>
    /// <param name="id">账号 id。</param>
    /// <param name="five">5 小时线文字。</param>
    /// <param name="seven">7 天线文字。</param>
    /// <returns>异步任务。</returns>
    private static async Task SaveLimitsAsync(string id, string five, string seven)
    {
        if (!int.TryParse(five, out int a) || !int.TryParse(seven, out int b) || a is < 1 or > 100 || b is < 1 or > 100)
        {
            MainWindow.Current.ReportError("停用线要填 1–100 的整数");
            return;
        }

        if (await UpdateAsync(id, new JsonObject { ["relay"] = new JsonObject { ["stop5h"] = a, ["stop7d"] = b } }))
        {
            MainWindow.Current.Info("停用线已保存");
        }
    }

    /// <summary>从反代移除一个 Claude 账号（加密保存的授权一起删）。</summary>
    /// <param name="name">账号名。</param>
    /// <returns>异步任务。</returns>
    private static async Task RemoveAsync(string name)
    {
        if (MessageBox.Show($"从反代移除 {name}？（加密保存的授权会删掉）", "AirLite", MessageBoxButton.OKCancel) == MessageBoxResult.OK
            && await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "relay.remove", ["name"] = name }) is not null)
        {
            MainWindow.Current.Info($"已移除 {name}");
        }
    }

    /// <summary>放弃账号（5 秒内再点一次才执行）。</summary>
    /// <param name="id">账号 id。</param>
    /// <returns>异步任务。</returns>
    private async Task DiscardAsync(string id)
    {
        if (!discardGate.Confirm(id, "再点一次确认放弃"))
        {
            return;
        }

        if (await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "workspace.discard", ["id"] = id }) is not null)
        {
            MainWindow.Current.Navigate("accounts");
            MainWindow.Current.Info("账号已放弃"); // 先换页再提示：提示属于“账号”页
        }
    }

    /// <summary>导入 Claude 授权文件（CPA 授权 JSON）到这个账号。</summary>
    /// <param name="id">账号 id。</param>
    /// <returns>异步任务。</returns>
    private static async Task ImportAsync(string id)
    {
        OpenFileDialog dialog = new() { Filter = "授权文件 (*.json)|*.json", Title = "选择 Claude 授权文件" }; // 选文件
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        JsonObject auth;
        try
        {
            auth = JsonNode.Parse(await File.ReadAllTextAsync(dialog.FileName)) as JsonObject ?? throw new InvalidDataException("不是 JSON 对象");
        }
        catch (Exception error)
        {
            MainWindow.Current.ReportError($"读不了这个文件：{error.Message}");
            return;
        }

        string name = auth.S("email").Length > 0 ? auth.S("email") : Path.GetFileNameWithoutExtension(dialog.FileName); // 账号名
        if (await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "relay.import", ["workspace"] = id, ["name"] = name, ["auth"] = auth }) is not null)
        {
            MainWindow.Current.Info($"已导入 {name}");
        }
    }

    /// <summary>提交 workspace.update。</summary>
    /// <param name="id">账号 id。</param>
    /// <param name="changes">改动。</param>
    /// <returns>成功返回 true。</returns>
    private static async Task<bool> UpdateAsync(string id, JsonObject changes) =>
        await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "workspace.update", ["id"] = id, ["changes"] = changes }) is not null;

    /// <summary>小号说明字。</summary>
    /// <param name="text">文字。</param>
    /// <returns>文字块。</returns>
    private static TextBlock Caption(string text)
    {
        TextBlock block = Ui.Text(text, 13, Tone.Muted); // 文字
        block.VerticalAlignment = VerticalAlignment.Center;
        block.Margin = new Thickness(4, 0, 4, 0);
        return block;
    }

    /// <summary>数字输入框。</summary>
    /// <param name="value">初值。</param>
    /// <param name="id">自动化 id。</param>
    /// <returns>输入框。</returns>
    private static TextBox Number(int value, string id)
    {
        TextBox box = new() { Text = value.ToString(System.Globalization.CultureInfo.InvariantCulture), Width = 56 }; // 输入框
        Ui.Ids(box, id);
        return box;
    }
}
