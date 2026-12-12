using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

namespace AirLite.Gui.Pages;

/// <summary>
/// 账号列表：按名称、节点和就绪状态筛选，开关和浏览器入口常驻。
/// 有问题（没登录、没过检测、快到期等）的卡右上角一个红色「!」，悬停看原因；点卡片进账号详情（登录、授权、改节点）。
/// 环境问题不在卡上重复：环境防护没开或没通过时，开关落锁、浏览器按钮灰掉，统一说「等首页环境防护通过」。
/// </summary>
internal sealed class AccountsPage : UserControl, IPage
{
    private readonly StackPanel cards = new();
    private string? rendered;
    private double scrollOffset;
    private readonly TextBox search = new() { Width = 220, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel filters = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 16) };
    private readonly Button checkAccounts;
    private int filter;

    /// <summary>页面内容。</summary>
    private readonly StackPanel page = new(); // 页面

    /// <summary>额度刷新定时器（页面可见时 60 秒一次，Guard 端也限流 60 秒）。</summary>
    private readonly DispatcherTimer usageTimer = new() { Interval = TimeSpan.FromSeconds(60) }; // 额度定时

    /// <summary>建页面。</summary>
    public AccountsPage()
    {
        Button add = Kit.Button("\ue710", "添加账号", "btnAddAccount", (_, _) => MainWindow.Current.Navigate("new"), "PrimaryButton"); // 添加
        DockPanel toolbar = new() { Margin = new Thickness(0, 0, 0, 12) };
        DockPanel.SetDock(add, Dock.Right);
        toolbar.Children.Add(add);
        checkAccounts = Kit.Button("", "检测账号网络", "btnCheckAccounts", async (_, _) => await MainWindow.Current.ClaudeRecheckAsync());
        checkAccounts.Margin = new Thickness(0, 0, 12, 0);
        DockPanel.SetDock(checkAccounts, Dock.Right);
        toolbar.Children.Add(checkAccounts);
        search.HorizontalAlignment = HorizontalAlignment.Left;
        Ui.Ids(search, "txtSearchAccount", "搜索账号或节点");
        Field.SetHint(search, "搜索账号或节点");
        search.TextChanged += (_, _) =>
        {
            if (MainWindow.Current.Latest is Snapshot snapshot) Render(snapshot);
        };
        toolbar.Children.Add(search);
        page.Children.Add(toolbar);
        page.Children.Add(filters);
        page.Children.Add(cards);
        ScrollViewer scroll = Blocks.Page(page);
        scroll.ScrollChanged += (_, _) => scrollOffset = scroll.VerticalOffset;
        Content = scroll;
        usageTimer.Tick += async (_, _) => await RefreshUsageAsync();
        Loaded += (_, _) => usageTimer.Start();
        Unloaded += (_, _) => usageTimer.Stop();
    }

    /// <summary>切到本页：画一次，卡片错峰进场，再拉额度。</summary>
    public async void OnShown()
    {
        if (MainWindow.Current.Latest is Snapshot snapshot)
        {
            Render(snapshot);
        }

        double previous = scrollOffset;
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (IsLoaded && Content is ScrollViewer view)
            {
                view.ScrollToVerticalOffset(previous);
                string id = MainWindow.Current.SelectedId;
                if (id.Length > 0)
                {
                    cards.Children.OfType<Border>().FirstOrDefault(x => Equals(x.Tag, id))?.MoveFocus(
                        new System.Windows.Input.TraversalRequest(System.Windows.Input.FocusNavigationDirection.First));
                }
            }
        }, DispatcherPriority.Loaded);
        Kit.ReplayUsage(); // 额度拿到后用量条从 0 长出来
        await RefreshUsageAsync();
    }

    /// <summary>快照变了。</summary>
    /// <param name="snapshot">最新快照。</param>
    public void OnSnapshot(Snapshot snapshot) => Render(snapshot);

    /// <summary>拉额度，拿到就重画。</summary>
    /// <returns>异步任务。</returns>
    private async Task RefreshUsageAsync()
    {
        if (await Quota.RefreshAsync() && MainWindow.Current.Latest is Snapshot snapshot)
        {
            rendered = null;
            Render(snapshot);
        }
    }

    /// <summary>画全部卡片。</summary>
    /// <param name="snapshot">快照。</param>
    private void Render(Snapshot snapshot)
    {
        string key = $"{snapshot.Key}|{MainWindow.Current.NodeNamesVersion}|{filter}|{search.Text}|{MainWindow.Current.CheckingNodes}";
        if (rendered == key)
        {
            return;
        }
        rendered = key;
        cards.Children.Clear();
        List<JsonObject> configs = snapshot.Configs.Where(c => !Snapshot.IsDiscarded(c)).ToList(); // 账号

        filters.Children.Clear();
        checkAccounts.IsEnabled = configs.Count > 0 && MainWindow.Current.EnvPassed;
        if (configs.Count > 0)
        {
            string[] labels = ["全部", "可用", "待完成", "已停用"];
            for (int i = 0; i < labels.Length; i++)
            {
                int index = i;
                Button tab = Kit.Button("", labels[i], "filterAccount_" + i, (_, _) =>
                {
                    filter = index;
                    if (MainWindow.Current.Latest is Snapshot current) Render(current);
                }, "GhostButton");
                filters.Children.Add(new Border { Child = tab, Margin = new Thickness(0, 0, 12, 0),
                    BorderThickness = new Thickness(0, 0, 0, i == filter ? 2 : 0) }.Paint(Border.BorderBrushProperty, "AccentBrush"));
            }
        }

        if (configs.Count == 0)
        {
            cards.Children.Add(Empty());
            return;
        }

        List<JsonObject> ready = snapshot.Relay.O("ready").Arr("accounts"); // 各账号就绪情况
        List<ExpiryItem> expiring = Expiry.Collect(configs, MainWindow.Current.RenewWarnDays); // 快到期
        string query = search.Text.Trim();
        for (int i = 0; i < configs.Count; i++)
        {
            JsonObject config = configs[i]; // 账号
            string id = config.S("id"); // 账号 id
            JsonObject? verdict = ready.FirstOrDefault(a => a.S("id") == id); // Guard 对这个账号的裁决（灯 + 下一步）
            bool usable = snapshot.Relay.B("running") && snapshot.Relay.B("enabled") && verdict.B("enabled") && verdict.B("loggedIn") &&
                verdict.B("relayOn") && ReadyLogic.LightOf(verdict) == ReadyLogic.Green;
            bool manualOff = verdict.S("enabledBy") == "user" && !verdict.B("enabled");
            if (filter == 1 && !usable || filter == 2 && (usable || manualOff) || filter == 3 && !manualOff ||
                !config.S("name").Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !MainWindow.Current.NodeName(config.S("nodeId")).Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            List<string> problems = verdict.Texts("problems"); // 问题
            problems.AddRange(expiring.Where(e => e.WorkspaceId == id).Select(e => e.Text));
            if (ReadyLogic.LightOf(verdict) == ReadyLogic.Red && problems.Count == 0)
            {
                problems.Add(verdict.O("next").S("text"));
            }

            if (cards.Children.Count == 0)
            {
                cards.Children.Add(TableHeader());
            }
            cards.Children.Add(AccountRow(snapshot, config, verdict, problems, false));
        }

        if (cards.Children.Count == 0)
        {
            cards.Children.Add(Ui.Text("没有符合条件的账号", 14, Tone.Muted));
        }
    }

    /// <summary>没有账号时的空状态卡。</summary>
    /// <returns>卡片。</returns>
    private static Border Empty()
    {
        StackPanel body = new() { HorizontalAlignment = HorizontalAlignment.Center }; // 内容
        (Viewbox icon, _) = Blocks.Icon("IcPerson", 40, "FaintBrush"); // 图标
        body.Children.Add(icon);
        TextBlock title = Ui.Text("还没有账号", 16, Tone.Ink_, true); // 标题
        title.HorizontalAlignment = HorizontalAlignment.Center;
        title.Margin = new Thickness(0, 12, 0, 4);
        body.Children.Add(title);
        TextBlock hint = Ui.Text("点右上角「添加账号」，或在「设置 → 常规」里从旧版导入。", 13, Tone.Muted); // 说明
        hint.HorizontalAlignment = HorizontalAlignment.Center;
        body.Children.Add(hint);
        Border card = Blocks.Card(body, "cardNoAccount", "还没有账号"); // 卡片
        card.Padding = new Thickness(24, 40, 24, 40);
        return card;
    }

    private static Grid Columns()
    {
        Grid row = new() { Margin = new Thickness(16, 0, 16, 0) };
        foreach (double width in new[] { 1.25, 1, 110, 105, 188 })
        {
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width,
                width < 2 ? GridUnitType.Star : GridUnitType.Pixel) });
        }
        return row;
    }

    private static void Cell(Grid row, FrameworkElement element, int column)
    {
        element.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(element, column);
        row.Children.Add(element);
    }

    internal static Grid TableHeader()
    {
        Grid row = Columns();
        row.Height = 40;
        string[] labels = ["账号", "专属节点", "浏览器", "反代授权", "操作"];
        for (int i = 0; i < labels.Length; i++)
        {
            TextBlock text = Ui.Text(labels[i], 13, Tone.Muted);
            if (i == 4)
            {
                text.HorizontalAlignment = HorizontalAlignment.Right;
            }
            Cell(row, text, i);
        }
        return row;
    }

    internal static Border AccountRow(Snapshot snapshot, JsonObject config, JsonObject? verdict, List<string> problems, bool compact)
    {
        string id = config.S("id");
        string name = config.S("name");
        JsonObject? session = snapshot.Session(id);
        bool open = Snapshot.HasBrowser(session);
        bool fused = GateLogic.Decide(snapshot.Status, id, true) == Gate.Fused;
        bool safe = ReadyLogic.ProtectionOn(UiPrefs.Protection, snapshot.Relay.O("ready"));
        Grid row = Columns();
        row.MinHeight = 72;
        DockPanel head = new();
        Border avatar = Kit.Avatar(name, config.S("color"), 36);
        avatar.Margin = new Thickness(0, 0, 12, 0);
        head.Children.Add(avatar);
        if (problems.Count > 0)
        {
            Border badge = Badge(problems);
            DockPanel.SetDock(badge, Dock.Right);
            head.Children.Add(badge);
        }
        TextBlock title = Ui.Text(name, 14, Tone.Ink_, true);
        title.ToolTip = name;
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        title.VerticalAlignment = VerticalAlignment.Center;
        head.Children.Add(title);
        Cell(row, head, 0);
        TextBlock node = Ui.Text(MainWindow.Current.NodeName(config.S("nodeId")), 13, Tone.Muted);
        node.ToolTip = node.Text;
        node.TextTrimming = TextTrimming.CharacterEllipsis;
        node.Margin = new Thickness(0, 0, 12, 0);
        Cell(row, node, 1);
        (string state, Tone tone) = open ? Snapshot.Describe(session) : ("未打开", Tone.Idle);
        Border pill = Kit.Pill(state, tone);
        pill.HorizontalAlignment = HorizontalAlignment.Left;
        Cell(row, pill, 2);
        string authorization = Snapshot.Authorization(verdict);
        Cell(row, Ui.Text(authorization, 13, authorization == "已授权" ? Tone.Ok : Tone.Muted), 3);
        StackPanel actions = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        Button browser = Ui.Button(open ? session.S("state") == "Open" ? "进入浏览器" : "查看检测" : "打开浏览器",
            "btnBrowser_" + id, async (_, _) => await MainWindow.Current.EnterAsync(id));
        browser.IsEnabled = open || safe && MainWindow.Current.CanOpenBrowser(id);
        browser.Height = 34;
        browser.ToolTip = open ? "切换会话，不再检测" : "新开时检查 Claude 环境";
        actions.Children.Add(browser);
        actions.Children.Add(Ui.Button("详情", "card_" + id, (_, _) => MainWindow.Current.OpenAccount(id), "GhostButton"));
        Cell(row, actions, 4);
        StackPanel body = new() { Children = { row } };
        if (!compact)
        {
            DockPanel options = new() { Margin = new Thickness(16, 0, 16, 12) };
            ActionSwitch enabled = new() { IsChecked = verdict.B("enabled"), Style = (Style)Application.Current.FindResource("SwitchCheck") };
            string reason = ReadyLogic.EnableLock(verdict, safe, fused);
            Interact.SetLocked(enabled, reason.Length > 0);
            Interact.SetLockedReason(enabled, reason);
            enabled.ToolTip = reason.Length > 0 ? reason : "允许反代使用这个账号";
            enabled.Click += async (_, _) => await SetEnabledAsync(id, enabled);
            Ui.Ids(enabled, "swCard_" + id, name + " 启用开关");
            DockPanel.SetDock(enabled, Dock.Right);
            options.Children.Add(enabled);
            TextBlock label = Ui.Text("启用账号", 13, Tone.Muted);
            label.Margin = new Thickness(12, 0, 8, 0);
            label.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(label, Dock.Right);
            options.Children.Add(label);
            JsonObject? bound = snapshot.Relay.Arr("accounts").FirstOrDefault(a => a.S("workspace") == id);
            if (bound is not null)
            {
                options.Children.Add(Quota.Block(bound, Quota.Of(id, bound.S("name")), false, compact: true));
            }
            else
            {
                TextBlock issue = Ui.Text(problems.FirstOrDefault() ?? "尚未关联反代账号", 13, problems.Count > 0 ? Tone.Warn : Tone.Muted);
                issue.TextWrapping = TextWrapping.Wrap;
                options.Children.Add(issue);
            }
            body.Children.Add(options);
        }
        Border result = Blocks.Card(body, "cardBody_" + id, name);
        result.Padding = new Thickness(0);
        result.Margin = new Thickness(0, 0, 0, 4);
        result.Tag = id;
        return result;
    }

    /// <summary>卡片上的启用开关：发给 Guard，照 Guard 的话提示；结果以下一轮快照为准（失败时重画退回真实状态）。</summary>
    /// <param name="id">账号 id。</param>
    /// <param name="box">开关。</param>
    /// <returns>异步任务。</returns>
    private static async Task SetEnabledAsync(string id, CheckBox box)
    {
        bool want = box.IsChecked == true; // 用户想要的状态
        box.IsEnabled = false;
        JsonNode? result = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "workspace.enable", ["id"] = id, ["enabled"] = want }); // Guard 的结果
        if (result is not null)
        {
            MainWindow.Current.Info(ReadyLogic.EnableNote(result as JsonObject));
        }

        box.IsEnabled = true;
        if (result is null)
        {
            box.IsChecked = !want; // 被拒绝：退回
        }
    }

    /// <summary>红色「!」：悬停列出要处理的事。</summary>
    /// <param name="problems">问题。</param>
    /// <returns>圆形标记。</returns>
    private static Border Badge(List<string> problems)
    {
        TextBlock mark = Ui.Text("!", 13, Tone.Bad, true); // 叹号
        mark.HorizontalAlignment = HorizontalAlignment.Center;
        mark.VerticalAlignment = VerticalAlignment.Center;
        StackPanel tip = new() { MaxWidth = 320 }; // 提示
        tip.Children.Add(Ui.Text("要处理（点卡片进详情）", 12, Tone.Ink_, true));
        foreach (string problem in problems)
        {
            TextBlock line = Ui.Text("· " + problem, 12, Tone.Muted); // 一条
            line.TextWrapping = TextWrapping.Wrap;
            line.Margin = new Thickness(0, 4, 0, 0);
            tip.Children.Add(line);
        }

        Border badge = new()
        {
            Width = 24, Height = 24, CornerRadius = new CornerRadius(12), Child = mark, ToolTip = tip,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0),
        }; // 标记
        ToolTipService.SetInitialShowDelay(badge, 120);
        return badge.Paint(Border.BackgroundProperty, Tone.Bad.Soft);
    }
}
