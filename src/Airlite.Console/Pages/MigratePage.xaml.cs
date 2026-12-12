// MigratePage.xaml.cs — 从 旧版迁移（05 §6）：向导（预览 → 确认写入 → 核对 → 清理）、浏览资料搬家、反代切换与回退。
// 旧版只读；机密（订阅、令牌、客户端 key、资料包密钥）只在内存里经管道交给 Guard，不显示、不落盘。

using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;

namespace AirLite.Gui.Pages;

/// <summary>旧版迁移页。</summary>
public partial class MigratePage : UserControl, IPage
{
    /// <summary>向导步骤名。</summary>
    private static readonly string[] StepNames = ["选来源", "预览", "确认写入", "核对", "清理"]; // 步骤

    /// <summary>当前预览票据；空表示没有预览。</summary>
    private string ticket = ""; // 票据

    /// <summary>预览里每个账号的勾选框（邮箱 → 勾选框）。</summary>
    private readonly List<(string Email, CheckBox Box)> accountBoxes = []; // 账号勾选

    /// <summary>是否有操作在跑，避免重复点击。</summary>
    private bool busy; // 忙碌标记

    /// <summary>创建页面。</summary>
    private void OnBack(object sender, RoutedEventArgs e) => MainWindow.Current.Navigate("settings");

    public MigratePage()
    {
        InitializeComponent();
        TxtDir.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AirLock"); // [内部名] 旧版数据文件夹的真实名字
        RenderStepper(0, false);
    }

    /// <summary>页面显示时刷新目标工作区列表。</summary>
    public void OnShown() => _ = LoadWorkspacesAsync();

    /// <summary>迁移页不跟快照变化。</summary>
    /// <param name="snapshot">快照。</param>
    void IPage.OnSnapshot(Snapshot snapshot)
    {
    }

    /// <summary>画步骤条。</summary>
    /// <param name="current">进行到第几步（0 起；等于步数表示全部完成）。</param>
    /// <param name="failed">当前步骤是否出错。</param>
    private void RenderStepper(int current, bool failed)
    {
        Kit.Stepper(Stepper, StepNames, current, failed, "migrateStep_");
    }

    /// <summary>预览（只读）：有旧票据先放弃。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private async void OnPreview(object sender, RoutedEventArgs e)
    {
        if (!Begin())
        {
            return;
        }

        try
        {
            await DiscardTicketAsync();
            PreviewPanel.Children.Clear();
            ResultPanel.Children.Clear();
            RenderStepper(1, false);
            JsonObject request = new() { ["cmd"] = "migrate.preview", ["dir"] = TxtDir.Text.Trim() }; // 请求
            if (TxtBackup.Text.Trim().Length > 0)
            {
                request["backup"] = TxtBackup.Text.Trim();
            }

            JsonNode? preview = await MainWindow.Current.CallAsync(request); // 预览
            if (preview is null)
            {
                RenderStepper(1, true);
                return;
            }

            ticket = preview.S("ticket");
            RenderPreview(preview);
            bool hashesOk = preview.O("source").B("hashesOk"); // 读前读后一致
            RenderStepper(hashesOk ? 2 : 1, !hashesOk);
            BtnApply.IsEnabled = hashesOk && ticket.Length > 0;
            BtnDiscard.IsEnabled = ticket.Length > 0;
        }
        finally
        {
            busy = false;
        }
    }

    /// <summary>画预览：来源、订阅、节点、反代授权、账号各一张卡片，数量用徽章；细节放悬停提示（全是打码后的信息）。</summary>
    /// <param name="preview">migrate.preview 的结果。</param>
    private void RenderPreview(JsonNode preview)
    {
        accountBoxes.Clear();
        JsonObject? source = preview.O("source"); // 来源
        JsonObject? subscription = preview.O("subscription"); // 订阅
        List<JsonObject> nodes = preview.Arr("nodes"); // 节点
        List<JsonObject> accounts = preview.Arr("accounts"); // 账号
        string backupName = Path.GetFileName(source.S("backup")); // 备份文件名
        bool hashesOk = source.B("hashesOk"); // 读前读后一致
        WrapPanel cards = new(); // 卡片排
        PreviewPanel.Children.Add(cards);

        cards.Children.Add(Tile("\uE8B7", "来源", hashesOk ? "✓" : "✕", hashesOk ? Tone.Ok : Tone.Bad,
            Ui.ShortTime(source.S("backupTime")),
            $"备份：{(backupName.Length > 0 ? backupName : "没有")}\n{(hashesOk ? "读前读后哈希一致" : "读的时候文件变了，请重新预览")}", "migrateSource"));
        bool hasSub = subscription.B("present"); // 有订阅
        cards.Children.Add(Tile("\uE71B", "订阅", hasSub ? "有" : "无", hasSub ? Tone.Ok : Tone.Idle,
            hasSub ? subscription.S("masked") : "—", "订阅写进保管库，不显示明文", "migrateSubscription"));
        cards.Children.Add(Tile("\uE774", "节点", nodes.Count.ToString(), nodes.Count > 0 ? Tone.Accent : Tone.Idle,
            string.Join("、", nodes.Take(2).Select(n => n.S("name"))) + (nodes.Count > 2 ? " …" : ""),
            string.Join("\n", nodes.Select(n => $"{n.S("name")}（{n.S("type")}）")), "migrateNodes"));
        cards.Children.Add(Tile("\uE8D7", "反代授权", preview.I("auths").ToString(), preview.I("auths") > 0 ? Tone.Accent : Tone.Idle,
            "切换时才导入", "切换反代时才导入这些授权", "migrateAuths"));

        // 账号卡：每个账号一行勾选框，状态用短标记，细节放悬停
        StackPanel accountList = new(); // 账号勾选列表
        int index = 0; // 序号
        foreach (JsonObject account in accounts)
        {
            index++;
            string email = account.S("email"); // 邮箱
            List<string> flags = []; // 状态标记
            if (account.B("discarded"))
            {
                flags.Add("已放弃");
            }

            if (account.B("paused"))
            {
                flags.Add("暂停");
            }

            if (account.B("draft"))
            {
                flags.Add("草稿");
            }

            if (account.B("exists"))
            {
                flags.Add("已有账号");
            }

            if (!account.B("hasAuth"))
            {
                flags.Add("无授权");
            }

            string detail = $"{email}\n节点 {account.S("node")} · 出口 {account.S("ip")} · 阈值 {account.S("stop5h")}%/{account.S("stop7d")}%"
                + (account.O("billing").S("renewAt").Length > 0 ? $"\n续费 {account.O("billing").S("renewAt")}" : ""); // 悬停细节
            StackPanel line = new() { Orientation = Orientation.Horizontal }; // 一行
            line.Children.Add(new TextBlock { Text = email, VerticalAlignment = VerticalAlignment.Center });
            foreach (string flag in flags)
            {
                line.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(8), Padding = new Thickness(8, 0, 8, 0), Margin = new Thickness(8, 0, 0, 0),
                    Child = new TextBlock { Text = flag, FontSize = 12 }.Paint(TextBlock.ForegroundProperty, Tone.Warn.Ink),
                }.Paint(Border.BackgroundProperty, Tone.Warn.Soft));
            }

            CheckBox box = new()
            {
                Content = line, IsChecked = !account.B("discarded") && !account.B("exists"), Margin = new Thickness(0, 4, 0, 0), ToolTip = detail,
            }; // 勾选框
            Ui.Ids(box, "migrateAccount_" + index, detail.Replace("\n", " · ") + (flags.Count > 0 ? " · " + string.Join("、", flags) : ""));
            accountBoxes.Add((email, box));
            accountList.Children.Add(box);
        }

        Border accountCard = Tile("\uE77B", "账号", accounts.Count.ToString(), accounts.Count > 0 ? Tone.Accent : Tone.Idle,
            "勾选的会建账号", "已放弃、已迁过的默认不勾", "migrateAccountsTitle", 440);
        ((StackPanel)accountCard.Child).Children.Add(accountList);
        cards.Children.Add(accountCard);

        // 不迁的项目：一行一个，来源原因放悬停
        foreach (JsonObject skip in preview.Arr("skipped"))
        {
            TextBlock skipped = Ui.Text($"不迁：{skip.S("what")}", 12, Tone.Muted); // 不迁说明
            skipped.ToolTip = skip.S("why");
            Ui.Ids(skipped, "migrateSkipped", $"不迁：{skip.S("what")}——{skip.S("why")}");
            PreviewPanel.Children.Add(skipped);
        }
    }

    /// <summary>画一张预览小卡片：图标、标题、数量徽章、一行摘要，悬停看细节。</summary>
    /// <param name="glyph">图标字符。</param>
    /// <param name="title">标题。</param>
    /// <param name="badge">徽章文字（数量或对错）。</param>
    /// <param name="badgeColor">徽章颜色。</param>
    /// <param name="summary">一行摘要。</param>
    /// <param name="tip">悬停提示。</param>
    /// <param name="id">自动化编号。</param>
    /// <param name="width">卡片宽度。</param>
    /// <returns>卡片（Child 是竖向 StackPanel，可继续往里加内容）。</returns>
    private static Border Tile(string glyph, string title, string badge, Tone badgeColor, string summary, string tip,
        string id, double width = 200)
    {
        DockPanel head = new(); // 标题行
        Border pill = new Border
        {
            CornerRadius = new CornerRadius(10), MinWidth = 24, Padding = new Thickness(8, 1, 8, 1),
            Child = new TextBlock
            {
                Text = badge, FontSize = 12, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center,
            }.Paint(TextBlock.ForegroundProperty, badgeColor.Ink),
        }.Paint(Border.BackgroundProperty, badgeColor.Soft); // 数量徽章
        DockPanel.SetDock(pill, Dock.Right);
        head.Children.Add(pill);
        head.Children.Add(new TextBlock { Text = glyph, FontFamily = Ui.IconFont, FontSize = 16, Margin = new Thickness(0, 0, 8, 0) }
            .Paint(TextBlock.ForegroundProperty, Tone.Accent.Ink));
        head.Children.Add(Ui.Text(title, 14, null, true));
        StackPanel body = new(); // 卡片内容
        body.Children.Add(head);
        body.Children.Add(Ui.Text(summary, 12, Tone.Muted));
        Border card = new Border
        {
            Width = width, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 0, 8, 8), VerticalAlignment = VerticalAlignment.Top, Child = body, ToolTip = tip,
        }.Paint(Border.BackgroundProperty, "SoftBrush").Paint(Border.BorderBrushProperty, "LineBrush"); // 卡片
        Ui.Ids(card, id, $"{title} {badge} {summary}");
        return card;
    }

    /// <summary>确认写入：只迁勾选的账号；写完读回核对，Guard 同时清掉票据并再核对 旧版文件哈希。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private async void OnApply(object sender, RoutedEventArgs e)
    {
        List<string> emails = accountBoxes.Where(a => a.Box.IsChecked == true).Select(a => a.Email).ToList(); // 要迁的账号
        if (ticket.Length == 0 || !Begin())
        {
            return;
        }

        try
        {
            bool importSub = ChkImportSub.IsChecked == true; // 导入订阅
            bool importNodes = ChkImportNodes.IsChecked == true; // 导入线路节点
            string question = MigrateApply.Question(emails.Count, importSub, importNodes); // 确认
            if (emails.Count == 0 || MessageBox.Show(question, "确认写入", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            {
                return;
            }

            RenderStepper(2, false);
            JsonNode? applied = await MainWindow.Current.CallAsync(MigrateApply.Request(ticket, emails, importSub, importNodes)); // 结果
            ticket = "";
            BtnApply.IsEnabled = false;
            BtnDiscard.IsEnabled = false;
            if (applied is null)
            {
                RenderStepper(2, true);
                return;
            }

            RenderStepper(3, false);
            RenderApplied(applied);
            bool ok = applied.B("ok"); // 读回全部一致
            bool unchanged = applied.B("sourceUnchanged"); // 旧版没变
            RenderStepper(ok ? (unchanged ? StepNames.Length : 4) : 3, !ok || !unchanged);
            await LoadWorkspacesAsync();
        }
        finally
        {
            busy = false;
        }
    }

    /// <summary>画写入和核对结果。</summary>
    /// <param name="applied">migrate.apply 的结果。</param>
    private void RenderApplied(JsonNode applied)
    {
        ResultPanel.Children.Clear();
        JsonObject? vault = applied.O("vault"); // 保管库
        JsonObject? lines = applied.O("lines"); // 线路
        Add(ResultPanel, "核对结果", "migrateResultTitle", null, true);
        Add(ResultPanel, $"订阅：{Action(vault.S("action"))}，读回{(vault.B("ok") ? "一致" : "不一致")}", "migrateResultVault", vault.B("ok") ? Tone.Ok : Tone.Bad);
        Add(ResultPanel, lines.S("action") == "off" ? "节点：按选择没导入" : $"节点：{lines.I("nodes")} 个进线路", "migrateResultLines",
            lines.I("nodes") > 0 ? Tone.Ok : Tone.Muted);
        int index = 0; // 序号
        foreach (JsonObject workspace in applied.Arr("workspaces"))
        {
            index++;
            List<string> bad = workspace.Arr("check").Where(c => !c.B("ok")).Select(c => c.S("field")).ToList(); // 不一致的字段
            string text = $"{workspace.S("email")}：{Action(workspace.S("action"))}，"
                + (bad.Count == 0 ? $"{workspace.Arr("check").Count} 项读回一致" : "不一致：" + string.Join("、", bad)); // 一行
            Add(ResultPanel, text, "migrateResultWorkspace_" + index, bad.Count == 0 && workspace.B("ok") ? Tone.Ok : Tone.Bad);
        }

        Add(ResultPanel, applied.B("sourceUnchanged") ? "清理：票据和内存明文已清；旧版文件哈希没变" : "旧版文件在迁移期间变了，请检查",
            "migrateResultSource", applied.B("sourceUnchanged") ? Tone.Ok : Tone.Bad);
    }

    /// <summary>放弃预览。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private async void OnDiscard(object sender, RoutedEventArgs e)
    {
        if (!Begin())
        {
            return;
        }

        try
        {
            await DiscardTicketAsync();
            PreviewPanel.Children.Clear();
            ResultPanel.Children.Clear();
            accountBoxes.Clear();
            RenderStepper(0, false);
            MainWindow.Current.Info("已放弃预览，内存里的明文已清。");
        }
        finally
        {
            busy = false;
        }
    }

    /// <summary>有票据就让 Guard 作废。</summary>
    /// <returns>异步任务。</returns>
    private async Task DiscardTicketAsync()
    {
        if (ticket.Length > 0)
        {
            await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "migrate.discard", ["ticket"] = ticket });
            ticket = "";
        }

        BtnApply.IsEnabled = false;
        BtnDiscard.IsEnabled = false;
    }

    /// <summary>填目标工作区下拉（迁移来的排前面）。</summary>
    /// <returns>异步任务。</returns>
    private async Task LoadWorkspacesAsync()
    {
        JsonNode? list = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "workspace.list" }); // 工作区
        if (list is null)
        {
            return;
        }

        string keep = (CmbWorkspace.SelectedItem as ComboBoxItem)?.Tag as string ?? ""; // 保留选择
        CmbWorkspace.Items.Clear();
        foreach (JsonObject workspace in list.Arr("items").OrderBy(w => w.O("migration") is null))
        {
            string email = workspace.S("email"); // 邮箱
            string label = workspace.S("name") + (email.Length > 0 && email != workspace.S("name") ? $"（{email}）" : ""); // 显示
            ComboBoxItem item = new() { Content = label, Tag = workspace.S("id") }; // 一项
            Ui.Ids(item, "workspaceOption_" + workspace.S("id"), label);
            CmbWorkspace.Items.Add(item);
            if (workspace.S("id") == keep)
            {
                CmbWorkspace.SelectedItem = item;
            }
        }

        if (CmbWorkspace.SelectedItem is null && CmbWorkspace.Items.Count > 0)
        {
            CmbWorkspace.SelectedIndex = 0;
        }
    }

    /// <summary>浏览资料搬家：生成一次性密钥 K → 导出脚本（K 走标准输入）→ Guard 写入并读回核对 → 删包。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private async void OnProfile(object sender, RoutedEventArgs e)
    {
        string userData = TxtProfileDir.Text.Trim(); // Edge 资料目录
        string workspace = (CmbWorkspace.SelectedItem as ComboBoxItem)?.Tag as string ?? ""; // 目标工作区
        string? script = FindTool("airlite-export-profile.ps1"); // 导出脚本
        if (!Directory.Exists(userData) || workspace.Length == 0 || script is null)
        {
            MainWindow.Current.ReportError(script is null ? "找不到导出脚本 tools\\migrate\\airlite-export-profile.ps1" : "先填 Edge 资料目录并选目标账号");
            return;
        }

        if (!Begin())
        {
            return;
        }

        string bundle = Path.Combine(Path.GetTempPath(), $"airlite-profile-{Convert.ToHexString(RandomNumberGenerator.GetBytes(6))}.alp"); // 资料包
        byte[] keyBytes = RandomNumberGenerator.GetBytes(32); // K
        string key = Convert.ToBase64String(keyBytes); // K（base64）
        Array.Clear(keyBytes);
        ProfilePanel.Children.Clear();
        BtnProfile.IsEnabled = false;
        try
        {
            Add(ProfilePanel, "导出中（离线打开资料副本，读 Cookie 和各站点存储）…", "profileStatus", Tone.Muted);
            string origins = TxtOrigins.Text.Trim(); // 额外站点（界面线程上先取出来，后台线程不能碰控件）
            JsonNode exported = await Task.Run(() => RunExporter(script, userData, bundle, origins, key)); // 导出结果
            ProfilePanel.Children.Clear();
            Add(ProfilePanel, $"导出：Cookie {exported.I("cookies")} 个，文件 {exported.I("files")} 个，站点 {exported.I("origins")} 个（Edge {exported.S("edgeVersion")}）",
                "profileExported", Tone.Ok);
            Add(ProfilePanel, "写入账号并重启读回核对中…", "profileStatus", Tone.Muted);
            JsonNode? imported = await MainWindow.Current.CallAsync(new JsonObject
            {
                ["cmd"] = "profile.import", ["workspace"] = workspace, ["bundle"] = bundle, ["key"] = key,
            }); // 写入结果
            ProfilePanel.Children.RemoveAt(ProfilePanel.Children.Count - 1);
            if (imported is not null)
            {
                RenderImported(imported);
            }
        }
        catch (Exception error)
        {
            ProfilePanel.Children.Clear();
            Add(ProfilePanel, "搬家失败：" + error.Message, "profileError", Tone.Bad);
        }
        finally
        {
            File.Delete(bundle);
            BtnProfile.IsEnabled = true;
            busy = false;
        }
    }

    /// <summary>跑导出脚本：K 从标准输入给，结果取最后一行 JSON。</summary>
    /// <param name="script">脚本路径。</param>
    /// <param name="userData">Edge 资料目录。</param>
    /// <param name="bundle">输出包。</param>
    /// <param name="origins">额外站点（空格分隔）。</param>
    /// <param name="key">K（base64）。</param>
    /// <returns>脚本输出的 JSON。</returns>
    private static JsonNode RunExporter(string script, string userData, string bundle, string origins, string key)
    {
        ProcessStartInfo start = new("powershell.exe")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        }; // 启动参数（K 不进命令行）
        foreach (string arg in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script, "-UserDataDir", userData, "-Out", bundle })
        {
            start.ArgumentList.Add(arg);
        }

        if (origins.Length > 0)
        {
            start.ArgumentList.Add("-Origins");
            start.ArgumentList.Add(origins);
        }

        using Process process = Process.Start(start) ?? throw new InvalidOperationException("启动 PowerShell 失败");
        process.StandardInput.WriteLine(key);
        process.StandardInput.Close();
        Task<string> output = process.StandardOutput.ReadToEndAsync(); // 标准输出
        Task<string> errors = process.StandardError.ReadToEndAsync(); // 错误输出
        if (!process.WaitForExit(TimeSpan.FromMinutes(5)))
        {
            process.Kill(true);
            throw new TimeoutException("导出超过 5 分钟没结束");
        }

        string last = output.Result.Trim().Split('\n').LastOrDefault()?.Trim() ?? ""; // 最后一行
        JsonNode? result = last.StartsWith('{') ? JsonNode.Parse(last) : null; // 结果
        if (process.ExitCode != 0 || result?["ok"]?.GetValue<bool>() != true)
        {
            string reason = errors.Result.Trim().Split('\n').FirstOrDefault(l => l.Trim().Length > 0)?.Trim() ?? last; // 原因
            throw new InvalidOperationException("导出脚本失败：" + reason);
        }

        return result;
    }

    /// <summary>画资料写入结果。</summary>
    /// <param name="imported">profile.import 的结果。</param>
    private void RenderImported(JsonNode imported)
    {
        JsonObject? cookies = imported.O("cookies"); // Cookie 核对
        JsonObject? files = imported.O("files"); // 文件
        bool full = imported.S("mode") == "full"; // 整份搬
        Add(ProfilePanel, full ? $"整份搬（Edge {imported.S("edgeVersion")}，本机内核 {imported.S("webViewVersion")}）" : imported.S("notice"),
            "profileMode", full ? null : Tone.Warn);
        bool cookiesOk = cookies.I("matched") == cookies.I("source") && cookies.I("setFailed") == 0
            && cookies.I("persistedAfterRestart") == cookies.I("persistent"); // Cookie 全部一致
        Add(ProfilePanel, $"Cookie：{cookies.I("matched")}/{cookies.I("source")} 一致，重启后持久 Cookie {cookies.I("persistedAfterRestart")}/{cookies.I("persistent")} 仍在",
            "profileCookies", cookiesOk ? Tone.Ok : Tone.Bad);
        Add(ProfilePanel, $"文件：写入 {files.I("written")} 个，逐个比 SHA-256" + (files.I("skipped") > 0 ? $"；跳过 {files.I("skipped")} 个" : ""), "profileFiles");
        List<JsonObject> probes = imported.Arr("probes"); // 站点存储核对
        if (probes.Count > 0)
        {
            int good = probes.Count(p => p.B("ok") && p.B("afterRestart")); // 一致的站点
            Add(ProfilePanel, $"本地存储和 IndexedDB：{good}/{probes.Count} 个站点一致（含重启后）", "profileProbes", good == probes.Count ? Tone.Ok : Tone.Bad);
        }

        foreach (JsonNode? error in imported["errors"] as JsonArray ?? [])
        {
            Add(ProfilePanel, error?.ToString() ?? "", "profileError", Tone.Bad);
        }

        Add(ProfilePanel, imported.B("ok") ? "搬家完成，资料包已删。" : "有不一致，见上面红字。", "profileDone", imported.B("ok") ? Tone.Ok : Tone.Bad, true);
    }

    /// <summary>反代切换：用"停掉 旧版反代以后"的新备份重新预览，再把授权导入 AirLite 反代。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private async void OnCutover(object sender, RoutedEventArgs e)
    {
        string question = "切换前请确认：旧版的反代已经停掉，并且停掉后点过「立即备份」。\n切换后由 AirLite 使用这些令牌，旧版那边不能再开反代。继续？"; // 确认
        if (MessageBox.Show(question, "切换反代", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK || !Begin())
        {
            return;
        }

        RelayPanel.Children.Clear();
        string fresh = ""; // 新票据
        try
        {
            JsonNode? preview = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "migrate.preview", ["dir"] = TxtDir.Text.Trim() }); // 新预览
            fresh = preview.S("ticket");
            if (preview is null || !preview.O("source").B("hashesOk"))
            {
                Add(RelayPanel, "重新预览失败，没有切换。", "relayError", Tone.Bad);
                return;
            }

            Add(RelayPanel, $"新备份：{Path.GetFileName(preview.O("source").S("backup"))}，授权 {preview.I("auths")} 份", "relayBackup");
            JsonObject request = new() { ["cmd"] = "migrate.relayCutover", ["ticket"] = fresh }; // 请求
            if (ChkClientKey.IsChecked == true)
            {
                string? clientKey = AirLockSecrets.Read(TxtDir.Text.Trim(), "cpa_api_key"); // 客户端 key（只在内存里）
                if (clientKey is { Length: > 0 })
                {
                    request["clientKey"] = clientKey;
                }
                else
                {
                    Add(RelayPanel, "secrets.xml 里没有 cpa_api_key，客户端 key 没迁。", "relayNoKey", Tone.Warn);
                }
            }

            JsonNode? result = await MainWindow.Current.CallAsync(request); // 切换结果
            request.Remove("clientKey");
            fresh = "";
            if (result is null)
            {
                return;
            }

            int index = 0; // 序号
            foreach (JsonObject one in result.Arr("imported"))
            {
                index++;
                Add(RelayPanel, $"{one.S("email")} → 账号 {one.S("workspace")}", "relayImported_" + index, Tone.Ok);
            }

            foreach (JsonNode? missing in result["missing"] as JsonArray ?? [])
            {
                Add(RelayPanel, $"没对上账号：{missing}", "relayMissing", Tone.Bad);
            }

            Add(RelayPanel, (result.B("ok") ? "切换完成" : "切换有问题") + (result.B("clientKey") ? "；客户端 key 已进保管库（客户端不用改 key）" : ""),
                "relayDone", result.B("ok") ? Tone.Ok : Tone.Bad, true);
        }
        catch (Exception error)
        {
            Add(RelayPanel, "切换失败：" + error.Message, "relayError", Tone.Bad);
        }
        finally
        {
            if (fresh.Length > 0)
            {
                await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "migrate.discard", ["ticket"] = fresh });
            }

            busy = false;
        }
    }

    /// <summary>回退：把 AirLite 当前授权按 旧版格式导出成加密包，写到下载目录；K 放剪贴板（30 秒后清掉）。</summary>
    /// <param name="sender">按钮。</param>
    /// <param name="e">事件。</param>
    private async void OnRollback(object sender, RoutedEventArgs e)
    {
        if (!Begin())
        {
            return;
        }

        try
        {
            RelayPanel.Children.Clear();
            JsonNode? result = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "migrate.relayRollback" }); // 回退包
            if (result is null)
            {
                return;
            }

            string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"); // 下载目录
            string path = Path.Combine(folder, $"airlite-rollback-{DateTime.Now:yyyyMMdd-HHmmss}.alp"); // 包
            await File.WriteAllBytesAsync(path, Convert.FromBase64String(result.S("bundle")));
            bool copied = await SecretClipboard.CopyAsync(result.S("key")); // K 进剪贴板
            Add(RelayPanel, $"已导出 {result.I("count")} 份授权：{path}", "rollbackPath", Tone.Ok);
            Add(RelayPanel, copied ? "解包密钥 K 已复制到剪贴板（30 秒后自动清掉）。" : "密钥没能放进剪贴板，请重试。", "rollbackKey", copied ? null : Tone.Bad);
            string restorer = FindTool("airlite-restore-auths.ps1") ?? "airlite-restore-auths.ps1"; // 恢复脚本
            Add(RelayPanel, $"把包和 {restorer} 拷进来宾，在来宾里：<K> | powershell -NoProfile -ExecutionPolicy Bypass -File airlite-restore-auths.ps1 "
                + "-Bundle <包> -OutDir C:\\CPA\\auths；用完删掉包。", "rollbackHow", Tone.Muted);
        }
        finally
        {
            busy = false;
        }
    }

    /// <summary>占用忙碌标记。</summary>
    /// <returns>拿到返回 true；已有操作在跑返回 false。</returns>
    private bool Begin()
    {
        if (busy)
        {
            return false;
        }

        busy = true;
        return true;
    }

    /// <summary>往面板加一行文字。</summary>
    /// <param name="panel">面板。</param>
    /// <param name="text">文字。</param>
    /// <param name="id">自动化编号。</param>
    /// <param name="color">颜色；null 用默认。</param>
    /// <param name="bold">加粗。</param>
    private static void Add(Panel panel, string text, string id, Tone? color = null, bool bold = false)
    {
        TextBlock block = Ui.Text(text, 13, color, bold); // 文字
        block.Margin = new Thickness(0, 4, 0, 0);
        Ui.Ids(block, id, text);
        // 结果区在三张卡下面，常在可视范围外：新行排好版后把整块结果区滚进视野，否则点完“写入”“切换”像没反应
        block.Loaded += ScrollPanelIntoView;
        panel.Children.Add(block);
    }

    /// <summary>新加的结果行排好版后，把它所在的结果区滚进视野（只滚一次）。</summary>
    /// <param name="sender">结果行。</param>
    /// <param name="e">事件参数。</param>
    private static void ScrollPanelIntoView(object sender, RoutedEventArgs e)
    {
        FrameworkElement block = (FrameworkElement)sender; // 结果行
        block.Loaded -= ScrollPanelIntoView;
        (block.Parent as FrameworkElement)?.BringIntoView();
    }

    /// <summary>写入动作的中文。</summary>
    /// <param name="action">created/updated/skipped/none。</param>
    /// <returns>中文。</returns>
    private static string Action(string action) => action switch
    {
        "created" => "新建",
        "written" => "已写入",
        "updated" => "更新",
        "skipped" => "已存在、跳过",
        "none" => "没有",
        "off" => "按选择没导入",
        _ => action,
    };

    /// <summary>找迁移脚本：随控制台发布在程序目录\tools\migrate\。</summary>
    /// <param name="name">脚本文件名。</param>
    /// <returns>完整路径；找不到返回 null。</returns>
    private static string? FindTool(string name)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "tools", "migrate", name); // 脚本
        return File.Exists(path) ? path : null;
    }
}
