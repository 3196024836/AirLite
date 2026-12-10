using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace AirLite.Gui.Pages;

/// <summary>
/// 首页：环境检测。打开软件自动检测；环境一变 Guard 立刻锁死浏览器、专属线路、反代，并自动重检，过了自动解锁。
/// 页面只展示 Guard 的环境闸门（status.env）：结论、原因、倒计时、各检测项；按钮只有重新检测、修复规则、确认警报。
/// </summary>
internal sealed class EnvPage : UserControl, IPage
{
    /// <summary>结论图标。</summary>
    private readonly Border heroTile = Kit.Tile("", Tone.Idle, 64); // 结论图标

    /// <summary>结论标题。</summary>
    private readonly TextBlock heroTitle = new() { FontSize = 26, FontWeight = FontWeights.SemiBold }; // 标题

    /// <summary>结论说明。</summary>
    private readonly TextBlock heroSub = new() { FontSize = 14, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) }; // 说明

    /// <summary>检测时间、倒计时。</summary>
    private readonly TextBlock heroMeta = new() { FontSize = 12, Margin = new Thickness(0, 10, 0, 0) }; // 时间行

    /// <summary>锁住了什么（没通过时显示）。</summary>
    private readonly Border lockNote = new() { CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 16, 0, 0) }; // 锁定说明

    /// <summary>检测项列表。</summary>
    private readonly StackPanel itemList = new(); // 检测项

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

    /// <summary>每秒刷新倒计时（只读最新快照，不发命令）。</summary>
    private readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromSeconds(1) }; // 倒计时

    /// <summary>正在跑手动检测。</summary>
    private bool running; // 检测中

    /// <summary>建页面。</summary>
    public EnvPage()
    {
        btnRecheck = Kit.Button("", "重新检测", "btnRecheck", async (_, _) => await RecheckAsync(), "LargePrimaryButton");
        btnRepair = Kit.Button("", "修复规则", "btnRepair", async (_, _) => await RepairAsync(), "LargeButton");
        btnAck = Kit.Button("", "确认警报", "btnAckEnv", async (_, _) => await AckAsync(), "LargeButton");

        // 结论卡
        StackPanel words = new() { VerticalAlignment = VerticalAlignment.Center }; // 文字
        words.Children.Add(heroTitle.Paint(TextBlock.ForegroundProperty, "InkBrush"));
        words.Children.Add(heroSub.Paint(TextBlock.ForegroundProperty, "MutedBrush"));
        words.Children.Add(heroMeta.Paint(TextBlock.ForegroundProperty, "FaintBrush"));
        Ui.Ids(heroTitle, "txtEnvState", "环境结论");
        Ui.Ids(heroSub, "txtEnvReason", "环境说明");
        Ui.Ids(heroMeta, "txtEnvMeta", "检测时间");
        DockPanel heroRow = new(); // 图标 + 文字
        heroTile.Margin = new Thickness(0, 0, 20, 0);
        heroTile.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(heroTile, Dock.Left);
        heroRow.Children.Add(heroTile);
        heroRow.Children.Add(words);
        WrapPanel actions = new() { Margin = new Thickness(84, 18, 0, 0) }; // 按钮行
        foreach (Button button in new[] { btnRecheck, btnRepair, btnAck })
        {
            button.Margin = new Thickness(0, 0, 10, 0);
            actions.Children.Add(button);
        }

        StackPanel hero = new(); // 结论卡内容
        hero.Children.Add(heroRow);
        hero.Children.Add(lockNote.Paint(Border.BackgroundProperty, "BadSoftBrush"));
        hero.Children.Add(actions);
        Ui.Ids(lockNote, "noteEnvLocked", "已锁死");

        // 检测项卡
        StackPanel list = new(); // 检测项卡内容
        list.Children.Add(Kit.Section("", "检测项"));
        TextBlock hint = Ui.Text("标「必过」的有一项没过就锁死；其余只提示，不影响使用。", 12, Tone.Muted); // 说明
        hint.Margin = new Thickness(0, 2, 0, 8);
        list.Children.Add(hint);
        list.Children.Add(itemList);

        // 日志卡（折叠）
        Expander logs = new() { Header = "运行日志（排查问题时看）", Content = logBox, Margin = new Thickness(0, 0, 0, 0) }; // 日志
        logs.Expanded += async (_, _) => await LoadLogsAsync();
        Ui.Ids(logs, "expLogs", "运行日志");

        StackPanel page = new() { Margin = new Thickness(28, 24, 28, 28), MaxWidth = 920 }; // 页面
        page.Children.Add(Card(hero, "cardEnvHero"));
        page.Children.Add(Card(list, "cardEnvItems"));
        page.Children.Add(Card(logs, "cardEnvLogs"));
        Content = new ScrollViewer { Content = page, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        clock.Tick += (_, _) => PaintMeta();
        Loaded += (_, _) => clock.Start();
        Unloaded += (_, _) => clock.Stop();
        Render(null);
    }

    /// <summary>切到本页。</summary>
    public void OnShown()
    {
        Render(MainWindow.Current.Latest);
    }

    /// <summary>快照变了。</summary>
    /// <param name="snapshot">最新快照。</param>
    public void OnSnapshot(Snapshot snapshot) => Render(snapshot);

    /// <summary>按环境闸门画整页。</summary>
    /// <param name="snapshot">快照；没连上为 null。</param>
    private void Render(Snapshot? snapshot)
    {
        JsonObject? env = snapshot?.Status.O("env"); // 环境闸门
        string state = env.S("state"); // 状态
        (string title, Tone tone) = MainWindow.EnvSummary(env, snapshot is null);
        heroTitle.Text = title;
        string glyph = state switch { "pass" => "", "fail" => "", _ => "" }; // 图标
        Border tile = Kit.Tile(glyph, tone, 64); // 新图标（换色、换字）
        UIElement icon = tile.Child; // 图标字（先从临时方块上摘下来，WPF 一个元素只能有一个父）
        tile.Child = null;
        heroTile.Child = icon;
        heroTile.Paint(Border.BackgroundProperty, tone.Soft);
        heroSub.Text = snapshot is null
            ? "连上 Guard 后自动检测"
            : state switch
            {
                "pass" => "必过项全部通过，可以打开浏览器、开启反代。电脑网络一变会自动重新检测。",
                "fail" => env.S("reason"),
                _ => env.S("reason").Length > 0 ? env.S("reason") : "正在检测，稍等几秒",
            };

        lockNote.Child = Ui.Text("浏览器、专属线路、反代已全部关闭，内部网络已锁死。环境恢复后自动解锁、反代自动恢复；浏览器要你重新打开。", 13, Tone.Ink_);
        ((TextBlock)lockNote.Child).TextWrapping = TextWrapping.Wrap;
        lockNote.Visibility = state == "fail" ? Visibility.Visible : Visibility.Collapsed;
        btnRecheck.IsEnabled = snapshot is not null && !running;
        btnRepair.IsEnabled = snapshot is not null && !running;
        btnAck.Visibility = snapshot?.Alert is null ? Visibility.Collapsed : Visibility.Visible;

        itemList.Children.Clear();
        List<JsonObject> items = env.Arr("items"); // 检测项
        if (items.Count == 0)
        {
            itemList.Children.Add(Ui.Text(snapshot is null ? "—" : "第一次检测还没出结果", 13, Tone.Muted));
        }

        foreach (JsonObject item in items.OrderBy(i => i.B("ok")).ThenByDescending(i => i.B("blocking")))
        {
            itemList.Children.Add(Row(item));
        }

        PaintMeta();
    }

    /// <summary>时间行：上次检测、连续失败次数、自动重检倒计时（读最新快照，每秒刷新）。</summary>
    private void PaintMeta()
    {
        JsonObject? env = MainWindow.Current.Latest?.Status.O("env"); // 环境闸门
        if (env is null)
        {
            heroMeta.Text = "";
            return;
        }

        List<string> parts = []; // 各段
        if (DateTime.TryParse(env.S("at"), out DateTime at))
        {
            parts.Add($"上次结论 {at:HH:mm:ss}");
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
        else if (env.S("state") == "pass")
        {
            parts.Add("网络有变化时自动重检");
        }

        heroMeta.Text = string.Join(" · ", parts);
    }

    /// <summary>一个检测项：状态方块、名字、必过标记、说明、修法。</summary>
    /// <param name="item">检测项。</param>
    /// <returns>一行。</returns>
    private static Border Row(JsonObject item)
    {
        bool ok = item.B("ok"); // 通过
        bool blocking = item.B("blocking"); // 必过
        Tone tone = ok ? Tone.Ok : blocking ? Tone.Bad : Tone.Warn; // 色调
        DockPanel row = new(); // 一行
        Border tile = Kit.Tile(ok ? "" : blocking ? "" : "", tone, 28); // 状态
        tile.Margin = new Thickness(0, 2, 12, 0);
        tile.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(tile, Dock.Left);
        row.Children.Add(tile);
        TextBlock verdict = Ui.Text(ok ? "通过" : blocking ? "没过" : "提示", 12, tone, true); // 结论
        verdict.Margin = new Thickness(12, 6, 0, 0);
        verdict.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(verdict, Dock.Right);
        row.Children.Add(verdict);
        StackPanel words = new(); // 文字
        StackPanel head = new() { Orientation = Orientation.Horizontal }; // 名字 + 必过
        head.Children.Add(Ui.Text(item.S("name"), 14, Tone.Ink_, true));
        if (blocking)
        {
            Border must = Kit.Pill("必过", Tone.Accent); // 必过标记
            must.Margin = new Thickness(8, 0, 0, 0);
            must.VerticalAlignment = VerticalAlignment.Center;
            head.Children.Add(must);
        }

        words.Children.Add(head);
        if (item.S("detail").Length > 0)
        {
            TextBlock detail = Ui.Text(item.S("detail"), 12, Tone.Muted); // 说明
            detail.TextWrapping = TextWrapping.Wrap;
            detail.Margin = new Thickness(0, 3, 0, 0);
            words.Children.Add(detail);
        }

        if (!ok && item.S("fix").Length > 0)
        {
            TextBlock fix = Ui.Text("怎么修：" + item.S("fix"), 12, Tone.Ink_); // 修法
            fix.TextWrapping = TextWrapping.Wrap;
            fix.Margin = new Thickness(0, 3, 0, 0);
            words.Children.Add(fix);
        }

        row.Children.Add(words);
        Border box = new() { Child = row, Padding = new Thickness(0, 10, 0, 10), BorderThickness = new Thickness(0, 0, 0, 1) }; // 外框
        Ui.Ids(box, "env_" + item.S("name"), $"{item.S("name")}：{(ok ? "通过" : "没过")}");
        return box.Paint(Border.BorderBrushProperty, "LineBrush");
    }

    /// <summary>卡片外框。</summary>
    /// <param name="child">内容。</param>
    /// <param name="id">自动化 id。</param>
    /// <returns>卡片。</returns>
    private static Border Card(UIElement child, string id)
    {
        Border card = new()
        {
            Child = child, CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1), Padding = new Thickness(24, 20, 24, 20),
            Margin = new Thickness(0, 0, 0, 16),
        }; // 卡片
        Ui.Ids(card, id);
        return card.Paint(Border.BackgroundProperty, "SurfaceBrush").Paint(Border.BorderBrushProperty, "LineBrush");
    }

    /// <summary>重新检测。</summary>
    /// <returns>异步任务。</returns>
    private async Task RecheckAsync()
    {
        running = true;
        btnRecheck.IsEnabled = false;
        heroMeta.Text = "正在检测…";
        try
        {
            await MainWindow.Current.RecheckAsync();
        }
        finally
        {
            running = false;
            Render(MainWindow.Current.Latest);
        }
    }

    /// <summary>修复规则：叫 Guard 重新核对并补齐隔离规则，然后重新检测。</summary>
    /// <returns>异步任务。</returns>
    private async Task RepairAsync()
    {
        running = true;
        btnRepair.IsEnabled = false;
        try
        {
            JsonNode? data = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "repair" }); // 响应
            if (data is not null)
            {
                MainWindow.Current.Info("规则已核对修复，正在重新检测");
                await MainWindow.Current.RecheckAsync();
            }
        }
        finally
        {
            running = false;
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
