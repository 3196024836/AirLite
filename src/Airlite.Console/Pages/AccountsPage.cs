using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

namespace AirLite.Gui.Pages;

/// <summary>
/// 账号列表：头部一条大状态（账号数、在供额度、要处理、最紧的额度），下面每个账号一张卡，只放名字、5 小时 / 7 天额度和刷新时间。
/// 有问题（没登录、没过检测、快到期等）的卡右上角一个红色「!」，悬停看原因；点卡片进账号详情处理。
/// 登录、开反代、打开浏览器、改节点都在详情页，这里不放按钮，保持一眼能扫完。
/// </summary>
internal sealed class AccountsPage : UserControl, IPage
{
    /// <summary>账号卡每张最窄多宽（再窄就换行少一列）。</summary>
    private const double CardMin = 420;

    /// <summary>账号卡最多几列。</summary>
    private const int CardMaxColumns = 3;

    /// <summary>账号卡（等宽等高，列数按页面宽度自适应：窄屏 1 列、常见 2 列、超宽 3 列）。</summary>
    private readonly UniformGrid cards = new() { Columns = 2 }; // 卡片

    /// <summary>头部大状态的位置（有账号时才放）。</summary>
    private readonly ContentControl hero = new() { Focusable = false }; // 大状态

    /// <summary>页面内容。</summary>
    private readonly StackPanel page = new(); // 页面

    /// <summary>额度刷新定时器（页面可见时 60 秒一次，Guard 端也限流 60 秒）。</summary>
    private readonly DispatcherTimer usageTimer = new() { Interval = TimeSpan.FromSeconds(60) }; // 额度定时

    /// <summary>建页面。</summary>
    public AccountsPage()
    {
        Button add = Kit.Button("\ue710", "添加账号", "btnAddAccount", (_, _) => MainWindow.Current.Navigate("new"), "PrimaryButton"); // 添加
        page.Children.Add(Blocks.Head("全部账号", "点卡片进详情；黄、红的卡片右下角有「下一步」按钮，红色「!」表示这个账号有事要处理。", add));
        page.Children.Add(hero);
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
        cards.Columns = LayoutLogic.Columns(cards.ActualWidth > 0 ? cards.ActualWidth : page.ActualWidth, CardMin, accountCount, CardMaxColumns);
    }

    private int accountCount; // 上次画的账号数（空页面是 0，列数为 1）

    /// <summary>画全部卡片。</summary>
    /// <param name="snapshot">快照。</param>
    private void Render(Snapshot snapshot)
    {
        cards.Children.Clear();
        List<JsonObject> configs = snapshot.Configs.Where(c => !Snapshot.IsDiscarded(c)).ToList(); // 账号
        FitColumns(configs.Count);
        hero.Content = null;
        if (configs.Count == 0)
        {
            cards.Children.Add(Empty());
            return;
        }

        List<JsonObject> ready = snapshot.Relay.O("ready").Arr("accounts"); // 各账号就绪情况
        List<ExpiryItem> expiring = Expiry.Collect(configs, MainWindow.Current.RenewWarnDays); // 快到期
        int attention = 0; // 要处理的账号数
        for (int i = 0; i < configs.Count; i++)
        {
            JsonObject config = configs[i]; // 账号
            string id = config.S("id"); // 账号 id
            JsonObject? verdict = ready.FirstOrDefault(a => a.S("id") == id); // Guard 对这个账号的裁决（灯 + 下一步）
            List<string> problems = verdict.Texts("problems"); // 问题
            problems.AddRange(expiring.Where(e => e.WorkspaceId == id).Select(e => e.Text));
            if (ReadyLogic.LightOf(verdict) == ReadyLogic.Red && problems.Count == 0)
            {
                problems.Add(verdict.O("next").S("text"));
            }

            attention += problems.Count > 0 ? 1 : 0;
            Grid card = Card(snapshot, config, problems, verdict); // 卡片
            card.Margin = new Thickness(i % 2 == 0 ? 0 : 8, 0, i % 2 == 0 ? 8 : 0, 16);
            cards.Children.Add(card);
        }

        hero.Content = Hero(snapshot, configs, attention);
    }

    /// <summary>头部大状态：账号数、在供额度的 Claude 账号、要处理的账号、用得最满的额度窗口，数字放大。</summary>
    /// <param name="snapshot">快照。</param>
    /// <param name="configs">没放弃的账号。</param>
    /// <param name="attention">有红「!」的账号数。</param>
    /// <returns>卡片。</returns>
    private static Border Hero(Snapshot snapshot, List<JsonObject> configs, int attention)
    {
        Dictionary<string, string> names = configs.ToDictionary(c => c.S("id"), c => c.S("name")); // 账号 id → 名字
        List<JsonObject> bound = snapshot.Relay.Arr("accounts").Where(a => names.ContainsKey(a.S("workspace"))).ToList(); // 绑定的 Claude 账号
        int supplying = bound.Count(a => !a.B("disabled")); // 在供额度
        (double Percent, string Where)? top = null; // 用得最满的窗口
        foreach (JsonObject account in bound)
        {
            JsonObject? q = Quota.Of(account.S("workspace"), account.S("name")); // 额度
            foreach ((string key, string label) in new[] { ("fiveHour", "5 小时"), ("sevenDay", "7 天") })
            {
                if (q.O(key)?["percent"] is JsonValue v && v.TryGetValue(out double p) && (top is null || p > top.Value.Percent))
                {
                    top = (p, $"{names[account.S("workspace")]} · {label}");
                }
            }
        }

        Tone peak = top is not { Percent: >= 70 } ? Tone.Ink_ : top.Value.Percent >= 90 ? Tone.Bad : Tone.Warn; // 最满的颜色
        (string Label, string Number, Tone Tone, string Note, string Id)[] cells =
        [
            ("账号", configs.Count.ToString(), Tone.Ink_, $"{bound.Count} 个已登录 Claude", "heroAccounts"),
            ("在供额度", supplying.ToString(), supplying > 0 ? Tone.Ok : Tone.Ink_, supplying > 0 ? "反代正在用它们的额度" : "还没有账号在供额度", "heroSupplying"),
            ("要处理", attention.ToString(), attention > 0 ? Tone.Bad : Tone.Ink_, attention > 0 ? "看卡片右上角的红色「!」" : "都没问题", "heroAttention"),
            ("用得最满", top is null ? "—" : $"{top.Value.Percent:0}%", peak, top?.Where ?? "还没有额度数据", "heroPeak"),
        ];
        Grid grid = new(); // 四格
        for (int i = 0; i < cells.Length; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            StackPanel cell = new(); // 一格
            cell.Children.Add(Ui.Text(cells[i].Label, 12, Tone.Muted));
            TextBlock number = Ui.Text(cells[i].Number, 28, cells[i].Tone, true); // 大数字
            number.Margin = new Thickness(0, 4, 0, 4);
            Ui.Ids(number, cells[i].Id, $"{cells[i].Label} {cells[i].Number}");
            cell.Children.Add(number);
            TextBlock note = Ui.Text(cells[i].Note, 12, Tone.Faint); // 说明
            note.TextTrimming = TextTrimming.CharacterEllipsis;
            cell.Children.Add(note);
            Border box = new() { Child = cell, Padding = new Thickness(i == 0 ? 0 : 24, 0, 16, 0), BorderThickness = new Thickness(i == 0 ? 0 : 1, 0, 0, 0) }; // 格子（左边竖线分隔）
            Grid.SetColumn(box, i);
            grid.Children.Add(box.Paint(Border.BorderBrushProperty, "LineBrush"));
        }

        Border card = Blocks.Card(grid, "cardAccountsHero", "账号总览"); // 卡片
        card.Margin = new Thickness(0, 0, 0, 16);
        return card;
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

    /// <summary>一张账号卡：头像 + 名字（有问题时右上红「!」），下面每个 Claude 账号的额度。整卡可点，进详情。</summary>
    /// <param name="snapshot">快照。</param>
    /// <param name="config">账号配置。</param>
    /// <param name="problems">要处理的问题（空 = 没问题）。</param>
    /// <param name="verdict">Guard 对这个账号的裁决（灯和下一步）；还没算出来为 null。</param>
    /// <returns>卡片（整卡是真按钮：键盘 Enter/空格、读屏、UIA Invoke 都能进详情；右下角的「下一步」按钮盖在卡上，和整卡按钮是兄弟，不嵌套）。</returns>
    private static Grid Card(Snapshot snapshot, JsonObject config, List<string> problems, JsonObject? verdict)
    {
        string id = config.S("id"); // 账号 id
        StackPanel body = new(); // 内容
        DockPanel head = new() { Margin = new Thickness(0, 0, 0, 16) }; // 头
        if (problems.Count > 0)
        {
            Border badge = Badge(problems); // 红「!」
            Ui.Ids(badge, "badge_" + id, "要处理：" + string.Join("；", problems));
            DockPanel.SetDock(badge, Dock.Right);
            head.Children.Add(badge);
        }

        Border avatar = Kit.Avatar(config.S("name"), config.S("color"), 36); // 头像
        avatar.Margin = new Thickness(0, 0, 12, 0);
        DockPanel.SetDock(avatar, Dock.Left);
        head.Children.Add(avatar);
        TextBlock name = Ui.Text(config.S("name"), 16, Tone.Ink_, true); // 名字
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        name.VerticalAlignment = VerticalAlignment.Center;
        Ui.Ids(name, "txtName_" + id, config.S("name"));
        head.Children.Add(name);
        body.Children.Add(head);

        List<JsonObject> bound = snapshot.Relay.Arr("accounts").Where(a => a.S("workspace") == id).ToList(); // 绑定的 Claude 账号
        if (bound.Count == 0)
        {
            body.Children.Add(Ui.Text("还没登录 Claude", 13, Tone.Faint));
        }

        for (int i = 0; i < bound.Count; i++)
        {
            StackPanel block = Quota.Block(bound[i], Quota.Of(id, bound[i].S("name")), bound.Count > 1); // 额度
            block.Margin = new Thickness(0, i == 0 ? 0 : 12, 0, 0);
            body.Children.Add(block);
        }

        string light = ReadyLogic.LightOf(verdict); // 灯
        string nextText = verdict.O("next").S("text"); // 下一步说明
        StackPanel foot = new() { Margin = new Thickness(0, 16, 0, 0) }; // 底部：灯 + 缺哪一步
        Border pill = Kit.Pill(ReadyLogic.LightWord(light), light switch { ReadyLogic.Green => Tone.Ok, ReadyLogic.Red => Tone.Bad, _ => Tone.Warn }); // 灯胶囊
        pill.HorizontalAlignment = HorizontalAlignment.Left;
        Ui.Ids(pill, "pill_" + id, $"{config.S("name")}：{ReadyLogic.LightWord(light)}");
        foot.Children.Add(pill);
        if (light != ReadyLogic.Green && nextText.Length > 0)
        {
            TextBlock need = Ui.Text(nextText, 13, light == ReadyLogic.Red ? Tone.Bad : Tone.Muted); // 缺哪一步
            need.TextWrapping = TextWrapping.Wrap;
            need.Margin = new Thickness(0, 8, 0, 0);
            Ui.Ids(need, "txtNext_" + id, nextText);
            foot.Children.Add(need);
        }

        string buttonText = verdict is null ? "" : ReadyLogic.AccountButton(verdict); // 下一步按钮字
        if (buttonText.Length > 0)
        {
            foot.Children.Add(new Border { Height = 32, Margin = new Thickness(0, 8, 0, 0) }); // 给下一步按钮留位置
        }

        body.Children.Add(foot);
        Border card = Blocks.Card(body, "cardBody_" + id); // 卡片外观
        card.Margin = new Thickness(0); // 间距放在外层按钮上，焦点环才贴着卡片
        Interact.Hover(card);
        Button open = new() { Content = card, Style = (Style)Application.Current.FindResource("CardButton") }; // 整卡是一个按钮
        Ui.Ids(open, "card_" + id, config.S("name"));
        open.Click += (_, _) => MainWindow.Current.OpenAccount(id);
        Grid cell = new(); // 整卡按钮 + 锁死遮罩 + 盖在右下角的下一步按钮
        cell.Children.Add(open);
        bool fused = GateLogic.Decide(snapshot.Status, id, true) == Gate.Fused; // 锁死（熔断待确认）
        string why = snapshot.Status.O("lastStops").O(id).S("reason"); // 锁死原因
        LockFx.Veil("list_" + id, fused, why.Length > 0 ? why : "出口变了，确认后才能重新打开", cell, 1, "veil_" + id); // 整卡锁定
        if (buttonText.Length > 0)
        {
            ReadyLogic.Route route = ReadyLogic.AccountRoute(verdict!); // 下一步去向
            bool check = ReadyLogic.AccountKey(verdict) == "confirmExit"; // 下一步是检测
            Button next = Kit.Button("", buttonText, "btnNext_" + id, async (_, _) =>
            {
                if (route.Kind == "env")
                {
                    MainWindow.Current.Navigate("env");
                    return;
                }

                MainWindow.Current.OpenAccount(id);
                if (check)
                {
                    await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "claude.recheck", ["id"] = id }); // 下一步是检测：到详情页直接开测
                }
            }, "GhostButton"); // 下一步
            next.HorizontalAlignment = HorizontalAlignment.Right;
            next.VerticalAlignment = VerticalAlignment.Bottom;
            next.Margin = new Thickness(0, 0, 16, 16);
            cell.Children.Add(next);
        }

        return cell;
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
