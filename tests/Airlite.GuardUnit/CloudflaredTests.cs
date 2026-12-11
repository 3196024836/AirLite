using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

using Airlite.Guard;

namespace Airlite.GuardUnit;

/// <summary>
/// Cloudflare 免费隧道：下载（带进度）→ 校验 → 启动 → 取地址 → 重启换地址 → 停止，以及哈希不对必须拒绝运行并删文件。
/// 全程用本机 HTTP 来源和假 cloudflared（tests/FakeCloudflared，不联网、不碰真 cloudflared）。
/// </summary>
internal static class CloudflaredTests
{
    /// <summary>跑全部检查。</summary>
    /// <param name="check">登记一项检查。</param>
    public static void Run(Action<string, bool> check)
    {
        ParsePropertyHolds(check);
        SourceOverrideIsDevOnly(check);
        string work = Path.Combine(Path.GetTempPath(), "airlite-cf-test-" + Guid.NewGuid().ToString("N")[..8]); // 工作目录
        Directory.CreateDirectory(work);
        try
        {
            byte[] fake = PublishFake(Path.Combine(work, "fake")); // 假 cloudflared 的文件内容
            string sha = Convert.ToHexString(SHA256.HashData(fake)).ToLowerInvariant(); // 它的哈希
            using LocalFileServer server = new(fake); // 本机来源
            FullFlow(check, work, fake, sha, server);
            HashMismatchRefuses(check, work, server);
            EarlyExit(check, work, sha, server);
        }
        finally
        {
            TryDeleteDir(work);
        }
    }

    /// <summary>属性：从各种日志行里取地址——真实格式的地址一定取到，服务地址 api.trycloudflare.com 和别的域名绝不当隧道地址。</summary>
    /// <param name="check">登记一项检查。</param>
    private static void ParsePropertyHolds(Action<string, bool> check)
    {
        Random rnd = new(20261211); // 固定种子
        string alphabet = "abcdefghijklmnopqrstuvwxyz0123456789"; // 主机名字符
        string[] templates =
        [
            "{0}", "2026-12-11T10:00:00Z INF |  {0}  |", "INF +--------------------+ {0} trailing", "|  {0}                                    |",
        ]; // 行模板
        int bad = 0; // 违反次数
        for (int i = 0; i < 5000; i++)
        {
            string host = string.Join('-', Enumerable.Range(0, rnd.Next(2, 5)).Select(_ => new string(Enumerable.Range(0, rnd.Next(2, 9)).Select(_ => alphabet[rnd.Next(alphabet.Length)]).ToArray()))); // 随机主机名
            string url = $"https://{host}.trycloudflare.com"; // 地址
            string line = string.Format(templates[rnd.Next(templates.Length)], url); // 一行
            if (Cloudflared.ParseUrl(line) != url)
            {
                bad++;
            }

            string noise = $"Post \"https://api.trycloudflare.com/tunnel\": dial tcp {rnd.Next(256)}.1.1.1:443 https://{host}.example.com https://trycloudflare.com"; // 不该取的行
            if (Cloudflared.ParseUrl(noise) is not null)
            {
                bad++;
            }
        }

        check("取地址属性：5000 行里真地址全取到、服务地址和别的域名全不取", bad == 0);
        check("取地址：空行和 null 返回 null", Cloudflared.ParseUrl("") is null && Cloudflared.ParseUrl(null) is null);
        check("取地址：大写会规整成小写", Cloudflared.ParseUrl("https://Foo-Bar.TryCloudflare.com") == "https://foo-bar.trycloudflare.com");
    }

    /// <summary>测试来源只在开发模式且两个变量都合规时生效；正式模式永远是钉死的官方地址和哈希。</summary>
    /// <param name="check">登记一项检查。</param>
    private static void SourceOverrideIsDevOnly(Action<string, bool> check)
    {
        string hash = new('a', 64); // 合规哈希
        CloudflaredSource official = Cloudflared.ResolveSource(false, "http://127.0.0.1:8123/x.exe", hash); // 正式模式
        check("正式模式忽略环境变量，用钉死的来源", official.Url == Cloudflared.PinnedUrl && official.Sha256 == Cloudflared.PinnedSha256 && !official.AllowLoopback);
        CloudflaredSource dev = Cloudflared.ResolveSource(true, "http://127.0.0.1:8123/x.exe", hash.ToUpperInvariant()); // 开发模式
        check("开发模式合规变量生效（哈希规整成小写）", dev.Url == "http://127.0.0.1:8123/x.exe" && dev.Sha256 == hash && dev.AllowLoopback);
        bool allPinned = new (string? Url, string? Hash)[]
        {
            (null, hash), ("http://127.0.0.1:8123/x.exe", null), ("https://127.0.0.1:8123/x.exe", hash), ("http://evil.example:8123/x.exe", hash),
            ("http://127.0.0.1/x.exe", hash), ("http://u:p@127.0.0.1:8123/x.exe", hash), ("http://127.0.0.1:8123/x.exe", "abc"),
        }.All(c => Cloudflared.ResolveSource(true, c.Url, c.Hash).Url == Cloudflared.PinnedUrl); // 不合规一律回到官方
        check("开发模式下不合规的变量一律回到官方来源", allPinned);
        check("钉死的哈希是 64 位小写十六进制，地址是官方 windows-amd64 发布文件",
            Cloudflared.PinnedSha256.Length == 64 && Cloudflared.PinnedSha256.All(c => char.IsAsciiHexDigitLower(c))
            && Cloudflared.PinnedUrl.StartsWith("https://github.com/cloudflare/cloudflared/releases/download/", StringComparison.Ordinal)
            && Cloudflared.PinnedUrl.EndsWith("/cloudflared-windows-amd64.exe", StringComparison.Ordinal));
    }

    /// <summary>完整流程：下载（有进度）→ 校验 → 启动 → 拿到地址 → 重启换地址 → 停止。</summary>
    /// <param name="check">登记一项检查。</param>
    /// <param name="work">工作目录。</param>
    /// <param name="fake">假文件内容。</param>
    /// <param name="sha">假文件哈希。</param>
    /// <param name="server">本机来源。</param>
    private static void FullFlow(Action<string, bool> check, string work, byte[] fake, string sha, LocalFileServer server)
    {
        string data = Path.Combine(work, "flow"); // 数据目录
        using Cloudflared cf = new(data, new CloudflaredSource(server.Url, sha, true)); // 被测对象
        List<(string State, long Bytes, long Total)> seen = new(); // 过程中看到的状态
        cf.Start(8317);
        JsonObject status = WaitUntil(cf, s => s["state"]!.GetValue<string>() is "running" or "failed", seen); // 等到运行或失败
        check("流程：启动后进入运行中", status["state"]!.GetValue<string>() == "running");
        string first = status["url"]!.GetValue<string>(); // 第一个地址
        check("流程：拿到 trycloudflare.com 地址", first.Length > 0 && Cloudflared.ParseUrl(first) == first);
        check("流程：下载中看得到进度（已下 > 0 且 < 总数）", seen.Any(x => x.State == "downloading" && x.Bytes > 0 && x.Bytes < x.Total) && seen.All(x => x.Total == 0 || x.Total == fake.Length));
        check("流程：经过校验中状态", seen.Any(x => x.State == "verifying"));
        check("流程：进度只增不减", seen.Zip(seen.Skip(1), (a, b) => b.Bytes >= a.Bytes).All(ok => ok));
        check("流程：文件落盘且哈希一致，没有 .part 残留", File.Exists(cf.ExePath) && Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(cf.ExePath))).ToLowerInvariant() == sha && !File.Exists(cf.ExePath + ".part"));
        check("流程：进程真的在跑", RunningFrom(cf.ExePath) == 1);
        int generation = status["generation"]!.GetValue<int>(); // 第一代
        long downloads = server.Hits; // 下载次数

        string second = first; // 重启后的地址
        for (int attempt = 0; attempt < 4 && second == first; attempt++) // 随机撞车概率约 1/65536，多试几次排除
        {
            cf.Start(8317);
            status = WaitUntil(cf, s => s["state"]!.GetValue<string>() == "failed" || (s["state"]!.GetValue<string>() == "running" && s["generation"]!.GetValue<int>() > generation), null);
            second = status["url"]!.GetValue<string>();
            generation = status["generation"]!.GetValue<int>();
        }

        check("重启：换了新地址，仍只有一个进程", second != first && Cloudflared.ParseUrl(second) == second && RunningFrom(cf.ExePath) == 1);
        check("重启：不重复下载（文件已校验过）", server.Hits == downloads);

        JsonObject stopped = cf.Stop(); // 停止后的状态
        Thread.Sleep(300);
        check("停止：状态回到 idle、地址清空、进程没了", stopped["state"]!.GetValue<string>() == "idle" && stopped["url"]!.GetValue<string>() == "" && RunningFrom(cf.ExePath) == 0);
    }

    /// <summary>哈希不对：不运行、删文件、报校验失败。</summary>
    /// <param name="check">登记一项检查。</param>
    /// <param name="work">工作目录。</param>
    /// <param name="server">本机来源。</param>
    private static void HashMismatchRefuses(Action<string, bool> check, string work, LocalFileServer server)
    {
        string data = Path.Combine(work, "bad"); // 数据目录
        using Cloudflared cf = new(data, new CloudflaredSource(server.Url, new string('0', 64), true)); // 期望哈希故意不对
        cf.Start(8317);
        JsonObject status = WaitUntil(cf, s => s["state"]!.GetValue<string>() is "running" or "failed", null);
        check("哈希不对：状态失败并说明校验失败", status["state"]!.GetValue<string>() == "failed" && status["error"]!.GetValue<string>().Contains("校验失败", StringComparison.Ordinal));
        check("哈希不对：文件和 .part 都已删除", !File.Exists(cf.ExePath) && !File.Exists(cf.ExePath + ".part"));
        check("哈希不对：没有运行任何进程，也没有地址", RunningFrom(cf.ExePath) == 0 && status["url"]!.GetValue<string>() == "");

        // 磁盘上已有的文件被换成别的东西：哈希对不上就删掉重新取；来源也连不上时，绝不运行它
        string planted = Path.Combine(work, "planted"); // 数据目录
        Directory.CreateDirectory(Path.Combine(planted, "cloudflared"));
        string exe = Path.Combine(planted, "cloudflared", "cloudflared.exe"); // 被换掉的文件
        File.WriteAllBytes(exe, "not cloudflared"u8.ToArray());
        using Cloudflared cf2 = new(planted, new CloudflaredSource("http://127.0.0.1:1/never.exe", new string('1', 64), true)); // 来源连不上
        cf2.Start(8317);
        status = WaitUntil(cf2, s => s["state"]!.GetValue<string>() is "running" or "failed", null);
        check("被换掉的文件：不运行、已删除", status["state"]!.GetValue<string>() == "failed" && !File.Exists(exe) && RunningFrom(exe) == 0);
    }

    /// <summary>进程没给地址就退出：状态失败并带退出码。</summary>
    /// <param name="check">登记一项检查。</param>
    /// <param name="work">工作目录。</param>
    /// <param name="sha">假文件哈希。</param>
    /// <param name="server">本机来源。</param>
    private static void EarlyExit(Action<string, bool> check, string work, string sha, LocalFileServer server)
    {
        Environment.SetEnvironmentVariable("FAKE_CLOUDFLARED_EXIT", "7");
        try
        {
            using Cloudflared cf = new(Path.Combine(work, "exit"), new CloudflaredSource(server.Url, sha, true)); // 被测对象
            cf.Start(8317);
            JsonObject status = WaitUntil(cf, s => s["state"]!.GetValue<string>() is "running" or "failed", null);
            check("进程先退出：状态失败、带退出码、没有地址", status["state"]!.GetValue<string>() == "failed" && status["error"]!.GetValue<string>().Contains('7') && status["url"]!.GetValue<string>() == "");
        }
        finally
        {
            Environment.SetEnvironmentVariable("FAKE_CLOUDFLARED_EXIT", null);
        }
    }

    /// <summary>用 WaitChange 等到满足条件（最多 60 秒）；每次变化都记下进度。</summary>
    /// <param name="cf">被测对象。</param>
    /// <param name="done">结束条件。</param>
    /// <param name="seen">过程记录；可空。</param>
    /// <returns>满足条件时的状态。</returns>
    private static JsonObject WaitUntil(Cloudflared cf, Func<JsonObject, bool> done, List<(string State, long Bytes, long Total)>? seen)
    {
        long since = -1; // 上次序号
        DateTime limit = DateTime.UtcNow.AddSeconds(60); // 截止
        while (true)
        {
            JsonObject s = cf.WaitChange(since, TimeSpan.FromSeconds(5)); // 当前状态
            since = s["seq"]!.GetValue<long>();
            seen?.Add((s["state"]!.GetValue<string>(), s["bytes"]!.GetValue<long>(), s["total"]!.GetValue<long>()));
            if (done(s) || DateTime.UtcNow > limit)
            {
                return s;
            }
        }
    }

    /// <summary>正在运行、路径等于给定文件的进程个数。</summary>
    /// <param name="exe">文件路径。</param>
    /// <returns>个数。</returns>
    private static int RunningFrom(string exe)
    {
        int count = 0; // 个数
        foreach (Process p in Process.GetProcessesByName("cloudflared"))
        {
            using (p)
            {
                try
                {
                    if (!p.HasExited && string.Equals(p.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase))
                    {
                        count++;
                    }
                }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // 读不到：不是我们的
                }
            }
        }

        return count;
    }

    /// <summary>把假 cloudflared 发布成单文件，读出内容。</summary>
    /// <param name="outDir">输出目录。</param>
    /// <returns>exe 内容。</returns>
    private static byte[] PublishFake(string outDir)
    {
        string root = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar); // 从输出目录往上找仓库根
        while (!Directory.Exists(Path.Combine(root, "tests", "FakeCloudflared")))
        {
            root = Path.GetDirectoryName(root) ?? throw new DirectoryNotFoundException("找不到 tests/FakeCloudflared");
        }

        string host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet"; // dotnet 命令
        ProcessStartInfo info = new(host) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string arg in new[] { "publish", Path.Combine(root, "tests", "FakeCloudflared", "FakeCloudflared.csproj"), "-c", "Release", "-o", outDir, "-nologo", "-v", "q" })
        {
            info.ArgumentList.Add(arg);
        }

        using Process publish = Process.Start(info)!; // 发布进程
        Task<string> error = publish.StandardError.ReadToEndAsync(); // 错误输出
        string output = publish.StandardOutput.ReadToEnd() + error.GetAwaiter().GetResult(); // 输出
        publish.WaitForExit();
        if (publish.ExitCode != 0)
        {
            throw new InvalidOperationException("发布假 cloudflared 失败：" + output);
        }

        return File.ReadAllBytes(Path.Combine(outDir, "cloudflared.exe"));
    }

    /// <summary>删目录，失败忽略。</summary>
    /// <param name="dir">目录。</param>
    private static void TryDeleteDir(string dir)
    {
        try
        {
            Directory.Delete(dir, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 临时目录，留着无妨
        }
    }

    /// <summary>本机 HTTP 来源：把一个文件分小块慢慢发出去（让进度看得见），并统计被下载的次数。</summary>
    private sealed class LocalFileServer : IDisposable
    {
        private readonly HttpListener listener = new(); // 监听器
        private readonly byte[] content; // 要发的文件
        private long hits; // 下载次数

        /// <summary>开始监听一个空闲端口。</summary>
        /// <param name="content">要发的文件。</param>
        public LocalFileServer(byte[] content)
        {
            this.content = content;
            TcpListener probe = new(IPAddress.Loopback, 0); // 挑空闲端口
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port; // 端口
            probe.Stop();
            Url = $"http://127.0.0.1:{port}/cloudflared-windows-amd64.exe";
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Start();
            _ = Task.Run(Loop);
        }

        /// <summary>文件地址。</summary>
        public string Url { get; }

        /// <summary>被下载的次数。</summary>
        public long Hits => Interlocked.Read(ref hits);

        /// <summary>停止监听。</summary>
        public void Dispose() => listener.Close();

        /// <summary>接受请求。</summary>
        /// <returns>任务。</returns>
        private async Task Loop()
        {
            while (listener.IsListening)
            {
                HttpListenerContext context; // 请求
                try
                {
                    context = await listener.GetContextAsync();
                }
                catch (Exception e) when (e is HttpListenerException or ObjectDisposedException)
                {
                    return;
                }

                _ = Task.Run(() => Serve(context));
            }
        }

        /// <summary>发文件：每块 8KB，块间隔 15ms。</summary>
        /// <param name="context">请求。</param>
        private void Serve(HttpListenerContext context)
        {
            try
            {
                Interlocked.Increment(ref hits);
                context.Response.ContentLength64 = content.Length;
                for (int offset = 0; offset < content.Length; offset += 8192)
                {
                    int count = Math.Min(8192, content.Length - offset); // 本块大小
                    context.Response.OutputStream.Write(content, offset, count);
                    context.Response.OutputStream.Flush();
                    Thread.Sleep(15);
                }
            }
            catch (Exception e) when (e is HttpListenerException or IOException or ObjectDisposedException)
            {
                // 对方断开
            }
            finally
            {
                context.Response.Close();
            }
        }
    }
}
