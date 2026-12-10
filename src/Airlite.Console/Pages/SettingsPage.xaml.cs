using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AirLite.Gui.Pages;

/// <summary>
/// 左边分组、右边一组一张卡的设置式页面，两种用法：
/// 「反代」页（relay = true）：连接（地址、key、SDK 接法；没 key 时空状态）、额度、定时刷新、备份、密钥；
/// 「设置」页（relay = false）：常规（含从 AirLock 导入）、通知、外观、关于与更新。
/// </summary>
public partial class SettingsPage : UserControl, IPage
{
    /// <summary>最少口令长度（与 Guard 一致）。</summary>
    private const int MinPassphrase = 10; // 口令最短长度

    /// <summary>是不是「反代」页。</summary>
    private readonly bool relayMode; // 反代页

    /// <summary>relay.clientConfig（hasKey、baseUrl、keyName、keyMasked）；还没拉为 null。</summary>
    private JsonObject? client; // 客户端配置

    /// <summary>正在拉客户端配置（防重复）。</summary>
    private bool loadingClient; // 拉取中

    /// <summary>「测一下」的结果文字和颜色。</summary>
    private (string Text, Tone Tone) probe = ("", Tone.Muted); // 测试结果

    /// <summary>上次画「连接」用的数据摘要（没变就不重画，免得每秒重建）。</summary>
    private string connectKey = "\u0000"; // 连接摘要

    /// <summary>上次画「额度」用的数据摘要。</summary>
    private string quotaKey = "\u0000"; // 额度摘要

    /// <summary>Guard 里自动备份当前是不是开着。</summary>
    private bool autoBackupOn; // 自动备份现状

    /// <summary>保管库里是不是已有自动备份口令。</summary>
    private bool hasPassphrase; // 已有口令

    /// <summary>保管库里现有的记录名（保存同名记录就是覆盖，要再点一次确认）。</summary>
    private readonly HashSet<string> vaultNames = new(StringComparer.Ordinal); // 现有记录名

    /// <summary>“保存密钥”覆盖已有记录时的再点一次确认。</summary>
    private readonly TwiceGate putGate; // 覆盖确认

    /// <summary>创建页面。</summary>
    /// <param name="relay">true = 「反代」页，false = 「设置」页。</param>
    public SettingsPage(bool relay)
    {
        InitializeComponent();
        relayMode = relay;
        foreach (RadioButton nav in new[] { NavConnect, NavQuota, NavSchedule, NavBackup, NavVault })
        {
            nav.Visibility = relay ? Visibility.Visible : Visibility.Collapsed;
        }

        foreach (RadioButton nav in new[] { NavGeneral, NavNotify, NavLook, NavAbout })
        {
            nav.Visibility = relay ? Visibility.Collapsed : Visibility.Visible;
        }

        // 反代页和设置页是同一个类的两个实例：分组名不同，否则同名单选组跨实例互相取消选中，进页时左边一项都不亮
        foreach (RadioButton nav in new[] { NavConnect, NavQuota, NavSchedule, NavBackup, NavVault, NavGeneral, NavNotify, NavLook, NavAbout })
        {
            nav.GroupName = relay ? "relayNav" : "setNav";
        }

        (relay ? NavConnect : NavGeneral).IsChecked = true;
        putGate = new TwiceGate(text => TxtVaultPut.Text = text ?? "保存密钥");
        TxtVaultName.TextChanged += (_, _) => putGate.Reset();
        ShowPrefs();
        UiPrefs.Changed += ShowPrefs;
    }

    /// <summary>正在把偏好写回控件（这时的选择变化不是用户操作）。</summary>
    private bool showingPrefs; // 回写中

    /// <summary>把外观偏好显示到控件上。</summary>
    private void ShowPrefs()
    {
        showingPrefs = true;
        ThemeDark.IsChecked = UiPrefs.Theme == "dark";
        ThemeLight.IsChecked = UiPrefs.Theme == "light";
        ThemeSystem.IsChecked = UiPrefs.Theme == "system";
        ChkReduceMotion.IsChecked = UiPrefs.ReduceMotion;
        SegCloseTray.IsChecked = UiPrefs.CloseToTray;
        SegCloseExit.IsChecked = !UiPrefs.CloseToTray;
        ChkAutostart.IsEnabled = Autostart.Available;
        ChkAutostart.IsChecked = Autostart.Available && Autostart.IsOn;
        if (!Autostart.Available)
        {
            TxtAutostartHint.Text = Autostart.WhyNot;
        }

        TxtVersion.Text = $"AirLite {CurrentVersion.ToString(3)}";
        showingPrefs = false;
    }

    /// <summary>本程序版本（csproj 的 Version）。</summary>
    private static Version CurrentVersion => typeof(SettingsPage).Assembly.GetName().Version ?? new Version(0, 0, 0);

    /// <summary>上次检查到的新版本；没有为 null。</summary>
    private Cloud.UpdateInfo? update; // 新版本

    /// <summary>开关开机自启：立即写注册表。</summary>
    /// <param name="sender">开关。</param>
    /// <param name="e">事件。</param>
    private void OnAutostartChanged(object sender, RoutedEventArgs e)
    {
        if (showingPrefs)
        {
            return;
        }

        bool on = ChkAutostart.IsChecked == true; // 要开还是关
        try
        {
            Autostart.Set(on);
            MainWindow.Current.Info(on ? "已开启开机自启" : "已关闭开机自启");
        }
        catch (Exception error) when (error is InvalidOperationException or UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            MainWindow.Current.ReportError("开机自启没改成：" + error.Message);
            ShowPrefs();
        }
    }

    /// <summary>检查更新。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private async void OnCheckUpdate(object sender, RoutedEventArgs e)
    {
        BtnCheckUpdate.IsEnabled = false;
        BtnInstallUpdate.Visibility = Visibility.Collapsed;
        TxtUpdateState.Text = "正在检查…";
        try
        {
            using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(20) }; // 连接
            Cloud.UpdateCheckResult result = await new Cloud.Updater(http).CheckAsync(CurrentVersion); // 结论
            update = result.Status == Cloud.UpdateStatus.UpdateAvailable ? result.Info : null;
            TxtUpdateState.Text = result.Message;
            BtnInstallUpdate.Visibility = update is null ? Visibility.Collapsed : Visibility.Visible;
        }
        catch (Exception error) when (error is Cloud.CloudException or HttpRequestException or TaskCanceledException)
        {
            TxtUpdateState.Text = "检查没成功：" + error.Message;
        }
        finally
        {
            BtnCheckUpdate.IsEnabled = true;
        }
    }

    /// <summary>下载新版本安装包（核对 SHA-256），确认后运行安装包并退出控制台。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private async void OnInstallUpdate(object sender, RoutedEventArgs e)
    {
        if (update is null)
        {
            return;
        }

        Cloud.UpdateInfo info = update; // 要装的版本
        BtnInstallUpdate.IsEnabled = false;
        BtnCheckUpdate.IsEnabled = false;
        try
        {
            using HttpClient http = new() { Timeout = TimeSpan.FromMinutes(10) }; // 连接
            string dir = Path.Combine(Path.GetTempPath(), "AirLite-update"); // 下载目录
            Progress<double> progress = new(p => TxtUpdateState.Text = $"正在下载 {info.Version}：{p:P0}"); // 进度
            string file = await new Cloud.Updater(http).DownloadAsync(info, dir, progress); // 安装包
            TxtUpdateState.Text = $"已下载并核对：{file}";
            string ask = $"新版本 {info.Version} 已下载并核对。现在安装？\n安装前会关闭所有浏览器、专属线路和反代，并退出控制台。"; // 确认文字
            if (MessageBox.Show(ask, "AirLite 更新", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            {
                return;
            }

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(file) { UseShellExecute = true });
            await MainWindow.Current.ExitAsync();
        }
        catch (Exception error) when (error is Cloud.CloudException or HttpRequestException or TaskCanceledException or IOException
                                      or System.ComponentModel.Win32Exception)
        {
            TxtUpdateState.Text = "更新没成功：" + error.Message;
        }
        finally
        {
            BtnInstallUpdate.IsEnabled = true;
            BtnCheckUpdate.IsEnabled = true;
        }
    }

    /// <summary>去「从 AirLock 导入」。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private void OnMigrate(object sender, RoutedEventArgs e) => MainWindow.Current.Navigate("migrate");

    /// <summary>选主题卡片：立即生效。</summary>
    /// <param name="sender">主题卡片（Tag 是 system / dark / light）。</param>
    /// <param name="e">事件。</param>
    private void OnThemeChanged(object sender, RoutedEventArgs e)
    {
        if (!showingPrefs && sender is RadioButton { Tag: string theme })
        {
            UiPrefs.SetTheme(theme);
        }
    }

    /// <summary>选关窗口行为：立即生效。</summary>
    /// <param name="sender">分段按钮。</param>
    /// <param name="e">事件。</param>
    private void OnCloseMode(object sender, RoutedEventArgs e)
    {
        if (!showingPrefs)
        {
            UiPrefs.SetCloseToTray(sender == SegCloseTray);
        }
    }

    /// <summary>左边切分组：只显示选中的那一组。</summary>
    /// <param name="sender">分组按钮。</param>
    /// <param name="e">事件。</param>
    private void OnGroup(object sender, RoutedEventArgs e)
    {
        if (GroupAbout is null)
        {
            return; // 还在 InitializeComponent 里，右边面板没建好
        }

        (RadioButton nav, FrameworkElement group)[] pairs =
        [
            (NavConnect, GroupConnect), (NavQuota, GroupQuota),
            (NavGeneral, GroupGeneral), (NavNotify, GroupNotify), (NavSchedule, GroupSchedule),
            (NavBackup, GroupBackup), (NavVault, GroupVault), (NavLook, GroupLook), (NavAbout, GroupAbout),
        ]; // 导航和面板对应
        foreach ((RadioButton nav, FrameworkElement group) in pairs)
        {
            bool show = nav == sender; // 是不是选中的这组
            group.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (show)
            {
                TranslateTransform slide = new(); // 进场位移
                group.RenderTransform = slide;
                Motion.To(group, OpacityProperty, 1, Motion.Base, Motion.Out, 0);
                Motion.To(slide, TranslateTransform.XProperty, 0, Motion.Base, Motion.Out, 12);
            }
        }
    }

    /// <summary>勾减少动效：立即生效。</summary>
    /// <param name="sender">勾选框。</param>
    /// <param name="e">事件。</param>
    private void OnReduceMotionChanged(object sender, RoutedEventArgs e)
    {
        if (!showingPrefs)
        {
            UiPrefs.SetReduceMotion(ChkReduceMotion.IsChecked == true);
        }
    }

    /// <summary>页面显示时读设置（反代页再读客户端配置、额度、备份和保管库）。</summary>
    public void OnShown()
    {
        connectKey = quotaKey = "\u0000";
        _ = LoadAsync();
        if (relayMode)
        {
            _ = LoadClientAsync();
            _ = RefreshQuotaAsync();
        }
    }

    /// <summary>快照变了：反代页按需重画「连接」和「额度」（数据没变不重画）。</summary>
    /// <param name="snapshot">快照。</param>
    void IPage.OnSnapshot(Snapshot snapshot)
    {
        if (!relayMode)
        {
            return;
        }

        if (client is not null && !client.B("hasKey") && snapshot.Relay.B("enabled"))
        {
            _ = LoadClientAsync(); // 总开关刚打开：Guard 这时才生成 key
        }

        RenderConnect(snapshot);
        RenderQuota(snapshot);
    }

    /// <summary>拉 relay.clientConfig（key 只给打码的）。</summary>
    /// <returns>异步任务。</returns>
    private async Task LoadClientAsync()
    {
        if (loadingClient)
        {
            return;
        }

        loadingClient = true;
        try
        {
            if (await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "relay.clientConfig" }) is JsonObject data)
            {
                client = data;
                if (MainWindow.Current.Latest is Snapshot snapshot)
                {
                    RenderConnect(snapshot);
                }
            }
        }
        finally
        {
            loadingClient = false;
        }
    }

    /// <summary>画「连接」：没 key 时空状态；有 key 时状态、地址、key、复制、测一下，再一张 SDK 接法卡。</summary>
    /// <param name="snapshot">快照。</param>
    private void RenderConnect(Snapshot snapshot)
    {
        JsonObject? relay = snapshot.Relay; // 反代状态
        bool hasKey = client.B("hasKey"); // 有 key
        string key = $"{client is null}|{hasKey}|{client.S("baseUrl")}|{client.S("keyMasked")}|{relay.B("enabled")}|{relay.B("running")}|{relay.I("port")}|{relay.S("error")}|{probe.Text}"; // 摘要
        if (key == connectKey)
        {
            return;
        }

        connectKey = key;
        SecretView.MaskAll();
        GroupConnect.Children.Clear();
        if (client is null)
        {
            return;
        }

        if (!hasKey)
        {
            GroupConnect.Children.Add(EmptyConnect());
            return;
        }

        string baseUrl = client.S("baseUrl"); // 地址
        bool running = relay.B("running"); // 在跑
        StackPanel body = new(); // 连接卡内容
        string summary = MainWindow.RelaySummary(relay); // 状态
        Border pill = Kit.Pill(summary.Replace("反代 ", "", StringComparison.Ordinal), running ? Tone.Ok : relay.B("enabled") ? Tone.Warn : Tone.Idle); // 状态胶囊
        Ui.Ids(pill, "pillRelayState", summary);
        body.Children.Add(Blocks.Head("连接", "本机程序用下面的地址和 key 连反代。总开关在首页。", pill));
        if (relay.S("error").Length > 0)
        {
            TextBlock error = Ui.Text("出错：" + relay.S("error"), 13, Tone.Bad); // 错误
            error.TextWrapping = TextWrapping.Wrap;
            error.Margin = new Thickness(0, 0, 0, 16);
            body.Children.Add(error);
        }

        TextBlock address = Blocks.Mono(baseUrl); // 地址
        Ui.Ids(address, "txtRelayUrl", "反代地址");
        body.Children.Add(Blocks.Field("地址", address));
        body.Children.Add(Blocks.Field("Key", new SecretView(client.S("keyName"), client.S("keyMasked"))));
        WrapPanel tools = new() { Margin = new Thickness(0, 8, 0, 0) }; // 操作
        Button copy = Kit.Button("\ue8c8", "复制客户端配置", "btnCopyConfig", async (_, _) => await CopyConfigAsync(), "PrimaryButton"); // 复制
        copy.ToolTip = "复制 ANTHROPIC_BASE_URL 和 ANTHROPIC_AUTH_TOKEN 两行；剪贴板 30 秒后自动清空";
        copy.Margin = new Thickness(0, 0, 8, 0);
        tools.Children.Add(copy);
        Button test = Kit.Button("\ue9d9", "测一下", "btnProbe", async (_, _) => await ProbeAsync()); // 测试
        test.IsEnabled = running;
        test.ToolTip = running ? "发一个最小请求，看反代通不通" : "反代运行后才能测";
        test.Margin = new Thickness(0, 0, 12, 0);
        tools.Children.Add(test);
        TextBlock result = Ui.Text(probe.Text, 12, probe.Tone); // 测试结果
        result.VerticalAlignment = VerticalAlignment.Center;
        Ui.Ids(result, "txtProbe", probe.Text);
        tools.Children.Add(result);
        body.Children.Add(tools);
        Border card = Blocks.Card(body, "cardConnect", "连接"); // 连接卡
        card.Margin = new Thickness(0, 0, 0, 16);
        GroupConnect.Children.Add(card);
        GroupConnect.Children.Add(SdkCard(baseUrl));
    }

    /// <summary>没有连接信息时的空状态（新装、还没开过反代）。</summary>
    /// <returns>卡片。</returns>
    private static Border EmptyConnect()
    {
        StackPanel body = new() { HorizontalAlignment = HorizontalAlignment.Center }; // 内容
        (Viewbox icon, _) = Blocks.Icon("IcPlug", 40, "FaintBrush"); // 图标
        body.Children.Add(icon);
        TextBlock title = Ui.Text("还没有连接信息", 16, Tone.Ink_, true); // 标题
        title.HorizontalAlignment = HorizontalAlignment.Center;
        title.Margin = new Thickness(0, 12, 0, 4);
        body.Children.Add(title);
        TextBlock hint = Ui.Text("首页环境检测通过后打开反代总开关，这里会自动生成连接 key 和地址。", 13, Tone.Muted); // 说明
        hint.HorizontalAlignment = HorizontalAlignment.Center;
        hint.TextAlignment = TextAlignment.Center;
        hint.TextWrapping = TextWrapping.Wrap;
        body.Children.Add(hint);
        Button home = Kit.Button("\ue80f", "去首页", "btnGoHome", (_, _) => MainWindow.Current.Navigate("env"), "GhostButton"); // 去首页
        home.HorizontalAlignment = HorizontalAlignment.Center;
        home.Margin = new Thickness(0, 16, 0, 0);
        body.Children.Add(home);
        Border card = Blocks.Card(body, "cardNoConnect", "还没有连接信息"); // 卡片
        card.Padding = new Thickness(24, 40, 24, 40);
        return card;
    }

    /// <summary>SDK 接法：环境变量、Python、Node 三种写法；key 只写占位，不出明文。</summary>
    /// <param name="baseUrl">反代地址。</param>
    /// <returns>卡片。</returns>
    private static Border SdkCard(string baseUrl)
    {
        StackPanel body = new(); // 内容
        body.Children.Add(Blocks.Head("接到 SDK 和工具", "把 <key> 换成上面的 key（点「复制客户端配置」最省事）。"));
        (string Label, string Code)[] samples =
        [
            ("Claude Code / 环境变量", $"ANTHROPIC_BASE_URL={baseUrl}\nANTHROPIC_AUTH_TOKEN=<key>"),
            ("Python", $"client = anthropic.Anthropic(base_url=\"{baseUrl}\", api_key=\"<key>\")"),
            ("Node", $"const client = new Anthropic({{ baseURL: \"{baseUrl}\", apiKey: \"<key>\" }});"),
        ]; // 写法
        foreach ((string label, string code) in samples)
        {
            TextBlock name = Ui.Text(label, 12, Tone.Muted, true); // 标签
            name.Margin = new Thickness(0, 0, 0, 4);
            body.Children.Add(name);
            TextBlock text = Blocks.Mono(code); // 代码
            text.TextWrapping = TextWrapping.Wrap;
            Border box = new() { Child = text, CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 0, 0, 12) }; // 代码框
            Ui.Ids(box, "sdk_" + label.Split(' ')[0], label);
            body.Children.Add(box.Paint(Border.BackgroundProperty, "SoftBrush"));
        }

        return Blocks.Card(body, "cardSdk", "接到 SDK 和工具");
    }

    /// <summary>复制客户端配置：取明文 key，拼成环境变量放进剪贴板（30 秒后自动清）。</summary>
    /// <returns>异步任务。</returns>
    private async Task CopyConfigAsync()
    {
        if (client is null || await SecretView.FetchAsync(client.S("keyName")) is not string secret)
        {
            return;
        }

        string text = $"ANTHROPIC_BASE_URL={client.S("baseUrl")}{Environment.NewLine}ANTHROPIC_AUTH_TOKEN={secret}"; // 配置
        MainWindow.Current.Info(await SecretClipboard.CopyAsync(text) ? "客户端配置已复制（剪贴板 30 秒后自动清空）" : "剪贴板被占用，没复制成功");
    }

    /// <summary>测一下：发一个最小请求。</summary>
    /// <returns>异步任务。</returns>
    private async Task ProbeAsync()
    {
        probe = ("测试中…", Tone.Muted);
        Repaint();
        if (await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "relay.probe" }) is JsonObject result)
        {
            int code = result.I("status", 0); // 状态码
            probe = code == 200 ? ($"通了 · {result.S("ms")} ms", Tone.Ok) : ($"没通 {code} · {result.S("body")}", Tone.Bad);
        }
        else
        {
            probe = ("", Tone.Muted);
        }

        Repaint();
    }

    /// <summary>用最新快照重画反代页的动态部分。</summary>
    private void Repaint()
    {
        if (MainWindow.Current.Latest is Snapshot snapshot)
        {
            RenderConnect(snapshot);
            RenderQuota(snapshot);
        }
    }

    /// <summary>拉额度后重画「额度」。</summary>
    /// <returns>异步任务。</returns>
    private async Task RefreshQuotaAsync()
    {
        if (await Quota.RefreshAsync())
        {
            quotaKey = "\u0000";
            Repaint();
        }
    }

    /// <summary>画「全部额度」：每个 Claude 账号一块（带所属账号名），点名字进账号详情。</summary>
    /// <param name="snapshot">快照。</param>
    private void RenderQuota(Snapshot snapshot)
    {
        List<JsonObject> accounts = snapshot.Relay.Arr("accounts"); // Claude 账号
        string key = string.Join("|", accounts.Select(a => $"{a.S("workspace")}/{a.S("name")}/{a.B("disabled")}")); // 摘要
        if (key == quotaKey)
        {
            return;
        }

        quotaKey = key;
        QuotaList.Children.Clear();
        if (accounts.Count == 0)
        {
            QuotaList.Children.Add(Ui.Text("还没有 Claude 账号。到账号详情里登录，或导入授权文件。", 13, Tone.Faint));
            return;
        }

        foreach (JsonObject account in accounts)
        {
            string workspace = account.S("workspace"); // 所属账号
            string owner = snapshot.Configs.FirstOrDefault(c => c.S("id") == workspace).S("name"); // 账号名
            Button link = Kit.Button("\ue716", owner.Length > 0 ? owner : "未绑定账号", "btnQuotaOwner_" + account.S("name"),
                (_, _) => MainWindow.Current.OpenAccount(workspace), "GhostButton"); // 所属
            link.IsEnabled = owner.Length > 0;
            link.HorizontalAlignment = HorizontalAlignment.Left;
            link.Margin = new Thickness(0, 0, 0, 8);
            QuotaList.Children.Add(link);
            StackPanel block = Quota.Block(account, Quota.Of(workspace, account.S("name")), true); // 额度
            block.Margin = new Thickness(0, 0, 0, 16);
            QuotaList.Children.Add(block);
        }
    }

    /// <summary>读 settings.get 和 vault.list。</summary>
    /// <returns>异步任务。</returns>
    private async Task LoadAsync()
    {
        JsonNode? settings = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "settings.get" }); // 设置
        if (settings is not null)
        {
            NodeChoices.FillPolicies(CmbPolicy, settings.S("defaultExitPolicy"));
            TxtStop5h.Text = settings.S("defaultStop5h");
            TxtStop7d.Text = settings.S("defaultStop7d");
            TxtRefresh.Text = settings.S("subscriptionRefreshHours");
            ChkNotify.IsChecked = settings["notify"]?.GetValue<bool>() ?? true;
            TxtWarnDays.Text = settings.S("renewWarnDays");
            ChkSchedule.IsChecked = settings.B("scheduleEnabled");
            TxtAnchor.Text = settings.S("scheduleAnchor");
            TxtHours.Text = settings.S("scheduleHours");
            TxtKeep.Text = settings.S("backupKeep");
            TxtMirror.Text = settings.S("backupMirrorDir");
        }

        await LoadScheduleStateAsync();
        await LoadBackupAsync();
        await LoadVaultAsync();
    }

    /// <summary>读 relay.status 里的定时刷新状态（下次时刻、最近一次结果）。</summary>
    /// <returns>异步任务。</returns>
    private async Task LoadScheduleStateAsync()
    {
        JsonObject? schedule = (await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "relay.status" })).O("schedule"); // 定时刷新
        if (schedule is null)
        {
            return;
        }

        string next = schedule.S("nextAt").Length > 0 ? "下次 " + Ui.ShortTime(schedule.S("nextAt")) : "未开启"; // 下次
        string last = schedule.S("lastAt").Length == 0
            ? "还没跑过"
            : $"上次 {Ui.ShortTime(schedule.S("lastAt"))}，{(schedule.B("skipped") ? "已跳过" : schedule.B("ok") ? "成功" : "失败")}"
                + (schedule.S("detail").Length > 0 ? "：" + schedule.S("detail") : ""); // 最近一次
        TxtScheduleState.Text = $"{next}；{last}";
    }

    /// <summary>读 backup.list，刷新备份状态行和列表。</summary>
    /// <returns>异步任务。</returns>
    private async Task LoadBackupAsync()
    {
        JsonNode? data = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "backup.list" }); // 备份列表
        if (data is null)
        {
            return;
        }

        autoBackupOn = data.B("autoBackup");
        hasPassphrase = data.B("hasPassphrase");
        ChkAutoBackup.IsChecked = autoBackupOn;
        JsonObject? last = data.O("last"); // 最近一次结果
        TxtBackupState.Text = last is null
            ? "还没备份过"
            : $"最近一次 {Ui.ShortTime(last.S("at"))}：{(last.B("ok") ? "成功" : "失败 " + last.S("error"))}"
                + (last.S("mirrorError").Length > 0 ? "；镜像失败 " + last.S("mirrorError") : "");
        BackupList.Children.Clear();
        foreach (JsonObject item in data.Arr("items"))
        {
            long size = item["size"]?.GetValue<long>() ?? 0; // 字节数
            BackupList.Children.Add(Ui.Text(
                $"{item.S("name")}  ·  {Math.Max(1, size / 1024)} KB  ·  {Ui.ShortTime(item.S("at"))}", 12, Tone.Muted));
        }
    }

    /// <summary>提交一组设置；成功后叫通知器重读并提示。</summary>
    /// <param name="changes">要改的字段。</param>
    /// <param name="done">成功提示。</param>
    /// <returns>成功返回 true。</returns>
    private async Task<bool> SetAsync(JsonObject changes, string done)
    {
        JsonNode? data = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "settings.set", ["changes"] = changes }); // 响应
        if (data is null)
        {
            return false;
        }

        Notifier.Current?.Refresh();
        MainWindow.Current.Info(done);
        return true;
    }

    /// <summary>保存通知开关和提前提醒天数。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private async void OnSaveNotify(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(TxtWarnDays.Text.Trim(), CultureInfo.InvariantCulture, out int days) || days is < 0 or > 30)
        {
            MainWindow.Current.ReportError("提前提醒天数要填 0 到 30 的整数。");
            return;
        }

        await SetAsync(new JsonObject { ["notify"] = ChkNotify.IsChecked == true, ["renewWarnDays"] = days }, "通知设置已保存。");
    }

    /// <summary>保存定时刷新额度的开关、起点和间隔。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private async void OnSaveSchedule(object sender, RoutedEventArgs e)
    {
        string anchor = TxtAnchor.Text.Trim(); // 起点
        if (!TimeSpan.TryParseExact(anchor, @"hh\:mm", CultureInfo.InvariantCulture, out _)
            || !int.TryParse(TxtHours.Text.Trim(), CultureInfo.InvariantCulture, out int hours) || hours is < 1 or > 24)
        {
            MainWindow.Current.ReportError("起点要写成 HH:mm（如 08:00），间隔要填 1 到 24 的整数。");
            return;
        }

        if (await SetAsync(
            new JsonObject { ["scheduleEnabled"] = ChkSchedule.IsChecked == true, ["scheduleAnchor"] = anchor, ["scheduleHours"] = hours },
            "定时刷新设置已保存。"))
        {
            await LoadScheduleStateAsync();
        }
    }

    /// <summary>保存保留份数、镜像目录和自动备份开关（开时口令存进保管库）。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private async void OnSaveBackup(object sender, RoutedEventArgs e)
    {
        string pass = PwdBackup.Password; // 口令
        bool enable = ChkAutoBackup.IsChecked == true; // 想要的开关
        if (!int.TryParse(TxtKeep.Text.Trim(), CultureInfo.InvariantCulture, out int keep) || keep is < 1 or > 100)
        {
            MainWindow.Current.ReportError("保留份数要填 1 到 100 的整数。");
            return;
        }

        if (enable && (pass.Length > 0 ? pass.Length < MinPassphrase : !hasPassphrase))
        {
            MainWindow.Current.ReportError($"打开自动备份要先填口令，至少 {MinPassphrase} 位。");
            return;
        }

        if (!await SetAsync(new JsonObject { ["backupKeep"] = keep, ["backupMirrorDir"] = TxtMirror.Text.Trim() }, "备份设置已保存。"))
        {
            return;
        }

        if (enable != autoBackupOn || enable && pass.Length > 0)
        {
            JsonObject request = new() { ["cmd"] = "backup.setAuto", ["enabled"] = enable }; // 开关请求
            if (enable && pass.Length > 0)
            {
                request["passphrase"] = pass;
            }

            PwdBackup.Clear();
            if (await MainWindow.Current.CallAsync(request) is not null)
            {
                MainWindow.Current.Info(enable ? "自动备份已打开。" : "自动备份已关闭（保管库里的口令已删）。");
            }
        }

        await LoadBackupAsync();
    }

    /// <summary>立即备份一次（口令框空着就用保管库里的）。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private async void OnBackupNow(object sender, RoutedEventArgs e)
    {
        string pass = PwdBackup.Password; // 口令
        if (pass.Length > 0 && pass.Length < MinPassphrase)
        {
            MainWindow.Current.ReportError($"口令至少 {MinPassphrase} 位。");
            return;
        }

        JsonObject request = new() { ["cmd"] = "backup.run" }; // 请求
        if (pass.Length > 0)
        {
            request["passphrase"] = pass;
        }

        PwdBackup.Clear();
        JsonNode? data = await MainWindow.Current.CallAsync(request); // 响应
        if (data is not null)
        {
            MainWindow.Current.Info(data.B("ok") ? $"已备份：{data.S("file")}" : "备份失败：" + data.S("error"));
        }

        await LoadBackupAsync();
    }

    /// <summary>选一个 .alb 备份文件填进路径框。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private void OnBrowseRestore(object sender, RoutedEventArgs e)
    {
        Microsoft.Win32.OpenFileDialog dialog = new() { Filter = "AirLite 备份 (*.alb)|*.alb", Title = "选择备份文件" }; // 选文件框
        if (Directory.Exists(TxtMirror.Text.Trim()))
        {
            dialog.InitialDirectory = TxtMirror.Text.Trim();
        }

        if (dialog.ShowDialog() == true)
        {
            TxtRestorePath.Text = dialog.FileName;
        }
    }

    /// <summary>从备份恢复：二次确认后调 backup.restore；口令错或文件坏时现有数据一个字都不动。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private async void OnRestore(object sender, RoutedEventArgs e)
    {
        string path = TxtRestorePath.Text.Trim(); // 备份文件
        string pass = PwdBackup.Password; // 口令
        if (path.Length == 0 || pass.Length == 0)
        {
            MainWindow.Current.ReportError("恢复要填备份文件路径和口令。");
            return;
        }

        if (MessageBox.Show(
            Window.GetWindow(this), $"用 {Path.GetFileName(path)} 恢复？\n同名的账号、保管库记录、反代账号、线路会被备份里的覆盖，设置整体覆盖。",
            "确认恢复", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
        {
            return;
        }

        JsonNode? data = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "backup.restore", ["path"] = path, ["passphrase"] = pass }); // 响应
        if (data is null)
        {
            TxtBackupState.Text = "没有恢复：口令不对、文件坏了、或有浏览器/反代还开着。现有数据没动。";
            return;
        }

        PwdBackup.Clear();
        MainWindow.Current.Info(
            $"已恢复：账号 {data.S("workspaces")}、线路来源 {data.S("sources")}、节点 {data.S("nodes")}、保管库 {data.S("vault")}、反代账号 {data.S("relayAccounts")}。");
        await LoadAsync();
    }

    /// <summary>重画保管库列表。</summary>
    /// <returns>异步任务。</returns>
    private async Task LoadVaultAsync()
    {
        JsonNode? vault = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "vault.list" }); // 保管库
        if (vault is null)
        {
            return;
        }

        SecretView.MaskAll();
        VaultList.Children.Clear();
        List<JsonObject> items = vault.Arr("items"); // 记录
        vaultNames.Clear();
        vaultNames.UnionWith(items.Select(item => item.S("name")));
        if (items.Count == 0)
        {
            VaultList.Children.Add(Ui.Text("保管库是空的。", 13, Tone.Muted));
        }

        foreach (JsonObject item in items)
        {
            VaultList.Children.Add(BuildItem(item));
        }
    }

    /// <summary>画一条保管库记录。</summary>
    /// <param name="item">记录。</param>
    /// <returns>控件。</returns>
    private UIElement BuildItem(JsonObject item)
    {
        string name = item.S("name"); // 记录名
        string kind = item.S("kind"); // 类型
        string note = item.S("note"); // 备注
        StackPanel panel = new(); // 内容
        panel.Children.Add(Ui.Text($"{name}  ·  {kind}", 14, null, true));
        if (note.Length > 0)
        {
            panel.Children.Add(Ui.Text(note, 12, Tone.Muted));
        }

        // 修改 / 删除靠右，值占剩下的宽度：每行的按钮都对齐，不随值长短错位
        DockPanel row = new() { Margin = new Thickness(0, 8, 0, 0) }; // 操作行
        Button edit = Ui.Button("修改", "btnVaultEdit_" + name, (_, _) => Edit(name, kind, note)); // 修改按钮
        Button? delete = null; // 删除按钮（下面的回调要改它的文字）
        TwiceGate deleteGate = new(text => delete!.Content = text ?? "删除"); // 删除确认
        delete = Ui.Button("删除", "btnVaultDelete_" + name, async (_, _) =>
        {
            if (deleteGate.Confirm(name, "再点一次删除（5 秒内）"))
            {
                await DeleteAsync(name);
            }
        }, "DangerButton");
        DockPanel.SetDock(delete, Dock.Right);
        DockPanel.SetDock(edit, Dock.Right);
        row.Children.Add(delete);
        row.Children.Add(edit);
        row.Children.Add(new SecretView(name, item.S("masked")) { HorizontalAlignment = HorizontalAlignment.Stretch });
        panel.Children.Add(row);
        // 同一张「已保存的密钥」卡片里一行一条，行间细线分隔（不再一条一张卡）
        Border line = new() { Child = panel, Padding = new Thickness(0, 12, 0, 12), BorderThickness = new Thickness(0, 0, 0, 1) }; // 一行
        line.Paint(Border.BorderBrushProperty, "LineBrush");
        Ui.Ids(line, "vault_" + name, name);
        return line;
    }

    /// <summary>修改已有记录：把名字带进表单；保存时是覆盖，要再点一次确认。</summary>
    /// <param name="name">记录名。</param>
    /// <param name="kind">类型。</param>
    /// <param name="note">备注。</param>
    private void Edit(string name, string kind, string note)
    {
        TxtFormTitle.Text = "修改密钥（填新值后保存）";
        TxtVaultName.Text = name;
        TxtVaultNote.Text = note;
        foreach (ComboBoxItem option in CmbKind.Items)
        {
            if ((string)option.Content == kind)
            {
                CmbKind.SelectedItem = option;
            }
        }

        PwdValue.Clear();
        PwdValue.Focus();
    }

    /// <summary>删除记录（按钮上已再点一次确认过）。</summary>
    /// <param name="name">记录名。</param>
    /// <returns>异步任务。</returns>
    private async Task DeleteAsync(string name)
    {
        JsonNode? data = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "vault.delete", ["name"] = name }); // 响应
        if (data is not null)
        {
            MainWindow.Current.Info($"已删除 {name}。");
            await LoadVaultAsync();
        }
    }

    /// <summary>保存默认值。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private async void OnSave(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(TxtRefresh.Text.Trim(), out int hours)) // 更新间隔
        {
            MainWindow.Current.ReportError("更新间隔要填整数。");
            return;
        }

        await SetAsync(new JsonObject { ["defaultExitPolicy"] = NodeChoices.Selected(CmbPolicy), ["subscriptionRefreshHours"] = hours }, "设置已保存。");
    }

    /// <summary>保存新账号默认停用线。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private async void OnSaveQuota(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(TxtStop5h.Text.Trim(), out int stop5h) || !int.TryParse(TxtStop7d.Text.Trim(), out int stop7d)
            || stop5h is < 1 or > 100 || stop7d is < 1 or > 100) // 停用线
        {
            MainWindow.Current.ReportError("停用线要填 1 到 100 的整数。");
            return;
        }

        await SetAsync(new JsonObject { ["defaultStop5h"] = stop5h, ["defaultStop7d"] = stop7d }, "默认停用线已保存。");
    }

    /// <summary>添加或覆盖密钥；覆盖已有记录要再点一次确认（不可逆，旧值找不回）。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private async void OnPut(object sender, RoutedEventArgs e)
    {
        string name = TxtVaultName.Text.Trim(); // 名称
        string value = PwdValue.Password; // 值
        string kind = (CmbKind.SelectedItem as ComboBoxItem)?.Content as string ?? "other"; // 类型
        if (name.Length == 0 || value.Length == 0)
        {
            MainWindow.Current.ReportError("名称和值都要填。");
            return;
        }

        if (vaultNames.Contains(name) && !putGate.Confirm(name, "再点一次覆盖（5 秒内）"))
        {
            return;
        }

        PwdValue.Clear();
        JsonNode? data = await MainWindow.Current.CallAsync(new JsonObject
        {
            ["cmd"] = "vault.put", ["name"] = name, ["kind"] = kind, ["value"] = value, ["note"] = TxtVaultNote.Text.Trim(),
        }); // 响应
        if (data is not null)
        {
            MainWindow.Current.Info($"已保存 {name}。");
            OnClearForm(this, new RoutedEventArgs());
            await LoadVaultAsync();
        }
    }

    /// <summary>清空添加表单。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private void OnClearForm(object sender, RoutedEventArgs e)
    {
        putGate.Reset();
        TxtFormTitle.Text = "添加密钥";
        TxtVaultName.Clear();
        TxtVaultNote.Clear();
        PwdValue.Clear();
        CmbKind.SelectedIndex = 0;
    }
}
