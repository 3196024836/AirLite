using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Airlite.Guard;

/// <summary>cloudflared 的下载来源：地址、期望哈希、是否允许本机 http（仅测试）。</summary>
/// <param name="Url">下载地址。</param>
/// <param name="Sha256">期望的 SHA-256（小写十六进制）。</param>
/// <param name="AllowLoopback">是否允许 http://127.0.0.1（只有开发模式的测试来源才为 true）。</param>
internal sealed record CloudflaredSource(string Url, string Sha256, bool AllowLoopback);

/// <summary>
/// Cloudflare 免费随机域名隧道（quick tunnel）：Guard 替用户下载 cloudflared（地址和 SHA-256 钉死在代码里，下载中边下边算哈希，
/// 不匹配立刻删文件不运行；每次启动前再核对一遍），启动 <c>cloudflared tunnel --url http://127.0.0.1:端口</c>，
/// 从它的输出里解析 https://xxx.trycloudflare.com。地址每次启动都会变；界面通过状态查询拿到（url、generation 变了就是新地址）。
/// 开发模式可用环境变量换成本机测试来源（见 <see cref="ResolveSource"/>），正式运行不读这两个变量。
/// 本类自成一体，不依赖 GuardCore。
/// </summary>
internal sealed class Cloudflared : IDisposable
{
    /// <summary>钉死的版本。</summary>
    public const string PinnedVersion = "2026.12.0";

    /// <summary>钉死的下载地址（cloudflare/cloudflared 官方发布，windows-amd64）。</summary>
    public const string PinnedUrl = "https://github.com/cloudflare/cloudflared/releases/download/2026.12.0/cloudflared-windows-amd64.exe";

    /// <summary>钉死的 SHA-256（与官方发布页该文件的摘要一致）。</summary>
    public const string PinnedSha256 = "d0e5ea55d46d0d28e5b55029f5a960b08751594634eb75e43652aeeb0082bcba";

    /// <summary>开发模式：覆盖下载地址的环境变量（只认 http://127.0.0.1:端口/...）。</summary>
    public const string UrlEnvName = "AIRLITE_CLOUDFLARED_URL";

    /// <summary>开发模式：覆盖期望哈希的环境变量（与上面的地址一起设才生效）。</summary>
    public const string HashEnvName = "AIRLITE_CLOUDFLARED_SHA256";

    /// <summary>允许访问的域名（GitHub 发布文件的下载与跳转）。</summary>
    private static readonly string[] AllowedHosts = ["github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com"]; // 域名白名单

    /// <summary>地址格式：随机子域名 + trycloudflare.com。</summary>
    private static readonly Regex UrlRegex = new(@"https://(?<host>[a-z0-9]+(?:-[a-z0-9]+)+)\.trycloudflare\.com", RegexOptions.Compiled | RegexOptions.IgnoreCase); // 隧道地址

    /// <summary>64 位十六进制。</summary>
    private static readonly Regex HexRegex = new("^[0-9a-f]{64}$", RegexOptions.Compiled); // SHA-256 格式

    /// <summary>文件大小硬上限（100MB；官方文件约 40MB）。</summary>
    private const long MaxBytes = 100L * 1024 * 1024; // 大小上限

    /// <summary>最多跟随的重定向次数。</summary>
    private const int MaxHops = 6; // 重定向上限

    /// <summary>启动后等地址的最长时间。</summary>
    private static readonly TimeSpan UrlTimeout = TimeSpan.FromSeconds(60); // 等地址

    /// <summary>共享实例（命令分发用）。</summary>
    private static Cloudflared? shared; // 共享实例

    /// <summary>共享实例的锁。</summary>
    private static readonly object SharedLock = new(); // 共享实例锁

    /// <summary>下载来源。</summary>
    private readonly CloudflaredSource source; // 来源

    /// <summary>文件夹（数据目录下的 cloudflared）。</summary>
    private readonly string directory; // 文件夹

    /// <summary>HTTP 客户端（不走系统代理、不自动跳转）。</summary>
    private readonly HttpClient http; // HTTP 客户端

    /// <summary>状态锁。</summary>
    private readonly object gate = new(); // 状态锁

    /// <summary>状态：idle / downloading / verifying / starting / running / failed。</summary>
    private string state = "idle"; // 状态

    /// <summary>已下载字节。</summary>
    private long bytes; // 已下载

    /// <summary>总字节（未知为 0）。</summary>
    private long total; // 总字节

    /// <summary>当前隧道地址；没有为空。</summary>
    private string url = ""; // 地址

    /// <summary>地址变化次数（界面据此判断是不是换了新地址）。</summary>
    private int generation; // 地址代数

    /// <summary>失败原因（中文）。</summary>
    private string error = ""; // 失败原因

    /// <summary>当前这一轮的编号；停止或重启会加一，让旧的回调失效。</summary>
    private int runId; // 轮次

    /// <summary>当前轮的取消源。</summary>
    private CancellationTokenSource? cts; // 取消源

    /// <summary>当前轮的工作任务。</summary>
    private Task? worker; // 工作任务

    /// <summary>cloudflared 进程。</summary>
    private Process? process; // 进程

    /// <summary>是否已释放。</summary>
    private bool disposed; // 已释放

    /// <summary>变化序号：任何状态变化都加一，界面据此“等变化”而不是定时轮询。</summary>
    private long seq; // 变化序号

    /// <summary>上次因下载进度而推送变化的时刻（限流，避免每 80KB 唤醒一次）。</summary>
    private long lastProgressTick; // 上次进度推送

    /// <summary>创建管理器。</summary>
    /// <param name="dataDir">Guard 数据目录；文件放在其下的 cloudflared 文件夹。</param>
    /// <param name="source">下载来源。</param>
    public Cloudflared(string dataDir, CloudflaredSource source)
    {
        if (!HexRegex.IsMatch(source.Sha256))
        {
            throw new ArgumentException("期望哈希必须是 64 位小写十六进制", nameof(source));
        }

        this.source = source;
        directory = Path.Combine(dataDir, "cloudflared");
        http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(15) })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    /// <summary>cloudflared.exe 的完整路径。</summary>
    public string ExePath => Path.Combine(directory, "cloudflared.exe");

    /// <summary>取共享实例（第一次调用时创建；进程退出时顺手收掉隧道）。</summary>
    /// <param name="dataDir">Guard 数据目录。</param>
    /// <param name="devMode">开发模式（只有它才会读环境变量里的测试来源）。</param>
    /// <returns>共享实例。</returns>
    public static Cloudflared For(string dataDir, bool devMode)
    {
        lock (SharedLock)
        {
            if (shared is null)
            {
                shared = new Cloudflared(dataDir, ResolveSource(devMode, Environment.GetEnvironmentVariable(UrlEnvName), Environment.GetEnvironmentVariable(HashEnvName)));
                AppDomain.CurrentDomain.ProcessExit += (_, _) => shared?.Stop();
            }

            return shared;
        }
    }

    /// <summary>决定下载来源：开发模式且两个变量都合规才用测试来源，否则一律用钉死的官方来源。</summary>
    /// <param name="devMode">开发模式。</param>
    /// <param name="urlValue">地址变量值。</param>
    /// <param name="hashValue">哈希变量值。</param>
    /// <returns>来源。</returns>
    public static CloudflaredSource ResolveSource(bool devMode, string? urlValue, string? hashValue)
    {
        CloudflaredSource pinned = new(PinnedUrl, PinnedSha256, false); // 官方来源
        if (!devMode || string.IsNullOrWhiteSpace(urlValue) || string.IsNullOrWhiteSpace(hashValue))
        {
            return pinned;
        }

        string hash = hashValue.Trim().ToLowerInvariant(); // 哈希
        bool ok = Uri.TryCreate(urlValue.Trim(), UriKind.Absolute, out Uri? uri)
            && uri.Scheme == Uri.UriSchemeHttp && uri.Host == "127.0.0.1" && !uri.IsDefaultPort
            && string.IsNullOrEmpty(uri.UserInfo) && HexRegex.IsMatch(hash); // 是否合规
        return ok ? new CloudflaredSource(uri!.ToString(), hash, true) : pinned;
    }

    /// <summary>从一行输出里取隧道地址。</summary>
    /// <param name="line">一行输出。</param>
    /// <returns>地址（小写）；没有返回 null。</returns>
    public static string? ParseUrl(string? line)
    {
        if (string.IsNullOrEmpty(line))
        {
            return null;
        }

        foreach (Match match in UrlRegex.Matches(line))
        {
            // 官方日志里还会出现 api.trycloudflare.com 这类服务地址，它们不含连字符的随机词，正则已排除
            return match.Value.ToLowerInvariant();
        }

        return null;
    }

    /// <summary>一键启动：没有文件就下载并校验，然后启动隧道；已在运行就先停掉再起（地址会变）。</summary>
    /// <param name="port">反代端口（隧道指向 http://127.0.0.1:端口）。</param>
    /// <returns>当前状态（后台继续推进，用 <see cref="Status"/> 查）。</returns>
    public JsonObject Start(int port)
    {
        if (port is < 1 or > 65535)
        {
            throw new InvalidDataException("反代端口不合法");
        }

        lock (gate)
        {
            if (disposed)
            {
                throw new ObjectDisposedException(nameof(Cloudflared));
            }

            if (state is "downloading" or "verifying" or "starting")
            {
                return StatusLocked(); // 正在忙，不重复启动
            }
        }

        Stop();
        lock (gate)
        {
            state = "downloading";
            bytes = 0;
            total = 0;
            error = "";
            int id = ++runId; // 本轮编号
            cts = new CancellationTokenSource();
            CancellationToken token = cts.Token; // 取消令牌
            worker = Task.Run(() => RunAsync(port, id, token));
            Touch();
            return StatusLocked();
        }
    }

    /// <summary>停止：取消下载、结束隧道进程（含子进程），状态回到 idle。</summary>
    /// <returns>停止后的状态。</returns>
    public JsonObject Stop()
    {
        Task? task; // 要等的任务
        Process? victim; // 要结束的进程
        lock (gate)
        {
            runId++;
            cts?.Cancel();
            task = worker;
            victim = process;
            process = null;
            state = "idle";
            url = "";
            error = "";
            bytes = 0;
            total = 0;
            Touch();
        }

        KillTree(victim);
        try
        {
            task?.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
            // 任务内部已处理
        }

        return Status();
    }

    /// <summary>当前状态。</summary>
    /// <returns>state、bytes、total、url、generation、error、version、running。</returns>
    public JsonObject Status()
    {
        lock (gate)
        {
            return StatusLocked();
        }
    }

    /// <summary>释放资源并停掉隧道。</summary>
    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            Touch();
        }

        Stop();
        http.Dispose();
    }

    /// <summary>等状态变化：序号已经不是 since 就立刻返回，否则最多等 wait。</summary>
    /// <param name="since">界面上次看到的序号；-1 表示立刻返回当前状态。</param>
    /// <param name="wait">最长等待时间。</param>
    /// <returns>当前状态（含 seq）。</returns>
    public JsonObject WaitChange(long since, TimeSpan wait)
    {
        lock (gate)
        {
            long deadline = Environment.TickCount64 + (long)wait.TotalMilliseconds; // 截止时刻
            while (since >= 0 && seq == since && !disposed)
            {
                long left = deadline - Environment.TickCount64; // 剩余毫秒
                if (left <= 0 || !Monitor.Wait(gate, (int)left))
                {
                    break;
                }
            }

            return StatusLocked();
        }
    }

    /// <summary>记一次状态变化并唤醒等待者（调用者已持锁）。</summary>
    private void Touch()
    {
        seq++;
        Monitor.PulseAll(gate);
    }

    /// <summary>取状态（调用者已持锁）。</summary>
    /// <returns>状态。</returns>
    private JsonObject StatusLocked() => new()
    {
        ["state"] = state, ["bytes"] = bytes, ["total"] = total, ["url"] = url, ["generation"] = generation,
        ["error"] = error, ["version"] = PinnedVersion, ["running"] = state == "running", ["seq"] = seq,
    };

    /// <summary>后台主流程：确认文件（没有或哈希不对就下载）→ 启动前再校验 → 启动 → 等地址。</summary>
    /// <param name="port">反代端口。</param>
    /// <param name="id">本轮编号。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>任务。</returns>
    private async Task RunAsync(int port, int id, CancellationToken token)
    {
        try
        {
            Directory.CreateDirectory(directory);
            TightenAcl(directory);
            if (!(File.Exists(ExePath) && await HashFileAsync(ExePath, token).ConfigureAwait(false) == source.Sha256))
            {
                TryDelete(ExePath);
                await DownloadAsync(id, token).ConfigureAwait(false);
            }

            Set(id, "verifying"); // 启动前再核对一遍：文件在下载后到启动前不能被换掉
            if (await HashFileAsync(ExePath, token).ConfigureAwait(false) != source.Sha256)
            {
                TryDelete(ExePath);
                throw new InvalidDataException("cloudflared 校验失败（文件被改过或下载不完整），已删除，没有运行");
            }

            token.ThrowIfCancellationRequested();
            KillStale();
            Set(id, "starting");
            TaskCompletionSource<bool> found = new(TaskCreationOptions.RunContinuationsAsynchronously); // 拿到地址（true）或进程先退出（false）
            Launch(port, id, found);
            Task winner = await Task.WhenAny(found.Task, Task.Delay(UrlTimeout, token)).ConfigureAwait(false); // 谁先到
            if (winner != found.Task)
            {
                throw new TimeoutException($"启动后 {UrlTimeout.TotalSeconds:0} 秒内没拿到隧道地址（网络可能连不上 Cloudflare）");
            }
        }
        catch (OperationCanceledException)
        {
            // Stop 已把状态改回 idle
        }
        catch (Exception e)
        {
            Fail(id, e.Message);
        }
    }

    /// <summary>下载到 .part，边下边算哈希，匹配才改名；不匹配删文件并抛错。</summary>
    /// <param name="id">本轮编号。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>任务。</returns>
    private async Task DownloadAsync(int id, CancellationToken token)
    {
        string part = ExePath + ".part"; // 临时文件
        try
        {
            string current = source.Url; // 当前地址
            HttpResponseMessage? response = null; // 最终响应
            for (int hop = 0; hop < MaxHops && response is null; hop++)
            {
                CheckHost(current);
                HttpResponseMessage candidate = await http.SendAsync(new HttpRequestMessage(HttpMethod.Get, current), HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                if ((int)candidate.StatusCode is 301 or 302 or 303 or 307 or 308 && candidate.Headers.Location is { } location)
                {
                    current = new Uri(new Uri(current), location).ToString();
                    candidate.Dispose();
                    continue;
                }

                response = candidate;
            }

            if (response is null)
            {
                throw new InvalidOperationException("下载跳转次数过多");
            }

            using (response)
            {
                if (!response.IsSuccessStatusCode)
                {
                    throw new InvalidOperationException($"下载失败：服务器返回 {(int)response.StatusCode}");
                }

                long length = response.Content.Headers.ContentLength ?? 0; // 声明长度
                if (length > MaxBytes)
                {
                    throw new InvalidOperationException("文件超过大小上限");
                }

                lock (gate)
                {
                    if (id == runId)
                    {
                        total = length;
                        Touch();
                    }
                }

                using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); // 哈希计算器
                await using (Stream input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
                await using (FileStream output = new(part, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
                {
                    byte[] buffer = new byte[81920]; // 读缓冲
                    long done = 0; // 已下载
                    while (true)
                    {
                        int read = await input.ReadAsync(buffer, token).ConfigureAwait(false); // 本次读到
                        if (read == 0)
                        {
                            break;
                        }

                        done += read;
                        if (done > MaxBytes)
                        {
                            throw new InvalidOperationException("文件超过大小上限");
                        }

                        hash.AppendData(buffer, 0, read);
                        await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                        lock (gate)
                        {
                            if (id == runId)
                            {
                                bytes = done;
                                if (Environment.TickCount64 - lastProgressTick >= 150)
                                {
                                    lastProgressTick = Environment.TickCount64;
                                    Touch();
                                }
                            }
                        }
                    }

                    await output.FlushAsync(token).ConfigureAwait(false);
                }

                Set(id, "verifying");
                if (Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant() != source.Sha256)
                {
                    throw new InvalidDataException("cloudflared 校验失败（文件被改过或下载不完整），已删除，没有运行");
                }
            }

            File.Move(part, ExePath, true);
        }
        finally
        {
            TryDelete(part); // 成功时 .part 已改名，这里什么也不做；失败或取消时清掉
        }
    }

    /// <summary>启动进程并监听输出。</summary>
    /// <param name="port">反代端口。</param>
    /// <param name="id">本轮编号。</param>
    /// <param name="found">拿到地址（true）或进程先退出（false）。</param>
    private void Launch(int port, int id, TaskCompletionSource<bool> found)
    {
        ProcessStartInfo info = new(ExePath)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
            WorkingDirectory = directory,
        }; // 启动参数
        foreach (string arg in new[] { "tunnel", "--no-autoupdate", "--url", $"http://127.0.0.1:{port}" })
        {
            info.ArgumentList.Add(arg);
        }

        Process child = new() { StartInfo = info, EnableRaisingEvents = true }; // 子进程
        void OnLine(object? _, DataReceivedEventArgs e)
        {
            string? address = ParseUrl(e.Data); // 本行里的地址
            if (address is null)
            {
                return;
            }

            lock (gate)
            {
                if (id != runId)
                {
                    return;
                }

                if (url != address)
                {
                    url = address;
                    generation++;
                }

                state = "running";
                error = "";
                Touch();
            }

            found.TrySetResult(true);
        }

        child.OutputDataReceived += OnLine;
        child.ErrorDataReceived += OnLine;
        child.Exited += (_, _) =>
        {
            int code = -1; // 退出码
            try
            {
                code = child.ExitCode;
            }
            catch (InvalidOperationException)
            {
                // 进程对象已被释放
            }

            Fail(id, $"cloudflared 退出了（退出码 {code}）");
            found.TrySetResult(false);
        };
        lock (gate)
        {
            if (id != runId)
            {
                child.Dispose();
                throw new OperationCanceledException();
            }

            child.Start();
            process = child;
        }

        child.BeginOutputReadLine();
        child.BeginErrorReadLine();
    }

    /// <summary>设状态（本轮仍有效才生效）。</summary>
    /// <param name="id">本轮编号。</param>
    /// <param name="next">新状态。</param>
    private void Set(int id, string next)
    {
        lock (gate)
        {
            if (id == runId)
            {
                state = next;
                Touch();
            }
        }
    }

    /// <summary>标记失败（本轮仍有效才生效），并收掉进程。</summary>
    /// <param name="id">本轮编号。</param>
    /// <param name="message">原因。</param>
    private void Fail(int id, string message)
    {
        Process? victim; // 要结束的进程
        lock (gate)
        {
            if (id != runId)
            {
                return;
            }

            state = "failed";
            error = message;
            url = "";
            victim = process;
            process = null;
            Touch();
        }

        KillTree(victim);
    }

    /// <summary>结束进程及其子进程，忽略任何失败。</summary>
    /// <param name="victim">进程；可空。</param>
    private static void KillTree(Process? victim)
    {
        if (victim is null)
        {
            return;
        }

        try
        {
            if (!victim.HasExited)
            {
                victim.Kill(entireProcessTree: true);
            }
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // 已经退出
        }
    }

    /// <summary>结束上次遗留的、路径正好是我们这个文件的 cloudflared（Guard 崩溃后可能留下）。</summary>
    private void KillStale()
    {
        foreach (Process other in Process.GetProcessesByName("cloudflared"))
        {
            using (other)
            {
                try
                {
                    if (string.Equals(other.MainModule?.FileName, ExePath, StringComparison.OrdinalIgnoreCase))
                    {
                        other.Kill(entireProcessTree: true);
                        other.WaitForExit(3000);
                    }
                }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                    // 读不到路径或已退出：不是我们的
                }
            }
        }
    }

    /// <summary>算文件的 SHA-256。</summary>
    /// <param name="path">文件。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>小写十六进制。</returns>
    private static async Task<string> HashFileAsync(string path, CancellationToken token)
    {
        await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true); // 文件流
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false)).ToLowerInvariant();
    }

    /// <summary>核对地址：https 且在白名单；测试来源额外允许本机 http。</summary>
    /// <param name="address">地址。</param>
    private void CheckHost(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out Uri? uri))
        {
            throw new InvalidOperationException("下载地址不合法");
        }

        bool official = uri.Scheme == Uri.UriSchemeHttps && AllowedHosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase); // 官方域名
        bool local = source.AllowLoopback && uri.Scheme == Uri.UriSchemeHttp && uri.Host == "127.0.0.1"; // 测试来源
        if (!official && !local)
        {
            throw new InvalidOperationException($"下载地址不在允许范围内：{uri.Host}");
        }
    }

    /// <summary>文件夹只让系统、管理员和当前身份写，普通用户只读可执行（防止被换掉）。</summary>
    /// <param name="folder">文件夹。</param>
    private static void TightenAcl(string folder)
    {
        DirectoryInfo info = new(folder); // 文件夹
        DirectorySecurity security = new(); // 新权限表
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit; // 子项继承
        foreach (SecurityIdentifier sid in new[]
        {
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            WindowsIdentity.GetCurrent().User!,
        }) // 完全控制的身份
        {
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        }

        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
        info.SetAccessControl(security);
    }

    /// <summary>尽力删除文件，失败忽略。</summary>
    /// <param name="file">文件路径。</param>
    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (IOException)
        {
            // 被占用就留着
        }
        catch (UnauthorizedAccessException)
        {
            // 没权限就留着
        }
    }
}
