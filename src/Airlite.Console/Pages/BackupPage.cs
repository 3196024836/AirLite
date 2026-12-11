using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;

namespace AirLite.Gui.Pages;

/// <summary>
/// 备份与导入页（从设置页进入）：加密备份（口令加密，key、订阅、账号授权都在密文里）、导入配置（自动认文件类型，
/// 先预览数量再确认，取消什么都不改）、GitHub 备份（占位，还没接）。
/// </summary>
internal sealed class BackupPage : UserControl, IPage
{
    /// <summary>加密参数说明（界面上原样写明）。</summary>
    private const string CryptoNote = "加密方式：AES-256-GCM；口令派生：PBKDF2-SHA256，600000 轮，随机盐。口令至少 10 个字符，忘了就解不开，我们也找不回。";

    private readonly StackPanel page = new(); // 页面
    private readonly StackPanel makeBody = new(); // 创建备份卡内容
    private readonly StackPanel importBody = new(); // 导入卡内容
    private readonly StackPanel listBody = new(); // 已有备份卡内容
    private readonly PasswordBox pwdMake = new(); // 备份口令
    private readonly PasswordBox pwdImport = new(); // 导入口令
    private readonly TextBox txtImportPath = new(); // 要导入的文件或文件夹
    private readonly TextBlock importState = Ui.Text("", 13, Tone.Muted); // 导入状态
    private readonly StackPanel previewBox = new(); // 预览结果
    private string kind = ""; // 识别出的类型：alb / legacy / ""
    private string previewedPath = ""; // 已预览过的文件（预览之后才允许确认）

    /// <summary>建页面。</summary>
    public BackupPage()
    {
        Button back = Kit.Button("", "返回设置", "btnBackupBack", (_, _) => MainWindow.Current.Navigate("settings")); // 返回
        page.Children.Add(Blocks.Head("备份与导入", "把 key、订阅、账号授权打包成一个口令加密的文件；也可以导入备份或旧版数据。", back));
        page.Children.Add(Blocks.Card(makeBody, "cardBackupMake", "创建加密备份"));
        page.Children.Add(Blocks.Card(listBody, "cardBackupList", "已有备份"));
        page.Children.Add(Blocks.Card(importBody, "cardBackupImport", "导入配置"));
        page.Children.Add(Blocks.Card(GithubCard(), "cardBackupGithub", "GitHub 备份"));
        Content = Blocks.Page(page);
        Ui.Ids(pwdMake, "pwdBackupMake", "备份口令");
        Ui.Ids(pwdImport, "pwdBackupImport", "导入口令");
        Ui.Ids(txtImportPath, "txtImportPath", "要导入的文件或文件夹");
        Field.SetHint(txtImportPath, "选择备份文件（.alb）、旧版备份包或旧版数据文件夹");
        BuildMake();
        BuildImport();
    }

    /// <summary>切到本页：清掉口令和预览，读备份列表。</summary>
    public async void OnShown()
    {
        pwdMake.Clear();
        pwdImport.Clear();
        ResetImport();
        await LoadListAsync();
        Blocks.Stagger(page, 1);
    }

    /// <summary>快照变化：本页不用。</summary>
    /// <param name="snapshot">快照。</param>
    public void OnSnapshot(Snapshot snapshot)
    {
    }

    /// <summary>画创建备份卡。</summary>
    private void BuildMake()
    {
        makeBody.Children.Add(Blocks.Head("创建加密备份", "里面有：反代 key、订阅、工作区、线路、账号授权。没有口令谁也打不开。"));
        makeBody.Children.Add(Blocks.Field("口令", pwdMake));
        TextBlock note = Ui.Text(CryptoNote, 12, Tone.Muted); // 加密参数
        note.Margin = new Thickness(0, 0, 0, 16);
        makeBody.Children.Add(note);
        StackPanel buttons = new() { Orientation = Orientation.Horizontal }; // 按钮行
        Button make = Ui.Button("创建并保存到文件…", "btnBackupMake", async (_, _) => await MakeAsync(), "PrimaryButton"); // 创建
        buttons.Children.Add(make);
        makeBody.Children.Add(buttons);
    }

    /// <summary>创建备份并让用户选保存位置。</summary>
    /// <returns>异步任务。</returns>
    private async Task MakeAsync()
    {
        string passphrase = pwdMake.Password; // 口令
        if (passphrase.Length < 10)
        {
            MainWindow.Current.ReportError("口令至少 10 个字符。");
            return;
        }

        JsonNode? made = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "backup.run", ["passphrase"] = passphrase }); // 备份结果
        pwdMake.Clear();
        if (made is null)
        {
            return;
        }

        await SaveAsAsync(made.S("name"));
        await LoadListAsync();
    }

    /// <summary>把 Guard 里的一份备份另存到用户选的位置。</summary>
    /// <param name="name">备份文件名。</param>
    /// <returns>异步任务。</returns>
    private static async Task SaveAsAsync(string name)
    {
        Microsoft.Win32.SaveFileDialog dialog = new() { FileName = name, Filter = "AirLite 加密备份 (*.alb)|*.alb", DefaultExt = ".alb" }; // 保存框
        if (dialog.ShowDialog() != true)
        {
            MainWindow.Current.Info("备份已留在备份文件夹里，没有另存。");
            return;
        }

        JsonNode? exported = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "backup.export", ["name"] = name }); // 密文
        if (exported is null)
        {
            return;
        }

        await File.WriteAllBytesAsync(dialog.FileName, Convert.FromBase64String(exported.S("data")));
        MainWindow.Current.Info("备份已保存。");
    }

    /// <summary>读并画已有备份列表。</summary>
    /// <returns>异步任务。</returns>
    private async Task LoadListAsync()
    {
        JsonNode? list = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "backup.list" }); // 列表
        listBody.Children.Clear();
        listBody.Children.Add(Blocks.Head("已有备份", "放在 AirLite 自己的备份文件夹里；可以另存一份到别处。"));
        if (list is null)
        {
            return;
        }

        List<JsonObject> items = list.Arr("items"); // 备份
        if (items.Count == 0)
        {
            listBody.Children.Add(Ui.Text("还没有备份。", 13, Tone.Muted));
            return;
        }

        foreach (JsonObject item in items.Take(10))
        {
            string name = item.S("name"); // 文件名
            DockPanel row = new(); // 一行
            Button save = Ui.Button("另存…", "btnBackupSave_" + name, async (_, _) => await SaveAsAsync(name));
            DockPanel.SetDock(save, Dock.Right);
            row.Children.Add(save);
            StackPanel words = new(); // 文字
            words.Children.Add(Blocks.Mono(name));
            words.Children.Add(Ui.Text($"{Ui.ShortTime(item.S("at"))}  ·  {(item["size"]?.GetValue<long>() ?? 0) / 1024} KB", 12, Tone.Muted));
            row.Children.Add(words);
            Border line = new() { Child = row, Padding = new Thickness(0, 12, 0, 12), BorderThickness = new Thickness(0, 0, 0, 1) }; // 带分隔线的行
            line.Paint(Border.BorderBrushProperty, "LineBrush");
            listBody.Children.Add(line);
        }
    }

    /// <summary>画导入卡。</summary>
    private void BuildImport()
    {
        importBody.Children.Add(Blocks.Head("导入配置", "自动认文件：本程序的加密备份，或旧版的备份包和数据文件夹。先预览，确认了才写入。"));
        Button pickFile = Ui.Button("选文件…", "btnImportFile", (_, _) => PickFile());
        Button pickDir = Ui.Button("选旧版文件夹…", "btnImportDir", (_, _) => PickFolder());
        StackPanel pickers = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) }; // 选择按钮
        pickFile.Margin = new Thickness(0, 0, 8, 0);
        pickers.Children.Add(pickFile);
        pickers.Children.Add(pickDir);
        importBody.Children.Add(txtImportPath);
        txtImportPath.IsReadOnly = true;
        txtImportPath.Margin = new Thickness(0, 0, 0, 8);
        importBody.Children.Add(pickers);
        importState.Margin = new Thickness(0, 8, 0, 8);
        importBody.Children.Add(importState);
        importBody.Children.Add(Blocks.Field("备份口令", pwdImport));
        previewBox.Margin = new Thickness(0, 0, 0, 16);
        importBody.Children.Add(previewBox);
        StackPanel buttons = new() { Orientation = Orientation.Horizontal }; // 按钮行
        Button preview = Ui.Button("预览", "btnImportPreview", async (_, _) => await PreviewAsync());
        Button apply = Ui.Button("确认导入", "btnImportApply", async (_, _) => await ApplyAsync(), "DangerButton");
        Button cancel = Ui.Button("取消", "btnImportCancel", (_, _) => ResetImport());
        foreach (Button button in new[] { preview, apply, cancel })
        {
            button.Margin = new Thickness(0, 0, 8, 0);
            buttons.Children.Add(button);
        }

        importBody.Children.Add(buttons);
    }

    /// <summary>选备份文件。</summary>
    private void PickFile()
    {
        Microsoft.Win32.OpenFileDialog dialog = new() { Filter = "备份文件 (*.alb;*.zip)|*.alb;*.zip|所有文件 (*.*)|*.*" }; // 选文件框
        if (dialog.ShowDialog() == true)
        {
            _ = SelectAsync(dialog.FileName);
        }
    }

    /// <summary>选旧版数据文件夹。</summary>
    private void PickFolder()
    {
        Microsoft.Win32.OpenFolderDialog dialog = new(); // 选文件夹框
        if (dialog.ShowDialog() == true)
        {
            _ = SelectAsync(dialog.FolderName);
        }
    }

    /// <summary>选定一个路径：问 Guard 认类型，再按类型提示下一步。</summary>
    /// <param name="path">路径。</param>
    /// <returns>异步任务。</returns>
    private async Task SelectAsync(string path)
    {
        ResetImport();
        txtImportPath.Text = path;
        JsonNode? found = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "backup.detect", ["path"] = path }); // 类型
        kind = found.S("kind");
        switch (kind)
        {
            case "alb":
                importState.Text = "认出：AirLite 加密备份。输入口令后点“预览”。";
                break;
            case "legacy":
                importState.Text = $"认出：{found.S("detail")}。旧版数据要逐步核对，请用旧版迁移向导。";
                previewBox.Children.Add(Ui.Button("打开旧版迁移向导", "btnOpenLegacy", (_, _) => MainWindow.Current.Navigate("migrate")));
                break;
            default:
                importState.Text = found.S("detail").Length > 0 ? found.S("detail") : "不认识这个文件。";
                break;
        }
    }

    /// <summary>预览：解密、校验、只显示各部分数量。</summary>
    /// <returns>异步任务。</returns>
    private async Task PreviewAsync()
    {
        if (kind != "alb")
        {
            MainWindow.Current.ReportError("先选一个 AirLite 加密备份（.alb）。");
            return;
        }

        JsonNode? summary = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "backup.preview", ["path"] = txtImportPath.Text, ["passphrase"] = pwdImport.Password }); // 数量
        if (summary is null)
        {
            previewedPath = "";
            return;
        }

        previewedPath = txtImportPath.Text;
        previewBox.Children.Clear();
        previewBox.Children.Add(Ui.Text("备份里有（只是数量，还没导入）：", 13, Tone.Muted));
        foreach ((string key, string label) in new[] { ("relayKeys", "反代 key"), ("relayAccounts", "反代账号"), ("workspaces", "工作区"), ("sources", "线路来源"), ("nodes", "线路节点"), ("vault", "保管库记录") })
        {
            previewBox.Children.Add(Blocks.Field(label, Ui.Text($"{summary.I(key)} 个", 13)));
        }

        previewBox.Children.Add(Ui.Text("导入会覆盖现有的同类内容。不想导入就点“取消”，什么都不会改。", 12, Tone.Warn));
    }

    /// <summary>确认导入（必须先预览过同一个文件）。</summary>
    /// <returns>异步任务。</returns>
    private async Task ApplyAsync()
    {
        if (kind != "alb" || previewedPath.Length == 0 || previewedPath != txtImportPath.Text)
        {
            MainWindow.Current.ReportError("先点“预览”确认内容，再导入。");
            return;
        }

        JsonNode? done = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "backup.restore", ["path"] = previewedPath, ["passphrase"] = pwdImport.Password }); // 结果
        if (done is null)
        {
            return;
        }

        ResetImport();
        MainWindow.Current.Info("已导入。");
    }

    /// <summary>清掉导入的选择、口令和预览（取消 = 什么都没改）。</summary>
    private void ResetImport()
    {
        kind = "";
        previewedPath = "";
        txtImportPath.Clear();
        pwdImport.Clear();
        importState.Text = "";
        previewBox.Children.Clear();
    }

    /// <summary>GitHub 备份卡（占位：还没注册 GitHub App，按钮不可用）。</summary>
    /// <returns>卡片内容。</returns>
    private static UIElement GithubCard()
    {
        StackPanel body = new(); // 内容
        Button login = Ui.Button("登录 GitHub", "btnGithubLogin", (_, _) => { }); // 登录
        login.IsEnabled = false;
        body.Children.Add(Blocks.Head("GitHub 备份", "把加密备份放到你自己的 GitHub 私有仓库。", login));
        body.Children.Add(Ui.Text("需要先配置：还没注册 GitHub App，现在不能用。", 13, Tone.Muted));
        return body;
    }
}
