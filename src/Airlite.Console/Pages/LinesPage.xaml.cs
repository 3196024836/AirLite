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
    private Dictionary<string, string> sourcesById = [];
    private Window? importDialog;
    private int listRevision;
    private bool listAvailable;
    private bool importing;
    private bool startingCheck;
    private sealed record NodeRow(string Id, string Name, string Source, string Exit, string Delay, string Result, string Phase);
    private readonly System.Windows.Threading.DispatcherTimer progressTimer = new() { Interval = TimeSpan.FromSeconds(1) }; // 完整检测进度（只在检测中才开）
    private readonly ScaleTransform fill = new(0, 1); // 总进度条长度
    private readonly Border bar = new() { Height = 6, CornerRadius = new CornerRadius(3), RenderTransformOrigin = new Point(0, 0.5) }; // 总进度条
    private readonly TextBlock count = new() { FontSize = 13, FontWeight = FontWeights.SemiBold, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center }; // done / total
    private readonly TextBlock progressSub = Ui.Text("", 12, Tone.Muted); // 进度说明
    private readonly ContentControl pillSlot = new() { VerticalAlignment = VerticalAlignment.Center, Focusable = false }; // 状态胶囊
    private readonly WrapPanel chips = new() { Margin = new Thickness(0, 12, 0, 0) }; // 计数小块
    private readonly Border progressCard; // 进度卡
    private List<JsonObject> nodes = []; // 最近读到的节点
    private JsonNode? status; // 最近读到的检测进度
    private int sourceCount; // 已有来源个数（给没填名字的新来源起名用）
    private int lastDone = -1; // 上次轮询时测完的个数（变了就重读节点）
    private bool testing; // 正在测延迟
    private bool polling; // 正在读检测进度

    public LinesPage()
    {
        InitializeComponent();
        progressTimer.Tick += async (_, _) => await PollCheckAsync();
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
        ProgressSlot.Content = progressCard;
    }

    private void OnOpenImport(object sender, RoutedEventArgs e)
    {
        FormParking.Content = null;
        ImportError.Text = "";
        Window dialog = new()
        {
            Owner = MainWindow.Current, Title = "导入订阅", Width = 540, SizeToContent = SizeToContent.Height,
            MaxHeight = Math.Max(420, MainWindow.Current.ActualHeight - 48), ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            FontFamily = FontFamily, FontSize = FontSize
        };
        dialog.Paint(Window.BackgroundProperty, "SurfaceBrush").Paint(Window.ForegroundProperty, "InkBrush");
        ScrollViewer scroll = new() { Content = ImportForm, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        dialog.Content = scroll;
        dialog.PreviewKeyDown += (_, key) =>
        {
            if (key.Key != System.Windows.Input.Key.Escape || importing) return;
            key.Handled = true;
            dialog.Close();
        };
        importDialog = dialog;
        dialog.Closing += (_, e) => e.Cancel = importing && MainWindow.Current.Latest is not null;
        try
        {
            dialog.ShowDialog();
        }
        finally
        {
            importDialog = null;
            scroll.Content = null;
            FormParking.Content = ImportForm;
            PwdUrl.Clear();
            TxtNodeText.Clear();
            TxtResText.Clear();
            TxtSourceName.Clear();
        }
    }

    /// <summary>页面显示时读线路；还在检测就接着显示进度；还有节点没测过延迟就补测一次。</summary>
    public void OnShown() => _ = ShowAsync();

    /// <summary>读列表和检测进度，再给还没有延迟结果的节点补测。</summary>
    /// <returns>异步任务。</returns>
    private async Task ShowAsync()
    {
        await LoadAsync();
        if (!IsVisible || changingMode || !listAvailable) return;
        await PollCheckAsync();
        if (IsVisible && nodes.Any(n => !NodeFilter.IsPolicy(n) && !results.ContainsKey(n.S("id"))))
        {
            await TestAllAsync();
        }
    }

    void IPage.OnSnapshot(Snapshot snapshot) { }

    private string exitMode = "";
    private int modeRevision;
    private bool changingMode;

    private void ShowMode(string mode)
    {
        exitMode = mode;
        FixedMode.IsChecked = mode == "fixed-ip";
        VariableMode.IsChecked = mode == "variable";
        ModeBar.IsEnabled = mode is "fixed-ip" or "variable";
        ModeHint.Text = mode == "fixed-ip"
            ? "完整检测时采样 3 次，只保留 IP 一致的节点。以后变化仍会停用线路。"
            : "适合轮换线路。不要求 IP 固定，仍检查专属线路和 Claude 环境。";
    }

    private async void OnMode(object sender, RoutedEventArgs e)
    {
        string mode = (string)((RadioButton)sender).Tag;
        if (mode == exitMode) return;
        if (changingMode || startingCheck || status.B("running"))
        {
            ShowMode(exitMode);
            ModeBar.IsEnabled = false;
            return;
        }
        string before = exitMode;
        if (MainWindow.Current.Latest?.Sessions.Any(Snapshot.HasBrowser) == true)
        {
            ShowMode(before);
            MainWindow.Current.Info("请先关闭正在运行的浏览器，再切换全局出口模式。账号不会自动改绑。");
            return;
        }
        int affected = MainWindow.Current.Latest?.Configs.Count(x => !Snapshot.IsDiscarded(x)) ?? 0;
        if (affected > 0 && !MainWindow.Current.Confirm("切换出口模式",
            $"此设置对全部 {affected} 个账号生效。节点将按新模式筛选，不合格的节点不能用于新开浏览器。不会自动改绑。", "切换模式"))
        {
            ShowMode(before);
            return;
        }
        changingMode = true;
        modeRevision++;
        SourceList.IsEnabled = OpenImport.IsEnabled = CheckAll.IsEnabled = ModeBar.IsEnabled = false;
        try
        {
            JsonNode? saved = await MainWindow.Current.CallAsync(new JsonObject
            {
                ["cmd"] = "settings.set", ["changes"] = new JsonObject { ["defaultExitPolicy"] = mode },
            });
            if (saved.S("defaultExitPolicy") != mode) return;
            exitMode = mode;
            status = null;
            nodes.Clear();
            RefreshList();
            await LoadNodesAsync();
            RefreshChainChoices();
            if (nodes.Any(n => !NodeFilter.IsPolicy(n) && NodeFilter.State(n) == "pending"))
            {
                await StartCheckAsync(null);
            }
            MainWindow.Current.Info(mode == "fixed-ip" ? "已切到固定模式，只有采样一致的节点可选。" : "已切到可变模式，仍须通过线路和 Claude 检测。");
        }
        finally
        {
            modeRevision++;
            changingMode = false;
            ShowMode(exitMode == mode ? mode : before);
            RefreshList();
        }
    }

    /// <summary>读 lines.list 和 vault.list 并重画来源与节点。</summary>
    /// <returns>异步任务。</returns>
    private async Task LoadAsync()
    {
        int revision = modeRevision;
        int request = ++listRevision;
        Task<JsonNode?> list = MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "lines.list" });
        Task<JsonNode?> masks = MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "vault.list" });
        JsonNode? lines = await list;
        JsonNode? vault = await masks;
        if (revision != modeRevision || request != listRevision || changingMode) return;
        listAvailable = lines is not null;
        if (lines is null)
        {
            nodes.Clear();
            RefreshList();
            SourceList.IsEnabled = ModeBar.IsEnabled = CheckAll.IsEnabled = false;
            TxtNoGood.Text = "未能读取订阅，请重新进入本页重试。";
            return;
        }

        ShowMode(lines.S("exitPolicy"));
        SecretView.MaskAll();
        Dictionary<string, string> masked = []; // 记录名到打码值
        foreach (JsonObject item in vault.Arr("items"))
        {
            masked[item.S("name")] = item.S("masked");
        }

        SourceList.Children.Clear();
        List<JsonObject> sources = lines.Arr("sources"); // 来源
        sourceCount = sources.Count;
        sourcesById = sources.ToDictionary(a => a.S("id"), a => a.S("name"));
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
        int revision = modeRevision;
        int request = listRevision;
        JsonNode? lines = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "lines.list" }); // 线路
        if (revision != modeRevision || request != listRevision) return;
        listAvailable = lines is not null && lines.S("exitPolicy") == exitMode;
        nodes = listAvailable ? lines.Arr("nodes") : [];
        RefreshList();
        if (!listAvailable) TxtNoGood.Text = "未能读取当前出口模式的节点，请重新进入本页重试。";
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
        DockPanel row = new() { MinHeight = 58, LastChildFill = true };
        if (id != "residential")
        {
            Button remove = Ui.Button("删除", "btnRemoveSource_" + id, async (_, _) =>
            {
                var ids = nodes.Where(n => n.S("source") == id).Select(n => n.S("id")).ToHashSet();
                var users = MainWindow.Current.Latest?.Configs.Where(a => !Snapshot.IsDiscarded(a) && ids.Contains(a.S("nodeId"))).ToList() ?? [];
                if (users.Count > 0)
                {
                    string names = string.Join("、", users.Select(a => a.S("name")));
                    if (MainWindow.Current.Confirm("来源正在使用", $"「{name}」正由 {names} 使用。先改绑才能删除。", "前往账号详情"))
                    {
                        MainWindow.Current.OpenAccount(users[0].S("id"));
                    }
                    return;
                }
                string question = $"删除「{name}」及其 {source.S("nodeCount")} 个节点？保存的订阅链接也会删除。";
                if (!MainWindow.Current.Confirm("删除来源", question, "确认删除"))
                {
                    return;
                }
                int index = SourceList.Children.IndexOf(row);
                row.IsEnabled = false;
                JsonNode? data = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "lines.remove", ["id"] = id });
                row.IsEnabled = true;
                if (data is null)
                {
                    return;
                }
                MainWindow.Current.Info(data.B("removed") ? $"已删除来源「{name}」" : "来源已不存在，已刷新列表");
                await LoadAsync();
                if (IsVisible && sourceCount > 0 && SourceList.Children[Math.Clamp(index, 0, sourceCount - 1)] is FrameworkElement next)
                {
                    next.MoveFocus(new System.Windows.Input.TraversalRequest(System.Windows.Input.FocusNavigationDirection.First));
                }
                else if (IsVisible)
                {
                    OpenImport.Focus();
                }
            }, "GhostButton");
            DockPanel.SetDock(remove, Dock.Right);
            row.Children.Add(remove.Paint(Control.ForegroundProperty, "BadBrush"));
            if (vaultName.Length > 0)
            {
                Button refresh = Ui.Button("更新", "btnRefresh_" + id, async (_, _) => await RefreshAsync(name), "GhostButton");
                DockPanel.SetDock(refresh, Dock.Right);
                row.Children.Add(refresh);
                Expander show = new() { Header = "订阅链接", VerticalAlignment = VerticalAlignment.Center, MaxWidth = 360,
                    Content = new SecretView(vaultName, masked.GetValueOrDefault(vaultName, "")) };
                DockPanel.SetDock(show, Dock.Right);
                row.Children.Add(show.Paint(Control.ForegroundProperty, "MutedBrush"));
            }
        }
        TextBlock meta = Ui.Text($"{source.S("nodeCount")} 个节点    {Ui.ShortTime(source.S("importedAt"))}", 13, Tone.Muted);
        meta.VerticalAlignment = VerticalAlignment.Center;
        meta.Margin = new Thickness(12, 0, 24, 0);
        meta.ToolTip = source.S("userInfo");
        DockPanel.SetDock(meta, Dock.Right);
        row.Children.Add(meta);
        Border icon = Kit.Tile("\ue968", Tone.Accent, 36);
        icon.Margin = new Thickness(0, 0, 12, 0);
        icon.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(icon);
        TextBlock title = Ui.Text(name, 14, null, true);
        title.ToolTip = name;
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        title.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(title);
        Ui.Ids(row, "source_" + id, name);
        return row;
    }

    private void OnFilter(object sender, RoutedEventArgs e) => FilterRows();

    private void FilterRows()
    {
        if (NodeTable.ItemsSource is null)
        {
            return;
        }
        var view = System.Windows.Data.CollectionViewSource.GetDefaultView(NodeTable.ItemsSource);
        view.Filter = item => item is NodeRow row && (FilterAll.IsChecked == true ||
            row.Phase == (FilterGood.IsChecked == true ? NodeLive.Passed : NodeLive.Failed));
        TxtNoGood.Visibility = view.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        TxtNoGood.Text = nodes.Count == 0 ? "还没有节点，点击「导入订阅」开始。" : "没有符合条件的节点。";
    }

    private void OnNodeSelected(object sender, SelectionChangedEventArgs e)
    {
        SelectedNode.Content = null;
        if (NodeTable.SelectedItem is NodeRow item && nodes.FirstOrDefault(n => n.S("id") == item.Id) is { } node)
        {
            NodeView detail = new(node, NodeTable.SelectedIndex + 1, DeleteResidentialAsync);
            detail.Update(node, status);
            TestResult? delay = results.GetValueOrDefault(item.Id);
            detail.Latency(delay?.Ok, delay?.Ms ?? 0, delay?.Detail ?? "", delay is not null);
            SelectedNode.Content = detail.Root;
        }
    }

    private void RefreshList()
    {
        List<JsonObject> real = nodes.Where(n => !NodeFilter.IsPolicy(n)).ToList();
        var rows = new List<NodeRow>(real.Count);
        foreach (JsonObject node in real.OrderBy(n => Rank(results.GetValueOrDefault(n.S("id")))))
        {
            string id = node.S("id");
            NodeLive.Row state = NodeLive.Of(node, status);
            TestResult? result = results.GetValueOrDefault(id);
            string delay = result is null ? "未测" : NodeFilter.Latency(result.Ok, result.Ms, result.Detail).Text;
            var check = node.O("check");
            string ip = check.O("exit").S("ip");
            rows.Add(new NodeRow(id, node.S("name"), sourcesById.GetValueOrDefault(node.S("source"), node.S("type")),
                check.B("unstable") ? "采样有变化" : ip.Length > 0 ? ip : "—", delay, state.Word, state.Phase));
        }
        string? keep = (NodeTable.SelectedItem as NodeRow)?.Id;
        NodeTable.ItemsSource = rows;
        NodeLive.Progress sum = NodeLive.Sum(real, status);
        FilterAll.Content = $"全部  {rows.Count}";
        FilterGood.Content = $"可用  {sum.Passed}";
        FilterBad.Content = $"未通过  {sum.Failed}";
        FilterRows();
        if (keep is not null)
        {
            NodeTable.SelectedItem = rows.FirstOrDefault(a => a.Id == keep);
        }
        MainWindow.Current.CheckingNodes = sum.Running || startingCheck || changingMode;
        bool idle = !sum.Running && !startingCheck && !changingMode;
        OpenImport.IsEnabled = idle;
        SourceList.IsEnabled = CheckAll.IsEnabled = idle && listAvailable;
        ModeBar.IsEnabled = idle && listAvailable && exitMode is "fixed-ip" or "variable";
        RenderProgress(sum);
    }

    private void RenderProgress(NodeLive.Progress sum)
    {
        int all = sum.Passed + sum.Failed + sum.Queued + sum.Active + sum.Untested; // 全部节点
        progressCard.Visibility = sum.Running ? Visibility.Visible : Visibility.Collapsed;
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
            ImportError.Text = "请粘贴住宅 IP，每行一条。";
            return;
        }

        bool chain = RadChain.IsChecked == true; // 链式
        string chainId = (CmbChain.SelectedItem as ComboBoxItem)?.Tag as string ?? ""; // 机场节点
        if (chain && chainId.Length == 0)
        {
            ImportError.Text = "链式需要先有一个合格的机场节点：先导入订阅并等检测完成，或改选直连。";
            return;
        }

        JsonObject request = new() { ["cmd"] = "residential.import", ["text"] = text, ["mode"] = chain ? "chain" : "direct" }; // 请求
        if (chain)
        {
            request["chain"] = chainId;
        }

        JsonNode? data = await SubmitImportAsync(request);
        if (data is null) return;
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

    /// <summary>导入订阅链接（只在点「导入并检测」时调用；粘贴不会自动导入）。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private async void OnImportUrl(object sender, RoutedEventArgs e)
    {
        string name = SourceName(); // 来源名
        string url = PwdUrl.Password.Trim(); // 订阅链接
        if (!IsUrl(url))
        {
            ImportError.Text = "请在订阅链接框里粘贴 http(s) 开头的订阅链接。";
            return;
        }

        MainWindow.Current.Info($"正在导入 {name}…");
        JsonNode? data = await SubmitImportAsync(new JsonObject { ["cmd"] = "lines.import", ["name"] = name, ["url"] = url }); // 响应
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
            ImportError.Text = "请粘贴节点文本。";
            return;
        }

        JsonNode? data = await SubmitImportAsync(new JsonObject { ["cmd"] = "lines.import", ["name"] = name, ["text"] = text }); // 响应
        if (data is not null)
        {

            MainWindow.Current.Info($"已导入 {name}：{Summary(data)}");
            await LoadAsync();
            await StartCheckAsync(null);
            await TestAllAsync();
        }
    }


    private async Task<JsonNode?> SubmitImportAsync(JsonObject request)
    {
        if (importing || importDialog is not Window dialog) return null;
        importing = true;
        ImportError.Text = "正在导入…";
        ImportForm.IsEnabled = false;
        try
        {
            string? failure = null; // 不从全局横幅读取，避免被并发命令覆盖
            JsonNode? result = await MainWindow.Current.CallAsync(request, message => failure = message);
            if (dialog != importDialog) return null;
            if (result is null)
            {
                ImportError.Text = failure ?? "导入未完成。输入已保留，可直接重试。";
                return null;
            }
            importing = false;
            dialog.Close();
            return result;
        }
        finally
        {
            importing = false;
            ImportForm.IsEnabled = true;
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
        if (startingCheck || status.B("running")) return;
        startingCheck = true;
        RefreshList();
        try
        {
            JsonObject request = new() { ["cmd"] = "lines.check" };
            if (source is not null) request["source"] = source;
            JsonNode? data = await MainWindow.Current.CallAsync(request);
            if (data is null) return;
            lastDone = -1;
            await PollOnceAsync();
            if (status is not null && !status.B("running")) await LoadNodesAsync();
        }
        finally
        {
            startingCheck = false;
            RefreshList();
        }
    }

    /// <summary>
    /// 读完整检测进度（Guard 没有推送，只在检测中每秒读一次）：每个节点的排队 / 检测中第几步立刻重画；
    /// 测完一个就重读节点拿它的结论；整轮结束停轮询再重读一次。
    /// </summary>
    /// <returns>异步任务。</returns>
    private async Task PollCheckAsync()
    {
        if (polling || startingCheck || changingMode)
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
        int revision = modeRevision;
        JsonNode? next = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "lines.checkStatus" });
        if (revision != modeRevision) return;
        if (next is null)
        {
            progressTimer.Stop();
            status = null;
            listAvailable = false;
            nodes.Clear();
            RefreshList();
            ModeBar.IsEnabled = CheckAll.IsEnabled = false;
            return;
        }
        bool was = status.B("running"); // 之前在测
        status = next;
        if (next.B("running"))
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
