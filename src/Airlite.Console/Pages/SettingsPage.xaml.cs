using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;

namespace AirLite.Gui.Pages;

/// <summary>设置页：默认值、通知、定时刷新额度、备份与恢复、保管库列表（查看/删除/修改）和添加密钥表单。</summary>
public partial class SettingsPage : UserControl, IPage
{
    /// <summary>最少口令长度（与 Guard 一致）。</summary>
    private const int MinPassphrase = 10; // 口令最短长度

    /// <summary>Guard 里自动备份当前是不是开着。</summary>
    private bool autoBackupOn; // 自动备份现状

    /// <summary>保管库里是不是已有自动备份口令。</summary>
    private bool hasPassphrase; // 已有口令

    /// <summary>保管库里现有的记录名（保存同名记录就是覆盖，要再点一次确认）。</summary>
    private readonly HashSet<string> vaultNames = new(StringComparer.Ordinal); // 现有记录名

    /// <summary>“保存密钥”覆盖已有记录时的再点一次确认。</summary>
    private readonly TwiceGate putGate; // 覆盖确认

    /// <summary>创建页面。</summary>
    public SettingsPage()
    {
        InitializeComponent();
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
        if (GroupGeneral is null)
        {
            return; // 还在 InitializeComponent 里，右边面板没建好
        }

        (RadioButton nav, FrameworkElement group)[] pairs =
        [
            (NavGeneral, GroupGeneral), (NavNotify, GroupNotify), (NavSchedule, GroupSchedule),
            (NavBackup, GroupBackup), (NavVault, GroupVault), (NavLook, GroupLook), (NavAbout, GroupAbout),
        ]; // 导航和面板对应
        foreach ((RadioButton nav, FrameworkElement group) in pairs)
        {
            bool show = nav == sender; // 是不是选中的这组
            group.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (show)
            {
                Motion.To(group, OpacityProperty, 1, Motion.Base, Motion.Out, 0);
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

    /// <summary>页面显示时读设置和保管库。</summary>
    public void OnShown() => _ = LoadAsync();

    /// <summary>本页不依赖每秒快照。</summary>
    /// <param name="snapshot">快照。</param>
    void IPage.OnSnapshot(Snapshot snapshot)
    {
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

        StackPanel row = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) }; // 操作行
        row.Children.Add(new SecretView(name, item.S("masked")));
        row.Children.Add(Ui.Button("修改", "btnVaultEdit_" + name, (_, _) => Edit(name, kind, note)));
        Button? delete = null; // 删除按钮（下面的回调要改它的文字）
        TwiceGate deleteGate = new(text => delete!.Content = text ?? "删除"); // 删除确认
        delete = Ui.Button("删除", "btnVaultDelete_" + name, async (_, _) =>
        {
            if (deleteGate.Confirm(name, "再点一次删除（5 秒内）"))
            {
                await DeleteAsync(name);
            }
        }, "DangerButton");
        row.Children.Add(delete);
        panel.Children.Add(row);
        Border card = new() { Style = (Style)FindResource("Card"), Padding = new Thickness(12), Margin = new Thickness(0, 0, 0, 8), MaxWidth = 700, HorizontalAlignment = HorizontalAlignment.Left, Child = panel }; // 卡片
        Ui.Ids(card, "vault_" + name, name);
        return card;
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
        if (!int.TryParse(TxtStop5h.Text.Trim(), out int stop5h) || !int.TryParse(TxtStop7d.Text.Trim(), out int stop7d)
            || !int.TryParse(TxtRefresh.Text.Trim(), out int hours)) // 解析出的数字
        {
            MainWindow.Current.ReportError("阈值和更新间隔都要填整数。");
            return;
        }

        JsonObject changes = new()
        {
            ["defaultExitPolicy"] = NodeChoices.Selected(CmbPolicy),
            ["defaultStop5h"] = stop5h,
            ["defaultStop7d"] = stop7d,
            ["subscriptionRefreshHours"] = hours,
        }; // 要改的字段
        JsonNode? data = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "settings.set", ["changes"] = changes }); // 响应
        if (data is not null)
        {
            MainWindow.Current.Info("设置已保存。");
        }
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
