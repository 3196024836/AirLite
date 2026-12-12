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
    private bool busy; // 忙碌标记

    /// <summary>正在由代码改颜色（避免色块和输入框互相触发）。</summary>
    private bool syncingColor; // 颜色回写中

    /// <summary>创建页面。</summary>
    public StartPage()
    {
        InitializeComponent();
        BuildSwatches();
        BtnCreate.IsEnabled = false;
    }

    /// <summary>页面显示时读节点列表和默认出口策略。</summary>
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

    /// <summary>出口策略卡片下面的一句话说明。</summary>
    /// <param name="policy">策略值。</param>
    /// <returns>说明。</returns>
    private static string PolicyHint(string policy) => policy switch
    {
        "fixed-ip" => "出口 IP 一变就熔断",
        "same-asn" => "运营商不变就放行",
        "same-country" => "国家不变就放行",
        _ => "",
    };

    /// <summary>读卡片列表当前选中项的 Tag。</summary>
    /// <param name="list">卡片列表。</param>
    /// <returns>选中值；没选返回空串。</returns>
    private static string Selected(ListBox list) => (list.SelectedItem as ListBoxItem)?.Tag as string ?? "";

    /// <summary>填节点卡片和出口策略卡片（默认策略取自 settings.get）；已选的保留。</summary>
    /// <returns>异步任务。</returns>
    private async Task LoadFormAsync()
    {
        BtnCreate.IsEnabled = false;
        string keepNode = Selected(CmbNode); // 保留已选节点
        string keepPolicy = Selected(CmbPolicy); // 保留已选策略
        List<JsonObject>? nodes = await NodeChoices.LoadAsync(); // 节点
        JsonNode? settings = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "settings.get" }); // 设置
        bool measure = false; // 有可选节点，要测延迟
        if (nodes is not null)
        {
            measure = FillNodes(nodes, keepNode, new Dictionary<string, string>()) > 0;
        }

        if (settings is not null)
        {
            CmbPolicy.Items.Clear();
            foreach (string policy in Ui.Policies)
            {
                CmbPolicy.Items.Add(Choice(policy, Ui.PolicyName(policy), PolicyHint(policy), false));
            }

            Pick(CmbPolicy, keepPolicy.Length > 0 ? keepPolicy : settings.S("defaultExitPolicy"));
        }

        BtnCreate.IsEnabled = measure && settings is not null && !busy;
        if (measure)
        {
            Dictionary<string, string> latency = await NodeChoices.LatencyAsync(nodes!); // 测到的延迟
            FillNodes(nodes!, Selected(CmbNode), latency);
        }
    }

    /// <summary>填节点卡片：只列合格的固定节点，第二行是类型、分数和延迟；已选的保留。</summary>
    /// <param name="nodes">全部节点。</param>
    /// <param name="keepNode">要保留选中的节点 id。</param>
    /// <param name="latency">节点 id → 延迟文字；还没测的显示“测延迟…”。</param>
    /// <returns>列出的节点数。</returns>
    private int FillNodes(List<JsonObject> nodes, string keepNode, IReadOnlyDictionary<string, string> latency)
    {
        List<(string Id, string Name, string Detail)> choices = NodeFilter.Choices(nodes, latency); // 候选
        CmbNode.Items.Clear();
        foreach ((string id, string name, string detail) in choices)
        {
            CmbNode.Items.Add(Choice(id, name, detail, true));
        }

        Pick(CmbNode, keepNode);
        TxtNoNode.Visibility = choices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        return choices.Count;
    }

    /// <summary>一张选择卡片：粗体标题 + 灰色第二行；Tag 存值，ToolTip 存标题（摘要里用）。</summary>
    /// <param name="value">值（节点 id 或策略）。</param>
    /// <param name="title">标题。</param>
    /// <param name="detail">第二行。</param>
    /// <param name="isNode">是节点卡片（第二行用等宽字）。</param>
    /// <returns>列表项。</returns>
    private static ListBoxItem Choice(string value, string title, string detail, bool isNode)
    {
        StackPanel body = new(); // 内容
        TextBlock head = Ui.Text(title, 13, null, true); // 标题
        head.TextTrimming = TextTrimming.CharacterEllipsis;
        body.Children.Add(head);
        TextBlock sub = Ui.Text(detail, 12, Tone.Muted); // 第二行
        sub.Margin = new Thickness(0, 4, 0, 0);
        sub.TextTrimming = TextTrimming.CharacterEllipsis;
        if (isNode)
        {
            sub.SetResourceReference(TextBlock.FontFamilyProperty, "FontMono");
        }

        body.Children.Add(sub);
        ListBoxItem item = new() { Content = body, Tag = value, ToolTip = title }; // 列表项
        Ui.Ids(item, (isNode ? "newNode_" : "newPolicy_") + value, title);
        return item;
    }

    /// <summary>按值选中卡片；找不到选第一张。</summary>
    /// <param name="list">卡片列表。</param>
    /// <param name="value">要选的值。</param>
    private static void Pick(ListBox list, string value)
    {
        list.SelectedItem = list.Items.Cast<ListBoxItem>().FirstOrDefault(i => (string)i.Tag == value)
            ?? list.Items.Cast<ListBoxItem>().FirstOrDefault();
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
        return length == 0 || length > 40 ? "名称要填 1 到 40 个字。" : null;
    }

    /// <summary>创建工作区，跳到详情页做网络检测。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private async void OnCreate(object sender, RoutedEventArgs e)
    {
        if (busy)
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
            MainWindow.Current.ReportError(problem);
            TxtName.Focus();
            return;
        }

        string name = TxtName.Text.Trim(); // 名称
        string nodeId = Selected(CmbNode); // 节点
        if (nodeId.Length == 0)
        {
            MainWindow.Current.ReportError("请先选一个节点（没有的话到“线路”页导入）。");
            CmbNode.Focus();
            return;
        }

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
                ["exitPolicy"] = Selected(CmbPolicy),
            }; // 新工作区
            JsonNode? created = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "workspace.create", ["workspace"] = workspace }); // 创建结果
            if (created is null)
            {
                return;
            }

            string id = created.S("id"); // 新账号
            await MainWindow.Current.WaitSnapshotAsync(s => s.Config(id) is not null, TimeSpan.FromSeconds(5)); // 等快照里有它，详情页才画得出来
            TxtName.Clear();
            TxtNote.Clear();
            TxtEmail.Clear();
            MainWindow.Current.OpenAccount(id);
            JsonNode? result = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "claude.recheck", ["id"] = id });
            if (result is JsonObject response)
            {
                string why = response.Arr("skipped").FirstOrDefault().S("why");
                MainWindow.Current.Info(why.Length == 0 ? $"已创建 {name}，正在核对账号出口。" : $"已创建 {name}，未开始检测：{why}");
            }
        }
        finally
        {
            busy = false;
            BtnCreate.IsEnabled = true;
        }
    }

    /// <summary>打开 AirLock 迁移向导。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private void OnOpenMigrate(object sender, RoutedEventArgs e) => MainWindow.Current.Navigate("migrate");
}
