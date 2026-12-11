using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace Airlite.Guard;

/// <summary>
/// 反代前门：Guard 自己监听对外端口，按 <see cref="RelayGate"/> 验 key、认外网，通过的才转给 CPA（CPA 只听内部回环端口）。
/// 转发时把认证头换成 CPA 的内部 key，并强制 Connection: close（一连接一请求，统计才准）。
/// 拒绝的回复带 x-airlite-gate 头，连通性检测靠它认出“到的是 AirLite 的前门”。
/// 资源上限：总连接数、还没读完请求头的连接数都有上限，转发中两头都没数据超过空闲时长就断；
/// 某把 key 被停用或删除时，用它正在跑的连接（包括流式回复）立刻掐断。
/// </summary>
internal sealed class RelayFront : IDisposable
{
    public const string MarkerHeader = "x-airlite-gate"; // 前门标记头
    private const int MaxHead = 64 * 1024; // 请求头上限
    private static readonly TimeSpan HeadTimeout = TimeSpan.FromSeconds(15); // 读请求头最长时间

    private readonly List<TcpListener> listeners = []; // 监听（第一个恒为回环）
    private readonly FrontLimits limits; // 资源上限
    private readonly ConcurrentDictionary<long, (string KeyId, CancellationTokenSource Cts)> live = new(); // 已放行、正在转发的连接
    private readonly Func<int> upstreamPort; // CPA 内部端口
    private readonly Func<string> access; // 当前访问方式
    private readonly RelayKeyStore store; // key 库
    private readonly Func<string> internalKey; // 转给 CPA 用的内部 key
    private readonly CancellationTokenSource stop = new(); // 停止
    private long rejected; // 被拒请求数
    private long nextConnection; // 连接流水号
    private int active; // 当前连接数（含还在读头的）
    private int pending; // 还没读完请求头的连接数

    /// <summary>创建并开始监听（单地址、默认上限）。</summary>
    /// <param name="bind">绑定地址。</param>
    /// <param name="port">端口（0 = 系统分配，测试用）。</param>
    /// <param name="upstreamPort">CPA 内部端口。</param>
    /// <param name="access">当前访问方式。</param>
    /// <param name="store">key 库。</param>
    /// <param name="internalKey">转给 CPA 用的内部 key。</param>
    public RelayFront(IPAddress bind, int port, Func<int> upstreamPort, Func<string> access, RelayKeyStore store, Func<string> internalKey)
        : this([bind], port, upstreamPort, access, store, internalKey, FrontLimits.Default)
    {
    }

    /// <summary>创建并开始监听。</summary>
    /// <param name="binds">绑定地址（见 <see cref="RelayAccess.BindAddresses"/>；第一个必须能绑上，其余绑不上只记日志）。</param>
    /// <param name="port">端口（0 = 系统分配，测试用；多个地址共用第一个绑上的端口）。</param>
    /// <param name="upstreamPort">CPA 内部端口。</param>
    /// <param name="access">当前访问方式。</param>
    /// <param name="store">key 库。</param>
    /// <param name="internalKey">转给 CPA 用的内部 key。</param>
    /// <param name="limits">资源上限。</param>
    public RelayFront(IReadOnlyList<IPAddress> binds, int port, Func<int> upstreamPort, Func<string> access, RelayKeyStore store, Func<string> internalKey, FrontLimits limits)
    {
        this.upstreamPort = upstreamPort;
        this.access = access;
        this.store = store;
        this.internalKey = internalKey;
        this.limits = limits;
        foreach (IPAddress bind in binds)
        {
            TcpListener listener = new(bind, listeners.Count == 0 ? port : Port); // 这个地址的监听
            try
            {
                listener.Start(128);
            }
            catch (SocketException error) when (listeners.Count > 0)
            {
                Log.Write($"反代前门：{bind} 绑不上（{error.SocketErrorCode}），只听其余地址");
                continue;
            }

            listeners.Add(listener);
        }

        store.Revoked += KillKey;
        foreach (TcpListener listener in listeners)
        {
            _ = Task.Run(() => AcceptLoop(listener));
        }
    }

    /// <summary>实际监听端口。</summary>
    public int Port => ((IPEndPoint)listeners[0].LocalEndpoint).Port;

    /// <summary>实际监听的地址（给同步线程比对“形状”、给测试看）。</summary>
    public IReadOnlyList<IPAddress> BoundAddresses => listeners.Select(l => ((IPEndPoint)l.LocalEndpoint).Address).ToList();

    /// <summary>当前连接数（含还在读头的）。</summary>
    public int Active => Volatile.Read(ref active);

    /// <summary>被拒请求数。</summary>
    public long Rejected => Interlocked.Read(ref rejected);

    /// <summary>停止监听。</summary>
    public void Dispose()
    {
        store.Revoked -= KillKey;
        stop.Cancel();
        foreach (TcpListener listener in listeners)
        {
            listener.Stop();
        }

        store.Flush();
    }

    /// <summary>掐断某把 key 正在跑的全部连接（key 被停用或删除时由 key 库触发）。</summary>
    /// <param name="keyId">key 编号。</param>
    private void KillKey(string keyId)
    {
        int killed = 0; // 掐断的连接数
        foreach ((string KeyId, CancellationTokenSource Cts) entry in live.Values)
        {
            if (entry.KeyId != keyId)
            {
                continue;
            }

            try
            {
                entry.Cts.Cancel();
                killed++;
            }
            catch (ObjectDisposedException)
            {
                // 连接刚好结束
            }
        }

        if (killed > 0)
        {
            Log.Write($"反代前门：key {keyId} 已停用，掐断 {killed} 条正在跑的连接");
        }
    }

    /// <summary>接连接。</summary>
    /// <param name="listener">哪个监听。</param>
    private async Task AcceptLoop(TcpListener listener)
    {
        while (!stop.IsCancellationRequested)
        {
            TcpClient client; // 新连接
            try
            {
                client = await listener.AcceptTcpClientAsync(stop.Token);
            }
            catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (SocketException error)
            {
                // 单次接连接失败（如握手时被重置）不能让前门停摆：记日志，稍等再接
                Log.Write($"反代前门：接连接出错（{error.SocketErrorCode}），继续监听");
                try
                {
                    await Task.Delay(100, stop.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                continue;
            }

            client.NoDelay = true;
            int nowActive = Interlocked.Increment(ref active); // 算上这条的连接数
            int nowPending = Interlocked.Increment(ref pending); // 算上这条的读头中连接数
            if (nowActive > limits.MaxConnections || nowPending > limits.MaxPending)
            {
                // 超上限：立刻回 503 关掉，不占槽位
                Interlocked.Decrement(ref active);
                Interlocked.Decrement(ref pending);

                Interlocked.Increment(ref rejected);
                _ = Task.Run(() => RejectBusy(client));
                continue;
            }

            _ = Task.Run(() => Handle(client));
        }
    }

    /// <summary>超上限：回 503 并关连接（最多等 2 秒）。</summary>
    /// <param name="client">连接。</param>
    private static async Task RejectBusy(TcpClient client)
    {
        using (client)
        {
            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes(new JsonObject { ["error"] = new JsonObject { ["type"] = "airlite_gate", ["message"] = "反代连接数已满，请稍后再试" } }.ToJsonString()); // 体字节
                string head = $"HTTP/1.1 503 Service Unavailable\r\nContent-Type: application/json; charset=utf-8\r\n{MarkerHeader}: 1\r\nRetry-After: 1\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n"; // 回复头
                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(2)); // 写超时
                NetworkStream stream = client.GetStream(); // 流
                await stream.WriteAsync(Encoding.ASCII.GetBytes(head), cts.Token);
                await stream.WriteAsync(bytes, cts.Token);
            }
            catch (Exception error) when (error is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                // 对端已走，不管
            }
        }
    }

    /// <summary>处理一条连接。</summary>
    /// <param name="client">连接。</param>
    private async Task Handle(TcpClient client)
    {
        long id = Interlocked.Increment(ref nextConnection); // 连接流水号
        bool headDone = false; // pending 计数是否已退
        using CancellationTokenSource connection = CancellationTokenSource.CreateLinkedTokenSource(stop.Token); // 这条连接的生命（key 停用时取消）
        using (client)
        {
            try
            {
                NetworkStream stream = client.GetStream(); // 客户端流
                (byte[] Head, byte[] Extra)? read; // 请求头和多读的正文
                using (CancellationTokenSource headCts = CancellationTokenSource.CreateLinkedTokenSource(stop.Token)) // 读头超时
                {
                    headCts.CancelAfter(HeadTimeout);
                    read = await ReadHead(stream, headCts.Token);
                }

                Interlocked.Decrement(ref pending);
                headDone = true;
                if (read is null)
                {
                    return;
                }

                string[] lines = Encoding.Latin1.GetString(read.Value.Head).Split("\r\n"); // 头部行
                string? malformed = CheckHead(lines, out long? contentLength); // 请求头不合规的原因
                if (malformed is not null)
                {
                    Interlocked.Increment(ref rejected);
                    await RejectBadRequest(stream, malformed);
                    return;
                }

                Dictionary<string, string> headers = new(StringComparer.Ordinal); // 请求头（名字小写）
                foreach (string line in lines.Skip(1))
                {
                    int colon = line.IndexOf(':'); // 冒号
                    if (colon > 0)
                    {
                        headers[line[..colon].Trim().ToLowerInvariant()] = line[(colon + 1)..].Trim();
                    }
                }

                GateDecision decision = RelayGate.Decide((client.Client.RemoteEndPoint as IPEndPoint)?.Address, headers, access(), store); // 判定
                if (!decision.Allowed)
                {
                    Interlocked.Increment(ref rejected);
                    await Reject(stream, decision);
                    return;
                }

                live[id] = (decision.KeyId!, connection);
                if (!store.IsUsable(decision.KeyId!))
                {
                    return; // 判定和登记之间 key 刚被停用：不转发
                }

                store.Record(decision.KeyId!, decision.External);
                await Forward(stream, lines, read.Value.Extra, contentLength, connection.Token);
            }
            catch (Exception error) when (error is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                // 对端断开、超时、key 被停用：这条连接作废即可
            }
            finally
            {
                live.TryRemove(id, out _);
                if (!headDone)
                {
                    Interlocked.Decrement(ref pending);
                }

                Interlocked.Decrement(ref active);
            }
        }
    }

    /// <summary>读到空行为止。</summary>
    /// <param name="stream">客户端流。</param>
    /// <param name="token">取消。</param>
    /// <returns>(头字节不含空行, 多读到的正文)；超限或对端关了返回 null。</returns>
    private static async Task<(byte[] Head, byte[] Extra)?> ReadHead(NetworkStream stream, CancellationToken token)
    {
        byte[] buffer = new byte[MaxHead]; // 缓冲
        int total = 0; // 已读
        byte[] marker = "\r\n\r\n"u8.ToArray(); // 头结束
        while (total < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), token); // 本次读到
            if (n == 0)
            {
                return null;
            }

            int from = Math.Max(0, total - 3); // 从哪开始找（防结束符被切开）
            total += n;
            int at = buffer.AsSpan(from, total - from).IndexOf(marker); // 结束符位置
            if (at >= 0)
            {
                int end = from + at; // 头结束下标
                return (buffer[..end], buffer[(end + 4)..total]);
            }
        }

        return null;
    }

    /// <summary>
    /// 检查请求头是否会被前门和 CPA 解析成不同的东西（请求走私）：裸 CR/LF、NUL、折行、重复或冲突的长度头、网址里带 key。
    /// </summary>
    /// <param name="lines">请求行 + 头部行（已按 CRLF 切开）。</param>
    /// <param name="contentLength">解析出的 Content-Length；没有为 null。</param>
    /// <returns>不合规的原因；合规返回 null。</returns>
    private static string? CheckHead(string[] lines, out long? contentLength)
    {
        contentLength = null;
        int lengthCount = 0; // Content-Length 出现次数
        bool chunked = false; // 有 Transfer-Encoding
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i]; // 这一行
            if (line.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0)
            {
                return "请求头含裸 CR/LF 或 NUL";
            }

            if (i == 0)
            {
                continue;
            }

            if (line.Length > 0 && (line[0] == ' ' || line[0] == '\t'))
            {
                return "请求头不许折行";
            }

            string name = line.Split(':', 2)[0].Trim().ToLowerInvariant(); // 头名
            if (name == "transfer-encoding")
            {
                chunked = true;
            }
            else if (name == "content-length")
            {
                lengthCount++;
                string value = line[(line.IndexOf(':') + 1)..].Trim(); // 长度值
                if (!long.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long parsed))
                {
                    return "Content-Length 不是合法数字";
                }

                if (lengthCount > 1)
                {
                    return "Content-Length 重复";
                }

                contentLength = parsed;
            }
        }

        if (chunked && lengthCount > 0)
        {
            return "Transfer-Encoding 与 Content-Length 不能同时出现";
        }

        string[] requestLine = lines[0].Split(' '); // 请求行：方法 目标 版本
        int query = requestLine.Length > 1 ? requestLine[1].IndexOf('?') : -1; // 查询串起点
        if (query >= 0)
        {
            foreach (string pair in requestLine[1][(query + 1)..].Split('&'))
            {
                string param = Uri.UnescapeDataString(pair.Split('=', 2)[0]); // 参数名
                if (param.Equals("key", StringComparison.OrdinalIgnoreCase))
                {
                    return "不许在网址里带 key，请用请求头";
                }
            }
        }

        return null;
    }

    /// <summary>回 400（请求头不合规）。</summary>
    /// <param name="stream">客户端流。</param>
    /// <param name="reason">原因。</param>
    private static async Task RejectBadRequest(NetworkStream stream, string reason)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(new JsonObject { ["error"] = new JsonObject { ["type"] = "airlite_gate", ["message"] = reason } }.ToJsonString()); // 体字节
        string head = $"HTTP/1.1 400 Bad Request\r\nContent-Type: application/json; charset=utf-8\r\n{MarkerHeader}: 1\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n"; // 回复头
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
        await stream.WriteAsync(bytes);
    }

    /// <summary>回拒绝。</summary>
    /// <param name="stream">客户端流。</param>
    /// <param name="decision">判定。</param>
    private static async Task Reject(NetworkStream stream, GateDecision decision)
    {
        string body = new JsonObject { ["error"] = new JsonObject { ["type"] = "airlite_gate", ["message"] = decision.Reason } }.ToJsonString(); // 回复体
        byte[] bytes = Encoding.UTF8.GetBytes(body); // 体字节
        string head = $"HTTP/1.1 {decision.Status} {(decision.Status == 401 ? "Unauthorized" : "Forbidden")}\r\nContent-Type: application/json; charset=utf-8\r\n{MarkerHeader}: 1\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n"; // 回复头
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
        await stream.WriteAsync(bytes);
    }

    /// <summary>转给 CPA 并双向搬运；两头都没数据超过空闲时长、或 token 取消（key 停用 / 前门关）就断。</summary>
    /// <param name="client">客户端流。</param>
    /// <param name="lines">请求头行（含请求行）。</param>
    /// <param name="extra">已多读的正文。</param>
    /// <param name="contentLength">Content-Length；有就最多转这么多正文字节，没有就转到客户端关闭。</param>
    /// <param name="token">这条连接的生命。</param>
    private async Task Forward(NetworkStream client, string[] lines, byte[] extra, long? contentLength, CancellationToken token)
    {
        using CancellationTokenSource idle = CancellationTokenSource.CreateLinkedTokenSource(token); // 空闲超时（每搬一块就重新计时）
        idle.CancelAfter(limits.IdleTimeout);
        CancellationToken flow = idle.Token; // 搬运用的 token
        void Touch()
        {
            try
            {
                idle.CancelAfter(limits.IdleTimeout);
            }
            catch (ObjectDisposedException)
            {
                // 已结束
            }
        }

        using TcpClient upstream = new() { NoDelay = true }; // 到 CPA 的连接
        await upstream.ConnectAsync(IPAddress.Loopback, upstreamPort(), flow);
        NetworkStream up = upstream.GetStream(); // CPA 流
        StringBuilder head = new(); // 改写后的请求头
        head.Append(lines[0]).Append("\r\n");
        foreach (string line in lines.Skip(1))
        {
            string name = line.Split(':', 2)[0].Trim().ToLowerInvariant(); // 头名
            if (line.Length == 0 || name is "x-api-key" or "x-goog-api-key" or "authorization" or "connection" or "proxy-connection" or "keep-alive")
            {
                continue;
            }

            head.Append(line).Append("\r\n");
        }

        string key = internalKey(); // 内部 key
        head.Append("x-api-key: ").Append(key).Append("\r\nAuthorization: Bearer ").Append(key).Append("\r\nConnection: close\r\n\r\n");
        await up.WriteAsync(Encoding.Latin1.GetBytes(head.ToString()), flow);
        if (contentLength is not null && extra.Length > contentLength)
        {
            extra = extra[..(int)contentLength.Value]; // 多出来的不是本请求的正文
        }

        if (extra.Length > 0)
        {
            await up.WriteAsync(extra, flow);
        }

        Task toUp = Task.Run(async () =>
        {
            await Pump(client, up, contentLength is null ? long.MaxValue : contentLength.Value - extra.Length, Touch, flow);
            upstream.Client.Shutdown(SocketShutdown.Send);
        }); // 客户端 → CPA
        _ = toUp.ContinueWith(t => _ = t.Exception, TaskScheduler.Default); // 后台方向的异常在这里收掉
        try
        {
            await Pump(up, client, long.MaxValue, Touch, flow); // CPA → 客户端
            try
            {
                await toUp.WaitAsync(TimeSpan.FromSeconds(1));
            }
            catch (Exception error) when (error is TimeoutException or IOException or SocketException or ObjectDisposedException or OperationCanceledException)
            {
                // 回复已结束，客户端那头不管了
            }
        }
        finally
        {
            idle.Cancel(); // 让客户端 → CPA 那头也停
        }
    }

    /// <summary>从 from 搬到 to，最多 limit 字节，每搬一块调一次 touch（重置空闲计时）。</summary>
    /// <param name="from">源。</param>
    /// <param name="to">目标。</param>
    /// <param name="limit">最多搬多少字节。</param>
    /// <param name="touch">有数据时调用。</param>
    /// <param name="token">取消。</param>
    private static async Task Pump(Stream from, Stream to, long limit, Action touch, CancellationToken token)
    {
        byte[] chunk = new byte[16 * 1024]; // 搬运缓冲
        long remaining = limit; // 还能搬的字节
        while (remaining > 0)
        {
            int n = await from.ReadAsync(chunk.AsMemory(0, (int)Math.Min(chunk.Length, remaining)), token); // 本次读到
            if (n == 0)
            {
                return;
            }

            touch();
            await to.WriteAsync(chunk.AsMemory(0, n), token);
            remaining -= n;
        }
    }
}

/// <summary>前门资源上限。</summary>
/// <param name="MaxConnections">同时最多几条连接（含还在读头的）。</param>
/// <param name="MaxPending">同时最多几条还没读完请求头的连接（没带 key 的人最多占这么多，给已验 key 的留位置）。</param>
/// <param name="IdleTimeout">转发中两头都没数据多久就断。</param>
internal sealed record FrontLimits(int MaxConnections, int MaxPending, TimeSpan IdleTimeout)
{
    /// <summary>默认：64 条连接、32 条读头中、10 分钟空闲（和 Anthropic SDK 非流式请求的默认超时一致，长思考不会被误断）。</summary>
    public static readonly FrontLimits Default = new(64, 32, TimeSpan.FromMinutes(10));
}
