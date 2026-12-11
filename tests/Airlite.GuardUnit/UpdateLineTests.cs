using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

using Airlite.Guard;

namespace Airlite.GuardUnit;

/// <summary>
/// 更新专用节点线路：候选节点挑选的属性测试（合格且没被账号占用、不看国家、按 id 稳定排序），
/// 本机测试源只在开发模式放行，以及经节点更新时的换节点、关线路、口令和白名单。
/// </summary>
internal static class UpdateLineTests
{
    /// <summary>随机节点类型（含策略组）。</summary>
    private static readonly string[] Types = ["vmess", "trojan", "ss", "Selector", "URLTest"];

    /// <summary>随机检测状态。</summary>
    private static readonly string?[] States = ["passed", "passed", "failed", "pending", "running", null];

    /// <summary>随机国家。</summary>
    private static readonly string?[] Countries = ["US", "JP", "DE", "HK", "SG", null];

    /// <summary>跑全部检查。</summary>
    /// <param name="check">登记一项检查。</param>
    public static void Run(Action<string, bool> check)
    {
        CandidatePropertyHolds(check);
        LoopbackOnlyInDevMode(check);
        NodeRouteFlow(check);
    }

    /// <summary>造一个节点 JSON。</summary>
    /// <param name="id">节点 id。</param>
    /// <param name="type">类型。</param>
    /// <param name="state">检测状态。</param>
    /// <param name="country">出口国家。</param>
    /// <returns>节点。</returns>
    private static JsonObject MakeNode(string id, string type, string? state, string? country) => new()
    {
        ["id"] = id,
        ["name"] = "节点-" + id,
        ["type"] = type,
        ["check"] = state is null ? null : new JsonObject
        {
            ["state"] = state,
            ["exit"] = country is null ? null : new JsonObject { ["country"] = country },
        },
    };

    /// <summary>属性：候选 = 合格（固定节点 + 检测 passed）且没被账号占用的节点，任何国家，按 id 稳定排序；换国家、打乱输入顺序都不改变结果。</summary>
    /// <param name="check">登记一项检查。</param>
    private static void CandidatePropertyHolds(Action<string, bool> check)
    {
        Random rnd = new(20261213); // 固定种子
        int bad = 0; // 违反的组数
        int nonEmpty = 0; // 候选非空的组数
        string first = ""; // 首个反例
        for (int round = 0; round < 20_000; round++)
        {
            int count = rnd.Next(0, 12); // 节点数
            List<JsonObject> nodes = new(); // 节点
            HashSet<string> used = new(); // 被账号占用的 id
            for (int i = 0; i < count; i++)
            {
                string id = $"n{rnd.Next(0, 40):D2}-{i}"; // 节点 id（带序号保证唯一）
                JsonObject node = MakeNode(id, Types[rnd.Next(Types.Length)], States[rnd.Next(States.Length)], Countries[rnd.Next(Countries.Length)]); // 节点
                node["source"] = rnd.Next(4) == 0 ? LineStore.ResidentialSourceId : "sub-" + rnd.Next(3); // 四分之一是住宅 IP
                nodes.Add(node);
                if (rnd.Next(3) == 0)
                {
                    used.Add(id);
                }
            }

            string[] expect = nodes
                .Where(n => n["type"]!.GetValue<string>() is "vmess" or "trojan" or "ss" && n["check"]?["state"]?.GetValue<string>() == "passed"
                    && !used.Contains(n["id"]!.GetValue<string>()) && n["source"]!.GetValue<string>() != LineStore.ResidentialSourceId)
                .Select(n => n["id"]!.GetValue<string>()).OrderBy(s => s, StringComparer.Ordinal).ToArray(); // 模型：期望候选
            string[] got = GuardCore.PickUpdateNodes(nodes, used.Contains).Select(c => c.Id).ToArray(); // 实际候选
            List<JsonObject> shuffled = nodes.OrderBy(_ => rnd.Next()).ToList(); // 打乱顺序
            string[] again = GuardCore.PickUpdateNodes(shuffled, used.Contains).Select(c => c.Id).ToArray(); // 打乱后的候选
            if (!got.SequenceEqual(expect) || !again.SequenceEqual(expect))
            {
                bad++;
                first = string.IsNullOrEmpty(first) ? $"第 {round} 组 期望[{string.Join(",", expect)}] 实际[{string.Join(",", got)}]" : first;
            }

            nonEmpty += expect.Length > 0 ? 1 : 0;
        }

        check($"更新线路/属性：候选节点 2 万组随机（合格 且 没被账号占用 且 不是住宅 IP，不看国家，按 id 排序，与输入顺序无关）全对（违反 {bad}，{first}）", bad == 0 && nonEmpty > 5_000);

        JsonObject[] nonUs = [MakeNode("a", "vmess", "passed", "JP"), MakeNode("b", "trojan", "passed", "US"), MakeNode("c", "vmess", "failed", "US")];
        check("更新线路/只有非美国节点合格时照样选得出来，美国的不被特殊对待",
            GuardCore.PickUpdateNodes(nonUs.Take(1), _ => false).Single().Country == "JP"
            && GuardCore.PickUpdateNodes(nonUs, id => id == "b").Single().Id == "a");
    }

    /// <summary>开一个只回固定文本的本机小服务（既当目标站，也当假节点入口），记录请求行和代理口令。</summary>
    private sealed class TinyServer : IDisposable
    {
        /// <summary>监听器。</summary>
        private readonly TcpListener listener = new(IPAddress.Loopback, 0); // 监听

        /// <summary>收到的请求行。</summary>
        public List<string> RequestLines { get; } = new(); // 请求行

        /// <summary>收到的 Proxy-Authorization 头（没有为 null）。</summary>
        public List<string?> ProxyAuth { get; } = new(); // 代理口令

        /// <summary>端口。</summary>
        public ushort Port => (ushort)((IPEndPoint)listener.LocalEndpoint).Port;

        /// <summary>没带代理口令时是否回 407（假入口为 true）。</summary>
        private readonly bool challenge; // 要求口令

        /// <summary>创建并开始接受连接。</summary>
        /// <param name="challenge">没带代理口令时是否回 407。</param>
        public TinyServer(bool challenge = false)
        {
            this.challenge = challenge;
            listener.Start();
            _ = Task.Run(AcceptLoop);
        }

        /// <summary>循环接受连接。</summary>
        private async Task AcceptLoop()
        {
            try
            {
                while (true)
                {
                    TcpClient client = await listener.AcceptTcpClientAsync().ConfigureAwait(false); // 新连接
                    _ = Task.Run(() => Serve(client));
                }
            }
            catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
            {
                // 关了
            }
        }

        /// <summary>读一个请求，回 200 和固定正文。</summary>
        /// <param name="client">连接。</param>
        private void Serve(TcpClient client)
        {
            using (client)
            {
                try
                {
                    using StreamReader reader = new(client.GetStream(), Encoding.ASCII, false, 1024, true); // 读请求
                    string? line = reader.ReadLine(); // 请求行
                    string? auth = null; // 代理口令
                    string? header; // 头
                    while (!string.IsNullOrEmpty(header = reader.ReadLine()))
                    {
                        if (header.StartsWith("Proxy-Authorization:", StringComparison.OrdinalIgnoreCase))
                        {
                            auth = header;
                        }
                    }

                    lock (RequestLines)
                    {
                        RequestLines.Add(line ?? "");
                        ProxyAuth.Add(auth);
                    }

                    if (challenge && auth is null)
                    {
                        client.GetStream().Write(Encoding.ASCII.GetBytes("HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"t\"\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
                        return; // 没带口令：要求认证（和真入口一样）
                    }

                    byte[] body = Encoding.UTF8.GetBytes("hello"); // 正文
                    byte[] head = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"); // 响应头
                    client.GetStream().Write(head);
                    client.GetStream().Write(body);
                }
                catch (IOException)
                {
                    // 对端断了
                }
            }
        }

        /// <summary>停止监听。</summary>
        public void Dispose() => listener.Stop();
    }

    /// <summary>假的节点线路提供方：指定的节点开线路失败，其余的开成假入口。</summary>
    private sealed class FakeLines(List<UpdateNodeCandidate> list, ushort proxyPort, HashSet<string> failing) : IUpdateNodeLines
    {
        /// <summary>开过的节点 id。</summary>
        public List<string> Opened { get; } = new(); // 开线路记录

        /// <summary>被关掉的线路数。</summary>
        public int Closed; // 关线路次数

        /// <inheritdoc />
        public IReadOnlyList<UpdateNodeCandidate> Candidates() => list;

        /// <inheritdoc />
        public Task<UpdateNodeLease> OpenAsync(UpdateNodeCandidate node, CancellationToken token)
        {
            Opened.Add(node.Id);
            if (failing.Contains(node.Id))
            {
                throw new InvalidOperationException($"节点 {node.Name}：模拟线路没通");
            }

            return Task.FromResult(new UpdateNodeLease(proxyPort, "u", "p", () => Interlocked.Increment(ref Closed)));
        }
    }

    /// <summary>造一个更新下载器的数据目录。</summary>
    /// <returns>临时目录。</returns>
    private static string TempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "airlite-upd-test-" + Guid.NewGuid().ToString("N")[..8]); // 临时目录
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>本机测试源（http://127.0.0.1）：只有开发模式放行，正式运行拒绝；其它 http 地址任何模式都拒绝。</summary>
    /// <param name="check">登记一项检查。</param>
    private static void LoopbackOnlyInDevMode(Action<string, bool> check)
    {
        string dir = TempDir(); // 数据目录
        try
        {
            using TinyServer server = new(); // 本机测试源
            string url = $"http://127.0.0.1:{server.Port}/x"; // 测试源地址
            using UpdateFetcher dev = new(dir, allowLoopback: true); // 开发模式
            using UpdateFetcher prod = new(dir, allowLoopback: false); // 正式模式
            bool devOk = dev.FetchAsync(url, true).GetAwaiter().GetResult()["status"]!.GetValue<int>() == 200; // 开发模式能取到
            bool prodRejected = Rejects(() => prod.FetchAsync(url, true).GetAwaiter().GetResult()); // 正式模式被拒
            bool devOtherRejected = Rejects(() => dev.FetchAsync($"http://127.0.0.2:{server.Port}/x", true).GetAwaiter().GetResult())
                && Rejects(() => dev.FetchAsync("http://example.com/x", true).GetAwaiter().GetResult()); // 开发模式也只放行 127.0.0.1
            check("更新线路/本机测试源 http://127.0.0.1 只在开发模式放行", devOk && prodRejected && devOtherRejected);
            check("更新线路/正式模式没发出任何请求就拒绝", server.RequestLines.Count == 1);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    /// <summary>动作是否被拒绝（抛异常）。</summary>
    /// <param name="action">动作。</param>
    /// <returns>抛了返回 true。</returns>
    private static bool Rejects(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException)
        {
            return true;
        }
    }

    /// <summary>经节点取：第一个节点开不通就换第二个；请求带本会话口令走入口；用完关线路；没有候选时报中文原因；正式模式下节点线路也不放行本机地址。</summary>
    /// <param name="check">登记一项检查。</param>
    private static void NodeRouteFlow(Action<string, bool> check)
    {
        string dir = TempDir(); // 数据目录
        try
        {
            using TinyServer proxy = new(challenge: true); // 假节点入口（同时是目标站）
            string url = $"http://127.0.0.1:{proxy.Port}/probe"; // 测试源地址
            List<UpdateNodeCandidate> list = [new("n1", "节点一", "JP"), new("n2", "节点二", "US")]; // 候选
            FakeLines lines = new(list, proxy.Port, ["n1"]); // n1 开不通
            using UpdateFetcher dev = new(dir, allowLoopback: true, nodes: lines); // 开发模式
            JsonObject reply = dev.FetchAsync(url, true, UpdateVia.Node).GetAwaiter().GetResult(); // 经节点取
            check("更新线路/经节点取：第一个节点开不通就换下一个并取到内容", reply["status"]!.GetValue<int>() == 200 && lines.Opened.SequenceEqual(["n1", "n2"]));
            check("更新线路/经节点取：请求发给本机入口并带会话口令（不是直连目标）",
                proxy.RequestLines.Count >= 1 && proxy.RequestLines.All(l => l.StartsWith("GET http://127.0.0.1:", StringComparison.Ordinal)) && proxy.ProxyAuth[^1] is not null);
            int seenByProxy = proxy.RequestLines.Count; // 入口目前收到的请求数
            dev.Dispose(); // 释放时收掉保留的线路
            check("更新线路/用完关线路：保留的临时线路随下载器释放被关掉", lines.Closed == 1);

            FakeLines none = new([], proxy.Port, []); // 没有候选
            using UpdateFetcher empty = new(dir, allowLoopback: true, nodes: none);
            bool noCandidate = Rejects(() => empty.FetchAsync(url, true, UpdateVia.Node).GetAwaiter().GetResult()); // 没候选应报错
            check("更新线路/没有合格且未被账号占用的节点时经节点更新报错而不是悄悄直连", noCandidate && none.Opened.Count == 0 && proxy.RequestLines.Count == seenByProxy);

            FakeLines prodLines = new(list, proxy.Port, []); // 正式模式的线路
            using UpdateFetcher prod = new(dir, allowLoopback: false, nodes: prodLines);
            bool prodRejected = Rejects(() => prod.FetchAsync(url, true, UpdateVia.Node).GetAwaiter().GetResult()); // 正式模式经节点也不许本机地址
            check("更新线路/正式模式经节点也不放行本机地址（白名单不变）", prodRejected && prodLines.Opened.Count == 0);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
