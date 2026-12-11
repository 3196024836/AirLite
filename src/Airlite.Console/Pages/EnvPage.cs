using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace AirLite.Gui.Pages;

/// <summary>
/// 首页：只有一列从上到下、可展开的检测项（本机防护 → 订阅有合格节点 → Claude 检测 → 反代总开关）。
/// 每行一盏三色灯（绿 / 黄 / 红），黄、红的行右边有「下一步」按钮；点行展开看细节。
/// 进入或刷新首页时从上到下逐项亮灯（每项间隔 <see cref="ScanStep"/> ms，只用 WPF 动画，减少动效时直接到终态）。
/// 清单内容由 <see cref="ReadyLogic.BuildHome"/> 算出，这里只负责画和执行下一步。
/// </summary>
internal sealed class EnvPage : UserControl, IPage
{
    /// <summary>逐项亮灯的间隔（毫秒，80 到 120 之间）。</summary>
    internal const int ScanStep = 100;

    /// <summary>状态灯格的边长。</summary>
    private const double DotSize = 28;

    /// <summary>展开后的内容缩进：灯格宽 + 灯与文字的间距。</summary>
    private const double DetailIndent = DotSize + 16;

    /// <summary>一句汇总（几项要处理）。</summary>
    private readonly TextBlock summary = new() { FontSize = 16, FontWeight = FontWeights.SemiBold }; // 汇总

    /// <summary>检测时间、倒计时。</summary>
    private readonly TextBlock meta = new() { FontSize = 12, Margin = new Thickness(0, 4, 0, 0) }; // 时间行

    /// <summary>检测项列表。</summary>
    private readonly StackPanel rowsPanel = new(); // 一列

    /// <summary>反代总开关（放在最后一行右侧）。</summary>
    private readonly ActionSwitch master = new(); // 总开关（读屏切换也走 Click 和锁）

    /// <summary>锁住了什么（锁死时显示）。</summary>
    private readonly Border lockNote = new() { CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 12, 16, 12), Margin = new Thickness(0, 0, 0, 16) }; // 锁定说明

    /// <summary>按钮：重新检测。</summary>
    private readonly Button btnRecheck; // 重新检测

    /// <summary>按钮：修复规则。</summary>
    private readonly Button btnRepair; // 修复规则

    /// <summary>按钮：确认警报（有全局警报才显示）。</summary>
    private readonly Button btnAck; // 确认警报

    /// <summary>日志文本。</summary>
    private readonly TextBox logBox = new()
    {
        IsReadOnly = true, FontSize = 12, Height = 220, TextWrapping = TextWrapping.NoWrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
    }; // 日志

    /// <summary>每秒刷新倒计时文字（只读最新快照，不发命令）。</summary>
    private readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromSeconds(1) }; // 倒计时

    /// <summary>展开着的行编号（重画时保留）。</summary>
    private readonly HashSet<string> expanded = []; // 展开的行

    /// <summary>行编号 → 行外框（滚动定位用）。</summary>
    private readonly Dictionary<string, Border> rowViews = []; // 行视图

    /// <summary>行编号 → 展开或收起。</summary>
    private readonly Dictionary<string, Action<bool>> openers = []; // 展开动作

    /// <summary>当前画着的清单。</summary>
    private List<ReadyLogic.HomeRow> rows = []; // 当前清单

    /// <summary>上次画的清单指纹；一样就不重画（展开状态和动画都不被打断）。</summary>
    private string drawn = ""; // 指纹

    /// <summary>下次重画要播逐项亮灯（进入首页、重新检测后置位）。</summary>
    private bool scanPending = true; // 要扫描

    /// <summary>正在跑手动检测或开关反代。</summary>
    private bool busy; // 忙

    /// <summary>建页面。</summary>
    public EnvPage()
    {
        btnRecheck = Kit.Button("", "重新检测", "btnRecheck", async (_, _) => await RecheckAsync(), "LargeButton");
        btnRepair = Kit.Button("", "修复规则", "btnRepair", async (_, _) => await RepairAsync(), "LargeButton");
        btnAck = Kit.Button("", "确认警报", "btnAckEnv", async (_, _) => await AckAsync(), "LargeButton");
        master.Style = (Style)FindResource("SwitchCheck");
        master.VerticalAlignment = VerticalAlignment.Center;
        Interact.SetHero(master, true); // 反代总开关：开着时光带循环流，表示正在通电
        master.Margin = new Thickness(16, 0, 0, 0);
        master.Click += async (_, _) => await ToggleAsync();
        Ui.Ids(master, "swRelayMaster", "反代总开关");

        // 顶行：左边汇总 + 时间，右边三个小操作
        StackPanel words = new() { VerticalAlignment = VerticalAlignment.Center }; // 文字
        words.Children.Add(summary.Paint(TextBlock.ForegroundProperty, "InkBrush"));
        words.Children.Add(meta.Paint(TextBlock.ForegroundProperty, "FaintBrush"));
        Ui.Ids(summary, "txtEnvState", "首页汇总");
        Ui.Ids(meta, "txtEnvMeta", "检测时间");
        StackPanel actions = new() { Orientation = Orientation.Horizontal }; // 按钮行
        foreach (Button button in new[] { btnRecheck, btnRepair, btnAck })
        {
            button.Margin = new Thickness(8, 0, 0, 0);
            actions.Children.Add(button);
        }

        DockPanel top = new() { Margin = new Thickness(0, 0, 0, 16) }; // 顶行
        DockPanel.SetDock(actions, Dock.Right);
        top.Children.Add(actions);
        top.Children.Add(words);

        TextBlock lockText = Ui.Text("浏览器、专属线路、反代已全部关闭，内部网络已锁死。环境恢复后自动解锁、反代自动恢复；浏览器要你重新打开。", 13, Tone.Ink_); // 锁定说明
        lockText.TextWrapping = TextWrapping.Wrap;
        lockNote.Child = lockText;
        lockNote.Paint(Border.BackgroundProperty, "BadSoftBrush");
        lockNote.Visibility = Visibility.Collapsed;
        Ui.Ids(lockNote, "noteEnvLocked", "已锁死");

        Border list = Blocks.Card(rowsPanel, "cardReady", "检测清单"); // 一列检测项
        list.Padding = new Thickness(24, 8, 24, 8);

        // 运行日志（折叠）
        Expander logs = new() { Header = "运行日志（排查问题时看）", Content = logBox }; // 日志
        logs.Expanded += async (_, _) => await LoadLogsAsync();
        Ui.Ids(logs, "expLogs", "运行日志");

        StackPanel page = new(); // 页面
        page.Children.Add(top);
        page.Children.Add(lockNote);
        page.Children.Add(list);
        page.Children.Add(Blocks.Card(logs, "cardEnvLogs", "运行日志"));
        Content = Blocks.Page(page);
        clock.Tick += (_, _) => PaintMeta();
        Loaded += (_, _) => clock.Start();
        Unloaded += (_, _) => clock.Stop();
        Render(null);
    }

    /// <summary>切到本页：重新逐项亮灯。</summary>
    public void OnShown()
    {
        scanPending = true;
        Render(MainWindow.Current.Latest);
    }

    /// <summary>快照变了：清单没变就不重画。</summary>
    /// <param name="snapshot">最新快照。</param>
    public void OnSnapshot(Snapshot snapshot) => Render(snapshot);

    /// <summary>按快照画整页。</summary>
    /// <param name="snapshot">快照；没连上为 null。</param>
    private void Render(Snapshot? snapshot)
    {
        Health health = snapshot is null ? Health.Connecting : MainWindow.Current.Health; // 结论
        JsonObject? relay = snapshot?.Relay; // 反代
        rows = ReadyLogic.BuildHome(relay, health == Health.Checking);
        summary.Text = health switch
        {
            Health.Connecting => "连上 Guard 后自动检测",
            Health.Checking => "正在检测…",
            _ => rows.Count == 0 ? "正在汇总…" : ReadyLogic.HomeSummary(rows),
        };

        bool locked = health == Health.Locked; // 锁死
        if (locked && lockNote.Visibility != Visibility.Visible)
        {
            lockNote.Visibility = Visibility.Visible;
            lockNote.RenderTransform = new TranslateTransform();
            Motion.To(lockNote, OpacityProperty, 1, Motion.Base, Motion.Out, 0);
            Motion.To((TranslateTransform)lockNote.RenderTransform, TranslateTransform.YProperty, 0, Motion.Base, Motion.Out, -8);
        }
        else if (!locked)
        {
            lockNote.Visibility = Visibility.Collapsed;
        }

        btnRecheck.IsEnabled = snapshot is not null && !busy;
        btnRepair.IsEnabled = snapshot is not null && !busy;
        btnAck.Visibility = snapshot?.Alert is null ? Visibility.Collapsed : Visibility.Visible;

        string signature = string.Join("\n", rows.Select(r => r.Signature)) + "|" + busy; // 清单指纹
        if (signature != drawn || scanPending)
        {
            bool scan = scanPending && rows.Count > 0; // 这次播逐项亮灯
            Rebuild(scan, snapshot is null);
            drawn = signature;
            scanPending = scanPending && rows.Count == 0;
        }

        PaintMaster(health, relay);
        PaintMeta();
    }

    /// <summary>重画整列。</summary>
    /// <param name="scan">播逐项亮灯。</param>
    /// <param name="offline">还没连上 Guard。</param>
    private void Rebuild(bool scan, bool offline)
    {
        rowsPanel.Children.Clear();
        rowViews.Clear();
        openers.Clear();
        if (rows.Count == 0)
        {
            TextBlock empty = Ui.Text(offline ? "连上 Guard 后显示" : "正在汇总…", 13, Tone.Muted); // 占位
            empty.Margin = new Thickness(0, 12, 0, 12);
            rowsPanel.Children.Add(empty);
            return;
        }

        for (int i = 0; i < rows.Count; i++)
        {
            rowsPanel.Children.Add(RowView(rows[i], i, i == rows.Count - 1, scan));
        }
    }

    /// <summary>灯色对应的色调。</summary>
    /// <param name="light">green / yellow / red。</param>
    /// <returns>色调。</returns>
    private static Tone ToneOf(string light) => light switch { ReadyLogic.Green => Tone.Ok, ReadyLogic.Red => Tone.Bad, _ => Tone.Warn };

    /// <summary>
    /// 一行：灯、名字 + 一句说明、下一步按钮（黄红才有）、展开箭头。点行展开细节（怎么修、逐账号明细）。
    /// 逐项亮灯：灯格底下是灰灯，上面是真色灯，真色灯从透明弹出来；名字同时从半透明亮起。
    /// </summary>
    /// <param name="row">这一行的数据。</param>
    /// <param name="index">第几行（决定亮灯的延迟）。</param>
    /// <param name="last">最后一行（不画底线）。</param>
    /// <param name="scan">播逐项亮灯。</param>
    /// <returns>行外框。</returns>
    private Border RowView(ReadyLogic.HomeRow row, int index, bool last, bool scan)
    {
        Tone tone = ToneOf(row.Light); // 色调
        string glyph = row.Light switch { ReadyLogic.Green => "", ReadyLogic.Red => "", _ => "" }; // 灯里的图标

        Grid lamp = new() { Width = DotSize, Height = DotSize, Margin = new Thickness(0, 0, 16, 0), VerticalAlignment = VerticalAlignment.Top }; // 灯格
        Border? waiting = scan ? Blocks.Dot(Tone.Idle, "") : null; // 扫描前垫着的灰灯：真色灯底色半透明，灰灯一直留着会透出灰点、把勾染脏，所以只在扫描时垫、亮灯时退掉
        if (waiting is not null)
        {
            lamp.Children.Add(waiting);
        }

        Border lit = Blocks.Dot(tone, glyph); // 真色灯
        ScaleTransform pop = new(1, 1); // 弹出缩放
        lit.RenderTransform = pop;
        lit.RenderTransformOrigin = new Point(0.5, 0.5);
        lamp.Children.Add(lit);

        StackPanel words = new() { VerticalAlignment = VerticalAlignment.Center }; // 名字 + 说明
        TextBlock name = Ui.Text(row.Name, 14, Tone.Ink_, true); // 名字
        TextBlock detail = Ui.Text(row.Detail, 12, Tone.Muted); // 一句说明
        detail.TextTrimming = TextTrimming.CharacterEllipsis;
        detail.Margin = new Thickness(0, 2, 0, 0);
        words.Children.Add(name);
        words.Children.Add(detail);

        Button chevron = Kit.IconButton("", "btnOpen_" + row.Id, "展开细节", (_, _) => { }); // 展开箭头
        chevron.VerticalAlignment = VerticalAlignment.Top;
        chevron.Margin = new Thickness(8, 0, 0, 0);

        DockPanel head = new(); // 头部
        DockPanel.SetDock(chevron, Dock.Right);
        head.Children.Add(chevron);
        if (row.Group == "relay")
        {
            DockPanel.SetDock(master, Dock.Right);
            Ui.Adopt(head, master); // 总开关整页只有一个：从上次画的旧行上摘下来再放
        }

        if (row.Button.Length > 0)
        {
            Button next = Kit.Button("", row.Button, "btn_" + row.Id, async (_, _) => await GoAsync(row.Route), "GhostButton"); // 下一步
            next.VerticalAlignment = VerticalAlignment.Center;
            next.Margin = new Thickness(16, 0, 0, 0);
            next.IsEnabled = !busy;
            DockPanel.SetDock(next, Dock.Right);
            head.Children.Add(next);
        }

        DockPanel.SetDock(lamp, Dock.Left);
        DockPanel main = new(); // 整块可点区域（灯 + 文字）
        main.Children.Add(lamp);
        main.Children.Add(words);
        Button toggle = new() { Content = main, Style = (Style)FindResource("CardButton") }; // 点它展开或收起
        Ui.Ids(toggle, "btnRow_" + row.Id, row.Name);
        head.Children.Add(toggle);

        StackPanel more = new() { Margin = new Thickness(DetailIndent, 8, 0, 0), Visibility = Visibility.Collapsed }; // 展开后的细节
        if (row.How.Length > 0)
        {
            TextBlock how = Ui.Text("怎么修：" + row.How, 12, Tone.Ink_); // 修法
            how.TextWrapping = TextWrapping.Wrap;
            more.Children.Add(how);
        }

        foreach (string line in row.Lines)
        {
            TextBlock text = Blocks.Mono(line); // 一条明细
            text.TextWrapping = TextWrapping.Wrap;
            text.TextTrimming = TextTrimming.None;
            text.Margin = new Thickness(0, 4, 0, 0);
            more.Children.Add(text);
        }

        if (more.Children.Count == 0)
        {
            more.Children.Add(Ui.Text(row.Light == ReadyLogic.Green ? "已通过" : row.Detail, 12, Tone.Muted));
        }

        StackPanel body = new(); // 行内容
        body.Children.Add(head);
        body.Children.Add(more);
        Border box = new()
        {
            Child = body, Padding = new Thickness(0, 12, 0, 12), BorderThickness = new Thickness(0, 0, 0, last ? 0 : 1),
        }; // 外框
        Ui.Ids(box, row.Id, $"{row.Name}：{row.Detail}");
        box.Paint(Border.BorderBrushProperty, "LineBrush");

        void Open(bool open)
        {
            detail.TextWrapping = open ? TextWrapping.Wrap : TextWrapping.NoWrap;
            detail.TextTrimming = open ? TextTrimming.None : TextTrimming.CharacterEllipsis;
            chevron.Content = open ? "" : "";
            more.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            if (open)
            {
                Motion.To(more, OpacityProperty, 1, Motion.Base, Motion.Out, 0);
            }
        }

        RoutedEventHandler flip = (_, _) =>
        {
            bool open = expanded.Add(row.Id); // 点一下翻转
            if (!open)
            {
                expanded.Remove(row.Id);
            }

            Open(open);
        }; // 翻转展开
        toggle.Click += flip;
        chevron.Click += flip;
        openers[row.Id] = Open;
        rowViews[row.Id] = box;
        Open(expanded.Contains(row.Id));

        if (waiting is not null)
        {
            int delay = index * ScanStep; // 第 index 项亮起的时刻
            Motion.To(waiting, OpacityProperty, 0, Motion.State, Motion.Out, 1, null, delay);
            Motion.To(lit, OpacityProperty, 1, Motion.State, Motion.Out, 0, null, delay);
            Motion.To(pop, ScaleTransform.ScaleXProperty, 1, Motion.State, Motion.Pop, 0.6, null, delay);
            Motion.To(pop, ScaleTransform.ScaleYProperty, 1, Motion.State, Motion.Pop, 0.6, null, delay);
            Motion.To(words, OpacityProperty, 1, Motion.State, Motion.Out, 0.4, null, delay);
        }

        return box;
    }

    /// <summary>总开关：开着就显示开；没就绪时只能关不能开。</summary>
    /// <param name="health">结论。</param>
    /// <param name="relay">relay.status。</param>
    private void PaintMaster(Health health, JsonObject? relay)
    {
        bool on = relay?.B("enabled") == true; // 开着
        master.IsChecked = on;
        bool locked = !on && !HealthLogic.CanToggle(health, on, busy, relay is not null); // 关着且条件不满足：锁住（点了轻抖 + 说原因，不灰死）
        master.IsEnabled = !busy && relay is not null;
        Interact.SetLocked(master, locked);
        Interact.SetLockedReason(master, rows.LastOrDefault(r => r.Group == "relay")?.Detail ?? "本机防护还没全部通过，先处理上面标黄或红的项");
    }

    /// <summary>执行一个下一步：只是跳转或把请求发给 Guard，不在界面里判断能不能。</summary>
    /// <param name="route">去向。</param>
    /// <returns>异步任务。</returns>
    private async Task GoAsync(ReadyLogic.Route route)
    {
        switch (route.Kind)
        {
            case "env":
                if (ReadyLogic.FirstEnvProblem(rows) is { } id && openers.TryGetValue(id, out Action<bool>? open))
                {
                    expanded.Add(id);
                    open(true);
                    rowViews[id].BringIntoView();
                }

                break;
            case "repair":
                await RepairAsync();
                break;
            case "recheck":
                await RecheckAsync();
                break;
            case "claude":
                await MainWindow.Current.ClaudeRecheckAsync();
                break;
            case "subs":
                MainWindow.Current.Navigate("subs");
                break;
            case "new":
                MainWindow.Current.Navigate("new");
                break;
            case "accounts":
                MainWindow.Current.Navigate("accounts");
                break;
            case "account":
                MainWindow.Current.OpenAccount(route.AccountId ?? "");
                break;
            case "toggle":
                busy = true;
                try
                {
                    if (await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "relay.set", ["enabled"] = true }) is not null)
                    {
                        MainWindow.Current.Info("反代已开启");
                    }
                }
                finally
                {
                    busy = false;
                    Render(MainWindow.Current.Latest);
                }

                break;
        }
    }

    /// <summary>时间行：上次检测、连续失败次数、自动重检倒计时（读最新快照，每秒刷新）。</summary>
    private void PaintMeta()
    {
        JsonObject? env = MainWindow.Current.Latest?.Status.O("env"); // 环境闸门
        if (env is null)
        {
            meta.Text = "";
            return;
        }

        List<string> parts = []; // 各段
        if (DateTime.TryParse(env.S("at"), out DateTime at))
        {
            parts.Add($"环境上次结论 {at:HH:mm:ss}");
        }

        int failures = env.I("failures"); // 连续失败
        if (failures > 0)
        {
            parts.Add($"连续没过 {failures} 次");
        }

        if (env["nextCheckInMs"] is JsonValue next && next.TryGetValue(out long ms))
        {
            parts.Add($"{Math.Max(1, (ms + 999) / 1000)} 秒后自动重检");
        }

        meta.Text = string.Join(" · ", parts);
    }

    /// <summary>点总开关：开要 Guard 裁决就绪（没就绪会被拒绝并说差哪步），关随时可以。结果以下一轮快照为准。</summary>
    /// <returns>异步任务。</returns>
    private async Task ToggleAsync()
    {
        bool on = master.IsChecked == true; // 用户要的状态
        busy = true;
        master.IsEnabled = false;
        try
        {
            if (await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "relay.set", ["enabled"] = on }) is not null)
            {
                MainWindow.Current.Info(on ? "反代已开启" : "反代已关闭");
            }
        }
        finally
        {
            busy = false;
            Render(MainWindow.Current.Latest); // 失败时开关退回真实状态
        }
    }

    /// <summary>重新检测。</summary>
    /// <returns>异步任务。</returns>
    private async Task RecheckAsync()
    {
        busy = true;
        btnRecheck.IsEnabled = false;
        meta.Text = "正在检测…";
        try
        {
            await MainWindow.Current.RecheckAsync();
        }
        finally
        {
            busy = false;
            scanPending = true; // 检测完，逐项重新亮灯
            Render(MainWindow.Current.Latest);
        }
    }

    /// <summary>修复规则：叫 Guard 重新核对并补齐隔离规则，然后重新检测。</summary>
    /// <returns>异步任务。</returns>
    private async Task RepairAsync()
    {
        busy = true;
        btnRepair.IsEnabled = false;
        try
        {
            if (await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "repair" }) is not null)
            {
                MainWindow.Current.Info("规则已核对修复，正在重新检测");
                await MainWindow.Current.RecheckAsync();
            }
        }
        finally
        {
            busy = false;
            Render(MainWindow.Current.Latest);
        }
    }

    /// <summary>确认全局警报。</summary>
    /// <returns>异步任务。</returns>
    private static async Task AckAsync()
    {
        if (await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "ack" }) is not null)
        {
            MainWindow.Current.Info("已确认警报");
        }
    }

    /// <summary>拉运行日志。</summary>
    /// <returns>异步任务。</returns>
    private async Task LoadLogsAsync()
    {
        JsonNode? log = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "log.tail", ["limit"] = 200 }); // 日志
        if (log is not null)
        {
            logBox.Text = string.Join(Environment.NewLine, (log["items"] as JsonArray)?.Select(n => n?.ToString() ?? "") ?? []);
            logBox.ScrollToEnd();
        }
    }
}
