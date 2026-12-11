using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AirLite.Gui.Pages;

/// <summary>
/// 「设置」页：左边分组、右边一组一张卡：常规（含自动开启账号、备份与导入入口）、通知、外观、关于与更新。
/// </summary>
public partial class SettingsPage : UserControl, IPage
{
    /// <summary>创建页面。</summary>
    public SettingsPage()
    {
        InitializeComponent();
        Button backup = Ui.Button("备份与导入", "btnOpenBackup", (_, _) => MainWindow.Current.Navigate("backup")); // 备份与导入入口
        backup.Margin = new Thickness(0);
        backup.VerticalAlignment = VerticalAlignment.Center;
        RowBackup.Children.Insert(0, backup);
        DockPanel.SetDock(backup, Dock.Right);
        NavGeneral.IsChecked = true;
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

        TxtVersion.Text = $"AirLite {Program.CurrentVersion.ToString(3)}";
        showingPrefs = false;
    }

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

    /// <summary>下载的取消开关；没在下载时为 null。</summary>
    private CancellationTokenSource? updateCts; // 取消开关

    /// <summary>已下载并核对通过、等着“重启并更新”的安装包路径；没有为 null。</summary>
    private string? readyFile; // 待安装文件

    /// <summary>创建更新器：线路一走传入的 HttpClient，线路二走 Guard；开发管道上环境变量 AIRLITE_UPDATE_BASE 可换成本机测试源。</summary>
    /// <param name="http">HTTP 客户端（必须关闭自动重定向，调用方负责释放）。</param>
    /// <returns>更新器。</returns>
    private static Cloud.Updater CreateUpdater(HttpClient http) => Cloud.Updater.Create(
        http, new GuardUpdateChannel(), PipePolicy.IsDevPipe(GuardClient.PipeName), Environment.GetEnvironmentVariable(Cloud.Updater.SourceEnvName));

    /// <summary>创建不自动跳转的 HttpClient（更新器自己逐跳检查地址）。</summary>
    /// <param name="timeout">超时。</param>
    /// <returns>客户端。</returns>
    private static HttpClient CreateHttp(TimeSpan timeout)
    {
        return new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = timeout };
    }

    /// <summary>字节数转成人看的文字（B/KB/MB）。</summary>
    /// <param name="bytes">字节数。</param>
    /// <returns>如 “12.3 MB”。</returns>
    private static string FormatBytes(double bytes)
    {
        if (bytes >= 1024 * 1024)
        {
            return $"{bytes / (1024 * 1024):0.0} MB";
        }

        return bytes >= 1024 ? $"{bytes / 1024:0} KB" : $"{bytes:0} B";
    }

    /// <summary>剩余时间转成文字。</summary>
    /// <param name="span">剩余时间；null 表示还算不出来。</param>
    /// <returns>如 “剩余 1 分 05 秒”。</returns>
    private static string FormatRemaining(TimeSpan? span)
    {
        if (span is null)
        {
            return "剩余时间计算中";
        }

        TimeSpan t = span.Value; // 剩余
        return t.TotalMinutes >= 1 ? $"剩余 {(int)t.TotalMinutes} 分 {t.Seconds:00} 秒" : $"剩余 {Math.Max(1, t.Seconds)} 秒";
    }

    /// <summary>把进度画到界面：进度条、百分比、速度、剩余时间；校验阶段只显示“校验中”。</summary>
    /// <param name="p">进度快照。</param>
    private void ShowUpdateProgress(Cloud.UpdateProgress p)
    {
        BarUpdate.Visibility = Visibility.Visible;
        TxtUpdateProgress.Visibility = Visibility.Visible;
        if (p.Phase == Cloud.UpdatePhase.Verifying)
        {
            BarUpdate.IsIndeterminate = true;
            TxtUpdateState.Text = "校验中…（核对 SHA-256）";
            TxtUpdateProgress.Text = FormatBytes(p.BytesDone);
            BtnCancelUpdate.IsEnabled = false;
            return;
        }

        BarUpdate.IsIndeterminate = p.BytesTotal <= 0;
        BarUpdate.Value = p.Percent;
        TxtUpdateState.Text = $"正在下载（{p.Route}）";
        string size = p.BytesTotal > 0 ? $"{FormatBytes(p.BytesDone)} / {FormatBytes(p.BytesTotal)}" : FormatBytes(p.BytesDone); // 已下载/总量
        string speed = p.BytesPerSecond > 0 ? $"{FormatBytes(p.BytesPerSecond)}/s" : "测速中"; // 速度
        TxtUpdateProgress.Text = $"{p.Percent:P0}  {size}  {speed}  {FormatRemaining(p.Remaining)}";
    }

    /// <summary>回到“没在下载”的界面状态。</summary>
    /// <param name="showInstall">是否显示主按钮（失败后可重试，成功后变“重启并更新”）。</param>
    private void ResetUpdateUi(bool showInstall)
    {
        BarUpdate.Visibility = Visibility.Collapsed;
        BarUpdate.IsIndeterminate = false;
        TxtUpdateProgress.Visibility = Visibility.Collapsed;
        BtnCancelUpdate.Visibility = Visibility.Collapsed;
        BtnCancelUpdate.IsEnabled = true;
        BtnInstallUpdate.Visibility = showInstall ? Visibility.Visible : Visibility.Collapsed;
        BtnInstallUpdate.IsEnabled = true;
        BtnCheckUpdate.IsEnabled = true;
    }

    /// <summary>检查更新：显示版本和发布说明，出现“更新”按钮。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private async void OnCheckUpdate(object sender, RoutedEventArgs e)
    {
        if (updateCts is not null)
        {
            return;
        }

        BtnCheckUpdate.IsEnabled = false;
        BtnInstallUpdate.Visibility = Visibility.Collapsed;
        PanUpdate.Visibility = Visibility.Collapsed;
        readyFile = null;
        TxtUpdateState.Text = "正在检查…";
        try
        {
            using HttpClient http = CreateHttp(TimeSpan.FromSeconds(20)); // 连接
            Cloud.UpdateCheckResult result = await CreateUpdater(http).CheckAsync(Program.CurrentVersion); // 结论
            update = result.Status == Cloud.UpdateStatus.UpdateAvailable ? result.Info : null;
            TxtUpdateState.Text = update is null ? result.Message : $"发现新版本 {update.Version.ToString(3)}（当前 {Program.CurrentVersion.ToString(3)}）";
            if (update is not null)
            {
                TxtReleaseNotes.Text = update.ReleaseNotes;
                PanUpdate.Visibility = Visibility.Visible;
                BtnInstallUpdate.Content = "更新";
                BtnInstallUpdate.Visibility = Visibility.Visible;
            }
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

    /// <summary>主按钮：还没下载时开始下载（页内进度条，可取消）；下载并核对完后变成“重启并更新”，再点就运行安装包并退出控制台。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private async void OnInstallUpdate(object sender, RoutedEventArgs e)
    {
        if (readyFile is not null)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(readyFile) { UseShellExecute = true });
                await MainWindow.Current.ExitAsync();
            }
            catch (System.ComponentModel.Win32Exception error)
            {
                TxtUpdateState.Text = "没能启动安装包：" + error.Message;
            }

            return;
        }

        if (update is null || updateCts is not null)
        {
            return;
        }

        Cloud.UpdateInfo info = update; // 要装的版本
        updateCts = new CancellationTokenSource();
        BtnInstallUpdate.Visibility = Visibility.Collapsed;
        BtnCheckUpdate.IsEnabled = false;
        BtnCancelUpdate.Visibility = Visibility.Visible;
        try
        {
            using HttpClient http = CreateHttp(TimeSpan.FromMinutes(10)); // 连接
            string dir = Path.Combine(Path.GetTempPath(), "AirLite-update"); // 下载目录
            Cloud.InlineProgress<Cloud.UpdateProgress> progress = new(p => Dispatcher.BeginInvoke(() => ShowUpdateProgress(p))); // 进度（下载在后台线程，转回界面线程）
            readyFile = await CreateUpdater(http).DownloadAsync(info, dir, progress, updateCts.Token);
            TxtUpdateState.Text = $"新版本 {info.Version.ToString(3)} 已下载并通过校验。重启并更新会关闭所有浏览器、专属线路和反代，并退出控制台。";
            BtnInstallUpdate.Content = "重启并更新";
        }
        catch (OperationCanceledException)
        {
            TxtUpdateState.Text = "已取消下载，没下完的文件已删除。";
        }
        catch (Exception error) when (error is Cloud.CloudException or HttpRequestException or IOException)
        {
            TxtUpdateState.Text = "更新没成功：" + error.Message;
        }
        finally
        {
            updateCts.Dispose();
            updateCts = null;
            ResetUpdateUi(true);
        }
    }

    /// <summary>取消正在进行的下载。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private void OnCancelUpdate(object sender, RoutedEventArgs e)
    {
        updateCts?.Cancel();
    }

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
            (NavGeneral, GroupGeneral), (NavNotify, GroupNotify), (NavLook, GroupLook), (NavAbout, GroupAbout),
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

    /// <summary>页面显示时读设置。</summary>
    public void OnShown()
    {
        _ = LoadAsync();
    }

    /// <summary>设置页不跟快照。</summary>
    /// <param name="snapshot">快照。</param>
    void IPage.OnSnapshot(Snapshot snapshot)
    {
    }

    /// <summary>读 settings.get，填到控件上。</summary>
    /// <returns>异步任务。</returns>
    private async Task LoadAsync()
    {
        JsonNode? settings = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "settings.get" }); // 设置
        if (settings is null)
        {
            return;
        }

        NodeChoices.FillPolicies(CmbPolicy, settings.S("defaultExitPolicy"));
        TxtRefresh.Text = settings.S("subscriptionRefreshHours");
        ChkNotify.IsChecked = settings["notify"]?.GetValue<bool>() ?? true;
        TxtWarnDays.Text = settings.S("renewWarnDays");
        showingPrefs = true;
        ChkAutoEnable.IsChecked = settings["autoEnableAccounts"]?.GetValue<bool>() ?? true; // Guard 缺省是开
        showingPrefs = false;
    }

    /// <summary>开关“自动开启账号”：立即写进 Guard 设置。</summary>
    /// <param name="sender">开关。</param>
    /// <param name="e">事件。</param>
    private async void OnAutoEnableChanged(object sender, RoutedEventArgs e)
    {
        if (showingPrefs)
        {
            return;
        }

        bool on = ChkAutoEnable.IsChecked == true; // 要开还是关
        if (!await SetAsync(new JsonObject { ["autoEnableAccounts"] = on }, on ? "已开启自动开启账号" : "已关闭自动开启账号"))
        {
            await LoadAsync(); // 没改成：控件退回 Guard 里的真实值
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
}
