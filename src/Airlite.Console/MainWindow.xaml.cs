using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using AirLite.Gui.Pages;

namespace AirLite.Gui;

/// <summary>每个页面都要实现的两个钩子。</summary>
internal interface IPage
{
    /// <summary>页面被切换显示时调用（可在这里拉一次数据）。</summary>
    void OnShown();

    /// <summary>每次轮询有变化时调用。</summary>
    /// <param name="snapshot">最新快照。</param>
    void OnSnapshot(Snapshot snapshot);
}

/// <summary>
/// 主窗口外壳：左栏导航（首页 / 账号 / 订阅 / 反代 / 设置）+ 顶栏（页面标题、环境胶囊、全部停止）+ 横幅 + 内容区 + 状态栏。
/// 进入页（<see cref="EnterView"/>）常驻在内容区，浏览器容器挂在它的浏览器框里；别的页面放在页面区。
/// 环境闸门在 Guard 里：环境没通过时 Guard 拒绝打开浏览器、拒绝开反代，界面只负责把状态讲清楚。
/// 后台任务每秒轮询 status、workspace.list、relay.status，绝不在界面线程上等管道；错误一律显示在横幅里，不弹消息框。
/// 关窗缩到托盘，后台照常运行；托盘菜单可打开、重新检测、开关反代、全部停止、退出。
/// </summary>
public partial class MainWindow : Window
{
    /// <summary>当前主窗口，页面和 <see cref="SecretView"/> 通过它调用 Guard。</summary>
    internal static MainWindow Current { get; private set; } = null!;

    /// <summary>页面表：键、标题、图标、页面对象、是否在左栏显示。</summary>
    private readonly List<(string Key, string Title, string Glyph, Lazy<UserControl> Page, bool InNav)> pages = []; // 页面表

    /// <summary>隐藏页面高亮哪个导航。</summary>
    private static readonly Dictionary<string, string> NavOf = new() { ["account"] = "accounts", ["enter"] = "accounts", ["new"] = "accounts", ["migrate"] = "settings", ["backup"] = "settings" }; // 隐藏页归属

    /// <summary>进入页（检测卡 + 浏览器框，常驻）。</summary>
    private readonly EnterView enter; // 进入页

    /// <summary>各账号的浏览器容器。</summary>
    private readonly Dictionary<string, BrowserContainer> containers = []; // 浏览器容器

    /// <summary>节点 id → 名字。</summary>
    private Dictionary<string, string> nodeNames = []; // 节点名

    /// <summary>上次拉节点名的时刻。</summary>
    private DateTime nodesAt = DateTime.MinValue; // 拉节点名时刻

    /// <summary>托盘图标（关窗后留在这里）。</summary>
    private readonly Tray tray = new(); // 托盘

    /// <summary>系统通知（托盘气泡）。</summary>
    private readonly Notifier notifier; // 系统通知

    /// <summary>正在真正退出：不再拦关窗。</summary>
    private bool exiting; // 退出中

    /// <summary>本次运行是否已提示过“还在托盘里运行”。</summary>
    private bool trayHinted; // 已提示托盘

    /// <summary>正在登记控制台。</summary>
    private bool attaching; // 登记中

    /// <summary>本次运行是否已发过一次 check.run（打开软件自动检测）。</summary>
    private bool envKicked; // 已自动检测

    /// <summary>导航按钮。</summary>
    private readonly Dictionary<string, Button> navButtons = []; // 导航按钮

    /// <summary>深浅切换按钮。</summary>
    private readonly Button btnTheme; // 深浅切换

    /// <summary>告警条现在针对的账号；全局警报为空串；没有告警为 null。</summary>
    private string? alertId; // 告警对象

    /// <summary>当前页面键。</summary>
    private string currentKey = ""; // 当前页面

    /// <summary>最新快照。</summary>
    private Snapshot? latest; // 最新快照

    /// <summary>上次推给页面的快照指纹。</summary>
    private string lastKey = ""; // 上次指纹

    /// <summary>轮询出错信息（连不上 Guard 等）；轮询成功后清空。</summary>
    private string? pollError; // 轮询错误

    /// <summary>命令出错信息；用户点关闭或下次命令成功后清空。</summary>
    private string? commandError; // 命令错误

    /// <summary>轮询取消源。</summary>
    private readonly CancellationTokenSource stop = new(); // 停止轮询

    /// <summary>当前提示属于哪个页面（发出提示时的页面键）；换页时别的页面的提示被清掉。</summary>
    private string infoOwner = ""; // 提示所属页面

    private string sessionKey = "";
    private readonly HashSet<string> openingBrowsers = [];
    private int connectionVersion;
    private int railSize;

    /// <summary>提示条自动消失计时器。</summary>
    private readonly DispatcherTimer infoTimer = new() { Interval = TimeSpan.FromMilliseconds(2600) }; // 提示消失计时

    /// <summary>创建主窗口并启动轮询。</summary>
    public MainWindow()
    {
        InitializeComponent();
        Current = this;
        notifier = new Notifier(tray);
        tray.OpenRequested += ShowFromTray;
        tray.RecheckRequested += () => _ = RecheckAsync();
        tray.RelayToggleRequested += () => _ = ToggleRelayAsync();
        tray.LockAllRequested += () => OnStopAll(this, new RoutedEventArgs());
        tray.ExitRequested += () => _ = ExitAsync();
        Closing += OnClosingToTray;
        enter = new EnterView();
        ContentArea.Children.Insert(0, enter);
        pages.Add(("env", "首页", "\ue80f", new(() => new EnvPage()), true));
        pages.Add(("subs", "订阅", "\ue968", new(() => new LinesPage()), true));
        pages.Add(("accounts", "账号", "\ue716", new(() => new AccountsPage()), true));
        pages.Add(("relay", "反代", "\ue71b", new(() => new RelayPage()), true));
        pages.Add(("settings", "设置", "\ue713", new(() => new SettingsPage()), true));
        pages.Add(("account", "账号详情", "", new(() => new AccountPage()), false));
        pages.Add(("enter", "浏览器", "", new(() => enter), false));
        pages.Add(("new", "添加账号", "", new(() => new StartPage()), false));
        pages.Add(("migrate", "旧版迁移", "", new(() => new MigratePage()), false));
        pages.Add(("backup", "备份与导入", "", new(() => new BackupPage()), false));
        foreach ((string key, string title, string glyph, Lazy<UserControl> _, bool inNav) in pages.Where(p => p.InNav))
        {
            string captured = key; // 闭包用的键
            StackPanel content = new() { Orientation = Orientation.Horizontal }; // 图标 + 文字
            content.Children.Add(new TextBlock { Text = glyph, FontSize = 16, Width = 22, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center }
                .Paint(TextBlock.FontFamilyProperty, "FontIcon"));
            content.Children.Add(new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center });
            Button nav = new() { Content = content, Style = (Style)FindResource("NavButton") }; // 导航按钮
            Ui.Ids(nav, "nav_" + key, title);
            nav.Click += (_, _) => Navigate(captured);
            navButtons[key] = nav;
            (key == "settings" ? RailBottom : NavPanel).Children.Add(nav);
        }

        btnTheme = new Button { Style = (Style)FindResource("GhostButton"), Width = 40, ToolTip = "切换深浅" };
        Ui.Ids(btnTheme, "btnTheme", "切换深浅");
        btnTheme.Click += (_, _) => UiPrefs.SetTheme(ThemeManager.IsDark ? "light" : "dark");
        TopActions.Children.Insert(1, btnTheme);
        ThemeManager.Applied += PaintThemeButton;
        ThemeManager.Applied += () => _ = SendThemeAsync();
        PaintThemeButton();
        SizeChanged += (_, e) => ApplyRail(e.NewSize.Width < CompactRailBelow);
        NavPanel.SizeChanged += (_, _) => MoveIndicator(false);
        RailBottom.SizeChanged += (_, _) => MoveIndicator(false);

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Escape && BackAccounts.IsVisible)
            {
                e.Handled = true;
                Navigate("accounts");
            }
        };
        Loaded += (_, _) => FpsLog.Start();
        infoTimer.Tick += (_, _) =>
        {
            infoTimer.Stop();
            Motion.To(InfoBar, OpacityProperty, 0, Motion.Base, Motion.Out, null, () => InfoBar.Visibility = Visibility.Collapsed);
        };
        SourceInitialized += (_, _) => ThemeManager.PaintTitleBar(this);
        Deactivated += (_, _) => SecretView.MaskAll();
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
            {
                SecretView.MaskAll();
            }
        };
        Closed += (_, _) =>
        {
            stop.Cancel();
            notifier.Dispose();
            tray.Dispose();
            ThemeManager.Stop();
            Motion.Stop();
        };
        Navigate("env");
        UpdateChrome();
        UpdateBanners();
        _ = Task.Run(() => PollLoopAsync(stop.Token));
    }

    /// <summary>当前操作的账号（工作区）id。</summary>
    internal string SelectedId { get; private set; } = ""; // 选中账号

    /// <summary>最新快照；还没拿到返回 null。</summary>
    internal Snapshot? Latest => latest;

    /// <summary>环境闸门是否通过（没连上 Guard 也算没通过）。</summary>
    internal int NodeNamesVersion { get; private set; }
    private bool checkingNodes;
    internal bool CheckingNodes
    {
        get => checkingNodes;
        set
        {
            if (checkingNodes == value) return;
            checkingNodes = value;
            if (PageHost.Content is StartPage form) form.OnShown();
            else if (latest is not null && PageHost.Content is EnvPage or AccountsPage or AccountPage)
                ((IPage)PageHost.Content).OnSnapshot(latest);
        }
    }
    internal bool EnvPassed => latest?.Status.O("env").S("state") == "pass";

    /// <summary>首页结论（Guard 就绪裁决的翻译）。</summary>
    internal Health Health => HealthLogic.Of(latest?.Status, latest?.Relay, latest is not null && pollError is null);

    /// <summary>等快照满足条件的挂起请求（每轮轮询应用后检查，不另开计时器）。</summary>
    private readonly List<(Func<Snapshot, bool> Test, TaskCompletionSource<Snapshot?> Done)> waits = []; // 挂起的等待

    /// <summary>等到某个快照满足条件；超时返回 null。条件在每轮轮询结果到达时检查。</summary>
    /// <param name="test">条件。</param>
    /// <param name="timeout">最长等多久。</param>
    /// <returns>满足条件的快照；超时为 null。</returns>
    internal async Task<Snapshot?> WaitSnapshotAsync(Func<Snapshot, bool> test, TimeSpan timeout)
    {
        if (latest is not null && test(latest))
        {
            return latest;
        }

        TaskCompletionSource<Snapshot?> done = new(); // 结果
        (Func<Snapshot, bool>, TaskCompletionSource<Snapshot?>) wait = (test, done); // 这次等待
        waits.Add(wait);
        using CancellationTokenSource timer = new(timeout); // 超时
        using CancellationTokenRegistration _ = timer.Token.Register(() => done.TrySetResult(null));
        Snapshot? result = await done.Task; // 结果
        waits.Remove(wait);
        return result;
    }

    /// <summary>打开某个账号的详情页。</summary>
    /// <param name="id">工作区 id。</param>
    internal void OpenAccount(string id)
    {
        Select(id);
        Navigate("account");
    }

    /// <summary>到期提醒提前几天（设置里的“通知”）。</summary>
    internal int RenewWarnDays => notifier.RenewWarnDays;

    /// <summary>节点名；不知道就返回 id 本身（空 id 返回空串）。</summary>
    /// <param name="nodeId">节点 id。</param>
    /// <returns>名字。</returns>
    internal string NodeName(string nodeId) => nodeNames.GetValueOrDefault(nodeId, nodeId);

    /// <summary>切换页面（也会把明文密钥全部打码）。进入页常驻，切走时只隐藏（浏览器框先由进入页藏好）。</summary>
    /// <param name="key">页面键：env/accounts/subs/relay/settings，隐藏页 account/enter/new/migrate。</param>
    internal void Navigate(string key)
    {
        if (key == "new" && (Health != Health.Running || !UiPrefs.Protection))
        {
            Navigate("env");
            Info("添加账号前，请先开启环境防护和反代。");
            return;
        }

        SecretView.MaskAll();
        bool changed = key != currentKey; // 换页了
        if (ToastLogic.ShouldClear(InfoBar.Visibility == Visibility.Visible, infoOwner, key))
        {
            infoTimer.Stop();
            Motion.To(InfoBar, OpacityProperty, 0, Motion.Fast, Motion.Out, null, () => InfoBar.Visibility = Visibility.Collapsed); // 别的页面的提示不跟着走
        }

        currentKey = key;
        BackAccounts.Visibility = key is "new" or "account" or "enter" ? Visibility.Visible : Visibility.Collapsed;
        Ui.Ids(BackAccounts, key == "new" ? "btnNewBack" : key == "account" ? "btnDetailAccounts" : "btnBrowserAccounts", "返回账号列表");
        EnvPill.Visibility = key == "env" ? Visibility.Collapsed : Visibility.Visible;
        UpdateSessions();
        Motion.Activate(key);
        TxtPageTitle.Text = pages.FirstOrDefault(p => p.Key == key).Title ?? "";
        if (key == "enter")
        {
            PageHost.Content = null;
            PageHost.Visibility = Visibility.Collapsed;
            enter.Visibility = Visibility.Visible;
            enter.Shown = true;
            if (changed)
            {
                Motion.To(enter, OpacityProperty, 1, Motion.Page, Motion.Out, 0);
            }
        }
        else
        {
            enter.Shown = false; // 先让进入页藏起浏览器框，再隐藏整个进入页
            enter.Visibility = Visibility.Hidden;
            UserControl? page = pages.FirstOrDefault(p => p.Key == key).Page?.Value; // 目标页面
            PageHost.Content = page;
            PageHost.Visibility = Visibility.Visible;
            (page as IPage)?.OnShown();
            if (latest is not null && page is not AccountPage and not AccountsPage)
            {
                (page as IPage)?.OnSnapshot(latest);
            }

            if (changed)
            {
                Motion.To(PageHost, OpacityProperty, 1, Motion.Page, Motion.Out, 0);
                Motion.To(PageMove, TranslateTransform.YProperty, 0, Motion.Page, Motion.Out, 5);
            }
        }

        string lit = NavOf.GetValueOrDefault(key, key); // 高亮的导航
        foreach ((string k, Button nav) in navButtons)
        {
            nav.Tag = k == lit ? "on" : null;
        }

        MoveIndicator(changed);
        UpdateBanners();
    }

    /// <summary>左栏指示条滑到高亮的导航按钮旁（220ms）。</summary>
    /// <param name="animate">播动画。</param>
    private void MoveIndicator(bool animate)
    {
        if (!navButtons.TryGetValue(NavOf.GetValueOrDefault(currentKey, currentKey), out Button? nav) || !nav.IsLoaded)
        {
            Dispatcher.BeginInvoke(() => MoveIndicator(false), DispatcherPriority.Loaded);
            return;
        }

        UIElement rail = (UIElement)NavIndicator.Parent; // 指示条所在画布
        double y = nav.TranslatePoint(new Point(0, (nav.ActualHeight - NavIndicator.Height) / 2), rail).Y; // 目标位置
        bool first = NavIndicator.Opacity == 0; // 第一次出现
        Motion.Set(NavIndicator, OpacityProperty, 1);
        Motion.To(NavIndicatorMove, TranslateTransform.YProperty, y, animate && !first ? Motion.Page : 0, Motion.Out);
    }

    /// <summary>深浅按钮：显示点了会切到哪个。</summary>
    private void PaintThemeButton()
    {
        btnTheme.Content = Kit.Glyph(ThemeManager.IsDark ? "\ue706" : "\ue708", 16);
        btnTheme.ToolTip = ThemeManager.IsDark ? "切到浅色" : "切到深色";
    }

    private const double CompactRailBelow = 980;
    private bool? compactRail; // 左栏现在是不是窄条（null = 还没定）

    /// <summary>左栏宽窄切换：窄条 64（只有图标，悬停出名字），宽栏 196（图标 + 文字）。只在跨过阈值时动。</summary>
    /// <param name="compact">要窄条。</param>
    private void ApplyRail(bool compact)
    {
        int width = compact ? 64 : ActualWidth < 1160 ? 172 : ActualWidth >= 1600 ? 244 : 212;
        Resources["TopHeight"] = ActualHeight < 700 ? 66d : width == 244 ? 110d : 92d;
        if (railSize == width)
        {
            return;
        }

        railSize = width;
        compactRail = compact;
        Resources["RailWidth"] = new GridLength(width);
        RailDock.Margin = new Thickness(compact ? 8 : 12, 0, compact ? 8 : 12, 0);
        BrandRow.Orientation = compact ? Orientation.Vertical : Orientation.Horizontal;
        BrandRow.Margin = compact ? new Thickness(0, 16, 0, 16) : new Thickness(8, 16, 0, 16);
        BrandRow.HorizontalAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        BrandName.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        sessionKey = "";
        UpdateSessions();
        foreach (Button nav in navButtons.Values)
        {
            ShapeRailButton(nav);
        }

        Dispatcher.BeginInvoke(() => MoveIndicator(false), DispatcherPriority.Loaded);
    }

    /// <summary>按左栏宽窄摆一个导航按钮：窄条只留居中的图标，名字放进悬停提示。</summary>
    /// <param name="nav">导航按钮（内容是 图标 + 文字）。</param>
    private void ShapeRailButton(Button nav)
    {
        if (nav.Content is not StackPanel { Children.Count: 2 } content || content.Children[0] is not TextBlock icon || content.Children[1] is not TextBlock label)
        {
            return;
        }

        bool compact = compactRail == true; // 窄条
        label.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        icon.Margin = new Thickness(0, 0, compact ? 0 : 12, 0);
        icon.TextAlignment = compact ? TextAlignment.Center : TextAlignment.Left;
        nav.HorizontalContentAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        nav.Padding = new Thickness(compact ? 0 : 12, 0, compact ? 0 : 12, 0);
        nav.ToolTip = compact ? label.Text : null;
        ToolTipService.SetPlacement(nav, System.Windows.Controls.Primitives.PlacementMode.Right);
    }

    /// <summary>选中一个账号（进入页、告警条按它显示）。</summary>
    /// <param name="id">工作区 id。</param>
    internal void Select(string id)
    {
        SelectedId = id;
        UpdateContainers();
        if (latest is not null)
        {
            enter.OnSnapshot(latest);
        }

        UpdateBanners();
    }

    internal bool CanOpenBrowser(string id)
    {
        if (CheckingNodes || !EnvPassed || latest?.Config(id) is not JsonObject config || Snapshot.IsDiscarded(config))
            return false;
        var ready = latest.Relay.O("ready").Arr("accounts").FirstOrDefault(a => a.S("id") == id);
        return ready.B("nodeOk") && GateLogic.Decide(latest.Status, id, true) != Gate.Fused;
    }

    /// <summary>
    /// 打开浏览器：切到进入页，建好（或复用）这个账号的浏览器容器，把容器句柄交给 Guard 打开（检测全由 Guard 做，环境没过 Guard 会拒绝）。
    /// </summary>
    /// <param name="id">工作区 id。</param>
    /// <returns>workspace.open 的响应；失败为 null。</returns>
    internal async Task<JsonNode?> EnterAsync(string id)
    {
        if (Snapshot.HasBrowser(latest?.Session(id)))
        {
            ShowBrowser(id);
            return latest?.Session(id);
        }
        if (!CanOpenBrowser(id))
        {
            Info("请先确认防护和专属节点已通过检测。");
            return null;
        }
        Select(id);
        Navigate("enter");
        if (!containers.TryGetValue(id, out BrowserContainer? box))
        {
            box = new BrowserContainer();
            Ui.Ids(box, "browserBox_" + id, "浏览器");
            containers[id] = box;
            enter.Frame.Children.Add(box);
            UpdateContainers();
        }

        if (!openingBrowsers.Add(id))
        {
            return latest?.Session(id);
        }

        int version = connectionVersion;
        try
        {
            await Dispatcher.InvokeAsync(() => box.UpdateLayout(), DispatcherPriority.Loaded);
            if (version != connectionVersion || !CanOpenBrowser(id))
            {
                return null;
            }
            if (box.Hwnd == IntPtr.Zero)
            {
                ReportError("浏览器容器没建好，没有打开");
                return null;
            }
            JsonNode? result = await CallAsync(new JsonObject { ["cmd"] = "workspace.open", ["id"] = id,
                ["parentHwnd"] = box.Hwnd.ToInt64(), ["theme"] = ThemeName() });
            if (result is not null && version == connectionVersion)
            {
                await WaitSnapshotAsync(s => Snapshot.HasBrowser(s.Session(id)), TimeSpan.FromSeconds(3));
            }
            return version == connectionVersion ? result : null;
        }
        finally
        {
            openingBrowsers.Remove(id);
        }
    }

    /// <summary>回到某个账号已经开着的浏览器。</summary>
    /// <param name="id">工作区 id。</param>
    internal void ShowBrowser(string id)
    {
        Select(id);
        Navigate("enter");
    }

    /// <summary>关闭某个账号的浏览器（浏览器先正常关，10 秒后强制），回到账号页。</summary>
    /// <param name="id">工作区 id。</param>
    /// <returns>异步任务。</returns>
    internal async Task CloseBrowserAsync(string id)
    {
        if (id.Length > 0 && await CallAsync(new JsonObject { ["cmd"] = "workspace.close", ["id"] = id }) is not null)
        {
            if (currentKey == "enter" && SelectedId == id)
            {
                Navigate("accounts");
            }

            Info("浏览器已关闭，专属线路已断开"); // 先换页再提示：提示属于换到的页面
        }
    }

    /// <summary>当前主题名（给 Guard 转给浏览器外壳）。</summary>
    /// <returns>dark 或 light。</returns>
    private static string ThemeName() => ThemeManager.IsDark ? "dark" : "light";

    /// <summary>主题变了：告诉 Guard，开着的浏览器外壳跟着换。发不出去不报错（下次打开时还会带上主题）。</summary>
    /// <returns>异步任务。</returns>
    private static async Task SendThemeAsync()
    {
        JsonObject request = new() { ["cmd"] = "ui.theme", ["theme"] = ThemeName() }; // 在界面线程取主题
        try
        {
            await Task.Run(() => GuardClient.CallAsync(request));
        }
        catch (Exception error)
        {
            UiLog.Write("主题同步给 Guard 失败：" + error.Message);
        }
    }

    /// <summary>浏览器框显示或隐藏后（进入页调用）：刷新容器。</summary>
    internal void OnFrameChanged() => UpdateContainers();

    /// <summary>浏览器框里只显示选中账号的容器，其它容器隐藏（浏览器进程照常运行）。</summary>
    private void UpdateContainers()
    {
        foreach ((string id, BrowserContainer box) in containers)
        {
            box.Visibility = EnvPassed && id == SelectedId ? Visibility.Visible : Visibility.Hidden;
        }
    }

    /// <summary>刷新外壳：环境胶囊、状态栏、托盘。</summary>
    private void UpdateChrome()
    {
        (string envText, Tone envTone) = HealthSummary();
        EnvText.Text = envText;
        EnvDot.Paint(Shape.FillProperty, envTone.Ink);
        System.Windows.Automation.AutomationProperties.SetName(EnvPill, envText);
        UpdateSessions();
        if (latest is null)
        {
            tray.SetRelay(false, false);
            tray.Show(TrayState.Idle, "AirLite · 正在连接 Guard");
            return;
        }

        List<JsonObject> configs = latest.Configs.Where(c => !Snapshot.IsDiscarded(c)).ToList(); // 在用的账号
        if (SelectedId.Length > 0 && !configs.Any(c => c.S("id") == SelectedId))
        {
            SelectedId = "";
        }

        if (configs.Any(c => c.S("nodeId").Length > 0 && !nodeNames.ContainsKey(c.S("nodeId"))) && DateTime.Now - nodesAt > TimeSpan.FromSeconds(30))
        {
            nodesAt = DateTime.Now;
            _ = LoadNodeNamesAsync();
        }

        JsonObject? relay = latest.Relay; // 反代
        tray.SetRelay(relay?.B("enabled") == true, (UiPrefs.Protection && HealthLogic.IsReady(Health)) || relay?.B("enabled") == true); // 环境防护关着不能从托盘开反代
        UpdateTray(configs, envText);
    }

    /// <summary>首页结论的一句话和色调（顶栏胶囊、状态栏、托盘、首页共用；没就绪绝不说“正常”）。</summary>
    /// <returns>(文字, 色调)。</returns>
    internal (string Text, Tone Tone) HealthSummary()
    {
        if (pollError is not null)
        {
            return ("连接中断 · 状态未知", Tone.Bad);
        }
        Health health = Health; // 结论
        if (!UiPrefs.Protection && health is Health.Ready or Health.NotReady or Health.Checking)
        {
            return ("内部网络已锁定", Tone.Idle); // 防护关着时不说“反代能开”
        }

        if (!UiPrefs.Protection && health == Health.Running)
        {
            return ("环境防护关着 · 反代仍在运行", Tone.Warn); // 反代是从别处（命令行、旧版本）开的：照实说，不说“已通过”
        }

        if (health is Health.Ready or Health.Running && latest?.AccountIssue is { } issue)
        {
            string name = issue.Name.Length > 12 ? issue.Name[..12] + "…" : issue.Name;
            return ($"{name} · 账号异常，去处理", Tone.Bad);
        }

        if (health == Health.Running && !latest!.Relay.B("running"))
        {
            return (latest.AuthorizedCount == 0 ? "防护已开启 · 反代待授权" : "防护已开启 · 反代待连接", Tone.Warn);
        }

        string text = HealthLogic.Headline(health, HealthLogic.Missing(latest?.Relay)); // 文字
        return (text, ToneOf(health));
    }

    /// <summary>结论的色调。</summary>
    /// <param name="health">结论。</param>
    /// <returns>色调。</returns>
    internal static Tone ToneOf(Health health) => health switch
    {
        Health.Connecting => Tone.Idle,
        Health.Locked => Tone.Bad,
        Health.Checking or Health.NotReady => Tone.Warn,
        _ => Tone.Ok,
    };

    /// <summary>反代的一句话状态。</summary>
    /// <param name="relay">relay.status。</param>
    /// <returns>文字。</returns>
    internal static string RelaySummary(JsonObject? relay, bool blocked = false)
    {
        if (relay is null)
        {
            return "反代 —";
        }

        if (!relay.B("configured"))
        {
            return "反代 没装";
        }

        if (!relay.B("enabled"))
        {
            return "反代 已关";
        }

        return relay.B("running") ? $"反代 运行中 · 端口 {relay.I("port")}" :
            blocked ? "反代未运行 · 账号异常" : "反代未运行 · 等待可用账号";
    }

    /// <summary>拉 lines.list 的节点名。</summary>
    /// <returns>异步任务。</returns>
    private async Task LoadNodeNamesAsync()
    {
        int version = connectionVersion;
        List<JsonObject>? nodes = await NodeChoices.LoadAsync(); // 节点
        if (nodes is not null && version == connectionVersion)
        {
            nodeNames = nodes.ToDictionary(n => n.S("id"), n => n.S("name").Length > 0 ? n.S("name") : n.S("id"));
            NodeNamesVersion++;
            if (latest is not null && PageHost.Content is EnvPage or AccountsPage or AccountPage)
                ((IPage)PageHost.Content).OnSnapshot(latest);
        }
    }

    /// <summary>向 Guard 登记本控制台进程（Guard 重启后会重新登记）。</summary>
    /// <returns>异步任务。</returns>
    private async Task AttachAsync()
    {
        attaching = true;
        try
        {
            await CallAsync(new JsonObject { ["cmd"] = "console.attach" });
        }
        finally
        {
            attaching = false;
        }
    }

    /// <summary>重新检测环境（环境页按钮、托盘菜单）。</summary>
    /// <returns>check.run 的响应；失败为 null。</returns>
    internal async Task<JsonNode?> RecheckAsync()
    {
        JsonNode? data = await CallAsync(new JsonObject { ["cmd"] = "check.run" }); // 响应
        if (data is null)
        {
            return null;
        }

        if (data.O("env").S("state") != "pass")
        {
            Info($"环境检测没通过：{data.O("env").S("reason")}");
            return data;
        }

        await ClaudeRecheckAsync("环境检测通过");
        return data;
    }

    /// <summary>首页的 Claude 检测（claude.recheck）：Guard 给每个确认过出口的账号走它自己的订阅线路，后台无窗口地测一遍；结果随快照逐项显示。</summary>
    /// <param name="prefix">提示前缀（可空）。</param>
    /// <returns>异步任务。</returns>
    internal async Task ClaudeRecheckAsync(string? prefix = null)
    {
        JsonNode? claude = await CallAsync(new JsonObject { ["cmd"] = "claude.recheck" }); // 响应
        if (claude is null)
        {
            return;
        }

        string note = RecheckWords.Note(claude); // 说明
        Info(prefix is null ? note : $"{prefix}，{note}");
    }

    /// <summary>开关反代（托盘菜单）：环境没过时 Guard 会拒绝开。</summary>
    /// <returns>异步任务。</returns>
    private async Task ToggleRelayAsync()
    {
        bool on = latest?.Relay?.B("enabled") != true; // 要开还是关
        if (on && !UiPrefs.Protection)
        {
            Navigate("env");
            Info("先在首页打开「环境防护」，全部通过后才能开反代");
            return;
        }

        if (await CallAsync(new JsonObject { ["cmd"] = "relay.set", ["enabled"] = on }) is not null)
        {
            Info(on ? "反代已开启" : "反代已关闭");
        }
    }

    /// <summary>破坏性或涉及授权的操作共用确认窗。默认焦点在取消，关闭窗口不提交。</summary>
    internal bool Confirm(string title, string text, string action)
    {
        Window dialog = new()
        {
            Owner = this, Title = title, Width = 456, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, FontFamily = FontFamily, FontSize = FontSize
        };
        dialog.Paint(BackgroundProperty, "SurfaceBrush").Paint(ForegroundProperty, "InkBrush");
        TextBlock message = Ui.Text(text, 14);
        message.TextWrapping = TextWrapping.Wrap;
        Button cancel = Ui.Button("取消", "confirmCancel", (_, _) => dialog.DialogResult = false);
        cancel.IsCancel = true;
        Button ok = Ui.Button(action, "confirmAccept", (_, _) => dialog.DialogResult = true, "PrimaryButton");
        ok.Margin = new Thickness(12, 0, 0, 0);
        StackPanel actions = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 24, 0, 0), Children = { cancel, ok } };
        dialog.Content = new StackPanel { Margin = new Thickness(24), Children = {
            new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 280, Content = message }, actions } };
        dialog.Loaded += (_, _) => cancel.Focus();
        return dialog.ShowDialog() == true;
    }


    private void OnBackAccounts(object sender, RoutedEventArgs e) => Navigate("accounts");

    private void UpdateSessions()
    {
        var active = latest?.Sessions.Where(Snapshot.HasBrowser).ToList() ?? [];
        bool compact = compactRail == true;
        string key = System.Text.Json.JsonSerializer.Serialize(active.Select(x => new { Id = x.S("id"), State = x.S("state"),
            Name = latest?.Config(x.S("id")).S("name"), Selected = currentKey == "enter" && SelectedId == x.S("id") }));
        if (sessionKey == key)
        {
            return;
        }
        sessionKey = key;
        SessionList.Children.Clear();
        SessionPanel.Visibility = active.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        SessionTitle.Text = compact ? active.Count.ToString() : $"浏览器会话     {active.Count}";
        foreach (JsonObject session in active)
        {
            string id = session.S("id");
            JsonObject? config = latest?.Config(id);
            string name = config.S("name");
            (string state, Tone tone) = Snapshot.Describe(session);
            DockPanel row = new() { VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(Kit.Avatar(name, config.S("color"), 25));
            if (!compact)
            {
                TextBlock dot = Ui.Text("●", 11, tone);
                DockPanel.SetDock(dot, Dock.Right);
                row.Children.Add(dot);
                TextBlock label = Ui.Text(name, 13);
                label.TextTrimming = TextTrimming.CharacterEllipsis;
                label.Margin = new Thickness(8, 0, 4, 0);
                label.VerticalAlignment = VerticalAlignment.Center;
                row.Children.Add(label);
            }
            Button item = new() { Style = (Style)FindResource("NavButton"), Content = row, ToolTip = $"{name} · {state}",
                HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(compact ? 8 : 10, 0, 8, 0),
                Tag = currentKey == "enter" && SelectedId == id ? "on" : null };
            Ui.Ids(item, "session_" + id, $"{name} · {state}");
            item.Click += (_, _) => ShowBrowser(id);
            SessionList.Children.Add(item);
        }
    }

    private void OnEnvPill(object sender, RoutedEventArgs e) => Navigate("env");

    /// <summary>顶栏和托盘的全部停止也要关防护，避免反代自动恢复。</summary>
    private async void OnStopAll(object sender, RoutedEventArgs e)
    {
        await ((EnvPage)pages.First(p => p.Key == "env").Page.Value).StopProtectionAsync();
    }

    /// <summary>关窗：设置为“缩到托盘”时只藏窗口（后台照常运行），否则走退出（先锁定全部）。</summary>
    /// <param name="sender">窗口。</param>
    /// <param name="e">可取消的关闭参数。</param>
    private void OnClosingToTray(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (exiting)
        {
            return;
        }

        e.Cancel = true;
        if (!UiPrefs.CloseToTray)
        {
            _ = ExitAsync();
            return;
        }

        SecretView.MaskAll();
        Hide();
        if (!trayHinted)
        {
            trayHinted = true;
            tray.Balloon("AirLite 还在后台运行", "环境检测和反代照常运行；右键托盘图标可重新检测、开关反代或退出", false);
        }
    }

    /// <summary>从托盘把窗口亮出来（托盘“打开主界面”、双击图标、再点桌面快捷方式）。</summary>
    internal void ShowFromTray()
    {
        if (exiting)
        {
            return;
        }

        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
    }

    /// <summary>真正退出：先叫 Guard 锁定全部（浏览器、出口、反代入口都关掉），再关窗结束进程。Guard 连不上也照样退出。</summary>
    /// <returns>异步任务。</returns>
    internal async Task ExitAsync()
    {
        if (exiting)
        {
            return;
        }

        exiting = true;
        Hide();
        await CallAsync(new JsonObject { ["cmd"] = "lock-all" });
        Close();
    }

    /// <summary>托盘颜色和悬停文字：首页结论优先（锁死红、没就绪黄），就绪后看各账号里最要紧的状态。</summary>
    /// <param name="configs">在用的账号配置。</param>
    /// <param name="healthText">首页结论一句话。</param>
    private void UpdateTray(List<JsonObject> configs, string healthText)
    {
        List<Gate> gates = configs.Select(c => GateLogic.Decide(latest?.Status, c.S("id"), true)).ToList(); // 各账号状态
        TrayState state = HealthLogic.Tray(Health, gates); // 托盘状态
        string text = GateLogic.TrayOf(gates) switch // 账号补充
        {
            TrayState.Bad => " · 有账号有问题",
            TrayState.Warn => " · 账号检测中",
            _ => "",
        };
        bool blocked = latest?.AccountIssue is not null;
        tray.Show(blocked ? TrayState.Bad : state, $"AirLite · {healthText}{(blocked ? "" : text)} · {RelaySummary(latest?.Relay, blocked)}");
    }

    /// <summary>发命令给 Guard（后台线程跑，不卡界面）。失败时在横幅显示错误并返回 null。</summary>
    /// <param name="request">请求。</param>
    /// <returns>响应 data；没有 data 时返回空对象；失败返回 null。</returns>
    /// <param name="showError">可选：把同一份提示显示在当前对话框里。</param>
    internal async Task<JsonNode?> CallAsync(JsonObject request, Action<string>? showError = null)
    {
        int version = connectionVersion;
        try
        {
            JsonNode? data = await Task.Run(() => GuardClient.CallAsync(request));
            if (version != connectionVersion) return null;
            commandError = null;
            UpdateBanners();
            return data ?? new JsonObject();
        }
        catch (Exception error)
        {
            if (version == connectionVersion)
            {
                string reason = error is GuardException ? error.Message : "操作未完成，请检查后台服务后重试。";
                string message = request["cmd"]?.GetValue<string>() switch
                {
                    "lines.import" when request["url"] is not null => $"订阅导入失败：{reason} 链接已保留在输入框，可直接重试。",
                    "lines.refresh" => $"订阅刷新失败：{reason} 原链接已保留，可直接重试。",
                    _ => reason,
                };
                ReportError(message);
                showError?.Invoke(message);
            }
            return null;
        }
    }

    /// <summary>在红色横幅显示错误。</summary>
    /// <param name="text">说明。</param>
    internal void ReportError(string text)
    {
        commandError = text;
        UpdateBanners();
    }

    /// <summary>浮出一条提示，8 秒后自动消失。</summary>
    /// <param name="text">说明。</param>
    internal void Info(string text)
    {
        TxtInfo.Text = text;
        infoOwner = currentKey;
        bool appearing = InfoBar.Visibility != Visibility.Visible; // 新出现
        InfoBar.Visibility = Visibility.Visible;
        Motion.To(InfoBar, OpacityProperty, 1, appearing ? Motion.Base : 0, Motion.Out, appearing ? 0 : null);
        Motion.To(InfoMove, TranslateTransform.YProperty, 0, appearing ? Motion.Base : 0, Motion.Out, appearing ? -6 : null);
        infoTimer.Stop();
        infoTimer.Start();
    }

    /// <summary>后台状态循环：Guard 状态一变（events.wait 长等返回）就取一份新快照，没变化最多 20 秒才回一次。
    /// 老版本 Guard 不认 events.wait 时退回每秒取 status、workspace.list、relay.status。</summary>
    /// <param name="token">取消令牌。</param>
    /// <returns>异步任务。</returns>
    private async Task PollLoopAsync(CancellationToken token)
    {
        long since = 0; // 上次看到的状态序号（0 = 还没看过，Guard 立刻返回）
        bool legacy = false; // Guard 不认 events.wait
        while (!token.IsCancellationRequested)
        {
            Snapshot? snapshot = null; // 本轮快照
            string? error = null; // 本轮错误
            try
            {
                if (!legacy)
                {
                    try
                    {
                        JsonNode? pushed = await GuardClient.CallAsync(new JsonObject { ["cmd"] = "events.wait", ["since"] = since, ["waitMs"] = EventWaitMs },
                            EventWaitMs + 10_000, token); // 有变化才返回的状态
                        since = pushed?["seq"]?.GetValue<long>() ?? 0;
                        snapshot = new Snapshot(pushed.O("status") ?? new JsonObject(), pushed.Arr("items"), pushed.O("relay"));
                    }
                    catch (GuardException e) when (e.Message.StartsWith("未知命令", StringComparison.Ordinal))
                    {
                        legacy = true;
                        UiLog.Write("Guard 不认 events.wait（老版本），退回每秒轮询");
                    }
                }

                if (legacy)
                {
                    JsonNode? status = await GuardClient.CallAsync(new JsonObject { ["cmd"] = "status" }, 8000, token); // 状态
                    JsonNode? list = await GuardClient.CallAsync(new JsonObject { ["cmd"] = "workspace.list" }, 8000, token); // 账号列表
                    JsonNode? relay = await GuardClient.CallAsync(new JsonObject { ["cmd"] = "relay.status" }, 8000, token); // 反代
                    snapshot = new Snapshot(status as JsonObject ?? new JsonObject(), list.Arr("items"), relay as JsonObject);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                error = $"连不上 Guard：{e.Message}";
                since = 0; // 重连后先拿一份完整状态
            }

            try
            {
                await Dispatcher.InvokeAsync(() => ApplyPoll(snapshot, error));
                if (legacy || error is not null)
                {
                    await Task.Delay(1000, token); // 老 Guard 每秒取；连不上时每秒重试
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>events.wait 单次最长等多久（毫秒）：没变化时也隔这么久刷新一次，让界面上的相对时间不至于太旧。</summary>
    private const int EventWaitMs = 20_000;

    /// <summary>在界面线程应用一轮轮询结果。</summary>
    /// <param name="snapshot">快照；失败为 null。</param>
    /// <param name="error">错误；成功为 null。</param>
    private void ApplyPoll(Snapshot? snapshot, string? error)
    {
        pollError = error;
        if (snapshot is not null)
        {
            latest = snapshot;
            UiPrefs.SyncProtection(snapshot.Status.O("env").B("enabled"));
            notifier.OnSnapshot(snapshot);
            UpdateChrome();
            UpdateContainers();
            if (snapshot.Key != lastKey)
            {
                lastKey = snapshot.Key;
                enter.OnSnapshot(snapshot); // 进入页常驻：不在眼前也要知道状态（浏览器框的安全规则不依赖页面）
                if (pages.FirstOrDefault(p => p.Key == currentKey).Page?.Value is IPage page && currentKey != "enter")
                {
                    page.OnSnapshot(snapshot);
                }
            }

            foreach ((Func<Snapshot, bool> test, TaskCompletionSource<Snapshot?> done) in waits.ToList())
            {
                if (test(snapshot))
                {
                    done.TrySetResult(snapshot);
                }
            }

            if (!envKicked)
            {
                envKicked = true;
                _ = CallAsync(new JsonObject { ["cmd"] = "check.run" }); // 打开软件自动检测一次环境
            }
        }

        if (snapshot is null && latest is not null)
        {
            connectionVersion++;
            latest = null;
            nodeNames.Clear();
            nodesAt = DateTime.MinValue;
            checkingNodes = false;
            enter.OnSnapshot(new Snapshot(new JsonObject(), []));
            foreach (var wait in waits.ToArray()) wait.Done.TrySetResult(null);
            foreach (Window child in OwnedWindows.Cast<Window>().ToArray()) child.Close();
            lastKey = "";
            UiPrefs.SyncProtection(false);
            UpdateContainers();
            UpdateChrome();
            Navigate("env"); // 不再显示上次成功的放行结果
        }

        if (snapshot is not null && !snapshot.Status.B("consoleAttached") && !attaching)
        {
            _ = AttachAsync();
        }

        UpdateBanners();
    }

    /// <summary>
    /// 刷新错误横幅和告警条。告警条两种：全局警报（cmd ack 确认）；或者某个账号熔断待确认、而它的进入页不在眼前
    /// （在眼前时检测卡上就有“我已确认”，顶栏不重复放）。
    /// </summary>
    private void UpdateBanners()
    {
        string? text = pollError ?? commandError; // 要显示的错误
        ErrorBanner.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
        TxtError.Text = text ?? "";

        JsonObject? alert = latest?.Alert; // 全局警报
        string? target = null; // 告警对象
        string message = ""; // 告警文字
        if (pollError is null && alert is not null)
        {
            target = "";
            message = $"要你处理：{alert.S("reason")}　{alert.S("hint")}";
        }
        else if (pollError is null && latest is not null)
        {
            foreach (JsonObject config in latest.Configs.Where(c => !Snapshot.IsDiscarded(c)))
            {
                string id = config.S("id"); // 账号
                bool inView = id == SelectedId && currentKey == "enter"; // 在眼前
                JsonObject? stopped = latest.Status.O("lastStops").O(id); // 上次断开
                if (!inView && latest.Session(id) is null && stopped?.B("needsAck") == true)
                {
                    target = id;
                    message = $"{config.S("name")} 已熔断 · {stopped.S("reason")}　确认后才能重新打开";
                    break;
                }
            }
        }

        bool appearing = target is not null && AlertBanner.Visibility != Visibility.Visible; // 新出现
        alertId = target;
        AlertBanner.Visibility = target is null ? Visibility.Collapsed : Visibility.Visible;
        TxtAlert.Text = message;
        if (appearing)
        {
            Motion.To(AlertMove, TranslateTransform.YProperty, 0, Motion.State, Motion.Out, -12);
            Motion.To(AlertBanner, OpacityProperty, 1, Motion.State, Motion.Out, 0);
        }
    }

    /// <summary>点关闭：清掉命令错误（连接错误只会在连上后消失）。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private void OnDismissError(object sender, RoutedEventArgs e)
    {
        commandError = null;
        UpdateBanners();
    }

    /// <summary>告警条“确认”：全局警报发 ack；账号熔断发 workspace.ack。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private async void OnAckAlert(object sender, RoutedEventArgs e)
    {
        string? id = alertId; // 告警对象
        if (id is null)
        {
            return;
        }

        BtnAck.IsEnabled = false;
        JsonNode? data = await CallAsync(id.Length == 0
            ? new JsonObject { ["cmd"] = "ack" }
            : new JsonObject { ["cmd"] = "workspace.ack", ["id"] = id }); // 响应
        BtnAck.IsEnabled = true;
        if (data is not null)
        {
            Info(data.S("message").Length > 0 ? data.S("message") : id.Length == 0 ? "已确认警报" : "已确认，可以重新打开");
        }
    }
}
