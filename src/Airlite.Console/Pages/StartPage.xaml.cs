using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AirLite.Gui.Pages;

/// <summary>
/// 开始使用页（原型 16/17）：三步横向向导。第 1 步起名配色，第 2 步选节点和出口策略（卡片单选），
/// 第 3 步核对摘要、创建并打开，下面的验收进度由每秒快照驱动。
/// </summary>
public partial class StartPage : UserControl, IPage
{
    /// <summary>向导三步的名字。</summary>
    private static readonly string[] WizardNames = ["起名配色", "线路与出口", "创建并验收"]; // 向导步骤

    /// <summary>验收进度的五步。</summary>
    private static readonly string[] StepNames = ["创建", "起线路", "核对出口", "等你确认绑定", "打开浏览器"]; // 验收步骤

    /// <summary>可选的工作区颜色（用户数据，不随主题变；第一个是默认蓝）。</summary>
    private static readonly string[] Palette = ["#4F8EF7", "#A855F7", "#F97316", "#10B981", "#EC4899", "#EAB308"]; // 色板

    /// <summary>向导当前在第几步（0 起）。</summary>
    private int wizard; // 向导位置

    /// <summary>当前跟踪的工作区 id；空表示还没创建。</summary>
    private string trackedId = ""; // 跟踪的工作区

    /// <summary>是否正在创建中，避免重复点击。</summary>
    private bool busy; // 忙碌标记

    /// <summary>正在由代码改颜色（避免色块和输入框互相触发）。</summary>
    private bool syncingColor; // 颜色回写中

    /// <summary>创建页面。</summary>
    public StartPage()
    {
        InitializeComponent();
        BuildSwatches();
        ShowWizard(0, false);
        RenderSteps(null);
    }

    /// <summary>页面显示时读节点列表和默认出口策略。</summary>
    public void OnShown() => _ = LoadFormAsync();

    /// <summary>收到新快照时更新验收进度。</summary>
    /// <param name="snapshot">快照。</param>
    void IPage.OnSnapshot(Snapshot snapshot)
    {
        if (trackedId.Length > 0)
        {
            RenderSteps(snapshot);
        }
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

    /// <summary>切到向导第几步：换面板（淡入 + 轻微上移）、重画步骤条、更新上一步/下一步。</summary>
    /// <param name="index">0–2。</param>
    /// <param name="animate">要不要动画。</param>
    private void ShowWizard(int index, bool animate)
    {
        wizard = index;
        FrameworkElement[] pages = [Page1, Page2, Page3]; // 三个面板
        for (int i = 0; i < pages.Length; i++)
        {
            pages[i].Visibility = i == index ? Visibility.Visible : Visibility.Collapsed;
        }

        FrameworkElement page = pages[index]; // 当前面板
        if (page.RenderTransform is not TranslateTransform move)
        {
            move = new TranslateTransform();
            page.RenderTransform = move;
        }

        Motion.To(page, OpacityProperty, 1, animate ? Motion.Base : 0, Motion.Out, 0);
        Motion.To(move, TranslateTransform.YProperty, 0, animate ? Motion.Base : 0, Motion.Out, 8);
        Kit.Stepper(Stepper, WizardNames, index, false, "wizard_");

        BtnPrev.IsEnabled = index > 0;
        BtnNext.Visibility = index < WizardNames.Length - 1 ? Visibility.Visible : Visibility.Hidden;
        if (index == 2)
        {
            RenderSummary();
        }
    }

    /// <summary>第 3 步顶部的摘要：头像、名字、节点 · 策略 · 邮箱。</summary>
    private void RenderSummary()
    {
        string name = TxtName.Text.Trim(); // 名字
        SummaryAvatar.Content = Kit.Avatar(name, TxtColor.Text.Trim(), 44);
        TxtSummaryName.Text = name;
        string node = (CmbNode.SelectedItem as ListBoxItem)?.ToolTip as string ?? "未选节点"; // 节点名
        string policy = Ui.PolicyName(Selected(CmbPolicy)); // 策略名
        string email = TxtEmail.Text.Trim(); // 邮箱
        TxtSummary.Text = $"{node} · {policy}" + (email.Length > 0 ? $" · {email}" : "");
    }

    /// <summary>上一步。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private void OnPrev(object sender, RoutedEventArgs e)
    {
        if (wizard > 0)
        {
            ShowWizard(wizard - 1, true);
        }
    }

    /// <summary>下一步：第 1 步要名字，第 2 步要节点。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private void OnNext(object sender, RoutedEventArgs e)
    {
        if (wizard == 0 && NameProblem() is string problem)
        {
            MainWindow.Current.ReportError(problem);
            TxtName.Focus();
            return;
        }

        if (wizard == 1 && Selected(CmbNode).Length == 0)
        {
            MainWindow.Current.ReportError("请先选一个节点（没有的话到“线路”页导入）。");
            return;
        }

        if (wizard < WizardNames.Length - 1)
        {
            ShowWizard(wizard + 1, true);
        }
    }

    /// <summary>名字不合格的原因。</summary>
    /// <returns>原因；合格返回 null。</returns>
    private string? NameProblem()
    {
        int length = TxtName.Text.Trim().Length; // 名字长度
        return length == 0 || length > 40 ? "名称要填 1 到 40 个字。" : null;
    }

    /// <summary>按状态重画验收进度的五步。</summary>
    /// <param name="snapshot">快照；null 表示还没创建。</param>
    private void RenderSteps(Snapshot? snapshot)
    {
        int current = 0; // 当前进行到第几步（0 起）
        string problem = ""; // 卡住的原因
        bool showAck = false; // 是否显示确认绑定按钮
        if (trackedId.Length > 0)
        {
            current = 1;
            JsonObject? session = snapshot?.Session(trackedId); // 会话状态
            if (session is not null)
            {
                string state = session.S("state"); // 状态
                if (state == "Open")
                {
                    current = StepNames.Length;
                }
                else if (session["pendingBind"] is not null)
                {
                    current = 3;
                    showAck = true;
                }
                else if (state == "Verifying")
                {
                    current = session["exit"] is not null ? 2 : 1;
                }
                else if (state == "Locked")
                {
                    problem = session.S("hint").Length > 0 ? session.S("hint") : session.S("reason");
                }
            }
        }

        Steps.Children.Clear();
        Steps.Visibility = trackedId.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        for (int i = 0; i < StepNames.Length; i++)
        {
            string mark = i < current ? "done" : i == current ? (problem.Length > 0 ? "failed" : "active") : "todo"; // 这一步状态
            DockPanel row = Kit.StepRow(i + 1, StepNames[i], mark); // 一行
            Ui.Ids(row, "step_" + (i + 1), StepNames[i] + (mark == "done" ? "（完成）" : mark == "todo" ? "（未开始）" : "（进行中）"));
            Steps.Children.Add(row);
        }

        if (problem.Length > 0)
        {
            TextBlock why = Ui.Text(problem, 12, Tone.Bad); // 卡住原因
            why.Margin = new Thickness(Kit.StepCircleSize + 12, 4, 0, 0); // 和步骤文字左端对齐
            why.TextWrapping = TextWrapping.Wrap;
            Steps.Children.Add(why);
        }

        BtnAckBind.Visibility = showAck ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>创建工作区并打开。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private async void OnCreate(object sender, RoutedEventArgs e)
    {
        if (busy)
        {
            return;
        }

        if (NameProblem() is string problem)
        {
            MainWindow.Current.ReportError(problem);
            ShowWizard(0, true);
            return;
        }

        string name = TxtName.Text.Trim(); // 名称
        string nodeId = Selected(CmbNode); // 节点
        if (nodeId.Length == 0)
        {
            MainWindow.Current.ReportError("请先选一个节点（没有的话到“线路”页导入）。");
            ShowWizard(1, true);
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

            trackedId = created.S("id");
            TxtStepTarget.Text = "验收进度：" + name;
            RenderSteps(MainWindow.Current.Latest);
            MainWindow.Current.Info($"已创建 {name}，正在打开…");
            JsonNode? opened = await MainWindow.Current.EnterAsync(trackedId); // 打开结果
            if (opened is not null)
            {
                MainWindow.Current.Info($"{name} 已发出打开请求，按下面的步骤继续。");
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

    /// <summary>确认首次出口绑定（workspace.ack）。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private async void OnAckBind(object sender, RoutedEventArgs e)
    {
        JsonNode? data = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "workspace.ack", ["id"] = trackedId }); // 响应
        if (data is not null)
        {
            MainWindow.Current.Info(data.S("message").Length > 0 ? data.S("message") : "已确认绑定。");
        }
    }
}
