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
    /// <summary>账号卡每张最窄多宽（再窄就换行少一列）。</summary>
    private const double CardMin = 300;

    /// <summary>账号卡最多几列。</summary>
    private const int CardMaxColumns = 4;

    /// <summary>卡片头部右边给启用开关留的宽度。</summary>
    private const double SwitchSlot = 56;

    /// <summary>卡片底部右边给浏览器按钮留的宽度。</summary>
    private const double BrowserSlot = 120;

    /// <summary>账号卡（等宽等高，列数按页面宽度自适应：窄屏 1 列、常见 2 列、超宽 3 列）。</summary>
    private readonly UniformGrid cards = new() { Columns = 2, Margin = new Thickness(0, 0, -16, 0) }; // 卡片（每张右边留 16 的缝，整体往右伸 16 抵掉最后一列的缝）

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
        cards.SizeChanged += (_, e) =>
        {
            if (e.WidthChanged)
            {
                FitColumns();
            }
        };
        Content = Blocks.Page(page);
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

        Blocks.Stagger(cards);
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
            Render(snapshot);
        }
    }

    /// <summary>按页面宽度定账号卡列数（宽度变了或卡片数变了时调）。</summary>
    /// <param name="count">账号数；不给就用上次的。</param>
    private void FitColumns(int? count = null)
    {
        accountCount = count ?? accountCount;
        cards.Columns = LayoutLogic.Columns(cards.ActualWidth > 0 ? cards.ActualWidth : page.ActualWidth, CardMin, accountCount == 0 ? 1 : CardMaxColumns, CardMaxColumns);
    }

    private int accountCount; // 上次画的账号数（空页面是 0，列数为 1）

    /// <summary>画全部卡片。</summary>
    /// <param name="snapshot">快照。</param>
    private void Render(Snapshot snapshot)
    {
        cards.Children.Clear();
        List<JsonObject> configs = snapshot.Configs.Where(c => !Snapshot.IsDiscarded(c)).ToList(); // 账号
        FitColumns(configs.Count);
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
            bool usable = snapshot.Relay.B("enabled") && verdict.B("enabled") && verdict.B("loggedIn") &&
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

            Grid card = Card(snapshot, config, problems, verdict); // 卡片
            card.Margin = new Thickness(0, 0, 16, 16);
            cards.Children.Add(card);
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

    /// <summary>
    /// 一张紧凑账号卡（像 AirLock）：头像 + 名字 + 右上角启用开关；中间额度；底部状态灯 + 一句现状 + 「打开浏览器」。
    /// 整卡点了进详情；开关和浏览器按钮盖在卡上，和整卡按钮是兄弟，不嵌套。
    /// 开关只把用户想要的状态发给 Guard（能不能开由 Guard 裁决）；环境防护没开或没通过时开关落锁、浏览器按钮灰掉，原因悬停可见。
    /// </summary>
    /// <param name="snapshot">快照。</param>
    /// <param name="config">账号配置。</param>
    /// <param name="problems">要处理的问题（空 = 没问题）。</param>
    /// <param name="verdict">Guard 对这个账号的裁决（灯和下一步）；还没算出来为 null。</param>
    /// <returns>卡片。</returns>
    private static Grid Card(Snapshot snapshot, JsonObject config, List<string> problems, JsonObject? verdict)
    {
        string id = config.S("id"); // 账号 id
        string name = config.S("name"); // 名字
        bool fused = GateLogic.Decide(snapshot.Status, id, true) == Gate.Fused; // 锁死（熔断待确认）
        bool protectedOk = ReadyLogic.ProtectionOn(UiPrefs.Protection, snapshot.Relay.O("ready")); // 环境防护开着且通过
        JsonObject? session = snapshot.Session(id); // 会话
        bool open = Snapshot.HasBrowser(session); // 浏览器开着

        StackPanel body = new(); // 内容
        DockPanel head = new() { Margin = new Thickness(0, 0, 0, 12) }; // 头（右边给开关留位置）
        Border slot = new() { Width = SwitchSlot }; // 开关的位置
        DockPanel.SetDock(slot, Dock.Right);
        head.Children.Add(slot);
        if (problems.Count > 0)
        {
            Border badge = Badge(problems); // 红「!」
            Ui.Ids(badge, "badge_" + id, "要处理：" + string.Join("；", problems));
            DockPanel.SetDock(badge, Dock.Right);
            head.Children.Add(badge);
        }

        Border avatar = Kit.Avatar(name, config.S("color"), 32); // 头像
        avatar.Margin = new Thickness(0, 0, 12, 0);
        DockPanel.SetDock(avatar, Dock.Left);
        head.Children.Add(avatar);
        TextBlock title = Ui.Text(name, 16, Tone.Ink_, true); // 名字
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        title.VerticalAlignment = VerticalAlignment.Center;
        Ui.Ids(title, "txtName_" + id, name);
        string nodeName = MainWindow.Current.NodeName(config.S("nodeId"));
        TextBlock node = Ui.Text(nodeName, 12, Tone.Muted);
        node.TextTrimming = TextTrimming.CharacterEllipsis;
        node.ToolTip = nodeName;
        head.Children.Add(new StackPanel { Children = { title, node } });
        body.Children.Add(head);

        List<JsonObject> bound = snapshot.Relay.Arr("accounts").Where(a => a.S("workspace") == id).ToList(); // 绑定的 Claude 账号
        if (bound.Count == 0)
        {
            body.Children.Add(Ui.Text("登录后显示额度", 13, Tone.Faint));
        }

        for (int i = 0; i < Math.Min(bound.Count, 1); i++)
        {
            StackPanel block = Quota.Block(bound[i], Quota.Of(id, bound[i].S("name")), false, compact: true); // 额度（紧凑：一窗口一行）
            block.Margin = new Thickness(0, i == 0 ? 0 : 8, 0, 0);
            body.Children.Add(block);
        }

        string light = ReadyLogic.CardLight(verdict, protectedOk); // 灯（防护没过不亮绿）
        string state = ReadyLogic.CardState(verdict, light, protectedOk, open); // 一句现状
        DockPanel foot = new() { Margin = new Thickness(0, 12, 0, 0) }; // 底部：灯 + 现状（右边给浏览器按钮留位置）
        Border buttonSlot = new() { Width = BrowserSlot, Height = 32 }; // 浏览器按钮的位置
        DockPanel.SetDock(buttonSlot, Dock.Right);
        foot.Children.Add(buttonSlot);
        Border pill = Kit.Pill(!protectedOk ? "已锁定" : ReadyLogic.LightWord(light), !protectedOk ? Tone.Idle : light switch { ReadyLogic.Green => Tone.Ok, ReadyLogic.Red => Tone.Bad, _ => Tone.Warn }); // 灯胶囊
        pill.VerticalAlignment = VerticalAlignment.Center;
        Ui.Ids(pill, "pill_" + id, $"{name}：{ReadyLogic.LightWord(light)}");
        DockPanel.SetDock(pill, Dock.Left);
        foot.Children.Add(pill);
        TextBlock stateLine = Ui.Text(state, 12, light == ReadyLogic.Red ? Tone.Bad : Tone.Muted); // 现状
        stateLine.TextTrimming = TextTrimming.CharacterEllipsis;
        stateLine.VerticalAlignment = VerticalAlignment.Center;
        stateLine.Margin = new Thickness(8, 0, 8, 0);
        stateLine.ToolTip = state;
        Ui.Ids(stateLine, "txtNext_" + id, state);
        foot.Children.Add(stateLine);
        body.Children.Add(foot);

        Border card = Blocks.Card(body, "cardBody_" + id); // 卡片外观
        card.Margin = new Thickness(0); // 间距放在外层，焦点环才贴着卡片
        card.Padding = new Thickness(16);
        card.CornerRadius = new CornerRadius(16);
        Interact.Hover(card);
        Button details = new() { Content = card, Style = (Style)Application.Current.FindResource("CardButton") }; // 整卡是一个按钮
        Ui.Ids(details, "card_" + id, name);
        details.Click += (_, _) => MainWindow.Current.OpenAccount(id);
        Grid cell = new(); // 整卡按钮 + 锁死遮罩 + 盖在上面的开关和浏览器按钮
        cell.Children.Add(details);
        string why = snapshot.Status.O("lastStops").O(id).S("reason"); // 锁死原因
        LockFx.Veil("list_" + id, fused, why.Length > 0 ? why : "出口变了，确认后才能重新打开", cell, 1, "veil_" + id); // 整卡锁定

        bool enabled = verdict.B("enabled"); // 账号开着
        ActionSwitch enable = new()
        {
            IsChecked = enabled, Style = (Style)Application.Current.FindResource("SwitchCheck"),
            VerticalAlignment = VerticalAlignment.Center,
        }; // 启用开关（放在和头像一样高的格子里居中，跟名字对齐）
        string lockReason = ReadyLogic.EnableLock(verdict, protectedOk, fused); // 开不了的原因
        Interact.SetLocked(enable, lockReason.Length > 0);
        Interact.SetLockedReason(enable, lockReason);
        enable.ToolTip = enabled ? "已启用：反代在用这个账号的额度。点一下停用" : lockReason.Length > 0 ? lockReason : "启用：反代开始用这个账号的额度";
        enable.Click += async (_, _) => await SetEnabledAsync(id, enable);
        Ui.Ids(enable, "swCard_" + id, name + " 启用开关");
        cell.Children.Add(new Grid
        {
            Height = 32, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 16, 16, 0), Children = { enable },
        });

        Button browser = Kit.Button("", open ? "回到浏览器" : "打开浏览器", "btnBrowser_" + id, async (_, _) =>
        {
            if (Snapshot.HasBrowser(MainWindow.Current.Latest?.Session(id)))
            {
                MainWindow.Current.ShowBrowser(id);
                return;
            }

            await MainWindow.Current.EnterAsync(id);
        }, "GhostButton"); // 打开 / 回到浏览器
        browser.HorizontalAlignment = HorizontalAlignment.Right;
        browser.VerticalAlignment = VerticalAlignment.Bottom;
        browser.Margin = new Thickness(0, 0, 8, 12);
        browser.IsEnabled = protectedOk && !fused;
        ToolTipService.SetShowOnDisabled(browser, true);
        browser.ToolTip = open ? "浏览器开着：回到它" : !protectedOk ? "先在首页打开「环境防护」，全部通过后才能打开浏览器"
            : fused ? "出口变了：先进详情确认" : "先检测这个账号的线路、出口和 Claude 环境，全部通过才放行";
        cell.Children.Add(browser);
        return cell;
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
