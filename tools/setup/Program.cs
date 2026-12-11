using System.Diagnostics;
using System.IO.Compression;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;

using Microsoft.Win32;

// AirLite 安装器：一个 exe 既装又升级，全程图形界面，没有黑窗口，不需要敲命令。
// exe 末尾追加了内容包：[外壳][payload.zip][SHA-256 32 字节][payload 长度 8 字节][魔数 8 字节]，由 build-setup.ps1 生成。
// 提权：app.manifest 写了 requireAdministrator，由 Windows 弹出标准 UAC 提示；程序不再自己重启自己。
// 流程：校验内容包 → 解到只有管理员能写的临时目录 → 准备 WebView2 → 没装过就跑 tools\install\install.ps1，
//   装过就跑 upgrade.ps1（脚本自己备份旧文件，失败自动回滚）→ 升级成功后以普通用户身份重新打开 AirLite → 删临时目录。
// 所有子进程（powershell、expand）都隐藏窗口，输出异步读进界面日志，并检查退出码。
// 参数：
//   --root <目录>          新装时的安装目录（默认 %ProgramFiles%\AirLite）；升级时忽略，用已装位置。
//   --webview2-dir <目录>  不下载 WebView2 固定版，用这个已解压的目录（含 msedgewebview2.exe）。
//   --allow-downgrade      已装版本比安装包新时也继续。
//   --verify               只校验内容包，不装（无界面，只看退出码）。   --extract-only <目录>  只解出内容包，不装（无界面）。
//   --quiet                成功后自动关闭窗口。   --theme dark|light  强制深/浅色（默认跟随系统）。
//   --dry-run              只演示界面流程，不碰系统；加 --from-version 0.4.0 --to-version 0.5.0 演示升级；加 --dry-run-fail 演示失败。
// 升级成功后以普通用户启动 <根>\app\AirLite.exe --updated-from <旧版本号>，供主程序弹"已更新到 x.y.z"。
// 退出码：0 成功 / 1 失败（脚本已回滚）/ 2 前提不满足（没动任何东西）/ 3 失败且有残留 / 4 内容包损坏。
// 注意：manifest 要求管理员，命令行自检（--verify 等）需要在管理员下运行，或设环境变量 __COMPAT_LAYER=RunAsInvoker。

/// <summary>安装器程序入口。</summary>
static class Program
{
    /// <summary>入口：无界面命令走 <see cref="RunHeadless"/>，其余开窗口并在后台线程安装。</summary>
    /// <param name="args">命令行参数。</param>
    /// <returns>退出码。</returns>
    [STAThread]
    public static int Main(string[] args)
    {
        // 只校验或只解包：不开窗口
        if (args.Contains("--verify") || Installer.Option(args, "--extract-only") != null)
        {
            return RunHeadless(args);
        }

        bool quiet = args.Contains("--quiet"); // 成功后自动关闭
        int code = 1; // 退出码
        bool started = false; // 后台任务是否已启动（防止重复触发）
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        var window = new SetupWindow(Installer.Option(args, "--theme")); // 安装窗口（--theme dark/light，默认跟随系统）
        window.Shown += (_, _) =>
        {
            if (started)
            {
                return;
            }
            started = true;
            Task.Run(() =>
            {
                try
                {
                    code = args.Contains("--dry-run")
                        ? DryRun(window, args)
                        : Installer.Run(Environment.ProcessPath ?? throw new InvalidOperationException("拿不到自身路径"), args, window);
                }
                catch (Exception error)
                {
                    window.Error($"安装器遇到意外错误：{error.Message}");
                    window.Log(error.ToString());
                    code = 1;
                }
                window.Finish(code, quiet);
            });
        };
        Application.Run(window);
        return code;
    }

    /// <summary>无界面的校验/解包（给打包脚本自检用，结果只体现在退出码）。</summary>
    /// <param name="args">命令行参数。</param>
    /// <returns>退出码。</returns>
    private static int RunHeadless(string[] args)
    {
        string self = Environment.ProcessPath ?? throw new InvalidOperationException("拿不到自身路径"); // 安装器 exe
        try
        {
            if (args.Contains("--verify"))
            {
                string tmp = Path.Combine(Path.GetTempPath(), $"airlite-setup-verify-{Guid.NewGuid():N}.zip"); // 临时 zip
                try
                {
                    return Payload.CopyVerified(self, tmp, null) ? 0 : 4;
                }
                finally
                {
                    File.Delete(tmp);
                }
            }
            string target = Installer.Option(args, "--extract-only")!; // 只解包的目标目录
            Directory.CreateDirectory(target);
            if (Directory.EnumerateFileSystemEntries(target).Any())
            {
                return 2;
            }
            return Payload.Extract(self, target, NullReporter.Instance) ? 0 : 4;
        }
        catch (Exception)
        {
            return 4;
        }
    }

    /// <summary>演示用：假装走完各步骤，不碰系统、不启动任何程序。</summary>
    /// <param name="ui">界面。</param>
    /// <param name="args">命令行参数（--from-version、--to-version、--dry-run-fail）。</param>
    /// <returns>退出码。</returns>
    private static int DryRun(IReporter ui, string[] args)
    {
        string? from = Installer.Option(args, "--from-version"); // 假的旧版本；给了就演示升级
        string to = Installer.Option(args, "--to-version") ?? "0.5.0"; // 假的新版本
        bool upgrade = from != null; // 是否演示升级
        ui.Log("[演示模式] 不会改动系统");
        ui.Plan(Installer.StepNames(upgrade));
        ui.Step(0, "正在校验并解压安装包");
        Thread.Sleep(900);
        ui.Step(1, "正在下载 WebView2 运行时");
        const long total = 420L * 1024 * 1024; // 假的总字节数
        for (long done = 0; done <= total; done += total / 50) // 已下载字节
        {
            ui.Progress(Math.Min(done, total), total);
            Thread.Sleep(70);
        }
        ui.Progress(total, total);
        ui.Step(2, upgrade ? $"正在把 {from} 升级到 {to}" : $"正在安装 {to}");
        foreach (string line in new[] { "检查环境……", "旧程序文件挪进备份……", "放入新文件……", "启动服务并核对……" }) // 假的脚本输出
        {
            ui.Log(line);
            Thread.Sleep(600);
        }
        if (args.Contains("--dry-run-fail"))
        {
            ui.Error(Installer.Explain(1, upgrade));
            return 1;
        }
        ui.Step(3, "正在收尾");
        Thread.Sleep(600);
        if (upgrade)
        {
            ui.Log($"[演示] 将以普通用户重新打开 AirLite：--updated-from {from}");
        }
        ui.Done(upgrade ? $"已升级到 {to}" : $"已安装 {to}");
        return 0;
    }
}

/// <summary>
/// exe 末尾内容包的读取和校验。
/// 只负责"把内容包完整、未被改动地拿出来"；装什么、怎么装归 <see cref="Installer"/>。
/// </summary>
static class Payload
{
    private const string Magic = "AIRLSET1"; // 末尾魔数
    private const int TrailerSize = 32 + 8 + 8; // SHA-256 + 长度 + 魔数

    /// <summary>把内容包复制到 zip 文件，同时算 SHA-256 和末尾记录的比对。</summary>
    /// <param name="exe">安装器 exe。</param>
    /// <param name="zipPath">输出的 zip 路径。</param>
    /// <param name="progress">进度回调（已复制，总数）；不需要时为 null。</param>
    /// <returns>哈希一致时为 true；不一致时删掉输出文件。</returns>
    public static bool CopyVerified(string exe, string zipPath, Action<long, long>? progress)
    {
        using FileStream input = File.OpenRead(exe); // 安装器本身

        // 读末尾：魔数、长度、哈希
        if (input.Length < TrailerSize)
        {
            throw new InvalidDataException("安装器不完整：没有内容包");
        }
        var trailer = new byte[TrailerSize]; // 末尾记录
        input.Seek(-TrailerSize, SeekOrigin.End);
        input.ReadExactly(trailer);
        if (Encoding.ASCII.GetString(trailer, 40, 8) != Magic)
        {
            throw new InvalidDataException("安装器不完整：找不到内容包标记（下载可能被截断）");
        }
        long length = BitConverter.ToInt64(trailer, 32); // 内容包长度
        if (length <= 0 || length > input.Length - TrailerSize)
        {
            throw new InvalidDataException("安装器不完整：内容包长度不对");
        }

        // 边复制边算哈希
        input.Seek(input.Length - TrailerSize - length, SeekOrigin.Begin);
        using (FileStream output = File.Create(zipPath))
        using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            var buffer = new byte[1 << 20]; // 复制缓冲
            long left = length; // 剩余字节
            while (left > 0)
            {
                int read = input.Read(buffer, 0, (int)Math.Min(buffer.Length, left)); // 本次读到的字节
                if (read <= 0)
                {
                    throw new EndOfStreamException("内容包读到一半没了");
                }
                hash.AppendData(buffer, 0, read);
                output.Write(buffer, 0, read);
                left -= read;
                progress?.Invoke(length - left, length);
            }
            if (hash.GetHashAndReset().AsSpan().SequenceEqual(trailer.AsSpan(0, 32)))
            {
                return true;
            }
        }
        File.Delete(zipPath);
        return false;
    }

    /// <summary>校验后把内容包解到目录。</summary>
    /// <param name="exe">安装器 exe。</param>
    /// <param name="directory">目标目录（调用方保证存在且安全）。</param>
    /// <param name="ui">界面汇报器。</param>
    /// <returns>校验通过并解完时为 true。</returns>
    public static bool Extract(string exe, string directory, IReporter ui)
    {
        string zip = Path.Combine(directory, ".payload.zip"); // 临时 zip
        if (!CopyVerified(exe, zip, ui.Progress))
        {
            ui.Error("安装包已损坏（SHA-256 对不上），请重新下载安装包。");
            return false;
        }
        try
        {
            ui.Detail("正在解压……");
            ZipFile.ExtractToDirectory(zip, directory);
        }
        finally
        {
            File.Delete(zip);
        }
        ui.Log($"已解到 {directory}");
        return true;
    }
}

/// <summary>
/// 安装/升级流程：在管理员下运行。判断装没装过，准备第三方程序，调用 tools\install 里的脚本。
/// 脚本自己负责检查、备份、回滚和退出码；这里不重复实现安装逻辑，只把结果翻译成人话。
/// </summary>
static class Installer
{
    private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\AirLite"; // 卸载项
    private const string ServiceKey = @"SYSTEM\CurrentControlSet\Services\AirLiteGuard"; // 服务注册表项

    /// <summary>界面上的四个步骤名。</summary>
    /// <param name="upgrade">是升级时为 true。</param>
    /// <returns>步骤名数组（下标即 Step 的序号）。</returns>
    public static string[] StepNames(bool upgrade)
    {
        return ["校验并解压安装包", "准备运行组件（WebView2）", upgrade ? "升级程序文件（自动备份，失败会还原）" : "安装程序文件", "收尾"];
    }

    /// <summary>把脚本退出码翻译成一句人话。</summary>
    /// <param name="code">脚本退出码。</param>
    /// <param name="upgrade">是升级时为 true。</param>
    /// <returns>给用户看的一句话。</returns>
    public static string Explain(int code, bool upgrade)
    {
        return code switch
        {
            1 when upgrade => "升级没有成功，已自动还原到旧版本，原来的 AirLite 可以继续使用。",
            1 => "安装没有成功，已撤销刚才做的改动，电脑保持原样。",
            2 => "安装前的检查没有通过，没有改动你的电脑。",
            3 => "没有成功，而且自动还原也没完成：旧文件保留在安装目录的 .upgrade-backup 里，请复制错误信息发给我们。",
            _ => "安装器遇到意外情况，请复制错误信息发给我们。",
        };
    }

    /// <summary>执行安装或升级。</summary>
    /// <param name="exe">安装器 exe。</param>
    /// <param name="args">命令行参数。</param>
    /// <param name="ui">界面汇报器。</param>
    /// <returns>退出码（脚本的退出码原样返回）。</returns>
    public static int Run(string exe, string[] args, IReporter ui)
    {
        string? installed = InstalledRoot(); // 已装目录；没装过为 null
        bool upgrade = installed != null; // 是否升级
        ui.Plan(StepNames(upgrade));
        string work = CreateLockedDirectory(); // 只有 SYSTEM 和管理员能写的临时目录
        string log = Path.Combine(Path.GetTempPath(), $"AirLite-Setup-{DateTime.Now:yyyyMMdd-HHmmss}.log"); // 日志
        try
        {
            // 解包、读版本和第三方清单
            ui.Step(0, "正在校验并解压安装包");
            if (!Payload.Extract(exe, work, ui))
            {
                return 4;
            }
            using JsonDocument setup = JsonDocument.Parse(File.ReadAllText(Path.Combine(work, "setup.json")));
            string version = setup.RootElement.GetProperty("version").GetString()!; // 安装包版本
            JsonElement deps = setup.RootElement.GetProperty("deps"); // 第三方清单
            ui.Log($"AirLite 安装器 {version}");

            // 判断装没装过：卸载项或服务任一存在就算装过
            string scripts = Path.Combine(work, "tools", "install"); // 安装脚本目录
            string publish = Path.Combine(work, "publish"); // 本版程序
            string mihomo = Path.Combine(work, "bin", "mihomo.exe"); // 本版 Mihomo
            string cpa = Path.Combine(work, "bin", "cli-proxy-api.exe"); // 本版 CPA
            var scriptArgs = new List<string> { "-PublishDir", publish }; // 传给脚本的参数
            string script; // 要运行的脚本
            string? old = null; // 已装版本（升级时有）
            if (installed == null)
            {
                string root = Option(args, "--root") ?? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "AirLite"); // 安装目录
                ui.Log($"没有找到已装的 AirLite，全新安装到 {root}");
                ui.Step(1, "正在准备 WebView2 运行时");
                string? webView = PrepareWebView2(args, deps.GetProperty("webview2"), work, ui);
                if (webView == null)
                {
                    return 2;
                }
                script = Path.Combine(scripts, "install.ps1");
                scriptArgs.AddRange(["-Root", root, "-WebView2FixedDir", webView, "-MihomoExe", mihomo, "-CpaExe", cpa]);
            }
            else
            {
                // 升级：拒绝降级；第三方程序只换已装且内容不同的
                old = Registry.LocalMachine.OpenSubKey(UninstallKey)?.GetValue("DisplayVersion") as string;
                ui.Log($"已装在 {installed}（版本 {old ?? "未知"}），升级到 {version}");
                if (IsNewer(old, version) && !args.Contains("--allow-downgrade"))
                {
                    ui.Error("已装版本比这个安装包新，没有改动。确实要降级，请在命令行加 --allow-downgrade。");
                    return 2;
                }
                script = Path.Combine(scripts, "upgrade.ps1");
                scriptArgs.AddRange(["-Root", installed]);
                AddIfChanged(scriptArgs, "-MihomoExe", mihomo, Path.Combine(installed, @"bin\mihomo\mihomo.exe"));
                AddIfChanged(scriptArgs, "-CpaExe", cpa, Path.Combine(installed, @"bin\cpa\cli-proxy-api.exe"));
                if (NeedsWebView2(installed, deps.GetProperty("webview2")))
                {
                    ui.Step(1, "正在准备 WebView2 运行时");
                    string? webView = PrepareWebView2(args, deps.GetProperty("webview2"), work, ui);
                    if (webView == null)
                    {
                        return 2;
                    }
                    scriptArgs.AddRange(["-WebView2FixedDir", webView]);
                }
                else
                {
                    ui.Step(1, "WebView2 运行时已是最新，跳过");
                }
            }

            // 运行脚本；升级成功后把"应用和功能"里的版本号改成新的（upgrade.ps1 不写注册表）
            ui.Step(2, upgrade ? $"正在升级到 {version}（旧文件先备份，失败自动还原）" : $"正在安装 {version}");
            int code = RunScript(script, scriptArgs, log, ui); // 脚本退出码
            ui.Log($"日志：{log}");
            if (code != 0)
            {
                ui.Error(Explain(code, upgrade));
                return code;
            }
            ui.Step(3, "正在收尾");
            if (installed != null)
            {
                using RegistryKey? key = Registry.LocalMachine.OpenSubKey(UninstallKey, writable: true);
                key?.SetValue("DisplayVersion", version);
                RelaunchApp(installed, old, ui);
            }
            ui.Done(upgrade ? $"已升级到 {version}" : $"已安装 {version}");
            return 0;
        }
        finally
        {
            TryDelete(work, ui);
        }
    }

    /// <summary>升级成功后，以登录用户（非管理员）身份重新打开 AirLite，并带上 --updated-from 旧版本号。</summary>
    /// <param name="root">安装目录。</param>
    /// <param name="old">升级前的版本号（未知时为 null）。</param>
    /// <param name="ui">界面汇报器。</param>
    private static void RelaunchApp(string root, string? old, IReporter ui)
    {
        string appExe = Path.Combine(root, "app", "AirLite.exe"); // 主程序
        if (!File.Exists(appExe))
        {
            ui.Log($"没找到 {appExe}，不自动打开。");
            return;
        }
        string arguments = $"--updated-from {old ?? "unknown"}"; // 传给主程序的参数
        if (ShellLaunch.StartAsShellUser(appExe, arguments, Path.GetDirectoryName(appExe)!, out string error))
        {
            ui.Log($"已重新打开 AirLite（{arguments}）");
        }
        else
        {
            ui.Log($"升级已完成，但没能自动打开 AirLite（{error}），请手动打开。");
        }
    }

    /// <summary>在 Program Files 下建一个只有 SYSTEM 和管理员能访问的临时目录。</summary>
    /// <returns>目录路径。</returns>
    /// <remarks>建目录时就带上受保护的 ACL：普通用户进程无法在解包和运行脚本之间换掉里面的文件。
    /// 不用 %TEMP% 或 ProgramData：普通用户在那里有删除/改名子目录的权限。</remarks>
    private static string CreateLockedDirectory()
    {
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            $"AirLite-Setup-{Guid.NewGuid():N}"); // 临时目录
        var security = new DirectorySecurity(); // 只给 SYSTEM 和管理员
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (WellKnownSidType sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
        {
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None,
                AccessControlType.Allow));
        }
        new DirectoryInfo(path).Create(security);
        return path;
    }

    /// <summary>找已装的 AirLite 目录：先看卸载项的 InstallLocation，再看服务程序路径。</summary>
    /// <returns>已装目录；没装过时为 null。</returns>
    private static string? InstalledRoot()
    {
        // 卸载项
        using (RegistryKey? key = Registry.LocalMachine.OpenSubKey(UninstallKey))
        {
            if (key?.GetValue("InstallLocation") is string location && location.Length > 0)
            {
                return location;
            }
        }

        // 服务：ImagePath 形如 "<根>\app\AirLite.Guard.exe" service
        using RegistryKey? service = Registry.LocalMachine.OpenSubKey(ServiceKey);
        if (service?.GetValue("ImagePath") is not string image)
        {
            return null;
        }
        string exePath = image.StartsWith('"') ? image[1..image.IndexOf('"', 1)] : image.Split(' ')[0]; // 服务程序
        return Path.GetDirectoryName(Path.GetDirectoryName(exePath));
    }

    /// <summary>判断已装版本是否比安装包新。</summary>
    /// <param name="installed">已装版本号（可能为空或不规范）。</param>
    /// <param name="package">安装包版本号。</param>
    /// <returns>已装版本更新时为 true；任一版本号读不懂时为 false。</returns>
    private static bool IsNewer(string? installed, string package)
    {
        return Version.TryParse(installed, out Version? a) && Version.TryParse(package, out Version? b) && a > b;
    }

    /// <summary>新文件和已装文件内容不同时，才把它加进脚本参数（升级只换已装的）。</summary>
    /// <param name="scriptArgs">脚本参数列表。</param>
    /// <param name="name">参数名。</param>
    /// <param name="source">安装包里的新文件。</param>
    /// <param name="current">已装的文件。</param>
    private static void AddIfChanged(List<string> scriptArgs, string name, string source, string current)
    {
        if (File.Exists(current) && Sha256(current) != Sha256(source))
        {
            scriptArgs.AddRange([name, source]);
        }
    }

    /// <summary>已装的 WebView2 固定版运行时版本是否和清单里的不同。</summary>
    /// <param name="root">已装目录。</param>
    /// <param name="webView2">清单里的 webview2 项。</param>
    /// <returns>需要换运行时时为 true。</returns>
    private static bool NeedsWebView2(string root, JsonElement webView2)
    {
        string exe = Path.Combine(root, @"runtime\webview2\msedgewebview2.exe"); // 已装运行时
        if (!File.Exists(exe))
        {
            return false;
        }
        return FileVersionInfo.GetVersionInfo(exe).FileVersion != webView2.GetProperty("version").GetString();
    }

    /// <summary>准备 WebView2 固定版运行时：用参数给的目录，或下载官方 cab、核对 SHA-256、用 expand 解开。</summary>
    /// <param name="args">命令行参数。</param>
    /// <param name="webView2">清单里的 webview2 项。</param>
    /// <param name="work">临时目录。</param>
    /// <param name="ui">界面汇报器。</param>
    /// <returns>含 msedgewebview2.exe 的目录；失败时为 null。</returns>
    private static string? PrepareWebView2(string[] args, JsonElement webView2, string work, IReporter ui)
    {
        // 用户给了现成目录
        string? given = Option(args, "--webview2-dir"); // 用户给的运行时目录
        if (given != null)
        {
            if (File.Exists(Path.Combine(given, "msedgewebview2.exe")))
            {
                return given;
            }
            ui.Error($"--webview2-dir 指定的目录里没有 msedgewebview2.exe：{given}");
            return null;
        }

        // 下载并核对
        string url = webView2.GetProperty("url").GetString()!; // 官方下载地址
        string expected = webView2.GetProperty("sha256").GetString()!; // 期望的 SHA-256
        string cab = Path.Combine(work, "webview2.cab"); // 下载到的 cab
        ui.Log($"下载 WebView2 固定版运行时 {webView2.GetProperty("version").GetString()}（约 420 MB）");
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) }; // 下载客户端
            using HttpResponseMessage response = http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
            response.EnsureSuccessStatusCode();
            long total = response.Content.Headers.ContentLength ?? 0; // 总字节数（未知为 0）
            using Stream body = response.Content.ReadAsStream();
            using FileStream file = File.Create(cab);
            var buffer = new byte[81920]; // 下载缓冲
            long done = 0; // 已下载字节
            int read; // 本次读到的字节
            while ((read = body.Read(buffer, 0, buffer.Length)) > 0)
            {
                file.Write(buffer, 0, read);
                done += read;
                ui.Progress(done, total);
            }
            ui.Progress(done, done);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or TaskCanceledException)
        {
            ui.Error($"下载 WebView2 运行时失败，请检查网络后重试（{error.Message}）。");
            return null;
        }
        ui.Detail("正在核对 SHA-256……");
        if (Sha256(cab) != expected)
        {
            ui.Error("WebView2 运行时下载内容和清单里的 SHA-256 不一致，已停止。可以稍后重试，或用 --webview2-dir 指定已解压的目录。");
            return null;
        }

        // 用系统自带的 expand 解开（隐藏窗口）
        ui.Detail("正在解压 WebView2 运行时……");
        ui.Progress(0, 0);
        string target = Path.Combine(work, "webview2"); // 解压目录
        Directory.CreateDirectory(target);
        int expandCode = Proc.Run(Path.Combine(Environment.SystemDirectory, "expand.exe"),
            [cab, "-F:*", target], ui, null, null); // expand 退出码
        if (expandCode != 0)
        {
            ui.Error($"解压 WebView2 运行时失败（expand 退出码 {expandCode}）。");
            return null;
        }
        File.Delete(cab);
        string? found = Directory.EnumerateFiles(target, "msedgewebview2.exe", SearchOption.AllDirectories)
            .Select(Path.GetDirectoryName).FirstOrDefault(); // 运行时根目录
        if (found == null)
        {
            ui.Error("WebView2 运行时解压后找不到 msedgewebview2.exe。");
        }
        return found;
    }

    /// <summary>用系统自带的 Windows PowerShell 隐藏窗口运行安装脚本，输出同时写到界面日志和日志文件。</summary>
    /// <param name="script">脚本路径。</param>
    /// <param name="scriptArgs">脚本参数。</param>
    /// <param name="log">日志文件。</param>
    /// <param name="ui">界面汇报器。</param>
    /// <returns>脚本退出码。</returns>
    private static int RunScript(string script, List<string> scriptArgs, string log, IReporter ui)
    {
        string powershell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"); // PowerShell
        var arguments = new List<string> { "-NoProfile", "-NonInteractive", "-WindowStyle", "Hidden", "-ExecutionPolicy", "Bypass", "-File", script }; // 命令行
        arguments.AddRange(scriptArgs);
        ui.Progress(0, 0);
        using var writer = new StreamWriter(log, append: false, new UTF8Encoding(true)) { AutoFlush = true }; // 日志
        object gate = new(); // 多路输出共用一个锁
        return Proc.Run(powershell, arguments, ui, line =>
        {
            lock (gate)
            {
                writer.WriteLine(line);
            }
        }, Encoding.UTF8);
    }

    /// <summary>文件的 SHA-256（小写十六进制）。</summary>
    /// <param name="path">文件路径。</param>
    /// <returns>哈希字符串。</returns>
    private static string Sha256(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    /// <summary>尽量删掉临时目录；删不掉只提示，不影响结果。</summary>
    /// <param name="path">目录路径。</param>
    /// <param name="ui">界面汇报器。</param>
    private static void TryDelete(string path, IReporter ui)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception error)
        {
            ui.Log($"临时目录没删干净（可手动删除）：{path}（{error.Message}）");
        }
    }

    /// <summary>读取形如 --name value 的参数。</summary>
    /// <param name="args">命令行参数。</param>
    /// <param name="name">参数名。</param>
    /// <returns>参数值；没给时为 null。</returns>
    public static string? Option(string[] args, string name)
    {
        int index = Array.IndexOf(args, name); // 参数名位置
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }
}

/// <summary>子进程运行器：一律隐藏窗口、重定向输出并异步读取、返回退出码。</summary>
static class Proc
{
    /// <summary>运行一个子进程并等它结束。</summary>
    /// <param name="file">可执行文件完整路径。</param>
    /// <param name="args">参数列表（逐个传，不拼字符串）。</param>
    /// <param name="ui">界面汇报器，每行输出写进日志。</param>
    /// <param name="sink">额外的行处理（写日志文件等）；不需要时为 null。</param>
    /// <param name="encoding">输出编码；null 用系统默认。</param>
    /// <returns>子进程退出码。</returns>
    public static int Run(string file, IEnumerable<string> args, IReporter ui, Action<string>? sink, Encoding? encoding)
    {
        var start = new ProcessStartInfo(file)
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = encoding, StandardErrorEncoding = encoding,
        }; // 子进程设置
        foreach (string arg in args)
        {
            start.ArgumentList.Add(arg);
        }
        using var process = new Process { StartInfo = start }; // 子进程
        void OnLine(object? _, DataReceivedEventArgs e)
        {
            if (e.Data == null)
            {
                return;
            }
            ui.Log(e.Data);
            sink?.Invoke(e.Data);
        }
        process.OutputDataReceived += OnLine;
        process.ErrorDataReceived += OnLine;
        process.Start();
        process.StandardInput.Close(); // 脚本万一要输入，直接读到结尾，不会卡住
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        process.WaitForExit();
        return process.ExitCode;
    }
}
