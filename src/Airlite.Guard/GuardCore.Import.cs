// GuardCore.Import.cs — 浏览资料搬家（05 §6.3）：解开 ALP1 包、写入工作区资料、用离线浏览器导入 Cookie 并核对。
// 浏览器在导入模式下不联网：所有请求被它自己拦下，探测页由它自己返回空白页。

using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Airlite.Guard;

/// <summary>GuardCore：资料导入部分。</summary>
internal sealed partial class GuardCore
{
    private const int ImportTimeoutMs = 120_000; // 一轮导入的超时
    private const int ImportExitMs = 30_000; // 等浏览器写盘退出的时间
    private static readonly string[] LimitedFiles = ["Bookmarks", "History"]; // 版本不够时只搬这些文件

    private ImportJob? import; // 正在进行的导入（同时只允许一个）

    /// <summary>导入浏览资料包。</summary>
    /// <param name="id">工作区 id（必须关着）。</param>
    /// <param name="bundlePath">ALP1 包路径。</param>
    /// <param name="keyText">K（base64）。</param>
    /// <param name="testWebViewVersion">测试用：假装的 WebView2 版本（只在开发模式由管道放行）。</param>
    /// <returns>计数和核对结果（不含 Cookie 值）。</returns>
    public JsonObject ImportProfile(string id, string bundlePath, string keyText, string? testWebViewVersion)
    {
        Workspaces.Get(id);
        ImportJob job = new() { Workspace = id }; // 本次导入
        lock (sync)
        {
            if (sessions.ContainsKey(id) || closingSessions.Any(s => s.Id == id)
                || (closingTasks.TryGetValue(id, out Task? closing) && !closing.IsCompleted))
            {
                throw new InvalidOperationException("先关闭这个工作区再导入");
            }

            if (import is not null)
            {
                throw new InvalidOperationException("已有导入在进行");
            }

            import = job;
        }

        byte[] key = ProfileBundle.ParseKey(keyText); // K
        byte[] plain = []; // 解密后的 zip
        try
        {
            FileInfo info = new(bundlePath); // 包文件
            if (!info.Exists || info.Length > ProfileBundle.MaxBytes)
            {
                throw new InvalidDataException("资料包不存在或太大");
            }

            plain = ProfileBundle.Open(File.ReadAllBytes(info.FullName), key);
            using ZipArchive zip = new(new MemoryStream(plain), ZipArchiveMode.Read);
            JsonObject manifest = JsonNode.Parse(ReadZip(zip, "manifest.json"))!.AsObject(); // 清单
            JsonArray cookies = JsonNode.Parse(ReadZip(zip, "cookies.json"))!.AsArray(); // 源 Cookie
            string edgeVersion = manifest["edgeVersion"]?.GetValue<string>() ?? throw new InvalidDataException("清单缺 edgeVersion"); // 源 Edge 版本
            string? runtimeDir = ImportRuntimeDir(); // WebView2 运行时
            string webViewVersion = testWebViewVersion ?? WebViewVersion(runtimeDir); // WebView2 版本
            bool full = Version.Parse(webViewVersion) >= Version.Parse(edgeVersion); // 能否整份搬
            string notice = full ? "" : $"本机浏览器内核 {webViewVersion} 比来源 Edge {edgeVersion} 旧：只搬 Cookie、书签和历史，其他资料（本地存储、IndexedDB）需要在网站上重新生成";

            string folder = Workspaces.DirectoryOf(id); // 工作区目录
            string browserDir = Path.Combine(folder, "browser"); // 浏览器资料目录
            string? backup = null; // 原资料改名后的目录
            if (Directory.Exists(browserDir))
            {
                backup = Path.Combine(folder, $"browser.before-import-{DateTime.Now:yyyyMMdd-HHmmss}");
                Directory.Move(browserDir, backup);
            }

            string profileDir = Path.Combine(browserDir, "EBWebView", "Default"); // 目标 Profile
            Directory.CreateDirectory(profileDir);
            int written = 0; // 写入文件数
            int skippedFiles = 0; // 因版本跳过的文件数
            foreach (JsonObject file in manifest["files"]!.AsArray().OfType<JsonObject>())
            {
                string relative = file["path"]!.GetValue<string>().Replace('\\', '/'); // 相对路径
                if (!full && !LimitedFiles.Contains(relative, StringComparer.OrdinalIgnoreCase))
                {
                    skippedFiles++;
                    continue;
                }

                string target = SafeChild(profileDir, relative); // 目标路径
                byte[] bytes = ReadZip(zip, "files/" + relative); // 内容
                string expected = file["sha256"]!.GetValue<string>(); // 清单哈希
                if (Sha(bytes) != expected)
                {
                    throw new InvalidDataException($"包内文件 {relative} 与清单不符");
                }

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.WriteAllBytes(target, bytes);
                if (Sha(File.ReadAllBytes(target)) != expected)
                {
                    throw new IOException($"写入 {relative} 后读回不一致");
                }

                written++;
            }

            JsonArray probes = full ? manifest["probes"]?.DeepClone().AsArray() ?? [] : []; // 要核对的站点
            job.RuntimeDir = runtimeDir;
            job.UserDataDir = browserDir;
            job.Cookies = cookies;
            job.Origins = new JsonArray(probes.OfType<JsonObject>().Select(p => (JsonNode)p["origin"]!.GetValue<string>()).ToArray());

            // 第一轮：写入 Cookie 并当场读回。
            JsonObject first = RunImportBrowser(job, verifyOnly: false);
            // 第二轮：重启后只读回，确认持久 Cookie 和本地存储都落盘了。
            JsonObject second = RunImportBrowser(job, verifyOnly: true);

            Dictionary<string, string> source = Canonical(cookies, persistentOnly: false); // 源 Cookie（规范化）
            Dictionary<string, string> sourcePersistent = Canonical(cookies, persistentOnly: true); // 源持久 Cookie
            int matched = CountMatches(source, Canonical(first["cookies"] as JsonArray ?? [], false)); // 第一轮一致数
            int persisted = CountMatches(sourcePersistent, Canonical(second["cookies"] as JsonArray ?? [], true)); // 第二轮一致数
            JsonArray probeChecks = []; // 每个站点的存储核对
            foreach (JsonObject probe in probes.OfType<JsonObject>())
            {
                string origin = probe["origin"]!.GetValue<string>(); // 站点
                string expected = probe["sha256"]!.GetValue<string>(); // 源哈希
                probeChecks.Add(new JsonObject
                {
                    ["origin"] = origin,
                    ["ok"] = DumpSha(first, origin) == expected,
                    ["afterRestart"] = DumpSha(second, origin) == expected,
                });
            }

            bool ok = matched == source.Count && persisted == sourcePersistent.Count
                && probeChecks.All(p => p!["ok"]!.GetValue<bool>() && p["afterRestart"]!.GetValue<bool>())
                && first["error"] is null && second["error"] is null; // 全部一致
            Workspaces.AppendEvent(id, ok ? "info" : "warn",
                $"导入浏览资料：Cookie {matched}/{source.Count}，文件 {written}{(full ? "" : "（版本受限）")}，核对{(ok ? "一致" : "有差异")}");
            Log.Write($"资料导入：{id} 模式={(full ? "完整" : "受限")} 文件={written} 跳过={skippedFiles} Cookie={matched}/{source.Count} 持久={persisted}/{sourcePersistent.Count} 站点={probeChecks.Count} 核对={ok}");
            return new JsonObject
            {
                ["mode"] = full ? "full" : "limited",
                ["notice"] = notice,
                ["edgeVersion"] = edgeVersion,
                ["webViewVersion"] = webViewVersion,
                ["backup"] = backup is null ? null : Path.GetFileName(backup),
                ["files"] = new JsonObject { ["written"] = written, ["skipped"] = skippedFiles },
                ["cookies"] = new JsonObject
                {
                    ["source"] = source.Count,
                    ["setFailed"] = first["setFailed"]?.DeepClone() ?? 0,
                    ["matched"] = matched,
                    ["persistent"] = sourcePersistent.Count,
                    ["persistedAfterRestart"] = persisted,
                },
                ["probes"] = probeChecks,
                ["errors"] = new JsonArray(new[] { first["error"], second["error"] }.Where(e => e is not null).Select(e => e!.DeepClone()).ToArray()),
                ["ok"] = ok,
            };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plain);
            lock (sync)
            {
                import = null;
            }
        }
    }

    /// <summary>导入模式的浏览器取参数。</summary>
    /// <param name="clientPid">浏览器 PID。</param>
    /// <returns>参数（含源 Cookie）。</returns>
    public JsonObject BrowserImportSession(int clientPid)
    {
        lock (sync)
        {
            ImportJob job = import is { } j && j.Pid == clientPid ? j : throw new InvalidOperationException("不是导入中的浏览器");
            return new JsonObject
            {
                ["runtimeDir"] = job.RuntimeDir,
                ["userDataDir"] = job.UserDataDir,
                ["verifyOnly"] = job.VerifyOnly,
                ["cookies"] = job.VerifyOnly ? new JsonArray() : job.Cookies.DeepClone(),
                ["origins"] = job.Origins.DeepClone(),
            };
        }
    }

    /// <summary>导入模式的浏览器交结果。</summary>
    /// <param name="clientPid">浏览器 PID。</param>
    /// <param name="result">结果。</param>
    /// <returns>空对象。</returns>
    public JsonObject BrowserImportResult(int clientPid, JsonObject result)
    {
        lock (sync)
        {
            ImportJob job = import is { } j && j.Pid == clientPid ? j : throw new InvalidOperationException("不是导入中的浏览器");
            job.Result.TrySetResult(result);
            return [];
        }
    }

    /// <summary>启动一轮导入模式浏览器，等它交结果并退出。</summary>
    /// <param name="job">导入任务。</param>
    /// <param name="verifyOnly">只读回不写入。</param>
    /// <returns>浏览器交回的结果。</returns>
    private JsonObject RunImportBrowser(ImportJob job, bool verifyOnly)
    {
        ManagedProgram host = policy.Single(ProgramRole.BrowserHost); // 浏览器外壳
        VerifyBinary(host);
        TaskCompletionSource exited = new(TaskCreationOptions.RunContinuationsAsynchronously); // 外壳退出
        int shellPid = 0; // 外壳 PID（作业里还有内核的子进程，它们退出不算）
        using JobHost process = new((pid, _) =>
        {
            if (pid == Volatile.Read(ref shellPid))
            {
                exited.TrySetResult();
            }
        }); // 作业：Dispose 时连内核一起结束
        lock (sync)
        {
            job.VerifyOnly = verifyOnly;
            job.Result = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
            using SafeAccessTokenHandle? token = launchAsConsoleUser ? UserSession.ConsoleUserToken() : null; // 用户令牌
            job.Pid = process.Launch(host.Path, $"--import {job.Workspace} --pipe {PipeName}", token);
            Volatile.Write(ref shellPid, job.Pid);
        }

        if (process.ActiveProcesses() == 0)
        {
            exited.TrySetResult(); // 退出消息先于记下 PID 到达时兜底
        }

        Log.Write($"导入浏览器：{job.Workspace} pid={job.Pid} 只核对={verifyOnly}");
        try
        {
            Task finished = Task.WhenAny(job.Result.Task, exited.Task); // 交结果或提前退出
            if (!finished.Wait(ImportTimeoutMs))
            {
                throw new TimeoutException("导入浏览器超时");
            }

            if (!job.Result.Task.IsCompleted)
            {
                throw new InvalidOperationException("导入浏览器没交结果就退出了");
            }

            if (!exited.Task.Wait(ImportExitMs))
            {
                Log.Write($"导入浏览器 {job.Pid} 没在 {ImportExitMs / 1000} 秒内退出，强制结束");
            }

            return job.Result.Task.Result;
        }
        finally
        {
            lock (sync)
            {
                job.Pid = 0;
            }
        }
    }

    /// <summary>导入用的 WebView2 运行时目录：固定版（视图槽位 1 或策略里的目录），空 = 常青版。</summary>
    private string? ImportRuntimeDir()
    {
        ManagedProgram? kernel = policy.Programs.FirstOrDefault(p => p.Role == ProgramRole.Browser && p.Slot == 1); // 槽位 1 的内核
        return kernel is not null ? Path.GetDirectoryName(kernel.Path) : policy.BrowserRuntimeDir;
    }

    /// <summary>WebView2 版本：固定版读 msedgewebview2.exe 的文件版本，常青版读注册表。</summary>
    private static string WebViewVersion(string? runtimeDir)
    {
        if (runtimeDir is not null)
        {
            FileVersionInfo info = FileVersionInfo.GetVersionInfo(Path.Combine(runtimeDir, "msedgewebview2.exe")); // 文件版本
            return $"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}.{info.FilePrivatePart}";
        }

        const string client = @"SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}"; // 常青版注册表项
        string? pv = Registry.LocalMachine.OpenSubKey(client)?.GetValue("pv") as string
            ?? Registry.CurrentUser.OpenSubKey(client.Replace(@"WOW6432Node\", ""))?.GetValue("pv") as string; // 版本
        return pv is { Length: > 0 } && pv != "0.0.0.0" ? pv : throw new InvalidOperationException("找不到 WebView2 运行时");
    }

    /// <summary>Cookie 规范化：键 = 名字|域|路径|分区，值 = 其余字段。</summary>
    /// <param name="cookies">CDP Cookie 数组。</param>
    /// <param name="persistentOnly">只要持久 Cookie。</param>
    /// <returns>键 → 值。</returns>
    private static Dictionary<string, string> Canonical(JsonArray cookies, bool persistentOnly)
    {
        Dictionary<string, string> result = []; // 结果
        foreach (JsonObject c in cookies.OfType<JsonObject>())
        {
            bool session = c["session"]?.GetValue<bool>() ?? true; // 会话 Cookie
            if (persistentOnly && session)
            {
                continue;
            }

            string partition = c["partitionKey"] is JsonObject pk
                ? $"{pk["topLevelSite"]}/{pk["hasCrossSiteAncestor"]}"
                : c["partitionKey"]?.ToString() ?? ""; // 分区键（新旧两种格式）
            string key = $"{c["name"]}|{c["domain"]}|{c["path"]}|{partition}"; // 身份
            long expires = session ? -1 : (long)Math.Floor(c["expires"]?.GetValue<double>() ?? -1); // 过期（秒，取整）
            result[key] = $"{c["value"]}|{c["secure"]}|{c["httpOnly"]}|{c["sameSite"] ?? "-"}|{session}|{expires}";
        }

        return result;
    }

    /// <summary>两份规范化 Cookie 中完全一致的个数。</summary>
    private static int CountMatches(Dictionary<string, string> expected, Dictionary<string, string> actual) =>
        expected.Count(e => actual.TryGetValue(e.Key, out string? v) && v == e.Value);

    /// <summary>浏览器交回的某站点存储摘要的哈希。</summary>
    private static string? DumpSha(JsonObject result, string origin) =>
        (result["probes"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(p => p["origin"]?.GetValue<string>() == origin)?["dump"]
            ?.GetValue<string>() is { } dump ? Sha(Encoding.UTF8.GetBytes(dump)) : null;

    /// <summary>读 zip 条目（单个最多 512 MB）。</summary>
    private static byte[] ReadZip(ZipArchive zip, string name)
    {
        ZipArchiveEntry entry = zip.GetEntry(name) ?? throw new InvalidDataException($"资料包里缺 {name}"); // 条目
        if (entry.Length > 512L << 20)
        {
            throw new InvalidDataException($"{name} 太大");
        }

        using Stream stream = entry.Open();
        using MemoryStream buffer = new();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    /// <summary>相对路径落在目录内（防 ..）。</summary>
    private static string SafeChild(string root, string relative)
    {
        string full = Path.GetFullPath(Path.Combine(root, relative)); // 完整路径
        string prefix = Path.GetFullPath(root).TrimEnd('\\') + "\\"; // 必须的前缀
        return !Path.IsPathRooted(relative) && full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? full
            : throw new InvalidDataException($"资料包里的路径不合法：{relative}");
    }

    /// <summary>SHA-256（小写十六进制）。</summary>
    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    /// <summary>一次导入的状态。</summary>
    private sealed class ImportJob
    {
        public string Workspace { get; init; } = ""; // 工作区 id
        public int Pid { get; set; } // 当前导入浏览器 PID
        public bool VerifyOnly { get; set; } // 本轮只核对
        public string? RuntimeDir { get; set; } // WebView2 运行时
        public string UserDataDir { get; set; } = ""; // 资料目录
        public JsonArray Cookies { get; set; } = []; // 源 Cookie
        public JsonArray Origins { get; set; } = []; // 要探测的站点
        public TaskCompletionSource<JsonObject> Result { get; set; } = new(); // 浏览器交回的结果
    }
}
