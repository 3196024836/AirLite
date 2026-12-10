using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;

namespace AirLite.Gui.Pages;

/// <summary>订阅页：粘贴 Clash 订阅链接即自动导入并测全部节点；来源列表（打码订阅 + 查看）；节点表带「合格」列（有账号在它上面过了 Claude 检测）。</summary>
public partial class LinesPage : UserControl, IPage
{
    /// <summary>延迟条满格对应的毫秒数。</summary>
    private const double BarFullMs = 250;

    /// <summary>延迟条宽度（像素）。</summary>
    private const double BarMaxWidth = 90;

    /// <summary>节点表的一行。</summary>
    /// <param name="Name">节点名。</param>
    /// <param name="Type">类型。</param>
    /// <param name="Udp">是否支持 UDP（“是/否”，给读屏和测试用）。</param>
    /// <param name="UdpMark">UDP 列显示的图标：对勾或横线。</param>
    /// <param name="Result">检测结果文字。</param>
    /// <param name="BarWidth">延迟条宽度。</param>
    /// <param name="Level">颜色档：ok / warn / bad / none。</param>
    /// <param name="Qualified">合格：有账号在这个节点上过了 Claude 检测。</param>
    /// <param name="QualifiedText">合格列文字。</param>
    private sealed record NodeRow(string Name, string Type, string Udp, string UdpMark, string Result, double BarWidth, string Level, bool Qualified, string QualifiedText);

    /// <summary>一个节点的检测结果。</summary>
    /// <param name="Ok">通没通。</param>
    /// <param name="Ms">延迟毫秒。</param>
    /// <param name="Detail">没通时的原因。</param>
    private sealed record TestResult(bool Ok, double Ms, string Detail);

    /// <summary>节点检测结果：节点 id 到结果。</summary>
    private readonly Dictionary<string, TestResult> results = []; // 检测结果

    /// <summary>最近读到的节点。</summary>
    private List<JsonObject> nodes = []; // 节点列表

    /// <summary>合格节点 id（来自 Guard 就绪结论 qualifiedNodes）。</summary>
    private HashSet<string> qualified = []; // 合格节点

    /// <summary>已有来源个数（给没填名字的新来源起名用）。</summary>
    private int sourceCount; // 来源数

    /// <summary>正在检测。</summary>
    private bool testing; // 检测中

    /// <summary>创建页面：订阅框粘贴即导入。</summary>
    public LinesPage()
    {
        InitializeComponent();
        DataObject.AddPastingHandler(PwdUrl, OnPasteUrl);
    }

    /// <summary>页面显示时读线路和保管库。</summary>
    public void OnShown() => _ = LoadAsync();

    /// <summary>快照里的合格节点变了才重画节点表。</summary>
    /// <param name="snapshot">快照。</param>
    void IPage.OnSnapshot(Snapshot snapshot)
    {
        HashSet<string> next = Qualified(snapshot); // 最新合格节点
        if (!next.SetEquals(qualified))
        {
            qualified = next;
            RefreshGrid();
        }
    }

    /// <summary>快照里的合格节点 id。</summary>
    /// <param name="snapshot">快照。</param>
    /// <returns>合格节点 id 集合。</returns>
    private static HashSet<string> Qualified(Snapshot snapshot) => snapshot.Relay.O("ready").Texts("qualifiedNodes").ToHashSet();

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
        if (MainWindow.Current.Latest is Snapshot snapshot)
        {
            qualified = Qualified(snapshot);
        }

        RefreshGrid();
    }

    /// <summary>画一个来源条目：状态点 + 名称 · 节点数，右边导入时间；有订阅的下一行是打码值和“立即更新”。</summary>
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

    /// <summary>重画节点表：延迟条按 0–250ms 映射到 0–90 像素，&lt;150 绿、其余黄、不通红。</summary>
    private void RefreshGrid()
    {
        NodeGrid.ItemsSource = nodes.OrderBy(n => qualified.Contains(n.S("id")) ? 0 : 1).ThenBy(n => Rank(results.GetValueOrDefault(n.S("id")))).Select(n =>
        {
            bool udp = n.B("udp"); // 支持 UDP
            TestResult? r = results.GetValueOrDefault(n.S("id")); // 检测结果
            string text = r is null ? "未检测" : r.Ok ? $"{r.Ms:0} ms" : "不通 · " + r.Detail; // 文字
            double width = r is { Ok: true } ? Math.Clamp(r.Ms / BarFullMs, 0.05, 1) * BarMaxWidth : 0; // 条宽
            string level = r is null ? "none" : !r.Ok ? "bad" : r.Ms < 150 ? "ok" : "warn"; // 颜色档
            bool ok = qualified.Contains(n.S("id")); // 合格
            return new NodeRow(n.S("name"), n.S("type"), udp ? "是" : "否", udp ? "\uE73E" : "\uE738", text, width, level, ok, ok ? "合格" : "—");
        }).ToList();
        TxtNoNodes.Visibility = nodes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        int usable = results.Values.Count(r => r.Ok); // 能用的个数
        int good = nodes.Count(n => qualified.Contains(n.S("id"))); // 合格个数
        string count = results.Count == 0 ? $"{nodes.Count} 个节点" : $"{usable} 个能用 / 共 {nodes.Count} 个"; // 数量
        TxtSub.Text = nodes.Count == 0 ? "粘贴 Clash 订阅链接就自动导入并测速" : $"{count} · {good} 个合格";
    }

    /// <summary>排序键：能用的按延迟排最前，没检测的其次，不通的最后。</summary>
    /// <param name="result">检测结果；没检测为 null。</param>
    /// <returns>越小越靠前。</returns>
    private static double Rank(TestResult? result) => result is null ? 1e6 : result.Ok ? result.Ms : 2e6;

    /// <summary>分段切换：订阅 / 节点文本。</summary>
    /// <param name="sender">分段按钮。</param>
    /// <param name="e">事件。</param>
    private void OnSegment(object sender, RoutedEventArgs e)
    {
        if (PanelUrl is null || PanelText is null)
        {
            return; // XAML 初始化时 IsChecked 先触发，控件还没建好
        }

        bool url = SegUrl.IsChecked == true; // 是否订阅
        PanelUrl.Visibility = url ? Visibility.Visible : Visibility.Collapsed;
        PanelText.Visibility = url ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>立即更新某来源的订阅（lines.refresh）。</summary>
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
            await TestAllAsync();
        }
    }

    /// <summary>导入节点文本。</summary>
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
            await TestAllAsync();
        }
    }

    /// <summary>全部连通检测（lines.test，ids 留空）。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private async void OnTestAll(object sender, RoutedEventArgs e) => await TestAllAsync();

    /// <summary>检测全部节点，能用的排到最前；同一时间只跑一次。导入或更新订阅后自动调用。</summary>
    /// <returns>异步任务。</returns>
    private async Task TestAllAsync()
    {
        if (testing || nodes.Count == 0)
        {
            return;
        }

        testing = true;
        MainWindow.Current.Info($"正在检测 {nodes.Count} 个节点，请稍等…");
        try
        {
            JsonNode? data = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "lines.test", ["ids"] = new JsonArray() }); // 响应
            if (data is null)
            {
                return;
            }

            results.Clear();
            foreach (JsonObject item in data.Arr("items"))
            {
                double ms = double.TryParse(item.S("ms"), System.Globalization.CultureInfo.InvariantCulture, out double v) ? v : 0; // 延迟
                results[item.S("id")] = new TestResult(item.B("ok"), ms, item.S("detail"));
            }

            RefreshGrid();
            int usable = results.Values.Count(r => r.Ok); // 能用的个数
            MainWindow.Current.Info($"检测完成：{usable} 个能用，{results.Count - usable} 个不通。");
        }
        finally
        {
            testing = false;
        }
    }
}
