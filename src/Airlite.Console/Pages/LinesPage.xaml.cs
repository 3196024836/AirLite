using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;

namespace AirLite.Gui.Pages;

/// <summary>订阅页：订阅链接 / Clash YAML / 住宅 IP 三种导入；节点表默认只列合格节点（带分数和延迟），可展开未合格；点一行看每项检测结果。</summary>
public partial class LinesPage : UserControl, IPage
{
    /// <summary>延迟条满格对应的毫秒数。</summary>
    private const double BarFullMs = 250;

    /// <summary>延迟条宽度（像素）。</summary>
    private const double BarMaxWidth = 90;

    /// <summary>每批测多少个节点。</summary>
    private const int TestChunk = 20;

    /// <summary>同时跑几批。</summary>
    private const int TestParallel = 3;

    /// <summary>节点表的一行。</summary>
    /// <param name="Id">节点 id。</param>
    /// <param name="Tag">标签（住宅）。</param>
    /// <param name="Name">节点名。</param>
    /// <param name="Type">类型。</param>
    /// <param name="Udp">是否支持 UDP（“是/否”）。</param>
    /// <param name="UdpMark">UDP 列图标。</param>
    /// <param name="Result">延迟文字。</param>
    /// <param name="BarWidth">延迟条宽度。</param>
    /// <param name="Level">延迟颜色档：ok / warn / bad / none。</param>
    /// <param name="ScoreText">合格列文字。</param>
    /// <param name="ScoreLevel">合格列颜色档。</param>
    /// <param name="Reason">未合格原因。</param>
    private sealed record NodeRow(string Id, string Tag, string Name, string Type, string Udp, string UdpMark, string Result, double BarWidth, string Level, string ScoreText, string ScoreLevel, string Reason);

    /// <summary>一个节点的连通结果。</summary>
    /// <param name="Ok">通没通；null 是没测或 UDP。</param>
    /// <param name="Ms">延迟毫秒。</param>
    /// <param name="Detail">说明。</param>
    private sealed record TestResult(bool? Ok, double Ms, string Detail);

    /// <summary>连通结果：节点 id 到结果。</summary>
    private readonly Dictionary<string, TestResult> results = []; // 检测结果

    /// <summary>最近读到的节点。</summary>
    private List<JsonObject> nodes = []; // 节点列表

    /// <summary>已有来源个数（给没填名字的新来源起名用）。</summary>
    private int sourceCount; // 来源数

    /// <summary>正在测延迟。</summary>
    private bool testing; // 检测中

    /// <summary>未合格节点是否展开。</summary>
    private bool showUnqualified; // 展开未合格

    /// <summary>当前选中的节点 id。</summary>
    private string selectedId = ""; // 选中节点

    /// <summary>完整检测进度轮询（只在检测中才开）。</summary>
    private readonly System.Windows.Threading.DispatcherTimer progressTimer = new() { Interval = TimeSpan.FromSeconds(1) }; // 进度计时

    /// <summary>创建页面：订阅框粘贴即导入。</summary>
    public LinesPage()
    {
        InitializeComponent();
        DataObject.AddPastingHandler(PwdUrl, OnPasteUrl);
        progressTimer.Tick += async (_, _) => await PollCheckAsync();
    }

    /// <summary>页面显示时读线路和保管库；还有节点没测过延迟就补测一次（每个节点都要显示延迟）。</summary>
    public void OnShown() => _ = ShowAsync();

    /// <summary>读列表，再给还没有延迟结果的节点补测。</summary>
    /// <returns>异步任务。</returns>
    private async Task ShowAsync()
    {
        await LoadAsync();
        if (nodes.Any(n => !NodeFilter.IsPolicy(n) && !results.ContainsKey(n.S("id"))))
        {
            await TestAllAsync();
        }
    }

    /// <summary>订阅页不看快照，合格状态来自 lines.list 的 check 字段。</summary>
    /// <param name="snapshot">快照。</param>
    void IPage.OnSnapshot(Snapshot snapshot)
    {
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
        RefreshGrid();
        RefreshChainChoices();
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

    /// <summary>重画节点表：默认只列合格节点，展开后后面接未合格的；延迟条按 0–250ms 映射。</summary>
    private void RefreshGrid()
    {
        List<JsonObject> good = nodes.Where(NodeFilter.IsQualified).OrderBy(n => Rank(results.GetValueOrDefault(n.S("id")))).ToList(); // 合格
        List<JsonObject> rest = nodes.Where(n => !NodeFilter.IsQualified(n)).ToList(); // 未合格
        int pending = rest.Count(n => NodeFilter.State(n) is "pending" or "running"); // 待检测
        NodeGrid.ItemsSource = good.Concat(showUnqualified ? rest : []).Select(ToRow).ToList();
        TxtNoNodes.Visibility = nodes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        BtnUnqualified.Visibility = rest.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        BtnUnqualified.Content = (showUnqualified ? "收起" : "展开") + $"未合格 {rest.Count} 个" + (pending > 0 ? $"（含待检测 {pending} 个）" : "");
        TxtSub.Text = nodes.Count == 0 ? "粘贴订阅链接就自动导入并检测" : $"{good.Count} 个合格 / 共 {nodes.Count} 个";
        ShowDetail(nodes.FirstOrDefault(n => n.S("id") == selectedId));
    }

    /// <summary>把节点转成表格行。</summary>
    /// <param name="n">节点。</param>
    /// <returns>表格行。</returns>
    private NodeRow ToRow(JsonObject n)
    {
        bool udp = n.B("udp"); // 支持 UDP
        TestResult? r = results.GetValueOrDefault(n.S("id")); // 连通结果
        (string text, string level) = r is null ? ("未检测", "none") : NodeFilter.Latency(r.Ok, r.Ms, r.Detail); // 延迟文字
        double width = r is { Ok: true } ? Math.Clamp(r.Ms / BarFullMs, 0.05, 1) * BarMaxWidth : 0; // 条宽
        JsonObject? check = n.O("check"); // 检测结果
        string score = check.S("score"); // 分数
        (string scoreText, string scoreLevel) = NodeFilter.State(n) switch
        {
            "passed" => (score.Length > 0 ? $"合格 · {score} 分" : "合格", "ok"),
            "failed" => ("未合格", "bad"),
            "running" => ("检测中", "warn"),
            _ => ("待检测", "none"),
        }; // 合格列
        return new NodeRow(n.S("id"), n.S("tag"), n.S("name"), n.S("type"), udp ? "是" : "否", udp ? "\uE73E" : "\uE738", text, width, level, scoreText, scoreLevel, check.S("reason"));
    }

    /// <summary>排序键：能用的按延迟排最前，没检测的其次，不通的最后。</summary>
    /// <param name="result">连通结果；没检测为 null。</param>
    /// <returns>越小越靠前。</returns>
    private static double Rank(TestResult? result) => result is null or { Ok: null } ? 1e6 : result.Ok == true ? result.Ms : 2e6;

    /// <summary>选中一行：显示详情。</summary>
    /// <param name="sender">表格。</param>
    /// <param name="e">事件。</param>
    private void OnNodeSelected(object sender, SelectionChangedEventArgs e)
    {
        if (NodeGrid.SelectedItem is NodeRow row)
        {
            selectedId = row.Id;
            ShowDetail(nodes.FirstOrDefault(n => n.S("id") == selectedId));
        }
    }

    /// <summary>画节点详情：状态、分数、失败原因、每一项检测结果；住宅节点再带打码账号和连接方式。</summary>
    /// <param name="node">节点；null 隐藏详情。</param>
    private void ShowDetail(JsonObject? node)
    {
        DetailBody.Children.Clear();
        if (node is null)
        {
            DetailCard.Visibility = Visibility.Collapsed;
            return;
        }

        DetailCard.Visibility = Visibility.Visible;
        JsonObject? check = node.O("check"); // 检测结果
        string state = NodeFilter.State(node); // 状态
        string stateText = state switch { "passed" => "合格", "failed" => "未合格", "running" => "检测中", _ => "待检测" }; // 状态文字
        DetailBody.Children.Add(Ui.Text(node.S("name"), 15, null, true));
        string head = stateText + (check.S("score").Length > 0 ? $" · {check.S("score")} 分" : "") + (check.S("latencyMs").Length > 0 ? $" · {check.S("latencyMs")} ms" : ""); // 概况
        TextBlock summary = Ui.Text(head, 13, state == "passed" ? Tone.Ok : state == "failed" ? Tone.Bad : Tone.Muted); // 概况行
        summary.Margin = new Thickness(0, 4, 0, 0);
        DetailBody.Children.Add(summary);
        if (check.S("reason").Length > 0)
        {
            (string verdictText, string verdictLevel) = NodeFilter.Verdict(state, check.S("reason")); // 结论文字和档位（合格时不能标红）
            TextBlock reason = Ui.Text(verdictText, 12, verdictLevel == "ok" ? Tone.Ok : verdictLevel == "bad" ? Tone.Bad : Tone.Muted); // 结论行
            reason.Margin = new Thickness(0, 4, 0, 0);
            DetailBody.Children.Add(reason);
        }

        JsonObject? exit = check.O("exit"); // 出口信息
        if (exit is not null)
        {
            TextBlock where = Ui.Text($"出口 {exit.S("ip")} · {exit.S("country")} · {exit.S("asn")}", 12, Tone.Muted); // 出口行
            where.Margin = new Thickness(0, 4, 0, 0);
            DetailBody.Children.Add(where);
        }

        if (node.S("tag").Length > 0)
        {
            string mode = node.S("mode") == "chain" ? "经机场节点链式" : "直连"; // 连接方式
            TextBlock res = Ui.Text($"住宅 · {mode} · 账号 {node.S("userMask")}（密码在保管库）", 12, Tone.Muted); // 住宅说明
            res.Margin = new Thickness(0, 4, 0, 0);
            DetailBody.Children.Add(res);
            string nodeId = node.S("id"); // 要删的节点
            string nodeName = node.S("name"); // 节点名（只含地址端口，不含账密）
            Button delete = Ui.Button("删除这条住宅 IP", "btnResDelete", async (_, _) => await DeleteResidentialAsync(nodeId, nodeName)); // 删除按钮
            delete.HorizontalAlignment = HorizontalAlignment.Left;
            delete.Margin = new Thickness(0, 8, 0, 0);
            DetailBody.Children.Add(delete);
        }

        foreach (JsonObject item in check.Arr("items"))
        {
            string s = item.S("state"); // 单项结果
            string mark = s == "ok" ? "通过" : s == "fail" ? "失败" : "未知"; // 标记
            string title = item.S("title").Length > 0 ? item.S("title") : item.S("name"); // 项目名
            string evidence = item.S("evidence").Length > 0 ? item.S("evidence") : item.S("detail"); // 依据
            string detail = evidence.Length > 0 ? $"：{evidence}" : ""; // 说明
            TextBlock line = Ui.Text($"{mark} · {title}{detail}", 12, s == "ok" ? Tone.Ok : s == "fail" ? Tone.Bad : Tone.Muted); // 单项行
            line.Margin = new Thickness(0, 4, 0, 0);
            DetailBody.Children.Add(line);
        }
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

        selectedId = "";
        MainWindow.Current.Info($"已删除 {nodeName}，账号密码已从保管库清除");
        await LoadAsync();
    }

    /// <summary>展开或收起未合格节点。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private void OnToggleUnqualified(object sender, RoutedEventArgs e)
    {
        showUnqualified = !showUnqualified;
        RefreshGrid();
    }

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

    /// <summary>订阅框粘贴：等粘贴落进密码框后，是 http(s) 链接就直接导入。</summary>
    /// <param name="sender">密码框。</param>
    /// <param name="e">粘贴事件。</param>
    private void OnPasteUrl(object sender, DataObjectPastingEventArgs e)
    {
        string text = e.SourceDataObject.GetData(DataFormats.UnicodeText) as string ?? ""; // 粘贴内容
        if (IsUrl(text.Trim()))
        {
            Dispatcher.BeginInvoke(() => OnImportUrl(PwdUrl, new RoutedEventArgs()), System.Windows.Threading.DispatcherPriority.Input);
        }
    }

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

    /// <summary>导入订阅链接（来自密码框；粘贴链接时自动调用）。</summary>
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

            RefreshGrid();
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

    /// <summary>开始完整检测（lines.check）并开进度轮询。</summary>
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

        TxtProgress.Text = $"正在检测 0 / {data.S("total")}";
        TxtProgress.Visibility = Visibility.Visible;
        progressTimer.Start();
    }

    /// <summary>读完整检测进度；检测结束就停轮询并重读节点。</summary>
    /// <returns>异步任务。</returns>
    private async Task PollCheckAsync()
    {
        JsonNode? status = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "lines.checkStatus" }); // 进度
        if (status is null)
        {
            progressTimer.Stop();
            return;
        }

        if (status.B("running"))
        {
            string current = string.Join("、", status.Texts("current").Take(2)); // 正在测的节点
            TxtProgress.Text = $"正在检测 {status.S("done")} / {status.S("total")}" + (current.Length > 0 ? $" · {current}" : "");
            return;
        }

        progressTimer.Stop();
        TxtProgress.Visibility = Visibility.Hidden;
        await LoadAsync();
    }
}
