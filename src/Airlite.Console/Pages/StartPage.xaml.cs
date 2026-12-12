using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AirLite.Gui.Pages;

/// <summary>单页创建：只需确认昵称和已通过检测的节点。</summary>
public partial class StartPage : UserControl, IPage
{
    /// <summary>可选的工作区颜色（用户数据，不随主题变；第一个是默认蓝）。</summary>
    private static readonly string[] Palette = ["#4F8EF7", "#A855F7", "#F97316", "#10B981", "#EC4899", "#EAB308"]; // 色板

    /// <summary>是否正在创建中，避免重复点击。</summary>
    private int loadVersion; // 快速切页时只让最后一次请求更新列表
    private bool busy; // 忙碌标记

    /// <summary>正在由代码改颜色（避免色块和输入框互相触发）。</summary>
    private bool syncingColor; // 颜色回写中

    /// <summary>创建页面。</summary>
    public StartPage()
    {
        InitializeComponent();
        BuildSwatches();
        BtnCreate.IsEnabled = false;
        TxtName.TextChanged += (_, _) => NameError.Visibility = Visibility.Collapsed;
        Unloaded += (_, _) => loadVersion++;
    }

    /// <summary>页面显示时读当前模式的节点列表。</summary>
    public void OnShown()
    {
        if (TxtName.Text.Length == 0)
        {
            HashSet<string> existing = MainWindow.Current.Latest?.Configs.Select(c => c.S("name")).ToHashSet() ?? [];
            int n = 1;
            while (existing.Contains($"我的账号 {n}")) n++;
            TxtName.Text = $"我的账号 {n}";
        }

        _ = LoadFormAsync();
    }

    /// <summary>这页不跟快照（创建完就离开）。</summary>
    /// <param name="snapshot">快照。</param>
    void IPage.OnSnapshot(Snapshot snapshot)
    {
    }

    private sealed class Candidate(JsonObject node, string source) : System.ComponentModel.INotifyPropertyChanged
    {
        public string Id { get; } = node.S("id");
        public string Name { get; } = node.S("name");
        public string Source { get; } = source;
        public string RowId => "newNode_" + Id;
        public string Delay { get; private set; } = "测延迟…";
        public string Detail { get; private set; } = node.S("name");
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        public void SetLatency(Dictionary<string, string> delays)
        {
            Delay = delays.GetValueOrDefault(Id, "未测");
            Detail = Name + " · " + NodeFilter.Detail(node, delays);
            PropertyChanged?.Invoke(this, new(nameof(Delay)));
            PropertyChanged?.Invoke(this, new(nameof(Detail)));
        }
    }

    private void OnNameKey(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter && BtnCreate.IsEnabled)
        {
            e.Handled = true;
            OnCreate(sender, e);
        }
    }

    private void OnSubscriptions(object sender, RoutedEventArgs e) => MainWindow.Current.Navigate("subs");

    private async Task LoadFormAsync()
    {
        int request = ++loadVersion;
        string? selected = CmbNode.SelectedValue as string;
        BtnCreate.IsEnabled = false;
        TxtNoNode.Visibility = Visibility.Collapsed;
        CmbNode.ItemsSource = null;
        TxtNodeCount.Text = "正在读取合格节点…";
        JsonNode? data = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "lines.list" });
        if (request != loadVersion)
        {
            return;
        }
        var sources = data.Arr("sources").ToDictionary(a => a.S("id"), a => a.S("name"));
        List<JsonObject> nodes = NodeFilter.Choosable(data.Arr("nodes")).ToList();
        string mode = data.S("exitPolicy") == "fixed-ip" ? "出口 IP 固定" : "出口可变";
        TxtNodeCount.Text = $"专属节点   ·   {mode}   ·   {nodes.Count} 个通过检测";
        if (nodes.Count == 0 || MainWindow.Current.CheckingNodes)
        {
            EmptyHint.Text = MainWindow.Current.CheckingNodes ? "节点正在检测，请等本轮结束。" : data is null ? "读取节点失败" :
                sources.Count == 0 ? "先导入订阅，再选择专属节点。" : "暂无合格节点，请查看检测结果。";
            TxtNoNode.Visibility = Visibility.Visible;
            return;
        }
        Candidate[] choices = nodes.Select(n => new Candidate(n, sources.GetValueOrDefault(n.S("source"), n.S("type")))).ToArray();
        CmbNode.ItemsSource = choices;
        CmbNode.SelectedValue = selected ?? choices[0].Id;
        if (CmbNode.SelectedIndex < 0) CmbNode.SelectedIndex = 0;
        CmbNode.ScrollIntoView(CmbNode.SelectedItem);
        BtnCreate.IsEnabled = !busy;
        Dictionary<string, string> latency = await NodeChoices.LatencyAsync(nodes);
        if (request != loadVersion) return;
        // 不替换整个 ItemsSource，延迟返回时保留键盘焦点、滚动位置和选择。
        foreach (Candidate choice in choices) choice.SetLatency(latency);
    }

    /// <summary>画色板：一排色块单选，选中写进颜色输入框。</summary>
    private void BuildSwatches()
    {
        foreach (string hex in Palette)
        {
            RadioButton swatch = new()
            {
                Style = (Style)FindResource("SwatchRadio"), GroupName = "newColor", Background = Ui.Swatch(hex), Tag = hex, ToolTip = hex,
                IsChecked = string.Equals(hex, TxtColor.Text.Trim(), StringComparison.OrdinalIgnoreCase),
            }; // 色块
            Ui.Ids(swatch, "swatch_" + hex.TrimStart('#'), "颜色 " + hex);
            swatch.Checked += (_, _) =>
            {
                if (!syncingColor)
                {
                    syncingColor = true;
                    TxtColor.Text = hex;
                    syncingColor = false;
                }
            };
            Swatches.Children.Add(swatch);
        }
    }

    /// <summary>手填颜色：和色板里一样的就把那块点亮，否则都不亮。</summary>
    /// <param name="sender">输入框。</param>
    /// <param name="e">事件。</param>
    private void OnColorTyped(object sender, TextChangedEventArgs e)
    {
        if (syncingColor || Swatches is null)
        {
            return; // 色块回写的，或还在 InitializeComponent 里
        }

        syncingColor = true;
        foreach (RadioButton swatch in Swatches.Children.OfType<RadioButton>())
        {
            swatch.IsChecked = string.Equals((string)swatch.Tag, TxtColor.Text.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        syncingColor = false;
    }

    /// <summary>名字不合格的原因。</summary>
    /// <returns>原因；合格返回 null。</returns>
    private string? NameProblem()
    {
        int length = TxtName.Text.Trim().Length; // 名字长度
        if (length is 0 or > 40)
        {
            return "请输入 1 到 40 个字的昵称。";
        }
        return MainWindow.Current.Latest?.Configs.Any(a => !Snapshot.IsDiscarded(a)
            && string.Equals(a.S("name").Trim(), TxtName.Text.Trim(), StringComparison.OrdinalIgnoreCase)) == true
            ? "这个昵称已被使用，请换一个。" : null;
    }

    /// <summary>创建工作区，跳到详情页做网络检测。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private async void OnCreate(object sender, RoutedEventArgs e)
    {
        if (busy || !BtnCreate.IsEnabled || MainWindow.Current.CheckingNodes)
        {
            return;
        }

        if (MainWindow.Current.Health != Health.Running)
        {
            MainWindow.Current.Navigate("env");
            MainWindow.Current.Info("请先开启环境防护和反代。");
            return;
        }

        if (NameProblem() is string problem)
        {
            NameError.Text = problem;
            NameError.Visibility = Visibility.Visible;
            TxtName.Focus();
            return;
        }

        string name = TxtName.Text.Trim(); // 名称
        string nodeId = CmbNode.SelectedValue as string ?? ""; // 节点
        if (nodeId.Length == 0)
        {
            MainWindow.Current.ReportError("请先选一个节点（没有的话到“订阅”页导入）。");
            CmbNode.Focus();
            return;
        }

        int revision = loadVersion;
        busy = true;
        BtnCreate.IsEnabled = false;
        try
        {
            JsonObject workspace = new()
            {
                ["name"] = name,
                ["color"] = TxtColor.Text.Trim(),
                ["email"] = TxtEmail.Text.Trim(),
                ["note"] = TxtNote.Text.Trim(),
                ["nodeId"] = nodeId,
            }; // 新工作区
            JsonNode? created = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "workspace.create", ["workspace"] = workspace }); // 创建结果
            if (created is null)
            {
                return;
            }

            string id = created.S("id"); // 新账号
            await MainWindow.Current.WaitSnapshotAsync(s => s.Config(id) is not null, TimeSpan.FromSeconds(5)); // 等快照里有它，详情页才画得出来
            if (revision != loadVersion || !IsVisible) return;
            loadVersion++;
            CmbNode.SelectedItem = null;
            TxtName.Clear();
            TxtNote.Clear();
            TxtEmail.Clear();
            if (MainWindow.Current.Latest?.Config(id) is null)
            {
                MainWindow.Current.Navigate("accounts");
                MainWindow.Current.Info("创建请求已提交，等待服务同步账号列表。");
                return;
            }
            MainWindow.Current.OpenAccount(id);
            MainWindow.Current.Info($"已创建 {name}，打开浏览器时会自动检测 Claude 环境。");
        }
        finally
        {
            busy = false;
            BtnCreate.IsEnabled = CmbNode.SelectedIndex >= 0 && !MainWindow.Current.CheckingNodes;
        }
    }

    /// <summary>打开 AirLock 迁移向导。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private void OnBack(object sender, RoutedEventArgs e) => MainWindow.Current.Navigate("accounts");
    private void OnOpenMigrate(object sender, RoutedEventArgs e) => MainWindow.Current.Navigate("migrate");
}
