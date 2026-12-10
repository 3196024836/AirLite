using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;

namespace AirLite.Gui.Pages;

/// <summary>
/// 账号与反代：上面一张反代卡（开关、地址、复制客户端配置、测一下），下面每个账号一张卡
/// （状态、出口、5 小时 / 7 天额度和重置时间、打开 / 关闭浏览器、详情里改节点和反代设置、登录添加 / 导入 Claude 账号）。
/// 环境没通过时整页提示已锁死，打开浏览器、开启反代按钮不可点（Guard 也会拒绝）。
/// </summary>
internal sealed class AccountsPage : UserControl, IPage
{
    /// <summary>保管库里客户端 key 的名字。</summary>
    private const string ClientKeyName = "cpa:client-key"; // 客户端 key

    /// <summary>环境锁定横幅。</summary>
    private readonly Border lockBanner = new() { CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 12, 16, 12), Margin = new Thickness(0, 0, 0, 16) }; // 锁定横幅

    /// <summary>反代卡内容。</summary>
    private readonly StackPanel relayBox = new(); // 反代卡

    /// <summary>账号卡列表。</summary>
    private readonly WrapPanel cards = new(); // 账号卡

    /// <summary>展开了详情的账号 id（重画后保持展开）。</summary>
    private readonly HashSet<string> expanded = []; // 展开的详情

    /// <summary>工作区 id → 额度条目（relay.usage）。</summary>
    private Dictionary<string, List<JsonObject>> usage = []; // 额度

    /// <summary>额度刷新定时器（页面可见时 60 秒一次，Guard 端也限流 60 秒）。</summary>
    private readonly DispatcherTimer usageTimer = new() { Interval = TimeSpan.FromSeconds(60) }; // 额度定时

    /// <summary>反代地址（relay.clientConfig 的 baseUrl）。</summary>
    private string baseUrl = ""; // 地址

    /// <summary>客户端 key 打码后的样子。</summary>
    private string keyMasked = ""; // 打码 key

    /// <summary>测一下的结果。</summary>
    private string probeText = ""; // 测试结果

    /// <summary>测一下结果的色调。</summary>
    private Tone probeTone = Tone.Muted; // 测试色调

    /// <summary>用户正在详情里输入时到来的快照，等焦点离开再画（不打断输入）。</summary>
    private Snapshot? pending; // 待画快照

    /// <summary>节点列表（展开详情时才拉）。</summary>
    private List<JsonObject>? nodes; // 节点

    /// <summary>建页面。</summary>
    public AccountsPage()
    {
        DockPanel head = new() { Margin = new Thickness(0, 8, 0, 12) }; // 账号标题行
        Button add = Kit.Button("", "添加账号", "btnAddAccount", (_, _) => MainWindow.Current.Navigate("new"), "PrimaryButton"); // 添加
        DockPanel.SetDock(add, Dock.Right);
        head.Children.Add(add);
        head.Children.Add(Kit.Section("", "账号"));

        StackPanel page = new() { Margin = new Thickness(28, 24, 28, 28) }; // 页面
        page.Children.Add(lockBanner.Paint(Border.BackgroundProperty, "BadSoftBrush"));
        page.Children.Add(Card(relayBox, "cardRelay"));
        page.Children.Add(head);
        page.Children.Add(cards);
        Ui.Ids(lockBanner, "bannerEnvLocked", "环境没通过，已锁死");
        Content = new ScrollViewer { Content = page, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        usageTimer.Tick += async (_, _) => await LoadUsageAsync();
        Loaded += (_, _) => usageTimer.Start();
        Unloaded += (_, _) => usageTimer.Stop();
        LostKeyboardFocus += (_, _) => FlushPending();
    }

    /// <summary>切到本页：画一次，拉地址和额度。</summary>
    public async void OnShown()
    {
        if (MainWindow.Current.Latest is Snapshot snapshot)
        {
            Render(snapshot);
        }

        await LoadClientAsync();
        await LoadUsageAsync();
    }

    /// <summary>快照变了。</summary>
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

    /// <summary>画整页。</summary>
    /// <param name="snapshot">快照。</param>
    private void Render(Snapshot snapshot)
    {
        bool passed = MainWindow.Current.EnvPassed; // 环境通过
        TextBlock lockText = Ui.Text("环境检测没通过：浏览器、专属线路、反代已全部关闭。到「环境检测」看原因，恢复后自动解锁。", 13, Tone.Ink_); // 锁定说明
        lockText.TextWrapping = TextWrapping.Wrap;
        lockBanner.Child = lockText;
        lockBanner.Visibility = passed ? Visibility.Collapsed : Visibility.Visible;
        RenderRelay(snapshot.Relay, passed);

        cards.Children.Clear();
        List<JsonObject> configs = snapshot.Configs.Where(c => !Snapshot.IsDiscarded(c)).ToList(); // 账号
        if (configs.Count == 0)
        {
            cards.Children.Add(Ui.Text("还没有账号。点右上角「添加账号」。", 14, Tone.Muted));
        }

        foreach (JsonObject config in configs)
        {
            cards.Children.Add(AccountCard(snapshot, config, passed));
        }
    }

    /// <summary>画反代卡。</summary>
    /// <param name="relay">relay.status；拿不到为 null。</param>
    /// <param name="passed">环境通过。</param>
    private void RenderRelay(JsonObject? relay, bool passed)
    {
        relayBox.Children.Clear();
        bool enabled = relay.B("enabled"); // 开关
        bool running = relay.B("running"); // 在运行
        (string summary, Tone tone) = relay is null ? ("反代 —", Tone.Idle)
            : !relay.B("configured") ? ("反代没装", Tone.Idle)
            : running ? ($"运行中 · 端口 {relay.I("port", 0)}", Tone.Ok)
            : enabled ? ("已开 · 等账号浏览器打开后开始服务", Tone.Warn)
            : ("已关", Tone.Idle); // 状态

        DockPanel head = new(); // 标题行
        Button toggle = Kit.Button(enabled ? "" : "", enabled ? "关闭反代" : "开启反代", "btnRelayToggle",
            async (_, _) => await SetRelayAsync(!enabled), enabled ? "LargeButton" : "LargePrimaryButton"); // 开关
        toggle.IsEnabled = relay is not null && relay.B("configured") && (enabled || passed);
        if (!passed && !enabled)
        {
            toggle.ToolTip = "环境检测通过后才能开启";
        }

        DockPanel.SetDock(toggle, Dock.Right);
        head.Children.Add(toggle);
        Border tile = Kit.Tile("", tone, 44); // 图标
        tile.Margin = new Thickness(0, 0, 14, 0);
        DockPanel.SetDock(tile, Dock.Left);
        head.Children.Add(tile);
        StackPanel words = new() { VerticalAlignment = VerticalAlignment.Center }; // 文字
        words.Children.Add(Ui.Text("Claude 反代", 17, Tone.Ink_, true));
        TextBlock state = Ui.Text(summary, 13, tone); // 状态
        Ui.Ids(state, "txtRelayState", summary);
        words.Children.Add(state);
        head.Children.Add(words);
        relayBox.Children.Add(head);

        if (relay.S("error").Length > 0)
        {
            TextBlock error = Ui.Text("出错：" + relay.S("error"), 12, Tone.Bad); // 错误
            error.TextWrapping = TextWrapping.Wrap;
            error.Margin = new Thickness(58, 6, 0, 0);
            relayBox.Children.Add(error);
        }

        // 地址、key、复制、测一下
        WrapPanel tools = new() { Margin = new Thickness(58, 14, 0, 0) }; // 工具行
        TextBlock address = Ui.Text(baseUrl.Length > 0 ? baseUrl : "地址 —", 13, Tone.Ink_); // 地址
        address.SetResourceReference(TextBlock.FontFamilyProperty, "FontMono");
        address.VerticalAlignment = VerticalAlignment.Center;
        address.Margin = new Thickness(0, 0, 14, 0);
        Ui.Ids(address, "txtRelayUrl", "反代地址");
        tools.Children.Add(address);
        if (keyMasked.Length > 0)
        {
            SecretView key = new(ClientKeyName, keyMasked) { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) }; // key
            tools.Children.Add(key);
        }

        Button copy = Kit.Button("", "复制客户端配置", "btnCopyConfig", async (_, _) => await CopyConfigAsync()); // 复制
        copy.Margin = new Thickness(0, 0, 8, 0);
        tools.Children.Add(copy);
        Button probe = Kit.Button("", "测一下", "btnProbe", async (_, _) => await ProbeAsync()); // 测试
        probe.IsEnabled = running;
        probe.Margin = new Thickness(0, 0, 10, 0);
        tools.Children.Add(probe);
        TextBlock result = Ui.Text(probeText, 12, probeTone); // 测试结果
        result.VerticalAlignment = VerticalAlignment.Center;
        Ui.Ids(result, "txtProbe", probeText);
        tools.Children.Add(result);
        relayBox.Children.Add(tools);

        // 授权进行中
        if (relay.O("authorizing") is JsonObject auth)
        {
            string text = auth.S("status") switch
            {
                "starting" => "正在启动 Claude 登录…",
                "waiting" => "已在账号的浏览器里打开 Claude 授权页，去那里登录并点授权",
                "forwarded" => "授权已收到，正在换令牌…",
                "done" => $"添加成功：{auth.S("account")}",
                _ => $"登录没成功：{auth.S("detail")}",
            }; // 授权说明
            TextBlock line = Ui.Text(text, 13, auth.S("status") == "failed" ? Tone.Bad : Tone.Accent); // 授权行
            line.TextWrapping = TextWrapping.Wrap;
            line.Margin = new Thickness(58, 10, 0, 0);
            Ui.Ids(line, "txtAuthState", text);
            relayBox.Children.Add(line);
        }

        TextBlock note = Ui.Text("反代只在账号浏览器开着、并在账号「详情」里打开了反代时服务；流量只走该账号自己的专属线路。环境一变会自动停，环境恢复后自动恢复。", 12, Tone.Faint); // 说明
        note.TextWrapping = TextWrapping.Wrap;
        note.Margin = new Thickness(58, 12, 0, 0);
        relayBox.Children.Add(note);
    }

    /// <summary>一个账号卡。</summary>
    /// <param name="snapshot">快照。</param>
    /// <param name="config">账号配置。</param>
    /// <param name="passed">环境通过。</param>
    /// <returns>卡片。</returns>
    private Border AccountCard(Snapshot snapshot, JsonObject config, bool passed)
    {
        string id = config.S("id"); // 账号 id
        JsonObject? session = snapshot.Session(id); // 会话
        Gate gate = GateLogic.Decide(snapshot.Status, id, true); // 闸门
        StackPanel body = new(); // 内容

        // 头：头像、名字、节点、状态
        DockPanel head = new(); // 头
        Border pill = Kit.Pill(GateLogic.TextOf(gate), ToneOf(gate)); // 状态
        pill.VerticalAlignment = VerticalAlignment.Top;
        Ui.Ids(pill, "pillGate_" + id, GateLogic.TextOf(gate));
        DockPanel.SetDock(pill, Dock.Right);
        head.Children.Add(pill);
        Border avatar = Kit.Avatar(config.S("name"), config.S("color")); // 头像
        avatar.Margin = new Thickness(0, 0, 12, 0);
        DockPanel.SetDock(avatar, Dock.Left);
        head.Children.Add(avatar);
        StackPanel titles = new() { VerticalAlignment = VerticalAlignment.Center }; // 名字
        TextBlock name = Ui.Text(config.S("name"), 15, Tone.Ink_, true); // 名字
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        Ui.Ids(name, "txtName_" + id, config.S("name"));
        titles.Children.Add(name);
        string node = config.S("nodeId"); // 节点
        TextBlock sub = Ui.Text(node.Length > 0 ? MainWindow.Current.NodeName(node) : "没选节点", 12, Tone.Muted); // 节点
        sub.TextTrimming = TextTrimming.CharacterEllipsis;
        titles.Children.Add(sub);
        head.Children.Add(titles);
        body.Children.Add(head);

        // 出口
        JsonObject? exit = session.O("exit") ?? config.O("boundExit"); // 出口
        string exitText = exit.S("ip").Length == 0 ? "出口 —" : $"出口 {exit.S("ip")}  {exit.S("country")}  {exit.S("asn")}"; // 出口
        TextBlock exitLine = Ui.Text(exitText, 12, Tone.Muted); // 出口行
        exitLine.SetResourceReference(TextBlock.FontFamilyProperty, "FontMono");
        exitLine.TextTrimming = TextTrimming.CharacterEllipsis;
        exitLine.Margin = new Thickness(0, 12, 0, 8);
        Ui.Ids(exitLine, "txtExit_" + id, exitText);
        body.Children.Add(exitLine);

        // 额度：每个绑定的 Claude 账号两条
        List<JsonObject> bound = snapshot.Relay.Arr("accounts").Where(a => a.S("workspace") == id).ToList(); // 绑定的 Claude 账号
        List<JsonObject> quota = usage.GetValueOrDefault(id) ?? []; // 额度
        if (bound.Count == 0)
        {
            body.Children.Add(Ui.Text("没绑定 Claude 账号（在「详情」里登录添加或导入）", 12, Tone.Faint));
        }

        foreach (JsonObject account in bound)
        {
            JsonObject? q = quota.FirstOrDefault(u => u.S("name") == account.S("name")); // 这个账号的额度
            body.Children.Add(QuotaBlock(account, q));
        }

        // 按钮
        WrapPanel actions = new() { Margin = new Thickness(0, 14, 0, 0) }; // 按钮行
        bool lineOnly = session.B("lineOnly"); // 只开着线路给反代用（没开浏览器）
        if (session is null || lineOnly)
        {
            Button open = Kit.Button("", "检测并打开浏览器", "btnOpen_" + id, async (_, _) => await MainWindow.Current.EnterAsync(id), "PrimaryButton"); // 打开
            open.IsEnabled = passed;
            open.ToolTip = passed ? "先检测这个账号的网络和环境，全部通过才放行" : "环境检测通过后才能打开";
            actions.Children.Add(Spaced(open));
            if (lineOnly)
            {
                TextBlock lineNote = Ui.Text("专属线路由 Guard 自动开着给反代用；要停，在「详情」里关这个账号的反代", 12, Tone.Muted); // 说明
                lineNote.TextWrapping = TextWrapping.Wrap;
                lineNote.Margin = new Thickness(0, 6, 0, 0);
                Ui.Ids(lineNote, "txtLine_" + id, lineNote.Text);
                actions.Children.Add(lineNote);
            }
        }
        else
        {
            actions.Children.Add(Spaced(Kit.Button("", "查看", "btnShow_" + id, (_, _) => MainWindow.Current.ShowBrowser(id), "PrimaryButton")));
            actions.Children.Add(Spaced(Kit.Button("", "关闭浏览器", "btnClose_" + id, async (_, _) => await MainWindow.Current.CloseBrowserAsync(id), "DangerButton")));
        }

        body.Children.Add(actions);

        // 详情
        Expander detail = new() { Header = "详情", Margin = new Thickness(0, 10, 0, 0), IsExpanded = expanded.Contains(id) }; // 详情
        Ui.Ids(detail, "expDetail_" + id, "详情");
        detail.Content = Detail(config, bound, session is not null && !lineOnly);
        detail.Expanded += async (_, _) =>
        {
            expanded.Add(id);
            if (nodes is null && (nodes = await NodeChoices.LoadAsync()) is not null && MainWindow.Current.Latest is Snapshot latest)
            {
                Render(latest);
            }
        };
        detail.Collapsed += (_, _) => expanded.Remove(id);
        body.Children.Add(detail);

        Border card = new()
        {
            Child = body, Width = 420, CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1), Padding = new Thickness(20, 18, 20, 16),
            Margin = new Thickness(0, 0, 16, 16),
        }; // 卡片
        Ui.Ids(card, "card_" + id, config.S("name"));
        return card.Paint(Border.BackgroundProperty, "SurfaceBrush").Paint(Border.BorderBrushProperty, "LineBrush");
    }

    /// <summary>一个 Claude 账号的额度：邮箱、5 小时、7 天，和各自的重置时间。</summary>
    /// <param name="account">relay.status 里的账号。</param>
    /// <param name="q">额度；没有为 null。</param>
    /// <returns>一块。</returns>
    private static StackPanel QuotaBlock(JsonObject account, JsonObject? q)
    {
        StackPanel box = new() { Margin = new Thickness(0, 4, 0, 4) }; // 一块
        string email = account.S("email").Length > 0 ? account.S("email") : account.S("name"); // 邮箱
        DockPanel title = new(); // 标题行
        if (account.B("disabled"))
        {
            Border off = Kit.Pill("已停用", Tone.Warn); // 停用
            DockPanel.SetDock(off, Dock.Right);
            title.Children.Add(off);
        }

        title.Children.Add(Ui.Text(email, 12, Tone.Ink_, true));
        box.Children.Add(title);
        foreach ((string key, string label) in new[] { ("fiveHour", "5 小时"), ("sevenDay", "7 天") })
        {
            JsonObject? window = q.O(key); // 这一窗口
            double? percent = window?["percent"] is JsonValue v && v.TryGetValue(out double p) ? p : null; // 百分比
            box.Children.Add(Kit.Usage(label, percent));
            string reset = window.S("resetsAt"); // 重置时间
            if (reset.Length > 0)
            {
                TextBlock when = Ui.Text($"{label}额度 {ResetText(reset)} 重置", 11, Tone.Faint); // 重置
                when.Margin = new Thickness(46, -2, 0, 2);
                box.Children.Add(when);
            }
        }

        if (q.S("error").Length > 0)
        {
            TextBlock error = Ui.Text("额度没取到：" + q.S("error"), 11, Tone.Warn); // 错误
            error.TextWrapping = TextWrapping.Wrap;
            box.Children.Add(error);
        }
        else if (q is null)
        {
            box.Children.Add(Ui.Text("额度要反代运行后才能查", 11, Tone.Faint));
        }

        Ui.Ids(box, "quota_" + account.S("name"), email);
        return box;
    }

    /// <summary>重置时间说人话：今天 HH:mm、明天 HH:mm、M月d日 HH:mm。</summary>
    /// <param name="iso">ISO 时间。</param>
    /// <returns>文字。</returns>
    internal static string ResetText(string iso)
    {
        if (!DateTimeOffset.TryParse(iso, out DateTimeOffset at))
        {
            return iso;
        }

        DateTime local = at.LocalDateTime; // 本地时间
        int days = (local.Date - DateTime.Today).Days; // 差几天
        return days switch { 0 => $"今天 {local:HH:mm}", 1 => $"明天 {local:HH:mm}", _ => $"{local:M月d日 HH:mm}" };
    }

    /// <summary>详情：节点、反代开关和停用阈值、Claude 账号（登录添加、导入、移除）。</summary>
    /// <param name="config">账号配置。</param>
    /// <param name="bound">绑定的 Claude 账号。</param>
    /// <param name="open">浏览器开着。</param>
    /// <returns>内容。</returns>
    private StackPanel Detail(JsonObject config, List<JsonObject> bound, bool open)
    {
        string id = config.S("id"); // 账号 id
        StackPanel box = new() { Margin = new Thickness(0, 8, 0, 0) }; // 内容

        // 节点
        box.Children.Add(Ui.Text("节点（改了要重新确认出口）", 12, Tone.Muted));
        DockPanel nodeRow = new() { Margin = new Thickness(0, 4, 0, 12) }; // 节点行
        ComboBox combo = new() { MinWidth = 220 }; // 节点
        Ui.Ids(combo, "cmbNode_" + id, "节点");
        if (nodes is not null)
        {
            NodeChoices.Fill(combo, nodes, config.S("nodeId"));
        }
        else
        {
            combo.Items.Add(new ComboBoxItem { Content = MainWindow.Current.NodeName(config.S("nodeId")), Tag = config.S("nodeId"), IsSelected = true });
        }

        Button saveNode = Kit.Button("", "保存", "btnSaveNode_" + id, async (_, _) =>
        {
            string nodeId = NodeChoices.Selected(combo); // 选中
            if (nodeId.Length > 0 && nodeId != config.S("nodeId") && await UpdateAsync(id, new JsonObject { ["nodeId"] = nodeId }))
            {
                MainWindow.Current.Info("节点已保存，下次打开浏览器时重新确认出口");
            }
        }); // 保存节点
        saveNode.IsEnabled = !open;
        saveNode.ToolTip = open ? "先关闭浏览器再改节点" : null;
        saveNode.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(saveNode, Dock.Right);
        nodeRow.Children.Add(saveNode);
        nodeRow.Children.Add(combo);
        box.Children.Add(nodeRow);

        // 反代
        JsonObject? relay = config.O("relay"); // 反代设置
        CheckBox serve = new() { IsChecked = relay.B("enabled"), Style = (Style)FindResource("SwitchCheck") }; // 反代开关（开关样式不显示文字，说明写在左边）
        Ui.Ids(serve, "swRelay_" + id, "这个账号提供反代");
        DockPanel serveRow = new() { Margin = new Thickness(0, 8, 0, 0) }; // 说明 + 开关
        DockPanel.SetDock(serve, Dock.Right);
        serveRow.Children.Add(serve);
        TextBlock serveText = Caption("这个账号提供反代"); // 说明
        serveText.VerticalAlignment = VerticalAlignment.Center;
        serveRow.Children.Add(serveText);
        box.Children.Add(serveRow);
        WrapPanel limits = new() { Margin = new Thickness(0, 8, 0, 0) }; // 阈值
        TextBox stop5h = Number(relay.I("stop5h", 90), "txtStop5h_" + id); // 5 小时阈值
        TextBox stop7d = Number(relay.I("stop7d", 95), "txtStop7d_" + id); // 7 天阈值
        limits.Children.Add(Caption("5 小时用到"));
        limits.Children.Add(stop5h);
        limits.Children.Add(Caption("%、7 天用到"));
        limits.Children.Add(stop7d);
        limits.Children.Add(Caption("% 时自动停用"));
        box.Children.Add(limits);
        Button saveRelay = Kit.Button("", "保存反代设置", "btnSaveRelay_" + id, async (_, _) =>
        {
            if (!int.TryParse(stop5h.Text, out int a) || !int.TryParse(stop7d.Text, out int b) || a is < 1 or > 100 || b is < 1 or > 100)
            {
                MainWindow.Current.ReportError("阈值要填 1–100 的整数");
                return;
            }

            JsonObject changes = new() { ["relay"] = new JsonObject { ["enabled"] = serve.IsChecked == true, ["stop5h"] = a, ["stop7d"] = b } }; // 改动
            if (await UpdateAsync(id, changes))
            {
                MainWindow.Current.Info("反代设置已保存");
            }
        }); // 保存反代
        saveRelay.Margin = new Thickness(0, 10, 0, 14);
        saveRelay.HorizontalAlignment = HorizontalAlignment.Left;
        box.Children.Add(saveRelay);

        // Claude 账号
        box.Children.Add(Ui.Text("Claude 账号", 12, Tone.Muted));
        foreach (JsonObject account in bound)
        {
            DockPanel row = new() { Margin = new Thickness(0, 4, 0, 0) }; // 一行
            string accountName = account.S("name"); // 账号名
            Button remove = Kit.Button("", "移除", "btnRemove_" + accountName, async (_, _) =>
            {
                if (MessageBox.Show($"从反代移除 {accountName}？（加密保存的授权会删掉）", "AirLite", MessageBoxButton.OKCancel) == MessageBoxResult.OK
                    && await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "relay.remove", ["name"] = accountName }) is not null)
                {
                    MainWindow.Current.Info($"已移除 {accountName}");
                }
            }, "GhostButton"); // 移除
            DockPanel.SetDock(remove, Dock.Right);
            row.Children.Add(remove);
            TextBlock who = Ui.Text(account.S("email").Length > 0 ? account.S("email") : accountName, 13, Tone.Ink_); // 邮箱
            who.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(who);
            box.Children.Add(row);
        }

        WrapPanel add = new() { Margin = new Thickness(0, 8, 0, 0) }; // 添加
        Button login = Kit.Button("", "登录添加", "btnAuthorize_" + id, async (_, _) =>
        {
            if (await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "relay.authorize", ["workspace"] = id }) is not null)
            {
                MainWindow.Current.ShowBrowser(id);
            }
        }); // 登录
        login.IsEnabled = open && relay.B("enabled");
        login.ToolTip = login.IsEnabled ? "在这个账号的浏览器里打开 Claude 授权页" : "要先打开反代、并打开这个账号的浏览器";
        add.Children.Add(Spaced(login));
        add.Children.Add(Spaced(Kit.Button("", "导入授权文件", "btnImport_" + id, async (_, _) => await ImportAsync(id))));
        box.Children.Add(add);
        return box;
    }

    /// <summary>小号说明字。</summary>
    /// <param name="text">文字。</param>
    /// <returns>文字块。</returns>
    private static TextBlock Caption(string text)
    {
        TextBlock block = Ui.Text(text, 12, Tone.Muted); // 文字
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
        TextBox box = new() { Text = value.ToString(System.Globalization.CultureInfo.InvariantCulture), Width = 48 }; // 输入框
        Ui.Ids(box, id);
        return box;
    }

    /// <summary>按钮加右边距。</summary>
    /// <param name="button">按钮。</param>
    /// <returns>同一个按钮。</returns>
    private static Button Spaced(Button button)
    {
        button.Margin = new Thickness(0, 0, 8, 6);
        return button;
    }

    /// <summary>卡片外框。</summary>
    /// <param name="child">内容。</param>
    /// <param name="id">自动化 id。</param>
    /// <returns>卡片。</returns>
    private static Border Card(UIElement child, string id)
    {
        Border card = new()
        {
            Child = child, CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1), Padding = new Thickness(24, 20, 24, 20),
            Margin = new Thickness(0, 0, 0, 16),
        }; // 卡片
        Ui.Ids(card, id);
        return card.Paint(Border.BackgroundProperty, "SurfaceBrush").Paint(Border.BorderBrushProperty, "LineBrush");
    }

    /// <summary>提交 workspace.update。</summary>
    /// <param name="id">账号 id。</param>
    /// <param name="changes">改动。</param>
    /// <returns>成功返回 true。</returns>
    private static async Task<bool> UpdateAsync(string id, JsonObject changes) =>
        await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "workspace.update", ["id"] = id, ["changes"] = changes }) is not null;

    /// <summary>开关反代。</summary>
    /// <param name="on">开还是关。</param>
    /// <returns>异步任务。</returns>
    private async Task SetRelayAsync(bool on)
    {
        if (await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "relay.set", ["enabled"] = on }) is not null)
        {
            MainWindow.Current.Info(on ? "反代已开启" : "反代已关闭");
            keyMasked = "";
            await LoadClientAsync();
        }
    }

    /// <summary>拉反代地址和打码 key。</summary>
    /// <returns>异步任务。</returns>
    private async Task LoadClientAsync()
    {
        if (await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "relay.clientConfig" }) is JsonObject client)
        {
            baseUrl = client.S("baseUrl");
            keyMasked = client.S("keyMasked");
            if (MainWindow.Current.Latest is Snapshot snapshot)
            {
                RenderRelay(snapshot.Relay, MainWindow.Current.EnvPassed);
            }
        }
    }

    /// <summary>拉额度（Guard 端 60 秒限流，反代没运行时只给缓存）。</summary>
    /// <returns>异步任务。</returns>
    private async Task LoadUsageAsync()
    {
        if (await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "relay.usage", ["refresh"] = true }) is not JsonObject data)
        {
            return;
        }

        usage = data.Arr("items").GroupBy(i => i.S("workspace")).ToDictionary(g => g.Key, g => g.ToList());
        if (MainWindow.Current.Latest is Snapshot snapshot && !(IsKeyboardFocusWithin && Keyboard.FocusedElement is TextBox or ComboBox))
        {
            Render(snapshot);
        }
    }

    /// <summary>复制客户端配置：取明文 key，拼成环境变量放进剪贴板（30 秒后自动清）。</summary>
    /// <returns>异步任务。</returns>
    private static async Task CopyConfigAsync()
    {
        if (await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "relay.clientConfig" }) is not JsonObject client)
        {
            return;
        }

        string? key = await SecretView.FetchAsync(ClientKeyName); // 明文 key
        if (key is null)
        {
            return;
        }

        string text = $"ANTHROPIC_BASE_URL={client.S("baseUrl")}{Environment.NewLine}ANTHROPIC_AUTH_TOKEN={key}"; // 配置
        MainWindow.Current.Info(await SecretClipboard.CopyAsync(text) ? "客户端配置已复制（剪贴板 30 秒后自动清空）" : "剪贴板被占用，没复制成功");
    }

    /// <summary>测一下：发一个最小请求。</summary>
    /// <returns>异步任务。</returns>
    private async Task ProbeAsync()
    {
        probeText = "测试中…";
        probeTone = Tone.Muted;
        RenderRelay(MainWindow.Current.Latest?.Relay, MainWindow.Current.EnvPassed);
        if (await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "relay.probe" }) is JsonObject result)
        {
            int code = result.I("status", 0); // 状态码
            probeText = code == 200 ? $"通了 · {result.S("ms")} ms" : $"没通 {code} · {result.S("body")}";
            probeTone = code == 200 ? Tone.Ok : Tone.Bad;
        }
        else
        {
            probeText = "";
        }

        RenderRelay(MainWindow.Current.Latest?.Relay, MainWindow.Current.EnvPassed);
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

    /// <summary>闸门状态色（GateLogic 是纯逻辑、不引用界面类型，颜色放这里）。</summary>
    /// <param name="gate">闸门状态。</param>
    /// <returns>颜色。</returns>
    private static Tone ToneOf(Gate gate) => gate switch
    {
        Gate.Checking or Gate.Claude or Gate.Bind => Tone.Warn,
        Gate.Open or Gate.Line => Tone.Ok,
        Gate.Fail or Gate.Fused => Tone.Bad,
        _ => Tone.Idle,
    };
}
