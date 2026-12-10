using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

using Microsoft.Win32;

// AirLite 安装器入口：一个 exe 既装又升级。
// exe 末尾追加了内容包：[外壳][payload.zip][SHA-256 32 字节][payload 长度 8 字节][魔数 8 字节]，由 build-setup.ps1 生成。
// 流程：校验内容包 → 不是管理员就用 runas 重启自己 → 解到只有管理员能写的临时目录 →
//   没装过就跑 tools\install\install.ps1，装过就跑 upgrade.ps1（两个脚本自己负责失败回滚）→ 删临时目录。
// 参数：
//   --root <目录>          新装时的安装目录（默认 %ProgramFiles%\AirLite）；升级时忽略，用已装位置。
//   --webview2-dir <目录>  不下载 WebView2 固定版，用这个已解压的目录（含 msedgewebview2.exe）。
//   --allow-downgrade      已装版本比安装包新时也继续。
//   --verify               只校验内容包，不装。      --extract-only <目录>  只解出内容包，不装（不需要管理员）。
//   --quiet                结束时不等回车。
// 退出码：0 成功 / 1 失败（脚本已回滚）/ 2 前提不满足（没动任何东西）/ 3 失败且有残留 / 4 内容包损坏。
Console.OutputEncoding = Encoding.UTF8;
bool quiet = args.Contains("--quiet"); // 结束时不等回车
int code; // 退出码
try
{
    code = Run(args);
}
catch (Exception error)
{
    Console.Error.WriteLine($"安装器出错：{error.Message}");
    code = 1;
}
if (!quiet && !Console.IsInputRedirected && Environment.UserInteractive)
{
    Console.WriteLine(code == 0 ? "完成。按回车键关闭。" : $"没有成功（退出码 {code}）。按回车键关闭。");
    Console.ReadLine();
}
return code;

/// <summary>按参数执行校验、解包或安装/升级。</summary>
/// <param name="args">命令行参数。</param>
/// <returns>退出码。</returns>
static int Run(string[] args)
{
    string self = Environment.ProcessPath ?? throw new InvalidOperationException("拿不到自身路径"); // 安装器 exe

    // 只校验或只解包：不需要管理员
    if (args.Contains("--verify"))
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"airlite-setup-verify-{Guid.NewGuid():N}.zip"); // 临时 zip
        try
        {
            bool ok = Payload.CopyVerified(self, tmp);
            Console.WriteLine(ok ? "内容包完整（SHA-256 一致）。" : "内容包损坏：SHA-256 不一致。");
            return ok ? 0 : 4;
        }
        finally
        {
            File.Delete(tmp);
        }
    }
    string? extractOnly = Installer.Option(args, "--extract-only"); // 只解包的目标目录
    if (extractOnly != null)
    {
        Directory.CreateDirectory(extractOnly);
        if (Directory.EnumerateFileSystemEntries(extractOnly).Any())
        {
            Console.Error.WriteLine($"目录不是空的：{extractOnly}");
            return 2;
        }
        return Payload.Extract(self, extractOnly) ? 0 : 4;
    }

    // 不是管理员：用 runas 重新启动自己，等它结束并转交退出码
    if (!IsAdmin())
    {
        Console.WriteLine("AirLite 安装需要管理员权限，正在申请……");
        var start = new ProcessStartInfo(self) { UseShellExecute = true, Verb = "runas" }; // 提权启动
        foreach (string arg in args)
        {
            start.ArgumentList.Add(arg);
        }
        try
        {
            using Process elevated = Process.Start(start)!;
            elevated.WaitForExit();
            return elevated.ExitCode;
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            Console.Error.WriteLine("已取消管理员授权，没有安装。");
            return 2;
        }
    }
    return Installer.Run(self, args);
}

/// <summary>当前进程是否以管理员身份运行。</summary>
/// <returns>是管理员时为 true。</returns>
static bool IsAdmin()
{
    using WindowsIdentity identity = WindowsIdentity.GetCurrent(); // 当前身份
    return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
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
    /// <returns>哈希一致时为 true；不一致时删掉输出文件。</returns>
    public static bool CopyVerified(string exe, string zipPath)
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
                int read = input.Read(buffer, 0, (int)Math.Min(buffer.Length, left));
                if (read <= 0)
                {
                    throw new EndOfStreamException("内容包读到一半没了");
                }
                hash.AppendData(buffer, 0, read);
                output.Write(buffer, 0, read);
                left -= read;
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
    /// <returns>校验通过并解完时为 true。</returns>
    public static bool Extract(string exe, string directory)
    {
        string zip = Path.Combine(directory, ".payload.zip"); // 临时 zip
        if (!CopyVerified(exe, zip))
        {
            Console.Error.WriteLine("内容包损坏：SHA-256 不一致，请重新下载安装包。");
            return false;
        }
        try
        {
            ZipFile.ExtractToDirectory(zip, directory);
        }
        finally
        {
            File.Delete(zip);
        }
        Console.WriteLine($"已解到 {directory}");
        return true;
    }
}

/// <summary>
/// 安装/升级流程：在管理员下运行。判断装没装过，准备第三方程序，调用 tools\install 里的脚本。
/// 脚本自己负责检查、回滚和退出码；这里不重复实现安装逻辑。
/// </summary>
static class Installer
{
    private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\AirLite"; // 卸载项
    private const string ServiceKey = @"SYSTEM\CurrentControlSet\Services\AirLiteGuard"; // 服务注册表项

    /// <summary>执行安装或升级。</summary>
    /// <param name="exe">安装器 exe。</param>
    /// <param name="args">命令行参数。</param>
    /// <returns>退出码（脚本的退出码原样返回）。</returns>
    public static int Run(string exe, string[] args)
    {
        string work = CreateLockedDirectory(); // 只有 SYSTEM 和管理员能写的临时目录
        string log = Path.Combine(Path.GetTempPath(), $"AirLite-Setup-{DateTime.Now:yyyyMMdd-HHmmss}.log"); // 日志
        try
        {
            // 解包、读版本和第三方清单
            if (!Payload.Extract(exe, work))
            {
                return 4;
            }
            using JsonDocument setup = JsonDocument.Parse(File.ReadAllText(Path.Combine(work, "setup.json")));
            string version = setup.RootElement.GetProperty("version").GetString()!; // 安装包版本
            JsonElement deps = setup.RootElement.GetProperty("deps"); // 第三方清单
            Console.WriteLine($"AirLite 安装器 {version}");

            // 判断装没装过：卸载项或服务任一存在就算装过
            string? installed = InstalledRoot(); // 已装目录
            string scripts = Path.Combine(work, "tools", "install"); // 安装脚本目录
            string publish = Path.Combine(work, "publish"); // 本版程序
            string mihomo = Path.Combine(work, "bin", "mihomo.exe"); // 本版 Mihomo
            string cpa = Path.Combine(work, "bin", "cli-proxy-api.exe"); // 本版 CPA
            var scriptArgs = new List<string> { "-PublishDir", publish }; // 传给脚本的参数
            string script; // 要运行的脚本
            if (installed == null)
            {
                string root = Option(args, "--root") ?? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "AirLite"); // 安装目录
                Console.WriteLine($"没有找到已装的 AirLite，全新安装到 {root}");
                string? webView = PrepareWebView2(args, deps.GetProperty("webview2"), work);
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
                string? old = Registry.LocalMachine.OpenSubKey(UninstallKey)?.GetValue("DisplayVersion") as string;
                Console.WriteLine($"已装在 {installed}（版本 {old ?? "未知"}），升级到 {version}");
                if (IsNewer(old, version) && !args.Contains("--allow-downgrade"))
                {
                    Console.Error.WriteLine("已装版本比这个安装包新。要降级请加 --allow-downgrade。");
                    return 2;
                }
                script = Path.Combine(scripts, "upgrade.ps1");
                scriptArgs.AddRange(["-Root", installed]);
                AddIfChanged(scriptArgs, "-MihomoExe", mihomo, Path.Combine(installed, @"bin\mihomo\mihomo.exe"));
                AddIfChanged(scriptArgs, "-CpaExe", cpa, Path.Combine(installed, @"bin\cpa\cli-proxy-api.exe"));
                if (NeedsWebView2(installed, deps.GetProperty("webview2")))
                {
                    string? webView = PrepareWebView2(args, deps.GetProperty("webview2"), work);
                    if (webView == null)
                    {
                        return 2;
                    }
                    scriptArgs.AddRange(["-WebView2FixedDir", webView]);
                }
            }

            // 运行脚本；升级成功后把"应用和功能"里的版本号改成新的（upgrade.ps1 不写注册表）
            int code = RunScript(script, scriptArgs, log);
            if (code == 0 && installed != null)
            {
                using RegistryKey? key = Registry.LocalMachine.OpenSubKey(UninstallKey, writable: true);
                key?.SetValue("DisplayVersion", version);
            }
            Console.WriteLine($"日志：{log}");
            return code;
        }
        finally
        {
            TryDelete(work);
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
    /// <returns>含 msedgewebview2.exe 的目录；失败时为 null。</returns>
    private static string? PrepareWebView2(string[] args, JsonElement webView2, string work)
    {
        // 用户给了现成目录
        string? given = Option(args, "--webview2-dir"); // 用户给的运行时目录
        if (given != null)
        {
            if (File.Exists(Path.Combine(given, "msedgewebview2.exe")))
            {
                return given;
            }
            Console.Error.WriteLine($"--webview2-dir 里没有 msedgewebview2.exe：{given}");
            return null;
        }

        // 下载并核对
        string url = webView2.GetProperty("url").GetString()!; // 官方下载地址
        string expected = webView2.GetProperty("sha256").GetString()!; // 期望的 SHA-256
        string cab = Path.Combine(work, "webview2.cab"); // 下载到的 cab
        Console.WriteLine($"下载 WebView2 固定版运行时 {webView2.GetProperty("version").GetString()}（约 420 MB）……");
        using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) })
        using (Stream body = http.GetStreamAsync(url).GetAwaiter().GetResult())
        using (FileStream file = File.Create(cab))
        {
            body.CopyTo(file);
        }
        if (Sha256(cab) != expected)
        {
            Console.Error.WriteLine("WebView2 运行时下载内容和清单里的 SHA-256 不一致，已停止。可以稍后重试，或用 --webview2-dir 指定已解压的目录。");
            return null;
        }

        // 用系统自带的 expand 解开
        string target = Path.Combine(work, "webview2"); // 解压目录
        Directory.CreateDirectory(target);
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "expand.exe"))
        {
            UseShellExecute = false, RedirectStandardOutput = true,
        }; // expand 命令
        start.ArgumentList.Add(cab);
        start.ArgumentList.Add("-F:*");
        start.ArgumentList.Add(target);
        using (Process expand = Process.Start(start)!)
        {
            expand.StandardOutput.ReadToEnd();
            expand.WaitForExit();
            if (expand.ExitCode != 0)
            {
                Console.Error.WriteLine($"expand 解压 WebView2 运行时失败，退出码 {expand.ExitCode}");
                return null;
            }
        }
        File.Delete(cab);
        string? found = Directory.EnumerateFiles(target, "msedgewebview2.exe", SearchOption.AllDirectories)
            .Select(Path.GetDirectoryName).FirstOrDefault(); // 运行时根目录
        if (found == null)
        {
            Console.Error.WriteLine("WebView2 运行时解压后找不到 msedgewebview2.exe");
        }
        return found;
    }

    /// <summary>用系统自带的 Windows PowerShell 运行安装脚本，输出同时写到屏幕和日志。</summary>
    /// <param name="script">脚本路径。</param>
    /// <param name="scriptArgs">脚本参数。</param>
    /// <param name="log">日志文件。</param>
    /// <returns>脚本退出码。</returns>
    private static int RunScript(string script, List<string> scriptArgs, string log)
    {
        string powershell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        var start = new ProcessStartInfo(powershell)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        }; // 脚本进程
        foreach (string arg in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script }.Concat(scriptArgs))
        {
            start.ArgumentList.Add(arg);
        }
        using var writer = new StreamWriter(log, append: false, new UTF8Encoding(true)) { AutoFlush = true }; // 日志
        object gate = new(); // 两路输出共用一个锁
        using Process process = Process.Start(start)!;
        process.OutputDataReceived += (_, e) => Echo(e.Data, Console.Out);
        process.ErrorDataReceived += (_, e) => Echo(e.Data, Console.Error);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        process.WaitForExit();
        return process.ExitCode;

        void Echo(string? line, TextWriter screen)
        {
            if (line == null)
            {
                return;
            }
            lock (gate)
            {
                screen.WriteLine(line);
                writer.WriteLine(line);
            }
        }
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
    private static void TryDelete(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"临时目录没删干净（可手动删除）：{path}（{error.Message}）");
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
