using System.Globalization;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AirLite.Gui.Pages;

/// <summary>
/// 账号详情的「网络检测」卡：头部（状态胶囊 + 检测按钮）→ 进度条（已出结果 / 12）→ 基础五步 → 可收起的 Claude 七项（实测 · 要求 · 修法）→ 结论。
/// 检测中读会话的实时步骤；测完读工作区记下的 claudeLast。卡片和各行跨快照复用，状态变了才播动画（转圈、弹一下、没过抖一下）。
/// </summary>
internal sealed class NetCheckCard
{
    /// <summary>总项数：基础五步 + Claude 七项。</summary>
    private const int Total = 12;

    private readonly CheckRow[] steps = CheckRow.BaseSteps.Select(s => new CheckRow(s.Id, s.Title, "account", "net_")).ToArray(); // 基础五步
    private readonly CheckRow[] items = CheckRow.ClaudeItems.Select(s => new CheckRow(s.Id, s.Title, "account", "item_")).ToArray(); // Claude 七项
    private readonly ScaleTransform fill = new(0, 1); // 进度条长度
    private readonly Border bar = new() { Height = 4, CornerRadius = new CornerRadius(2), RenderTransformOrigin = new Point(0, 0.5) }; // 进度条
    private readonly TextBlock count = new() { FontSize = 12, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center }; // n / 12
    private readonly TextBlock sub = Ui.Text("", 12, Tone.Muted); // 副标题：上次检测时间和出口
    private readonly TextBlock summary = Ui.Text("", 13, Tone.Ink_); // 结论
    private readonly Border summaryBox = new() { CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 12, 16, 12), Margin = new Thickness(0, 16, 0, 0) }; // 结论框
    private readonly ContentControl pillSlot = new() { VerticalAlignment = VerticalAlignment.Center }; // 状态胶囊位
    private readonly Button run; // 检测按钮
    private readonly Fold fold; // Claude 七项（可收起）
    private readonly TextBlock foldWord = Ui.Text("", 12, Tone.Muted); // 七项的小结
    private readonly Border card; // 卡片
    private string accountId = ""; // 现在画的账号
    private bool userFolded; // 用户自己点过展开 / 收起（之后不再按结果自动开合）
    private bool busy; // 正在发检测请求

    /// <summary>建卡片（只建一次，每次快照调 <see cref="Update"/>）。</summary>
    public NetCheckCard()
    {
        StackPanel body = new(); // 内容
        DockPanel head = new() { Margin = new Thickness(0, 0, 0, 16) }; // 头部
        run = Kit.Button("\ue72c", "检测", "btnNetCheck", async (_, _) => await RunAsync());
        run.Margin = new Thickness(12, 0, 0, 0);
        run.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(run, Dock.Right);
        head.Children.Add(run);
        DockPanel.SetDock(pillSlot, Dock.Right);
        head.Children.Add(pillSlot);
        Border tile = Kit.Tile("\ue774", Tone.Accent, 40); // 图标
        tile.Margin = new Thickness(0, 0, 16, 0);
        DockPanel.SetDock(tile, Dock.Left);
        head.Children.Add(tile);
        StackPanel words = new() { VerticalAlignment = VerticalAlignment.Center }; // 标题 + 副标题
        words.Children.Add(Ui.Text("网络检测", 16, Tone.Ink_, true));
        sub.Margin = new Thickness(0, 4, 0, 0);
        sub.TextTrimming = TextTrimming.CharacterEllipsis;
        Ui.Ids(sub, "txtNetCheckSub", "");
        words.Children.Add(sub);
        head.Children.Add(words);
        body.Children.Add(head);

        Grid track = new() { VerticalAlignment = VerticalAlignment.Center }; // 进度槽
        track.Children.Add(new Border { Height = 4, CornerRadius = new CornerRadius(2) }.Paint(Border.BackgroundProperty, "LineBrush"));
        bar.RenderTransform = fill;
        track.Children.Add(bar);
        DockPanel progress = new() { Margin = new Thickness(0, 0, 0, 8) }; // 进度条 + 计数
        count.Paint(TextBlock.FontFamilyProperty, "FontMono");
        Ui.Ids(count, "txtNetCheckCount", "");
        DockPanel.SetDock(count, Dock.Right);
        progress.Children.Add(count);
        progress.Children.Add(track);
        body.Children.Add(progress);

        foreach (CheckRow row in steps)
        {
            body.Children.Add(row.Box);
        }

        StackPanel list = new() { Margin = new Thickness(16, 0, 0, 0) }; // 七项
        foreach (CheckRow row in items)
        {
            list.Children.Add(row.Box);
        }

        StackPanel foldHead = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 8) }; // 七项标题
        foldHead.Children.Add(Ui.Text("Claude 环境七项", 14, Tone.Ink_, true));
        foldWord.Margin = new Thickness(12, 0, 0, 0);
        foldWord.VerticalAlignment = VerticalAlignment.Center;
        foldHead.Children.Add(foldWord);
        fold = new Fold(foldHead, list, "netItems", "Claude 环境七项");
        fold.Toggled += _ => userFolded = true;
        Border foldLine = new() { Child = fold.Root, BorderThickness = new Thickness(0, 1, 0, 0), Margin = new Thickness(0, 8, 0, 0), Padding = new Thickness(0, 8, 0, 0) }; // 分隔
        body.Children.Add(foldLine.Paint(Border.BorderBrushProperty, "LineBrush"));

        summary.TextWrapping = TextWrapping.Wrap;
        Ui.Ids(summary, "txtNetCheckSummary", "");
        summaryBox.Child = summary;
        body.Children.Add(summaryBox);
        card = Blocks.Card(body, "cardNetCheck", "网络检测");
    }

    /// <summary>按快照更新整张卡，返回卡片（页面每次重画都重新放进去）。</summary>
    /// <param name="config">账号配置。</param>
    /// <param name="ready">Guard 的就绪裁决（带 claudeChecking、claudeLast）；没有为 null。</param>
    /// <param name="session">会话（检测会话或浏览器；没有为 null）。</param>
    /// <returns>卡片。</returns>
    public Border Update(JsonObject config, JsonObject? ready, JsonObject? session)
    {
        string id = config.S("id"); // 账号 id
        if (id != accountId)
        {
            accountId = id;
            userFolded = false;
            foreach (CheckRow row in steps.Concat(items))
            {
                row.Reset();
            }
        }

        NetCheckView view = NetCheckView.Of(ready, session); // 该显示什么
        for (int i = 0; i < steps.Length; i++)
        {
            (string state, string note) = view.Steps[i];
            steps[i].Update(state, note);
        }

        for (int i = 0; i < items.Length; i++)
        {
            (string state, string note) = view.Items[i];
            items[i].Update(state, note);
        }

        (string word, Tone tone) = view.Status switch
        {
            NetCheckView.Running => ("检测中", Tone.Warn),
            NetCheckView.Passed => ("通过", Tone.Ok),
            NetCheckView.Failed => ("没过", Tone.Bad),
            NetCheckView.Undetermined => ("无法判定", Tone.Warn),
            _ => ("还没检测", Tone.Idle),
        };
        Border pill = Kit.Pill(word, tone); // 状态
        Ui.Ids(pill, "pillNetCheck", "网络检测：" + word);
        pillSlot.Content = pill;

        int done = view.Settled; // 已出结果
        count.Text = $"{done} / {Total}";
        count.Paint(TextBlock.ForegroundProperty, tone.Ink);
        Ui.Ids(count, "txtNetCheckCount", $"已出结果 {done} 项，共 {Total} 项");
        bar.Paint(Border.BackgroundProperty, view.Status switch
        {
            NetCheckView.Passed => "BarAccentBrush",
            NetCheckView.Failed => "BarBadBrush",
            _ => "BarWarnBrush",
        });
        Motion.To(fill, ScaleTransform.ScaleXProperty, done / (double)Total, Motion.State, Motion.Out);

        JsonObject? last = ready.O("claudeLast"); // 上次结果
        string when = When(last.S("at")); // 上次时间
        string ip = view.Status == NetCheckView.Running ? session.O("exit").S("ip") : last.S("ip"); // 出口
        string subText = view.Status == NetCheckView.Running ? "正在检测：线路 → 出口 → Claude 环境，不会打开浏览器窗口"
            : last is null ? "建好账号会自动检测一次；也可以随时点右边的按钮"
            : $"上次检测 {when}" + (ip.Length > 0 ? " · 出口 " + ip : ""); // 副标题
        sub.Text = subText;
        Ui.Ids(sub, "txtNetCheckSub", subText);

        int itemOk = view.Items.Count(i => i.State == "ok"); // 七项通过数
        int itemBad = view.Items.Count(i => i.State is "fail" or "undetermined"); // 七项没过数
        foldWord.Text = itemOk + itemBad == 0 ? "还没出结果" : itemBad == 0 ? $"{itemOk} 项全过" : $"{itemOk} 项通过 · {itemBad} 项没过";
        foldWord.Paint(TextBlock.ForegroundProperty, (itemBad > 0 ? Tone.Bad : itemOk > 0 ? Tone.Ok : Tone.Muted).Ink);
        if (!userFolded)
        {
            bool want = itemBad > 0 || view.Status == NetCheckView.Running && view.Items.Any(i => i.State != "wait"); // 没过或正在出结果时展开
            fold.Set(want, fold.IsOpen != want);
        }

        summary.Text = view.Summary;
        Ui.Ids(summary, "txtNetCheckSummary", view.Summary);
        summaryBox.Visibility = view.Summary.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        summaryBox.Paint(Border.BackgroundProperty, (view.Status switch
        {
            NetCheckView.Passed => Tone.Ok,
            NetCheckView.Failed => Tone.Bad,
            NetCheckView.Running => Tone.Accent,
            _ => Tone.Warn,
        }).Soft);

        bool open = Snapshot.HasBrowser(session); // 浏览器开着
        bool hasNode = config.S("nodeId").Length > 0; // 选了节点
        run.Content = Kit.Label("\ue72c", view.Status == NetCheckView.Running ? "检测中…" : last is null ? "检测" : "重新检测");
        run.Style = (Style)Application.Current.FindResource(view.Status is NetCheckView.Failed or NetCheckView.Undetermined or NetCheckView.None && hasNode ? "PrimaryButton" : "GhostButton");
        run.IsEnabled = !busy && view.Status != NetCheckView.Running && !open && hasNode && MainWindow.Current.EnvPassed;
        run.ToolTip = !hasNode ? "先在下面「账号设置」选节点" : open ? "浏览器开着：用进入时的现场检测结果" : !MainWindow.Current.EnvPassed ? "首页环境检测通过后才能检测" : "后台检测这个账号的线路、出口和 Claude 环境，不打开浏览器";
        return card;
    }

    /// <summary>发检测请求；被跳过时说明原因。</summary>
    /// <returns>异步任务。</returns>
    private async Task RunAsync()
    {
        string id = accountId; // 账号
        busy = true;
        run.IsEnabled = false;
        try
        {
            JsonNode? result = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "claude.recheck", ["id"] = id }); // 结果
            JsonObject? skip = result.Arr("skipped").FirstOrDefault(); // 被跳过
            if (skip is not null)
            {
                MainWindow.Current.ReportError("没法检测：" + skip.S("why"));
            }
            else if (result is not null)
            {
                await MainWindow.Current.WaitSnapshotAsync(s => s.Relay.O("ready").Arr("accounts").FirstOrDefault(a => a.S("id") == id).B("claudeChecking") || s.Session(id) is not null, TimeSpan.FromSeconds(3));
            }
        }
        finally
        {
            busy = false;
        }
    }

    /// <summary>ISO 时间换成“几分钟前 / 今天 14:05 / 12-10 14:05”。</summary>
    /// <param name="iso">ISO 时间。</param>
    /// <returns>人话时间；读不出返回空。</returns>
    private static string When(string iso)
    {
        if (!DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime at))
        {
            return "";
        }

        TimeSpan ago = DateTime.Now - at.ToLocalTime(); // 过去多久
        return ago.TotalMinutes < 1 ? "刚刚" : ago.TotalMinutes < 60 ? $"{(int)ago.TotalMinutes} 分钟前"
            : at.ToLocalTime().Date == DateTime.Today ? "今天 " + at.ToLocalTime().ToString("HH:mm") : at.ToLocalTime().ToString("MM-dd HH:mm");
    }
}
