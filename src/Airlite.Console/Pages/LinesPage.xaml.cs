using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;

namespace AirLite.Gui.Pages;

/// <summary>线路页：导入订阅/节点文本、来源列表（打码订阅 + 查看）、节点表和连通检测。</summary>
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
    private sealed record NodeRow(string Name, string Type, string Udp, string UdpMark, string Result, double BarWidth, string Level);

    /// <summary>一个节点的检测结果。</summary>
    /// <param name="Ok">通没通。</param>
    /// <param name="Ms">延迟毫秒。</param>
    /// <param name="Detail">没通时的原因。</param>
    private sealed record TestResult(bool Ok, double Ms, string Detail);

    /// <summary>节点检测结果：节点 id 到结果。</summary>
    private readonly Dictionary<string, TestResult> results = []; // 检测结果

    /// <summary>最近读到的节点。</summary>
    private List<JsonObject> nodes = []; // 节点列表

    /// <summary>正在检测。</summary>
    private bool testing; // 检测中

    /// <summary>创建页面。</summary>
    public LinesPage()
    {
        InitializeComponent();
    }

    /// <summary>页面显示时读线路和保管库。</summary>
    public void OnShown() => _ = LoadAsync();

    /// <summary>本页不依赖每秒快照。</summary>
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
        dot.Margin = new Thickness(0, 0, 10, 0);
        head.Children.Add(dot);
        TextBlock title = Ui.Text($"{name} · {source.S("nodeCount")} 个节点", 13, null, true); // 名称
        title.VerticalAlignment = VerticalAlignment.Center;
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        head.Children.Add(title);
        StackPanel panel = new() { Margin = new Thickness(0, 0, 0, 10) }; // 内容
        panel.Children.Add(head);
        if (source.S("userInfo").Length > 0)
        {
            TextBlock info = Ui.Text(source.S("userInfo"), 12, Tone.Muted); // 流量信息
            info.Margin = new Thickness(34, 2, 0, 0);
            panel.Children.Add(info);
        }

        if (vaultName.Length > 0)
        {
            WrapPanel row = new() { Margin = new Thickness(34, 6, 0, 0) }; // 操作行
            row.Children.Add(new SecretView(vaultName, masked.GetValueOrDefault(vaultName, "")));
            row.Children.Add(Ui.Button("立即更新", "btnRefresh_" + id, async (_, _) => await RefreshAsync(name)));
            panel.Children.Add(row);
        }

        Ui.Ids(panel, "source_" + id, name);
        return panel;
    }

    /// <summary>重画节点表：延迟条按 0–250ms 映射到 0–90 像素，&lt;150 绿、其余黄、不通红。</summary>
    private void RefreshGrid()
    {
        NodeGrid.ItemsSource = nodes.OrderBy(n => Rank(results.GetValueOrDefault(n.S("id")))).Select(n =>
        {
            bool udp = n.B("udp"); // 支持 UDP
            TestResult? r = results.GetValueOrDefault(n.S("id")); // 检测结果
            string text = r is null ? "未检测" : r.Ok ? $"{r.Ms:0} ms" : "不通 · " + r.Detail; // 文字
            double width = r is { Ok: true } ? Math.Clamp(r.Ms / BarFullMs, 0.05, 1) * BarMaxWidth : 0; // 条宽
            string level = r is null ? "none" : !r.Ok ? "bad" : r.Ms < 150 ? "ok" : "warn"; // 颜色档
            return new NodeRow(n.S("name"), n.S("type"), udp ? "是" : "否", udp ? "\uE73E" : "\uE738", text, width, level);
        }).ToList();
        TxtNoNodes.Visibility = nodes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        int usable = results.Values.Count(r => r.Ok); // 能用的个数
        string count = results.Count == 0 ? $"{nodes.Count} 个节点" : $"{usable} 个能用 / 共 {nodes.Count} 个"; // 数量
        TxtSub.Text = nodes.Count == 0 ? "订阅加密存进保管库，只显示打码值" : $"{count} · 订阅加密存进保管库，只显示打码值";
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

    /// <summary>导入订阅链接（来自密码框）。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private async void OnImportUrl(object sender, RoutedEventArgs e)
    {
        string name = TxtSourceName.Text.Trim(); // 来源名
        string url = PwdUrl.Password.Trim(); // 订阅链接
        if (name.Length == 0 || url.Length == 0)
        {
            MainWindow.Current.ReportError("请填来源名称，并在密码框里粘贴订阅链接。");
            return;
        }

        PwdUrl.Clear();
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
        string name = TxtSourceName.Text.Trim(); // 来源名
        string text = TxtNodeText.Text.Trim(); // 节点文本
        if (name.Length == 0 || text.Length == 0)
        {
            MainWindow.Current.ReportError("请填来源名称和节点文本。");
            return;
        }

        JsonNode? data = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "lines.import", ["name"] = name, ["text"] = text }); // 响应
        if (data is not null)
        {
            TxtNodeText.Clear();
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
