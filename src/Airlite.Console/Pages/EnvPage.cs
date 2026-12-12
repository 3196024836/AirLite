using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

namespace AirLite.Gui.Pages;

/// <summary>
/// 首页：顶上两个大开关「环境防护」「反代」，下面是检测清单。
/// 打开环境防护 → 清单展开、逐项亮灯，并自动按 <see cref="ReadyLogic.AutoStep"/> 检测、修规则、补测订阅节点和 Claude；本机防护全部通过，防护就算开着。
/// 防护没开时反代开关锁住（点了说原因）。关掉防护 = 停掉全部浏览器、专属线路和反代。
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

    /// <summary>环境掉线后再次自动修复的最短间隔（Guard 自己也在定时复查，这里只补“修规则”这一步，防止来回折腾）。</summary>
    private static readonly TimeSpan AutoAgain = TimeSpan.FromMinutes(2);

    /// <summary>环境防护大开关。</summary>
    private readonly BigToggle protect = new(true, "环境防护", "swProtect"); // 防护

    /// <summary>反代大开关。</summary>
    private readonly Border accountAlert = new() { Padding = new Thickness(16), CornerRadius = new CornerRadius(12), Margin = new Thickness(0, 0, 0, 16) };
    private readonly TextBlock accountError = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly BigToggle relayTile = new(false, "反代", "swRelayMaster"); // 反代

    /// <summary>正在自动做哪一步（自动修复进行中才显示）。</summary>
    private readonly TextBlock autoText = new() { FontSize = 13, VerticalAlignment = VerticalAlignment.Center }; // 进行中的一步

    /// <summary>自动修复进度条（进行中才显示）。</summary>
    private readonly Border autoBar = new() { CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 12, 16, 12), Margin = new Thickness(0, 0, 0, 16), Visibility = Visibility.Collapsed }; // 进度条

    /// <summary>一句汇总（几项要处理）。</summary>
    private readonly TextBlock summary = new() { FontSize = 16, FontWeight = FontWeights.SemiBold }; // 汇总

    /// <summary>检测时间、倒计时。</summary>
    private readonly TextBlock meta = new() { FontSize = 12, Margin = new Thickness(0, 4, 0, 0) }; // 时间行

    /// <summary>检测项列表。</summary>
    private readonly StackPanel rowsPanel = new(); // 一列

    private readonly StackPanel recent = new();
    private readonly TextBlock[] counters = [Ui.Text("—", 17, null, true), Ui.Text("—", 17, null, true), Ui.Text("—", 17, null, true)];
    private string? recentKey;
    private readonly StackPanel guide = new();
    private readonly Expander checks = new() { Header = "查看检测详情", Margin = new Thickness(0, 0, 0, 12) };
    private string guideKey = "";
    private bool opening;

    /// <summary>锁住了什么（锁死时显示）。</summary>
    private readonly Border lockNote = new() { CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 12, 16, 12), Margin = new Thickness(0, 0, 0, 16) }; // 锁定说明

    /// <summary>按钮：重新检测并修复。</summary>
    private readonly Button btnRecheck; // 重新检测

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

    /// <summary>下次重画要播逐项亮灯（进入首页、重新检测、打开防护后置位）。</summary>
    private bool scanPending = true; // 要扫描

    private bool busy; // 普通操作不阻止紧急关闭
    private bool stopping;
    private bool Busy => busy || stopping;

    /// <summary>自动检测修复正在跑的那一步（空 = 没在跑）。</summary>
    private string autoStep = ""; // 当前步

    /// <summary>自动修复的轮次（关掉防护或重新开始时加一，旧的那轮停下）。</summary>
    private int autoTurn; // 轮次

    /// <summary>上次自动修复开始的时刻。</summary>
    private DateTime autoAt = DateTime.MinValue; // 上次开始

    /// <summary>上一张快照里本机防护是否通过（从通过掉到没过时再自动修一次）。</summary>
    private bool? wasReady; // 上次的防护结论

    /// <summary>建页面。</summary>
    public EnvPage()
    {
        btnRecheck = Kit.Button("", "重新检测修复", "btnRecheck", async (_, _) => await RecheckAsync(), "LargeButton");
        btnAck = Kit.Button("", "确认警报", "btnAckEnv", async (_, _) => await AckAsync(), "LargeButton");
        protect.Switch.Click += async (_, _) => await ProtectAsync();
        relayTile.Switch.Click += async (_, _) => await ToggleAsync();

        UniformGrid metrics = new() { Columns = 3, Margin = new Thickness(12, 12, 12, 12) };
        string[] labels = ["可用节点", "已授权账号", "运行中的浏览器"];
        string[] destinations = ["subs", "relay", "accounts"];
        string[] glyphs = ["\ue968", "\ue716", "\ue774"];
        for (int i = 0; i < counters.Length; i++)
        {
            string key = destinations[i];
            DockPanel row = new();
            Border tile = Kit.Tile(glyphs[i], i == 2 ? Tone.Ok : Tone.Accent, 40);
            tile.Margin = new Thickness(0, 0, 12, 0);
            row.Children.Add(tile);
            TextBlock arrow = Ui.Text("›", 18, Tone.Muted);
            arrow.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(arrow, Dock.Right);
            row.Children.Add(arrow);
            row.Children.Add(new StackPanel { Children = { Ui.Text(labels[i], 13, Tone.Muted), counters[i] } });
            Button link = Ui.Button(labels[i], "home_" + key, (_, _) => MainWindow.Current.Navigate(key), "GhostButton");
            link.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            link.Content = row;
            link.Height = 64;
            metrics.Children.Add(link);
        }
        Border tiles = protect.Hero(relayTile, metrics);

        // 自动修复进度
        DockPanel autoRow = new(); // 一行
        TextBlock spin = Kit.Glyph("", 14); // 转圈图标
        spin.Margin = new Thickness(0, 0, 8, 0);
        spin.VerticalAlignment = VerticalAlignment.Center;
        autoRow.Children.Add(spin);
        autoRow.Children.Add(autoText.Paint(TextBlock.ForegroundProperty, "InkBrush"));
        autoBar.Child = autoRow;
        autoBar.Paint(Border.BackgroundProperty, "AccentSoftBrush");
        Ui.Ids(autoBar, "barAutoFix", "自动检测修复进度");
        Ui.Ids(autoText, "txtAutoStep", "正在做的一步");

        TextBlock lockText = Ui.Text("浏览器、专属线路、反代已全部关闭，内部网络已锁死。环境恢复后自动解锁、反代自动恢复；浏览器要你重新打开。", 13, Tone.Ink_); // 锁定说明
        lockText.TextWrapping = TextWrapping.Wrap;
        lockNote.Child = lockText;
        lockNote.Paint(Border.BackgroundProperty, "BadSoftBrush");
        lockNote.Visibility = Visibility.Collapsed;
        Ui.Ids(lockNote, "noteEnvLocked", "已锁死");

        // 清单：标题行（汇总 + 时间，右边两个小操作）+ 一列检测项
        StackPanel words = new() { VerticalAlignment = VerticalAlignment.Center }; // 文字
        words.Children.Add(summary.Paint(TextBlock.ForegroundProperty, "InkBrush"));
        words.Children.Add(meta.Paint(TextBlock.ForegroundProperty, "FaintBrush"));
        Ui.Ids(summary, "txtEnvState", "首页汇总");
        Ui.Ids(meta, "txtEnvMeta", "检测时间");
        StackPanel actions = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center }; // 按钮行
        foreach (Button button in new[] { btnRecheck, btnAck })
        {
            button.Margin = new Thickness(8, 0, 0, 0);
            actions.Children.Add(button);
        }

        DockPanel head = new() { Margin = new Thickness(0, 12, 0, 8) }; // 标题行
        DockPanel.SetDock(actions, Dock.Right);
        head.Children.Add(actions);
        head.Children.Add(words);
        StackPanel listBody = new(); // 清单内容
        listBody.Children.Add(head);
        listBody.Children.Add(guide);
        checks.Paint(Control.ForegroundProperty, "InkBrush");
        checks.Content = rowsPanel;
        listBody.Children.Add(checks);
        Border list = Blocks.Card(listBody, "cardReady", "检测清单"); // 清单卡
        list.Padding = new Thickness(24, 8, 24, 8);

        // 运行日志（折叠）
        Expander logs = new() { Header = "运行日志（排查问题时看）", Content = logBox }; // 日志
        logs.Paint(Control.ForegroundProperty, "InkBrush");
        logs.Expanded += async (_, _) => await LoadLogsAsync();
        Ui.Ids(logs, "expLogs", "运行日志");

        StackPanel page = new(); // 页面
        DockPanel issue = new();
        Button resolve = Ui.Button("去处理", "btnResolveAccount", (_, _) =>
        {
            if (MainWindow.Current.Latest?.AccountIssue is not { } problem) return;
            if (problem.ShowGate) MainWindow.Current.ShowBrowser(problem.Id);
            else MainWindow.Current.OpenAccount(problem.Id);
        });
        DockPanel.SetDock(resolve, Dock.Right);
        resolve.Margin = new Thickness(16, 0, 0, 0);
        issue.Children.Add(resolve);
        issue.Children.Add(accountError.Paint(TextBlock.ForegroundProperty, "BadBrush"));
        accountAlert.Child = issue;
        page.Children.Add(accountAlert.Paint(Border.BackgroundProperty, "BadSoftBrush"));
        page.Children.Add(tiles);
        page.Children.Add(autoBar);
        page.Children.Add(lockNote);
        page.Children.Add(recent);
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

    /// <summary>快照变了：清单没变就不重画；防护开着而本机防护刚连上就没过、或从通过掉到没过，就自动修一次（两次之间至少隔 <see cref="AutoAgain"/>）。</summary>
    /// <param name="snapshot">最新快照。</param>
    public void OnSnapshot(Snapshot snapshot)
    {
        Render(snapshot);
        if (snapshot.Relay is null)
        {
            wasReady = null;
            return;
        }

        bool ready = ReadyLogic.MasterCanOpen(snapshot.Relay.O("ready")); // 本机防护通过
        bool fell = wasReady != false && !ready; // 刚连上就没过，或从通过掉到没过
        wasReady = ready;
        bool first = autoAt == DateTime.MinValue; // 这次启动还没自动跑过
        if (!stopping && UiPrefs.Protection && autoStep.Length == 0 && (first || (fell && DateTime.UtcNow - autoAt > AutoAgain)) && MainWindow.Current.Health != Health.Checking)
        {
            _ = AutoRunAsync();
        }
    }

    /// <summary>按快照画整页。</summary>
    /// <param name="snapshot">快照；没连上为 null。</param>
    private void Render(Snapshot? snapshot)
    {
        Health health = snapshot is null ? Health.Connecting : MainWindow.Current.Health; // 结论
        JsonObject? relay = snapshot?.Relay; // 反代
        bool intent = UiPrefs.Protection || opening; // 用户要防护
        rows = ReadyLogic.BuildHome(relay, health == Health.Checking || autoStep.Length > 0);
        summary.Text = health switch
        {
            Health.Connecting => "连上 Guard 后自动检测",
            Health.Checking when intent => "正在检测…",
            _ => !intent ? "开始使用" : rows.Count == 0 ? "正在汇总…" : ReadyLogic.HomeSummary(rows),
        };

        bool locked = health == Health.Locked && intent; // 锁死（防护关着时页面已经说了“关着”，不再叠一条红字）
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

        autoText.Text = ReadyLogic.AutoStepText(autoStep);
        autoBar.Visibility = autoStep.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        btnRecheck.IsEnabled = snapshot is not null && !Busy && autoStep.Length == 0;
        btnRecheck.Visibility = intent ? Visibility.Visible : Visibility.Collapsed;
        btnAck.Visibility = snapshot?.Alert is null ? Visibility.Collapsed : Visibility.Visible;

        int count = snapshot?.Configs.Count(a => !Snapshot.IsDiscarded(a)) ?? 0;
        counters[0].Text = relay is null ? "—" : MainWindow.Current.CheckingNodes ? "检测中" : relay.O("ready").Texts("qualifiedNodes").Count.ToString();
        counters[1].Text = relay is null ? "—" : $"{snapshot!.AuthorizedCount} / {count}";
        counters[2].Text = snapshot is null ? "—" : $"{snapshot.BrowserCount} / {count}";
        string? recentVersion = snapshot is null ? null : $"{snapshot.Key}|{MainWindow.Current.NodeNamesVersion}|{MainWindow.Current.CheckingNodes}";
        if (recentKey != recentVersion)
        {
            recentKey = recentVersion;
            recent.Children.Clear();
            if (snapshot is not null && count > 0)
            {
                Button all = Ui.Button("全部账号  →", "homeAll", (_, _) => MainWindow.Current.Navigate("accounts"), "GhostButton");
                recent.Children.Add(Blocks.Head("我的账号", "", all));
                recent.Children.Add(AccountsPage.TableHeader());
                foreach (JsonObject config in snapshot.Configs.Where(a => !Snapshot.IsDiscarded(a))
                    .OrderByDescending(a => Snapshot.HasBrowser(snapshot.Session(a.S("id")))).Take(3))
                {
                    var verdict = relay.O("ready").Arr("accounts").FirstOrDefault(a => a.S("id") == config.S("id"));
                    recent.Children.Add(AccountsPage.AccountRow(snapshot, config, verdict, verdict.Texts("problems"), true));
                }
                recent.Margin = new Thickness(0, 4, 0, 16);
            }
        }
        var problem = snapshot?.AccountIssue;
        accountAlert.Visibility = problem is null ? Visibility.Collapsed : Visibility.Visible;
        accountError.Text = problem is { } issue ? $"{issue.Name}：{issue.Reason}" : "";
        if (problem is not null) summary.Text = "账号异常 · 请先处理上方提示";
        bool guided = problem is null && relay is not null && (!intent || HealthLogic.IsReady(health) && !relay.O("ready").Arr("accounts").Any(a => a.B("loggedIn") && a.B("relayOn")));
        guide.Visibility = guided ? Visibility.Visible : Visibility.Collapsed;
        if (guided)
        {
            summary.Text = "开始使用";
            PaintGuide(relay!, intent);
        }
        checks.Visibility = intent ? Visibility.Visible : Visibility.Collapsed;
        if (autoStep.Length > 0 || locked || snapshot?.Alert is not null)
        {
            checks.IsExpanded = true;
        }
        else if (scanPending)
        {
            checks.IsExpanded = false;
        }

        string signature = string.Join("\n", rows.Select(r => r.Signature)) + "|" + Busy + "|" + intent; // 清单指纹
        if (signature != drawn || scanPending)
        {
            bool scan = scanPending && rows.Count > 0 && intent; // 这次播逐项亮灯
            Rebuild(scan, snapshot is null);
            drawn = signature;
            scanPending = scanPending && rows.Count == 0;
        }

        PaintProtect(health, relay, intent);
        PaintRelay(relay, intent);
        PaintMeta();
    }

    /// <summary>只有当前一步显示主操作，后续步骤不能跳过环境校验。</summary>
    private void PaintGuide(JsonObject relay, bool intent)
    {
        JsonObject? ready = relay.O("ready");
        JsonObject? account = ready.Arr("accounts").FirstOrDefault();
        bool qualified = ready.Texts("qualifiedNodes").Count > 0;
        bool relayOn = relay.B("enabled");
        int step = !qualified ? 0 : !intent || !relayOn ? 1 : account is null ? 2 : 3;
        string key = $"{step}|{intent}|{account.S("id")}|{Busy}";
        if (key == guideKey)
        {
            return;
        }

        guideKey = key;
        guide.Children.Clear();
        string[] titles = ["导入订阅", "开启环境防护", "添加账号", "关联反代账号"];
        string[] hints = ["导入后自动筛选可用节点。", "自动检测并修复，通过后同时开启反代。", "确认名称和专属节点，创建独立环境。", "只用网页可跳过。需要反代时关联并授权。"];
        if (intent && !relayOn)
        {
            titles[1] = "开启反代";
            hints[1] = "环境防护已通过，可以单独打开反代。";
        }

        for (int i = 0; i < titles.Length; i++)
        {
            DockPanel row = new() { Margin = new Thickness(0, 12, 0, 12) };
            TextBlock number = Ui.Text(i < step ? "✓" : (i + 1).ToString(), 14, Tone.Ink_, true);
            number.HorizontalAlignment = HorizontalAlignment.Center;
            number.VerticalAlignment = VerticalAlignment.Center;
            number.Paint(TextBlock.ForegroundProperty, i == step ? "OnAccentBrush" : i < step ? "OkBrush" : "MutedBrush");
            Border dot = new() { Width = 34, Height = 34, CornerRadius = new CornerRadius(17), Child = number, Margin = new Thickness(0, 0, 16, 0) };
            row.Children.Add(dot.Paint(Border.BackgroundProperty, i == step ? "AccentBrush" : i < step ? Tone.Ok.Soft : "AccentSoftBrush"));
            if (i == step)
            {
                Button next = Kit.Button("", i == 3 ? "查看账号" : titles[i], "btnGuideNext", async (_, _) =>
                {
                    if (step == 0) MainWindow.Current.Navigate("subs");
                    else if (step == 2) MainWindow.Current.Navigate("new");
                    else if (step == 3) MainWindow.Current.OpenAccount(account.S("id"));
                    else if (!intent) await ProtectAsync();
                    else await ToggleAsync(true);
                }, "PrimaryButton");
                next.IsEnabled = !Busy;
                DockPanel.SetDock(next, Dock.Right);
                row.Children.Add(next);
            }

            StackPanel words = new();
            words.Children.Add(Ui.Text(titles[i], 15, Tone.Ink_, true));
            TextBlock hint = Ui.Text(hints[i], 13, Tone.Muted);
            hint.Margin = new Thickness(0, 4, 0, 0);
            words.Children.Add(hint);
            row.Children.Add(words);
            guide.Children.Add(new Border { Child = row, BorderThickness = new Thickness(0, 0, 0, i < 3 ? 1 : 0) }.Paint(Border.BorderBrushProperty, "LineBrush"));
        }
    }

    /// <summary>防护大开关：开关跟用户意图走，颜色和一句话说清现在是检测中、开着、还是没过。</summary>
    /// <param name="health">结论。</param>
    /// <param name="relay">relay.status。</param>
    /// <param name="intent">用户要防护。</param>
    private void PaintProtect(Health health, JsonObject? relay, bool intent)
    {
        JsonObject? ready = relay.O("ready"); // 裁决
        protect.Switch.IsChecked = ReadyLogic.ProtectionOn(intent, ready);
        protect.Switch.IsEnabled = !stopping && (intent || !busy) && relay is not null;
        if (stopping)
        {
            protect.Paint(Tone.Idle, "正在停止浏览器和反代…");
        }
        else if (!intent && relay is not null)
        {
            protect.Paint(Tone.Idle, "导入订阅后，自动检测并修复环境");
        }
        else if (relay is null)
        {
            protect.Paint(Tone.Idle, "连上 Guard 后自动检测");
        }
        else if (autoStep.Length > 0 || health == Health.Checking)
        {
            protect.Paint(Tone.Warn, autoStep.Length > 0 ? ReadyLogic.AutoStepText(autoStep) : "正在检测…");
        }
        else if (ReadyLogic.ProtectionOn(intent, ready))
        {
            protect.Paint(Tone.Ok, "仅允许通过检测的专属线路");
        }
        else
        {
            JsonObject? bad = ready.Arr("protection").FirstOrDefault(p => p.S("state") != "ok"); // 第一项没过的
            protect.Paint(Tone.Bad, bad is null ? "没通过 · 看下面标红的项" : $"没通过：{bad.S("name")} · 修好后自动打开");
        }
    }

    /// <summary>反代大开关：防护没开时锁住（点了轻抖 + 说原因，不灰死）；开着的随时能关。</summary>
    /// <param name="relay">relay.status。</param>
    /// <param name="intent">用户要防护。</param>
    private void PaintRelay(JsonObject? relay, bool intent)
    {
        bool on = relay?.B("enabled") == true; // 开着
        string reason = ReadyLogic.RelayLockReason(intent, relay); // 锁住的原因
        relayTile.Switch.IsChecked = on;
        relayTile.Switch.IsEnabled = !Busy && relay is not null;
        Interact.SetLocked(relayTile.Switch, reason.Length > 0);
        Interact.SetLockedReason(relayTile.Switch, reason);
        ReadyLogic.HomeRow? row = ReadyLogic.RelayRow(relay); // 反代现在的样子
        if (reason.Length > 0 || row is null)
        {
            relayTile.Paint(Tone.Idle, reason.Length > 0 ? "环境防护开启后自动打开" : "连上 Guard 后显示");
            return;
        }

        if (on && !relay.B("running"))
        {
            bool blocked = MainWindow.Current.Latest?.AccountIssue is not null;
            bool pending = MainWindow.Current.Latest?.AuthorizedCount == 0;
            relayTile.Paint(pending ? Tone.Warn : blocked ? Tone.Bad : Tone.Warn, pending ? "待授权 · 尚未监听本机端口" :
                blocked ? "账号线路被阻断，反代未运行" : "等待已授权账号的线路连接");
            return;
        }

        relayTile.Paint(on ? Tone.Ok : Tone.Idle, !on ? "仅暂停反代，不影响浏览器" :
            relay.O("ready").I("enabledCount") == 0 || !relay.Arr("accounts").Any() ? "等待可用账号与授权" : row.Detail);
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
        if (row.Button.Length > 0)
        {
            Button next = Kit.Button("", row.Button, "btn_" + row.Id, async (_, _) => await GoAsync(row.Route), "GhostButton"); // 下一步
            next.VerticalAlignment = VerticalAlignment.Center;
            next.Margin = new Thickness(16, 0, 0, 0);
            next.IsEnabled = !Busy;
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
        if (env is null || !UiPrefs.Protection)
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

    /// <summary>点环境防护：开 = 记下意图、展开清单、自动检测修复；关 = 停掉全部浏览器、专属线路和反代。</summary>
    /// <returns>异步任务。</returns>
    private async Task ProtectAsync()
    {
        if (!UiPrefs.Protection && !opening)
        {
            if (MainWindow.Current.Latest?.Relay.O("ready").Texts("qualifiedNodes").Count is not > 0)
            {
                protect.Switch.IsChecked = false;
                MainWindow.Current.Navigate("subs");
                MainWindow.Current.Info("请先导入订阅，等至少一个节点通过检测。");
                return;
            }

            scanPending = true;
            opening = true;
            await AutoRunAsync(enableProtection: true);
            return;
        }

        await StopProtectionAsync();
    }

    /// <summary>顶栏和首页共用关停入口，先取消本页自动修复，再等待服务确认。</summary>
    internal async Task StopProtectionAsync()
    {
        if (stopping) return;
        if (!MainWindow.Current.Confirm("全部停止", "将关闭所有浏览器、专属线路和反代。确定停止防护？", "全部停止"))
        {
            Render(MainWindow.Current.Latest);
            return;
        }
        opening = false;
        autoTurn++; // 正在跑的自动修复停下
        autoStep = "";
        stopping = true;
        Render(MainWindow.Current.Latest);
        try
        {
            if (await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "protection.set", ["enabled"] = false }) is not null)
            {
                Snapshot? stopped = await MainWindow.Current.WaitSnapshotAsync(s => s.Status.O("env").S("state") == "off"
                    && s.Sessions.Count == 0 && s.Relay is not null && !s.Relay.B("enabled") && !s.Relay.B("running"), TimeSpan.FromSeconds(3));
                MainWindow.Current.Info(stopped is null ? "未收到停止确认，状态未知" : "环境防护已关：浏览器、专属线路和反代都已停");
            }
        }
        finally
        {
            stopping = false;
            Render(MainWindow.Current.Latest);
        }
    }

    /// <summary>
    /// 自动检测修复一轮：按 <see cref="ReadyLogic.AutoStep"/> 一步一步做，每步做完等 Guard 推来新快照再决定下一步。
    /// 每步一轮只做一次，最多四步必停；关掉防护或开始新一轮时旧的这轮停下。
    /// </summary>
    /// <param name="enableProtection">只在用户主动开启时切换 Guard 防护，普通重检不改变意图。</param>
    /// <returns>异步任务。</returns>
    private async Task AutoRunAsync(bool enableProtection = false)
    {
        int turn = ++autoTurn; // 这一轮
        autoAt = DateTime.UtcNow;
        HashSet<string> tried = []; // 做过的步骤
        try
        {
            while (turn == autoTurn && (opening || UiPrefs.Protection))
            {
                string step = ReadyLogic.AutoStep(MainWindow.Current.Latest?.Relay.O("ready"), tried); // 下一步
                if (step is "done" or "stuck")
                {
                    break;
                }

                tried.Add(step);
                autoStep = step;
                Render(MainWindow.Current.Latest);
                Snapshot? before = MainWindow.Current.Latest; // 做之前的快照
                switch (step)
                {
                    case "check":
                        if (await MainWindow.Current.CallAsync(enableProtection
                            ? new JsonObject { ["cmd"] = "protection.set", ["enabled"] = true }
                            : new JsonObject { ["cmd"] = "check.run" }) is null)
                        {
                            return;
                        }
                        break;
                    case "repair":
                        if (await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "repair" }) is not null && turn == autoTurn)
                        {
                            await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "check.run" });
                        }

                        break;
                    case "lines":
                        await CheckLinesAsync(turn);
                        break;
                    case "claude":
                        await MainWindow.Current.ClaudeRecheckAsync();
                        break;
                }

                await MainWindow.Current.WaitSnapshotAsync(s => !ReferenceEquals(s, before), TimeSpan.FromSeconds(5)); // 等结果推过来
            }
        }
        finally
        {
            if (turn == autoTurn)
            {
                opening = false;
                autoStep = "";
                scanPending = true; // 做完，逐项重新亮灯
                Render(MainWindow.Current.Latest);
            }
        }
    }

    /// <summary>自动修复里的“检测订阅节点”：发起完整检测，Guard 每推一次新快照就读一次进度，测完返回（最多等 20 分钟）。</summary>
    /// <param name="turn">所属轮次（防护关了就不再等）。</param>
    /// <returns>异步任务。</returns>
    private async Task CheckLinesAsync(int turn)
    {
        if (await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "lines.check" }) is null)
        {
            return; // 没有订阅或正在测：错误已提示
        }

        DateTime until = DateTime.UtcNow.AddMinutes(20); // 最多等到
        while (turn == autoTurn && DateTime.UtcNow < until)
        {
            Snapshot? before = MainWindow.Current.Latest; // 读进度前的快照
            JsonNode? status = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "lines.checkStatus" }); // 进度
            if (status is null || status["running"]?.GetValue<bool>() != true)
            {
                return;
            }

            autoText.Text = $"正在检测订阅节点 {status["done"]?.GetValue<int>() ?? 0}/{status["total"]?.GetValue<int>() ?? 0}…（不挡账号检测）";
            await MainWindow.Current.WaitSnapshotAsync(s => !ReferenceEquals(s, before), TimeSpan.FromSeconds(25));
        }
    }

    /// <summary>点反代开关：开要防护开着且 Guard 裁决就绪（没就绪会被拒绝并说差哪步），关随时可以。结果以下一轮快照为准。</summary>
    /// <returns>异步任务。</returns>
    private async Task ToggleAsync(bool? requested = null)
    {
        bool on = requested ?? relayTile.Switch.IsChecked == true; // 用户要的状态
        busy = true;
        relayTile.Switch.IsEnabled = false;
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

    /// <summary>重新检测修复：防护开着就重跑一轮自动修复，关着只检测。</summary>
    /// <returns>异步任务。</returns>
    private async Task RecheckAsync()
    {
        if (UiPrefs.Protection)
        {
            scanPending = true;
            await AutoRunAsync();
            return;
        }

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
