using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AirLite.Gui.Pages;

/// <summary>
/// 订阅页：订阅链接 / Clash YAML / 住宅 IP 三种导入（都要点「导入」才导入，粘贴不会自动导入）；
/// 右边是「完整检测」进度卡（总进度条 + 通过 / 没过 / 检测中 / 排队计数）和节点清单：
/// 合格节点在上；未合格的收在可展开的一组里，每个节点一行写着排队 / 检测中第几步 / 通过 / 没过的具体原因，点开看五步和 Claude 七项。
/// </summary>
public partial class LinesPage : UserControl, IPage
{
    /// <summary>每批测多少个节点。</summary>
    private const int TestChunk = 20;

    /// <summary>同时跑几批。</summary>
    private const int TestParallel = 3;

    /// <summary>一个节点的连通结果。</summary>
    /// <param name="Ok">通没通；null 是没测或 UDP。</param>
    /// <param name="Ms">延迟毫秒。</param>
    /// <param name="Detail">说明。</param>
    private sealed record TestResult(bool? Ok, double Ms, string Detail);

    private readonly Dictionary<string, TestResult> results = []; // 延迟结果
    private readonly Dictionary<string, NodeView> views = []; // 节点行（跨刷新复用）
    private readonly System.Windows.Threading.DispatcherTimer progressTimer = new() { Interval = TimeSpan.FromSeconds(1) }; // 完整检测进度（只在检测中才开）
    private readonly StackPanel restList = new(); // 未合格节点
    private readonly TextBlock restWord = Ui.Text("", 12, Tone.Muted); // 未合格那组的小结
    private readonly Fold restFold; // 未合格（可收起）
    private readonly ScaleTransform fill = new(0, 1); // 总进度条长度
    private readonly Border bar = new() { Height = 6, CornerRadius = new CornerRadius(3), RenderTransformOrigin = new Point(0, 0.5) }; // 总进度条
    private readonly TextBlock count = new() { FontSize = 13, FontWeight = FontWeights.SemiBold, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center }; // done / total
    private readonly TextBlock progressSub = Ui.Text("", 12, Tone.Muted); // 进度说明
    private readonly ContentControl pillSlot = new() { VerticalAlignment = VerticalAlignment.Center, Focusable = false }; // 状态胶囊
    private readonly WrapPanel chips = new() { Margin = new Thickness(0, 12, 0, 0) }; // 计数小块
    private readonly Border progressCard; // 进度卡
    private readonly Border accountCard;
    private readonly Button checkAccounts;
    private readonly TextBlock accountSummary = Ui.Text("", 12, Tone.Muted);
    private readonly ScaleTransform accountFill = new(0, 1);
    private List<JsonObject> nodes = []; // 最近读到的节点
    private JsonNode? status; // 最近读到的检测进度
    private int sourceCount; // 已有来源个数（给没填名字的新来源起名用）
    private int lastDone = -1; // 上次轮询时测完的个数（变了就重读节点）
    private bool testing; // 正在测延迟
    private bool polling; // 正在读检测进度
    private bool restTouched; // 用户自己点过未合格那组（之后不再自动开合）

    /// <summary>创建页面：进度卡和未合格那组在代码里建。</summary>
    public LinesPage()
    {
        InitializeComponent();
        progressTimer.Tick += async (_, _) => await PollCheckAsync();
        Cols.SizeChanged += (_, e) => FitColumns(e.NewSize.Width);

        StackPanel restHead = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 8) }; // 未合格标题
        restHead.Children.Add(Ui.Text("未合格和待检测", 14, Tone.Ink_, true));
        restWord.Margin = new Thickness(12, 0, 0, 0);
        restWord.VerticalAlignment = VerticalAlignment.Center;
        restHead.Children.Add(restWord);
        restFold = new Fold(restHead, restList, "unqualified", "未合格节点");
        restFold.Toggled += _ => restTouched = true;
        RestSlot.Content = restFold.Root;

        StackPanel body = new(); // 进度卡内容
        DockPanel head = new() { Margin = new Thickness(0, 0, 0, 16) }; // 头部
        DockPanel.SetDock(pillSlot, Dock.Right);
        head.Children.Add(pillSlot);
        Border tile = Kit.Tile("\ue9d2", Tone.Accent, 40); // 图标
        tile.Margin = new Thickness(0, 0, 16, 0);
        DockPanel.SetDock(tile, Dock.Left);
        head.Children.Add(tile);
        StackPanel words = new() { VerticalAlignment = VerticalAlignment.Center }; // 标题 + 说明
        words.Children.Add(Ui.Text("订阅节点", 16, Tone.Ink_, true));
        progressSub.Margin = new Thickness(0, 4, 0, 0);
        progressSub.TextWrapping = TextWrapping.Wrap;
        Ui.Ids(progressSub, "txtCheckSub", "");
        words.Children.Add(progressSub);
        head.Children.Add(words);
        body.Children.Add(head);
        Grid track = new() { VerticalAlignment = VerticalAlignment.Center }; // 进度槽
        track.Children.Add(new Border { Height = 6, CornerRadius = new CornerRadius(3) }.Paint(Border.BackgroundProperty, "LineBrush"));
        bar.RenderTransform = fill;
        track.Children.Add(bar);
        DockPanel line = new(); // 进度条 + 计数
        count.Paint(TextBlock.FontFamilyProperty, "FontMono");
        DockPanel.SetDock(count, Dock.Right);
        line.Children.Add(count);
        line.Children.Add(track);
        body.Children.Add(line);
        body.Children.Add(chips);
        progressCard = Blocks.Card(body, "cardCheckProgress", "完整检测进度");
        progressCard.Margin = new Thickness(0);
        // 账号进度来自 Guard 的账号快照，不跟随订阅轮询，也不共用按钮忙碌状态。
        checkAccounts = Kit.Button("", "检测账号网络", "btnCheckAccountNetwork", async (_, _) => await MainWindow.Current.ClaudeRecheckAsync());
        DockPanel accountHead = Blocks.Head("账号网络", "", checkAccounts);
        accountSummary.TextWrapping = TextWrapping.Wrap;
        accountSummary.Margin = new Thickness(0, 0, 0, 12);
        Grid accountTrack = new();
        accountTrack.Children.Add(new Border { Height = 6, CornerRadius = new CornerRadius(3) }.Paint(Border.BackgroundProperty, "LineBrush"));
        accountTrack.Children.Add(new Border { Height = 6, CornerRadius = new CornerRadius(3), RenderTransform = accountFill }
            .Paint(Border.BackgroundProperty, "BarAccentBrush"));
        accountCard = Blocks.Card(new StackPanel { Children = { accountHead, accountSummary, accountTrack } }, "cardAccountNetwork", "账号网络进度");
        accountCard.Margin = new Thickness(0, 12, 0, 0);
        accountCard.Visibility = Visibility.Collapsed;
        ProgressSlot.Content = new StackPanel { Children = { progressCard, accountCard } };
    }

    /// <summary>窄窗口（右栏放不下）时把「导入」和节点清单叠成上下一栏，宽了再并排。</summary>
    /// <param name="width">两栏总宽。</param>
    private void FitColumns(double width)
    {
        bool stack = LayoutLogic.Stack(width, 360, 480); // 叠成一栏
        Cols.ColumnDefinitions[0].Width = stack ? new GridLength(1, GridUnitType.Star) : new GridLength(360);
        Cols.ColumnDefinitions[1].Width = new GridLength(stack ? 0 : 16);
        Cols.ColumnDefinitions[2].Width = stack ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        Grid.SetColumn(RightCol, stack ? 0 : 2);
        Grid.SetRow(RightCol, stack ? 1 : 0);
        RightCol.Margin = new Thickness(0, stack ? 16 : 0, 0, 0);
    }

    /// <summary>页面显示时读线路；还在检测就接着显示进度；还有节点没测过延迟就补测一次。</summary>
    public void OnShown() => _ = ShowAsync();

    /// <summary>读列表和检测进度，再给还没有延迟结果的节点补测。</summary>
    /// <returns>异步任务。</returns>
    private async Task ShowAsync()
    {
        await LoadAsync();
        await PollCheckAsync();
        if (nodes.Any(n => !NodeFilter.IsPolicy(n) && !results.ContainsKey(n.S("id"))))
        {
            await TestAllAsync();
        }
    }

    /// <summary>单列账号网络的当前结果，未检测不能算通过，重检时不重复计算旧结果。</summary>
    /// <param name="snapshot">服务快照。</param>
    void IPage.OnSnapshot(Snapshot snapshot)
    {
        List<JsonObject> accounts = snapshot.Relay.O("ready").Arr("accounts");
        accountCard.Visibility = accounts.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (accounts.Count == 0) return;

        int active = accounts.Count(a => a.B("claudeChecking"));
        int passed = accounts.Count(a => !a.B("claudeChecking") && a.B("claudePassed"));
        int failed = accounts.Count(a => !a.B("claudeChecking") && !a.B("claudePassed") && a.O("claudeLast")?["passed"]?.GetValue<bool>() == false);
        bool allowed = MainWindow.Current.EnvPassed && snapshot.Alert is null;
        checkAccounts.IsEnabled = allowed && active == 0;
        accountSummary.Text = allowed
            ? $"通过 {passed}   ·   未通过 {failed}   ·   检测中 {active}   ·   待检测 {accounts.Count - passed - failed - active}"
            : "请先在首页开启环境防护。账号网络检测不需要等待订阅节点全部测完。";
        Ui.Ids(accountSummary, "txtAccountNetworkProgress", accountSummary.Text);
        Motion.To(accountFill, ScaleTransform.ScaleXProperty, allowed ? (passed + failed) / (double)accounts.Count : 0, Motion.State, Motion.Out);
    }

    /// <summary>读 lines.list 和 vault.list 并重画来源与节点。</summary>
    /// <returns>异步任务。</returns>
    private async Task LoadAsync()
    {
        JsonNode? lines = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "lines.list" }); // 线路
        JsonNode? vault = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "vault.list" }); // 保管库
        if (lines is null)
        {
            return;
        }

        SecretView.MaskAll();
        Dictionary<string, string> masked = []; // 记录名到打码值
        foreach (JsonObject item in vault.Arr("items"))
        {
            masked[item.S("name")] = item.S("masked");
        }

        SourceList.Children.Clear();
        List<JsonObject> sources = lines.Arr("sources"); // 来源
        sourceCount = sources.Count;
        if (sources.Count == 0)
        {
            SourceList.Children.Add(Ui.Text("还没有导入任何来源", 12, Tone.Faint));
        }

        foreach (JsonObject source in sources)
        {
            SourceList.Children.Add(BuildSource(source, masked));
        }

        nodes = lines.Arr("nodes");
        RefreshList();
        RefreshChainChoices();
    }

    /// <summary>只重读节点（检测进行中每测完一个调一次）。</summary>
    /// <returns>异步任务。</returns>
    private async Task LoadNodesAsync()
    {
        JsonNode? lines = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "lines.list" }); // 线路
        if (lines is not null)
        {
            nodes = lines.Arr("nodes");
            RefreshList();
        }
    }

    /// <summary>画一个来源条目：状态点 + 名称 · 节点数，右边导入时间；有订阅的下一行是打码值和“立即更新”（每个订阅各自更新）。</summary>
    /// <param name="source">来源。</param>
    /// <param name="masked">保管库打码值表。</param>
    /// <returns>控件。</returns>
    private UIElement BuildSource(JsonObject source, Dictionary<string, string> masked)
    {
        string id = source.S("id"); // 来源 id
        string name = source.S("name"); // 来源名
        string vaultName = source.S("vault"); // 保管库记录名
        DockPanel head = new(); // 标题行
        TextBlock time = Ui.Text(Ui.ShortTime(source.S("importedAt")), 12, Tone.Faint); // 导入时间
        time.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(time, Dock.Right);
        head.Children.Add(time);
        Border dot = Kit.Tile("", Tone.Ok, 24); // 状态小圆
        dot.CornerRadius = new CornerRadius(12);
        dot.Child = new Border { Width = 7, Height = 7, CornerRadius = new CornerRadius(4) }.Paint(Border.BackgroundProperty, Tone.Ok.Ink);
        dot.Margin = new Thickness(0, 0, 8, 0);
        head.Children.Add(dot);
        TextBlock title = Ui.Text($"{name} · {source.S("nodeCount")} 个节点", 13, null, true); // 名称
        title.VerticalAlignment = VerticalAlignment.Center;
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        head.Children.Add(title);
        StackPanel panel = new() { Margin = new Thickness(0, 0, 0, 12) }; // 内容
        panel.Children.Add(head);
        if (source.S("userInfo").Length > 0)
        {
            TextBlock info = Ui.Text(source.S("userInfo"), 12, Tone.Muted); // 流量信息
            info.Margin = new Thickness(32, 4, 0, 0);
            panel.Children.Add(info);
        }

        if (vaultName.Length > 0)
        {
            // 竖排：打码链接一行（窄时截断，按钮不被挤出卡片），「立即更新」另起一行
            StackPanel row = new() { Margin = new Thickness(32, 8, 0, 0) }; // 操作区
            row.Children.Add(new SecretView(vaultName, masked.GetValueOrDefault(vaultName, "")));
            Button refresh = Ui.Button("立即更新", "btnRefresh_" + id, async (_, _) => await RefreshAsync(name)); // 更新按钮
            refresh.HorizontalAlignment = HorizontalAlignment.Left;
            refresh.Margin = new Thickness(0, 8, 0, 0);
            row.Children.Add(refresh);
            panel.Children.Add(row);
        }

        Ui.Ids(panel, "source_" + id, name);
        return panel;
    }

    /// <summary>
    /// 重画节点清单：合格的按延迟排在上面；其余收在「未合格和待检测」里，按 检测中 → 排队 → 没过 → 待检测 排。
    /// 节点行跨刷新复用（展开状态、动画都保留），顺序没变就不动。检测进行中自动展开未合格那组（用户点过就不再自动）。
    /// </summary>
    private void RefreshList()
    {
        List<JsonObject> real = nodes.Where(n => !NodeFilter.IsPolicy(n)).ToList(); // 真节点（策略组不算）
        HashSet<string> alive = real.Select(n => n.S("id")).ToHashSet(); // 还在的节点
        foreach (string gone in views.Keys.Where(k => !alive.Contains(k)).ToList())
        {
            views.Remove(gone);
        }

        List<(NodeView View, NodeLive.Row Row, double Rank)> rows = []; // 每个节点
        foreach (JsonObject n in real)
        {
            string id = n.S("id"); // 节点 id
            if (!views.TryGetValue(id, out NodeView? view))
            {
                view = new NodeView(n, NextIndex(), DeleteResidentialAsync);
                views[id] = view;
            }

            NodeLive.Row row = view.Update(n, status); // 显示内容
            TestResult? r = results.GetValueOrDefault(id); // 延迟
            view.Latency(r?.Ok, r?.Ms ?? 0, r?.Detail ?? "", r is not null);
            rows.Add((view, row, Rank(r)));
        }

        static int Order(string phase) => phase switch { NodeLive.Running => 0, NodeLive.Queued => 1, NodeLive.Failed => 2, _ => 3 };
        List<NodeView> good = rows.Where(x => x.Row.Phase == NodeLive.Passed).OrderBy(x => x.Rank).Select(x => x.View).ToList(); // 合格
        List<NodeView> rest = rows.Where(x => x.Row.Phase != NodeLive.Passed).OrderBy(x => Order(x.Row.Phase)).ThenBy(x => x.Rank).Select(x => x.View).ToList(); // 其余
        Place(GoodList, good);
        Place(restList, rest);

        NodeLive.Progress sum = NodeLive.Sum(real, status); // 计数
        TxtGoodCount.Text = $"{good.Count} 个合格 / 共 {real.Count} 个";
        Ui.Ids(TxtGoodCount, "txtGoodCount", TxtGoodCount.Text);
        TxtSub.Text = real.Count == 0 ? "填好名称和订阅链接，点「导入」" : $"{good.Count} 个合格 / 共 {real.Count} 个";
        TxtNoGood.Text = real.Count == 0 ? "还没有节点：在左边填名称、粘贴订阅链接，再点「导入」"
            : sum.Running ? "正在检测，合格的节点会一个个出现在这里" : "还没有合格节点：点右上「完整检测」，或展开下面看每个节点没过的原因";
        TxtNoGood.Visibility = good.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RestBox.Visibility = rest.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        List<string> parts = []; // 未合格小结
        AddPart(parts, sum.Active, "检测中");
        AddPart(parts, sum.Queued, "排队");
        AddPart(parts, sum.Failed, "没过");
        AddPart(parts, sum.Untested, "待检测");
        restWord.Text = string.Join(" · ", parts);
        if (!restTouched)
        {
            bool want = sum.Running || good.Count == 0 && sum.Failed > 0; // 检测中或没有合格节点时展开
            restFold.Set(want, restFold.IsOpen != want);
        }

        RenderProgress(sum);
    }

    /// <summary>下一个自动化编号序号（节点行用）。</summary>
    /// <returns>序号。</returns>
    private int NextIndex() => nextIndex++;

    private int nextIndex = 1; // 节点行序号

    /// <summary>把节点行按顺序放进清单；顺序没变就不动（不打断动画）。</summary>
    /// <param name="list">清单。</param>
    /// <param name="order">新顺序。</param>
    private static void Place(Panel list, List<NodeView> order)
    {
        if (list.Children.Count == order.Count && order.Select((v, i) => ReferenceEquals(list.Children[i], v.Root)).All(x => x))
        {
            return;
        }

        list.Children.Clear();
        foreach (NodeView view in order)
        {
            if (view.Root.Parent is Panel old)
            {
                old.Children.Remove(view.Root); // 从另一组挪过来
            }

            list.Children.Add(view.Root);
        }
    }

    /// <summary>非零才加一段计数。</summary>
    /// <param name="parts">段落。</param>
    /// <param name="n">个数。</param>
    /// <param name="word">名字。</param>
    private static void AddPart(List<string> parts, int n, string word)
    {
        if (n > 0)
        {
            parts.Add($"{word} {n}");
        }
    }

    /// <summary>画进度卡：状态胶囊、说明、总进度条（done / total）、通过 / 没过 / 检测中 / 排队 / 待检测计数。</summary>
    /// <param name="sum">计数。</param>
    private void RenderProgress(NodeLive.Progress sum)
    {
        int all = sum.Passed + sum.Failed + sum.Queued + sum.Active + sum.Untested; // 全部节点
        progressCard.Visibility = all == 0 ? Visibility.Collapsed : Visibility.Visible;
        (string word, Tone tone) = sum.Running ? ("检测中", Tone.Warn) : sum.Untested == all ? ("还没检测", Tone.Idle) : sum.Untested > 0 ? ("部分已测", Tone.Warn) : sum.Passed > 0 ? ("已测完", Tone.Ok) : ("全部没过", Tone.Bad);
        Border pill = Kit.Pill(word, tone); // 状态
        Ui.Ids(pill, "pillCheck", "完整检测：" + word);
        pillSlot.Content = pill;

        List<string> current = status.Texts("current"); // 正在测的节点名
        string waiting = status.S("waiting"); // 排队卡住的原因
        string aborted = status.S("aborted"); // 上一轮被打断的原因
        string sub = sum.Running && current.Count == 0 && waiting.Length > 0
            ? $"排队中，还没开始：{waiting}（空出来就自动接着测）"
            : sum.Running
            ? $"共 {sum.Total} 个，已完成 {sum.Done} 个，正在同时检测 {sum.Active} 个" + (current.Count > 0 ? " · " + string.Join("、", current.Take(2)) : "")
            : aborted.Length > 0 && sum.Untested > 0 ? $"上一轮检测中断，{sum.Untested} 个没测：{aborted}"
            : sum.Untested == all ? "点右上「完整检测」：自动并行检测节点，期间也可以检测账号网络"
            : $"共 {all} 个节点：{sum.Passed} 个通过，{sum.Failed} 个没过" + (sum.Untested > 0 ? $"，{sum.Untested} 个还没测" : ""); // 说明
        progressSub.Text = sub;
        Ui.Ids(progressSub, "txtCheckSub", sub);

        int done = sum.Running ? sum.Done : sum.Passed + sum.Failed; // 进度分子
        int total = sum.Running ? Math.Max(sum.Total, 1) : Math.Max(all, 1); // 进度分母
        count.Text = sum.Running ? $"{sum.Done} / {sum.Total}" : $"{done} / {all}";
        count.Paint(TextBlock.ForegroundProperty, tone.Ink);
        Ui.Ids(count, "txtCheckProgress", sum.Running ? $"正在检测 {sum.Done} / {sum.Total}" : $"已测 {done} / {all}");
        bar.Paint(Border.BackgroundProperty, sum.Running ? "BarWarnBrush" : sum.Passed > 0 ? "BarAccentBrush" : sum.Failed > 0 ? "BarBadBrush" : "BarWarnBrush");
        Motion.To(fill, ScaleTransform.ScaleXProperty, Math.Clamp(done / (double)total, 0, 1), Motion.State, Motion.Out);

        chips.Children.Clear();
        chips.Children.Add(Chip("\ue73e", "通过", sum.Passed, Tone.Ok));
        chips.Children.Add(Chip("\ue711", "没过", sum.Failed, Tone.Bad));
        if (sum.Running || sum.Active + sum.Queued > 0)
        {
            chips.Children.Add(Chip("\ue895", "检测中", sum.Active, Tone.Warn));
            chips.Children.Add(Chip("\ue823", "排队", sum.Queued, Tone.Idle));
        }

        chips.Children.Add(Chip("\ue91f", "待检测", sum.Untested, Tone.Idle));
    }

    /// <summary>一个计数小块：图标 + 名字 + 数字。</summary>
    /// <param name="glyph">图标。</param>
    /// <param name="word">名字。</param>
    /// <param name="n">个数。</param>
    /// <param name="tone">颜色。</param>
    /// <returns>小块。</returns>
    private static Border Chip(string glyph, string word, int n, Tone tone)
    {
        StackPanel row = new() { Orientation = Orientation.Horizontal }; // 内容
        row.Children.Add(new TextBlock { Text = glyph, FontFamily = Ui.IconFont, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) }.Paint(TextBlock.ForegroundProperty, tone.Ink));
        row.Children.Add(Ui.Text(word, 12, Tone.Muted));
        TextBlock num = Ui.Text(n.ToString(), 12, n > 0 ? tone : Tone.Faint, true); // 数字
        num.Margin = new Thickness(8, 0, 0, 0);
        num.Paint(TextBlock.FontFamilyProperty, "FontMono");
        row.Children.Add(num);
        Border chip = new() { Child = row, CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(0, 0, 8, 8) }; // 小块
        chip.Paint(Border.BackgroundProperty, (n > 0 ? tone : Tone.Idle).Soft);
        Ui.Ids(chip, "chip_" + word, $"{word} {n} 个");
        return chip;
    }

    /// <summary>排序键：能用的按延迟排最前，没检测的其次，不通的最后。</summary>
    /// <param name="result">连通结果；没检测为 null。</param>
    /// <returns>越小越靠前。</returns>
    private static double Rank(TestResult? result) => result is null or { Ok: null } ? 1e6 : result.Ok == true ? result.Ms : 2e6;

    /// <summary>分段切换：订阅 / YAML / 住宅 IP。</summary>
    /// <param name="sender">分段按钮。</param>
    /// <param name="e">事件。</param>
    private void OnSegment(object sender, RoutedEventArgs e)
    {
        if (PanelUrl is null || PanelText is null || PanelRes is null || PanelName is null)
        {
            return; // XAML 初始化时 IsChecked 先触发，控件还没建好
        }

        PanelUrl.Visibility = SegUrl.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelText.Visibility = SegText.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelRes.Visibility = SegRes.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelName.Visibility = SegRes.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>连接方式切换：直连时不要选机场节点。</summary>
    /// <param name="sender">单选框。</param>
    /// <param name="e">事件。</param>
    private void OnResMode(object sender, RoutedEventArgs e)
    {
        if (PanelChain is not null)
        {
            PanelChain.Visibility = RadChain.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    /// <summary>链式下拉：只列合格的机场固定节点（不含住宅和策略组）。</summary>
    private void RefreshChainChoices()
    {
        string keep = (CmbChain.SelectedItem as ComboBoxItem)?.Tag as string ?? ""; // 之前选的
        CmbChain.Items.Clear();
        foreach (JsonObject n in NodeFilter.Choosable(nodes).Where(n => n.S("tag").Length == 0))
        {
            CmbChain.Items.Add(new ComboBoxItem { Content = n.S("name"), Tag = n.S("id") });
        }

        ComboBoxItem? pick = CmbChain.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == keep) ?? CmbChain.Items.OfType<ComboBoxItem>().FirstOrDefault(); // 选中项
        CmbChain.SelectedItem = pick;
    }

    /// <summary>导入住宅 IP（residential.import）；账号密码只经管道进保管库。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private async void OnImportResidential(object sender, RoutedEventArgs e)
    {
        string text = TxtResText.Text.Trim(); // 住宅文本
        if (text.Length == 0)
        {
            MainWindow.Current.ReportError("请粘贴住宅 IP，每行一条。");
            return;
        }

        bool chain = RadChain.IsChecked == true; // 链式
        string chainId = (CmbChain.SelectedItem as ComboBoxItem)?.Tag as string ?? ""; // 机场节点
        if (chain && chainId.Length == 0)
        {
            MainWindow.Current.ReportError("链式需要先有一个合格的机场节点：先导入订阅并等检测完成，或改选直连。");
            return;
        }

        JsonObject request = new() { ["cmd"] = "residential.import", ["text"] = text, ["mode"] = chain ? "chain" : "direct" }; // 请求
        if (chain)
        {
            request["chain"] = chainId;
        }

        JsonNode? data = await MainWindow.Current.CallAsync(request); // 响应
        if (data is null)
        {
            return;
        }

        TxtResText.Clear();
        List<string> rejected = data.Texts("rejected"); // 拒绝的行
        MainWindow.Current.Info($"已导入住宅 IP {data.S("imported")} 条" + (rejected.Count > 0 ? $"，{rejected.Count} 条格式不对（{string.Join("；", rejected.Take(3))}）" : ""));
        await LoadAsync();
        await StartCheckAsync("residential");
    }

    /// <summary>选 YAML 文件，读进文本框并导入。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private async void OnUploadYaml(object sender, RoutedEventArgs e)
    {
        Microsoft.Win32.OpenFileDialog dialog = new() { Filter = "Clash 配置 (*.yaml;*.yml;*.txt)|*.yaml;*.yml;*.txt|所有文件 (*.*)|*.*" }; // 选文件框
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        string text; // 文件内容
        try
        {
            text = await File.ReadAllTextAsync(dialog.FileName);
        }
        catch (IOException ex)
        {
            MainWindow.Current.ReportError("读文件失败：" + ex.Message);
            return;
        }

        TxtNodeText.Text = text;
        if (TxtSourceName.Text.Trim().Length == 0)
        {
            TxtSourceName.Text = Path.GetFileNameWithoutExtension(dialog.FileName);
        }

        OnImportText(this, new RoutedEventArgs());
    }

    /// <summary>立即更新某来源的订阅（lines.refresh），更新后该来源节点的检测结果重置，自动重新检测。</summary>
    /// <param name="sourceName">来源名。</param>
    /// <returns>异步任务。</returns>
    private async Task RefreshAsync(string sourceName)
    {
        MainWindow.Current.Info($"正在更新订阅 {sourceName}…");
        JsonNode? data = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "lines.refresh", ["name"] = sourceName }); // 响应
        if (data is not null)
        {
            MainWindow.Current.Info($"订阅 {sourceName} 已更新：{Summary(data)}");
            await LoadAsync();
            await StartCheckAsync(null);
            await TestAllAsync();
        }
    }

    /// <summary>导入结果的一句话摘要。</summary>
    /// <param name="data">响应 data。</param>
    /// <returns>摘要文字。</returns>
    private static string Summary(JsonNode data) =>
        $"节点 {data.S("nodes")} 个，忽略 {(data["ignored"] as JsonArray)?.Count ?? 0} 个，拒绝 {(data["rejected"] as JsonArray)?.Count ?? 0} 个";

    /// <summary>是不是一条 http(s) 订阅链接（整段无空白）。</summary>
    /// <param name="text">文字。</param>
    /// <returns>是链接。</returns>
    internal static bool IsUrl(string text) =>
        !text.Any(char.IsWhiteSpace) && Uri.TryCreate(text, UriKind.Absolute, out Uri? uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    /// <summary>来源名：没填就起名「订阅 N」。</summary>
    /// <returns>来源名。</returns>
    private string SourceName()
    {
        string name = TxtSourceName.Text.Trim(); // 填的名字
        return name.Length > 0 ? name : $"订阅 {sourceCount + 1}";
    }

    /// <summary>导入订阅链接（只在点「导入」时调用；粘贴不会自动导入）。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private async void OnImportUrl(object sender, RoutedEventArgs e)
    {
        string name = SourceName(); // 来源名
        string url = PwdUrl.Password.Trim(); // 订阅链接
        if (!IsUrl(url))
        {
            MainWindow.Current.ReportError("请在订阅链接框里粘贴 http(s) 开头的订阅链接。");
            return;
        }

        PwdUrl.Clear();
        TxtSourceName.Clear();
        MainWindow.Current.Info($"正在导入 {name}…");
        JsonNode? data = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "lines.import", ["name"] = name, ["url"] = url }); // 响应
        if (data is not null)
        {
            MainWindow.Current.Info($"已导入 {name}：{Summary(data)}");
            await LoadAsync();
            await StartCheckAsync(null);
            await TestAllAsync();
        }
    }

    /// <summary>导入节点文本（粘贴或上传的 Clash YAML）。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private async void OnImportText(object sender, RoutedEventArgs e)
    {
        string name = SourceName(); // 来源名
        string text = TxtNodeText.Text.Trim(); // 节点文本
        if (text.Length == 0)
        {
            MainWindow.Current.ReportError("请粘贴节点文本。");
            return;
        }

        JsonNode? data = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "lines.import", ["name"] = name, ["text"] = text }); // 响应
        if (data is not null)
        {
            TxtNodeText.Clear();
            TxtSourceName.Clear();
            MainWindow.Current.Info($"已导入 {name}：{Summary(data)}");
            await LoadAsync();
            await StartCheckAsync(null);
            await TestAllAsync();
        }
    }


    /// <summary>刷新延迟（lines.test）。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private async void OnTestAll(object sender, RoutedEventArgs e) => await TestAllAsync();

    /// <summary>刷新全部节点的延迟：分批（每批 20 个）、最多 3 批同时跑；同一时间只跑一次。</summary>
    /// <returns>异步任务。</returns>
    private async Task TestAllAsync()
    {
        List<string> ids = nodes.Where(n => !NodeFilter.IsPolicy(n)).Select(n => n.S("id")).ToList(); // 要测的节点
        if (testing || ids.Count == 0)
        {
            return;
        }

        testing = true;
        MainWindow.Current.Info($"正在测 {ids.Count} 个节点的延迟…");
        try
        {
            using SemaphoreSlim gate = new(TestParallel); // 并发闸
            await Task.WhenAll(ids.Chunk(TestChunk).Select(chunk => TestChunkAsync(chunk, gate)));
            MainWindow.Current.Info($"延迟刷新完成：{results.Values.Count(r => r.Ok == true)} 个能连上，{results.Values.Count(r => r.Ok == false)} 个超时或不通。");
        }
        finally
        {
            testing = false;
        }
    }

    /// <summary>测一批节点的延迟，结果写进表。</summary>
    /// <param name="chunk">这一批的节点 id。</param>
    /// <param name="gate">并发闸。</param>
    /// <returns>异步任务。</returns>
    private async Task TestChunkAsync(string[] chunk, SemaphoreSlim gate)
    {
        await gate.WaitAsync();
        try
        {
            JsonArray ids = new(chunk.Select(i => (JsonNode)JsonValue.Create(i)!).ToArray()); // 这批 id
            JsonNode? data = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "lines.test", ["ids"] = ids }); // 响应
            foreach (JsonObject item in data.Arr("items"))
            {
                bool? ok = item["ok"] is null ? null : item.B("ok"); // 通没通
                double ms = double.TryParse(item.S("ms"), System.Globalization.CultureInfo.InvariantCulture, out double v) ? v : 0; // 延迟
                results[item.S("id")] = new TestResult(ok, ms, item.S("detail"));
            }

            RefreshList();
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>点「完整检测」：检测全部节点。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private async void OnCheckAll(object sender, RoutedEventArgs e) => await StartCheckAsync(null);

    /// <summary>开始完整检测（lines.check），立刻读一次进度并开轮询。</summary>
    /// <param name="source">只检测这个来源；null 是全部。</param>
    /// <returns>异步任务。</returns>
    private async Task StartCheckAsync(string? source)
    {
        JsonObject request = new() { ["cmd"] = "lines.check" }; // 请求
        if (source is not null)
        {
            request["source"] = source;
        }

        JsonNode? data = await MainWindow.Current.CallAsync(request); // 响应
        if (data is null)
        {
            return;
        }

        restTouched = false; // 新一轮：自动展开未合格那组，让人看到每个节点的进度
        await PollCheckAsync();
    }

    /// <summary>
    /// 读完整检测进度（Guard 没有推送，只在检测中每秒读一次）：每个节点的排队 / 检测中第几步立刻重画；
    /// 测完一个就重读节点拿它的结论；整轮结束停轮询再重读一次。
    /// </summary>
    /// <returns>异步任务。</returns>
    private async Task PollCheckAsync()
    {
        if (polling)
        {
            return; // 上一次还没回来（管道慢时计时器不叠请求）
        }

        polling = true;
        try
        {
            await PollOnceAsync();
        }
        finally
        {
            polling = false;
        }
    }

    /// <summary>读一次进度并重画（见 <see cref="PollCheckAsync"/>）。</summary>
    /// <returns>异步任务。</returns>
    private async Task PollOnceAsync()
    {
        JsonNode? next = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "lines.checkStatus" }); // 进度
        bool was = status.B("running"); // 之前在测
        status = next;
        if (next is not null && next.B("running"))
        {
            progressTimer.Start();
            int done = next.I("done", 0); // 测完几个
            if (done != lastDone)
            {
                lastDone = done;
                await LoadNodesAsync(); // 有新结论
                return;
            }

            RefreshList();
            return;
        }

        progressTimer.Stop();
        lastDone = -1;
        if (was)
        {
            await LoadAsync(); // 刚测完：拿最终结论
            int good = nodes.Count(NodeFilter.IsQualified); // 合格数
            MainWindow.Current.Info($"完整检测结束：{good} 个节点合格");
            return;
        }

        RefreshList();
    }

    /// <summary>删除一条住宅 IP：先确认；Guard 同时清掉保管库里的账密，有账号在用时 Guard 拒绝并说明是哪个账号。</summary>
    /// <param name="nodeId">节点 id。</param>
    /// <param name="nodeName">节点名。</param>
    /// <returns>异步任务。</returns>
    private async Task DeleteResidentialAsync(string nodeId, string nodeName)
    {
        if (MessageBox.Show($"删除「{nodeName}」？\n保管库里它的账号密码会一并清除，不能恢复。", "删除住宅 IP", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
        {
            return;
        }

        JsonNode? data = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "residential.remove", ["id"] = nodeId }); // 响应（被账号用着时 Guard 报错，CallAsync 会显示原因）
        if (data is null)
        {
            return;
        }

        MainWindow.Current.Info($"已删除 {nodeName}，账号密码已从保管库清除");
        await LoadAsync();
    }
}
