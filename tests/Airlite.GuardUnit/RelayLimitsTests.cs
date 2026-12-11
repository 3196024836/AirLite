using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

using Airlite.Guard;

namespace Airlite.GuardUnit;

/// <summary>
/// 反代前门的资源与暴露面：监听地址（Tailscale 不听全部网卡）、连接数上限、空闲超时、停用 key 立刻掐断它正在跑的流式请求。
/// </summary>
internal static class RelayLimitsTests
{
    /// <summary>跑全部检查。</summary>
    /// <param name="check">登记一项检查。</param>
    public static void Run(Action<string, bool> check)
    {
        BindPolicy(check);
        TailscaleNotOnLan(check);
        ConnectionCap(check);
        IdleTimeout(check);
        RevokeKillsStreams(check);
    }

    /// <summary>属性：任何方式、任何“Tailscale 地址”，只有域名方式会听全部网卡；Tailscale 只听回环 + 100.64/10；第一个恒为回环或 Any。</summary>
    /// <param name="check">登记一项检查。</param>
    private static void BindPolicy(Action<string, bool> check)
    {
        Random random = new(20261211); // 固定种子
        int bad = 0; // 反例数
        string example = ""; // 第一个反例
        for (int i = 0; i < 5000; i++)
        {
            string access = RelayAccess.All[random.Next(RelayAccess.All.Length)]; // 随机方式
            IPAddress? ts = random.Next(4) switch
            {
                0 => null,
                1 => new IPAddress([100, (byte)random.Next(64, 128), (byte)random.Next(256), (byte)random.Next(256)]),
                2 => new IPAddress([(byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256)]),
                _ => IPAddress.Any,
            }; // 随机“Tailscale 地址”（含不合法的）
            IReadOnlyList<IPAddress> binds = RelayAccess.BindAddresses(access, ts); // 结果
            bool ok = access == RelayAccess.Domain
                ? binds.SequenceEqual([IPAddress.Any])
                : binds.Count > 0 && binds[0].Equals(IPAddress.Loopback)
                  && binds.All(b => !b.Equals(IPAddress.Any) && !b.Equals(IPAddress.IPv6Any))
                  && binds.Skip(1).All(b => access == RelayAccess.Tailscale && RelayHost.IsTailscaleAddress(b)); // 期望
            if (!ok)
            {
                bad++;
                example = example.Length > 0 ? example : $"{access}/{ts} → {string.Join(",", binds)}";
            }
        }

        check($"监听地址：5000 组随机方式 × 地址，只有域名方式听全部网卡，Tailscale 只听回环 + 100.64/10（反例 {bad} 个 {example}）", bad == 0);
        check("监听地址：Tailscale 在线时听回环 + Tailscale 地址", RelayAccess.BindAddresses(RelayAccess.Tailscale, IPAddress.Parse("100.101.102.103")).SequenceEqual([IPAddress.Loopback, IPAddress.Parse("100.101.102.103")]));
    }

    /// <summary>真监听：Tailscale 方式下，从本机局域网地址连不上前门（旧代码听 0.0.0.0，能连上）。</summary>
    /// <param name="check">登记一项检查。</param>
    private static void TailscaleNotOnLan(Action<string, bool> check)
    {
        IPAddress? lan = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses.Select(a => a.Address))
            .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a) && !RelayHost.IsTailscaleAddress(a)); // 本机非回环 IPv4
        if (lan is null)
        {
            check("监听地址：本机没有局域网 IPv4，跳过真连接检查", true);
            return;
        }

        RelayKeyStore store = new(""); // key 库
        using RelayFront tailscale = new(RelayAccess.BindAddresses(RelayAccess.Tailscale, null), 0, () => 1, () => RelayAccess.Tailscale, store, () => "internal", FrontLimits.Default); // Tailscale 方式（Tailscale 没在线）
        using RelayFront domain = new(RelayAccess.BindAddresses(RelayAccess.Domain, null), 0, () => 1, () => RelayAccess.Domain, store, () => "internal", FrontLimits.Default); // 域名方式（对照）
        check($"监听地址：Tailscale 方式从局域网地址 {Mask(lan)} 连不上，回环能连", !CanConnect(lan, tailscale.Port) && CanConnect(IPAddress.Loopback, tailscale.Port));
        check("监听地址：域名方式从局域网地址能连（对照组）", CanConnect(lan, domain.Port));
    }

    /// <summary>连接数上限：没读完头的连接超过上限立刻 503；随机开关连接后计数回到 0（守恒）。</summary>
    /// <param name="check">登记一项检查。</param>
    private static void ConnectionCap(Action<string, bool> check)
    {
        using FakeUpstream upstream = new(FakeUpstream.Mode.Ok); // 假 CPA
        RelayKeyStore store = new(""); // key 库
        string plain = store.Create("上限").Plain; // key
        using RelayFront front = new([IPAddress.Loopback], 0, () => upstream.Port, () => RelayAccess.Local, store, () => "internal", new FrontLimits(4, 2, TimeSpan.FromSeconds(30))); // 小上限
        List<TcpClient> hogs = []; // 只连不发的连接
        for (int i = 0; i < 2; i++)
        {
            TcpClient hog = new(); // 占位连接
            hog.Connect(IPAddress.Loopback, front.Port);
            hogs.Add(hog);
        }

        WaitUntil(() => front.Active == 2, 3000);
        int third = Status(front.Port, plain); // 第 3 条（读头中已满）
        check($"连接上限：读头中的连接满了，新连接立刻 503（实得 {third}）", third == 503);
        foreach (TcpClient hog in hogs)
        {
            hog.Dispose();
        }

        WaitUntil(() => front.Active == 0, 3000);
        int after = Status(front.Port, plain); // 释放后
        check($"连接上限：占位连接断开后恢复正常（实得 {after}）", after == 200);

        Random random = new(7); // 随机开关
        List<Task> tasks = []; // 并发请求
        for (int i = 0; i < 60; i++)
        {
            int kind = random.Next(3); // 0 正常 1 只连不发 2 乱发
            tasks.Add(Task.Run(() =>
            {
                try
                {
                    if (kind == 0)
                    {
                        Status(front.Port, plain);
                    }
                    else
                    {
                        using TcpClient c = new(); // 连接
                        c.Connect(IPAddress.Loopback, front.Port);
                        if (kind == 2)
                        {
                            c.GetStream().Write("garbage\r\n\r\n"u8);
                        }

                        Thread.Sleep(50);
                    }
                }
                catch (Exception error) when (error is IOException or SocketException)
                {
                    // 被 503 关掉也算正常
                }
            }));
        }

        Task.WaitAll([.. tasks], 20000);
        bool drained = WaitUntil(() => front.Active == 0, 5000); // 计数回 0
        check($"连接上限：60 条随机连接（正常/只连/乱发）结束后连接计数回到 0（实得 {front.Active}）", drained);
    }

    /// <summary>空闲超时：上游发一段就卡住，前门在空闲时长后断开客户端（旧代码一直挂着）。</summary>
    /// <param name="check">登记一项检查。</param>
    private static void IdleTimeout(Action<string, bool> check)
    {
        using FakeUpstream upstream = new(FakeUpstream.Mode.Stall); // 发一段就卡住的假 CPA
        RelayKeyStore store = new(""); // key 库
        string plain = store.Create("空闲").Plain; // key
        using RelayFront front = new([IPAddress.Loopback], 0, () => upstream.Port, () => RelayAccess.Local, store, () => "internal", new FrontLimits(8, 8, TimeSpan.FromSeconds(1))); // 1 秒空闲
        using TcpClient client = Open(front.Port, plain); // 流式请求
        bool gotFirst = ReadSome(client, 3000) > 0; // 先收到一段
        System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew(); // 计时
        bool closed = WaitClosed(client, 6000); // 等被断开
        check($"空闲超时：上游卡住后 {watch.ElapsedMilliseconds} ms 被断开（上限 1 秒空闲，允许到 6 秒）", gotFirst && closed);
        WaitUntil(() => front.Active == 0, 3000);
        check("空闲超时：断开后连接计数回到 0", front.Active == 0);
    }

    /// <summary>停用或删除 key：它正在跑的流式请求 2 秒内被掐断，别的 key 的流不受影响。</summary>
    /// <param name="check">登记一项检查。</param>
    private static void RevokeKillsStreams(Action<string, bool> check)
    {
        using FakeUpstream upstream = new(FakeUpstream.Mode.Stream); // 一直流式吐数据的假 CPA
        RelayKeyStore store = new(""); // key 库
        (RelayKey a, string aPlain) = store.Create("甲"); // 要停用的
        (RelayKey b, string bPlain) = store.Create("乙"); // 不动的
        (RelayKey c, string cPlain) = store.Create("丙"); // 要删除的
        using RelayFront front = new([IPAddress.Loopback], 0, () => upstream.Port, () => RelayAccess.Local, store, () => "internal", FrontLimits.Default);
        using TcpClient streamA = Open(front.Port, aPlain); // 甲的流
        using TcpClient streamB = Open(front.Port, bPlain); // 乙的流
        using TcpClient streamC = Open(front.Port, cPlain); // 丙的流
        bool flowing = ReadSome(streamA, 3000) > 0 && ReadSome(streamB, 3000) > 0 && ReadSome(streamC, 3000) > 0; // 三条都在流
        store.SetDisabled(a.Id, true);
        bool aClosed = WaitClosed(streamA, 2000); // 甲被掐
        bool bAlive = ReadSome(streamB, 2000) > 0; // 乙还在流
        store.Delete(c.Id);
        bool cClosed = WaitClosed(streamC, 2000); // 丙被掐
        bool bStill = ReadSome(streamB, 2000) > 0; // 乙仍在流
        check("停用 key：三条流式请求先都在跑", flowing);
        check("停用 key：被停用的那把 2 秒内断开流式请求", aClosed);
        check("删除 key：被删的那把 2 秒内断开流式请求", cClosed);
        check("停用 / 删除 key：别的 key 的流不受影响", bAlive && bStill);
        check("停用 key：之后用它发新请求 403", Status(front.Port, aPlain) == 403);
    }

    /// <summary>打码地址（日志里不留完整内网 IP）。</summary>
    /// <param name="ip">地址。</param>
    /// <returns>只留前两段。</returns>
    private static string Mask(IPAddress ip) => string.Join('.', ip.ToString().Split('.').Take(2)) + ".x.x";

    /// <summary>能不能连上。</summary>
    /// <param name="ip">地址。</param>
    /// <param name="port">端口。</param>
    /// <returns>是否连上。</returns>
    private static bool CanConnect(IPAddress ip, int port)
    {
        using TcpClient client = new(); // 连接
        try
        {
            return client.ConnectAsync(ip, port).Wait(2000) && client.Connected;
        }
        catch (AggregateException)
        {
            return false;
        }
    }

    /// <summary>发一个带 key 的请求，回状态码。</summary>
    /// <param name="port">前门端口。</param>
    /// <param name="key">key。</param>
    /// <returns>状态码；没回复为 0。</returns>
    private static int Status(int port, string key)
    {
        using TcpClient client = new(); // 连接
        client.ReceiveTimeout = 5000;
        client.Connect(IPAddress.Loopback, port);
        NetworkStream stream = client.GetStream(); // 流
        stream.Write(Encoding.ASCII.GetBytes($"GET /v1/models HTTP/1.1\r\nHost: x\r\nx-api-key: {key}\r\n\r\n"));
        byte[] buffer = new byte[64]; // 缓冲
        int got = 0; // 读到
        try
        {
            got = stream.Read(buffer);
        }
        catch (IOException)
        {
        }

        string text = Encoding.ASCII.GetString(buffer, 0, got); // 回复开头
        return text.StartsWith("HTTP/1.1 ", StringComparison.Ordinal) && text.Length >= 12 ? int.Parse(text[9..12]) : 0;
    }

    /// <summary>开一个带 key 的请求连接（不读回复）。</summary>
    /// <param name="port">前门端口。</param>
    /// <param name="key">key。</param>
    /// <returns>连接。</returns>
    private static TcpClient Open(int port, string key)
    {
        TcpClient client = new(); // 连接
        client.Connect(IPAddress.Loopback, port);
        client.GetStream().Write(Encoding.ASCII.GetBytes($"POST /v1/messages HTTP/1.1\r\nHost: x\r\nx-api-key: {key}\r\nContent-Length: 2\r\n\r\n{{}}"));
        return client;
    }

    /// <summary>在时限内读一点数据。</summary>
    /// <param name="client">连接。</param>
    /// <param name="ms">时限。</param>
    /// <returns>读到的字节数（超时或断开为 0）。</returns>
    private static int ReadSome(TcpClient client, int ms)
    {
        client.ReceiveTimeout = ms;
        try
        {
            return client.GetStream().Read(new byte[4096]);
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException)
        {
            return 0;
        }
    }

    /// <summary>等对端关掉连接（读到 0 或被重置）；期间读到的数据丢弃。</summary>
    /// <param name="client">连接。</param>
    /// <param name="ms">时限。</param>
    /// <returns>时限内被关返回 true。</returns>
    private static bool WaitClosed(TcpClient client, int ms)
    {
        DateTime until = DateTime.UtcNow.AddMilliseconds(ms); // 截止
        byte[] buffer = new byte[4096]; // 缓冲
        while (DateTime.UtcNow < until)
        {
            client.ReceiveTimeout = Math.Max(1, (int)(until - DateTime.UtcNow).TotalMilliseconds);
            try
            {
                if (client.GetStream().Read(buffer) == 0)
                {
                    return true;
                }
            }
            catch (IOException error) when (error.InnerException is SocketException { SocketErrorCode: SocketError.TimedOut })
            {
                return false;
            }
            catch (IOException)
            {
                return true; // 被重置也算断开
            }
        }

        return false;
    }

    /// <summary>等条件成立（每 20ms 看一次，只用于测试）。</summary>
    /// <param name="condition">条件。</param>
    /// <param name="ms">时限。</param>
    /// <returns>是否成立。</returns>
    private static bool WaitUntil(Func<bool> condition, int ms)
    {
        DateTime until = DateTime.UtcNow.AddMilliseconds(ms); // 截止
        while (!condition() && DateTime.UtcNow < until)
        {
            Thread.Sleep(20);
        }

        return condition();
    }

    /// <summary>假 CPA：Ok 回 200；Stall 回头和一段后卡住；Stream 每 100ms 吐一段直到连接断。</summary>
    private sealed class FakeUpstream : IDisposable
    {
        /// <summary>行为。</summary>
        public enum Mode
        {
            Ok,
            Stall,
            Stream,
        }

        private readonly TcpListener listener = new(IPAddress.Loopback, 0); // 监听
        private readonly CancellationTokenSource stop = new(); // 停止
        private readonly Mode mode; // 行为

        /// <summary>开始监听。</summary>
        /// <param name="mode">行为。</param>
        public FakeUpstream(Mode mode)
        {
            this.mode = mode;
            listener.Start();
            _ = Task.Run(Loop);
        }

        /// <summary>端口。</summary>
        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

        /// <summary>停止。</summary>
        public void Dispose()
        {
            stop.Cancel();
            listener.Stop();
        }

        /// <summary>接连接。</summary>
        private async Task Loop()
        {
            while (!stop.IsCancellationRequested)
            {
                TcpClient client; // 新连接
                try
                {
                    client = await listener.AcceptTcpClientAsync(stop.Token);
                }
                catch (Exception)
                {
                    return;
                }

                _ = Task.Run(() => Serve(client));
            }
        }

        /// <summary>服务一条连接。</summary>
        /// <param name="client">连接。</param>
        private async Task Serve(TcpClient client)
        {
            using (client)
            {
                try
                {
                    NetworkStream stream = client.GetStream(); // 流
                    _ = await stream.ReadAsync(new byte[8192], stop.Token); // 读掉请求头（只要有一点就行，读多少不重要）
                    if (mode == Mode.Ok)
                    {
                        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"u8.ToArray(), stop.Token);
                        return;
                    }

                    await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\nevent: ping\n\n"u8.ToArray(), stop.Token);
                    while (!stop.IsCancellationRequested)
                    {
                        await Task.Delay(100, stop.Token);
                        if (mode == Mode.Stream)
                        {
                            await stream.WriteAsync("data: {}\n\n"u8.ToArray(), stop.Token);
                        }
                    }
                }
                catch (Exception)
                {
                    // 前门断了
                }
            }
        }
    }
}
