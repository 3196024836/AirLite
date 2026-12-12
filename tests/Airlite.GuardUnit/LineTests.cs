using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

using Airlite.Core.Lines;
using Airlite.Guard;

namespace Airlite.GuardUnit;

/// <summary>线路块的属性测试：住宅 IP 四种写法的账密原样往返且不泄露；策略组永远进不了可选节点；订阅刷新后检测结果重置；链式配置正确。</summary>
internal static class LineTests
{
    /// <summary>来源的节点、链接和引用必须一起处理，不波及其他来源。</summary>
    internal static void SourceRemoval(Action<string, bool> check, string dir)
    {
        string root = Path.Combine(dir, "remove-source");
        Vault vault = new(root);
        LineStore lines = new(root, vault);
        using CancellationTokenSource stop = new();
        (TcpListener listener, int port) = StartFeed(stop.Token);
        try
        {
            string id = lines.Import("订阅", $"http://127.0.0.1:{port}/ok", null, 1)["source"]!.GetValue<string>();
            string node = lines.CheckTargets(id).Single().Id;
            string other = lines.Import("保留", null, "proxies:\n  - {name: other, type: socks5, server: 203.0.113.8, port: 1080}", 1)["source"]!.GetValue<string>();
            lines.NodeUsers = n => n == node ? ["使用中"] : [];
            bool Refused()
            {
                try { lines.RemoveSource(id, 1); return false; }
                catch (InvalidOperationException) { return lines.CheckTargets(id).Count == 1 && vault.List().Count > 0; }
            }

            check("账号引用阻止来源删除", Refused());
            lines.NodeUsers = null;
            lines.ImportResidential("chain.example.com:9000:test:example-only", "chain", node, 1);
            check("链式住宅引用阻止来源删除", Refused());
            lines.RemoveResidential(lines.CheckTargets(LineStore.ResidentialSourceId).Single().Id, 1);
            check("删除来源并清除节点和订阅链接", lines.RemoveSource(id, 1) && lines.CheckTargets(id).Count == 0 && vault.List().Count == 0);
            check("重复删除不影响另一个来源", !lines.RemoveSource(id, 1) && lines.CheckTargets(other).Count == 1 && lines.List()["sources"]!.AsArray().Count == 1);
        }
        finally
        {
            stop.Cancel();
            listener.Stop();
        }
    }

    /// <summary>账密随机字符表：含冒号、@、斜杠、空格、中文、百分号。</summary>
    private static readonly string[] Alphabet = ["a", "B", "3", ":", "@", "/", " ", "中", "文", "-", "_", ".", "!", "%", "+"];

    /// <summary>跑全部检查。</summary>
    /// <param name="check">登记一项检查。</param>
    public static void Run(Action<string, bool> check)
    {
        string dir = Path.Combine(Path.GetTempPath(), "airlite-linetest-" + Guid.NewGuid().ToString("N")); // 临时目录
        Directory.CreateDirectory(dir);
        Log.Init(Path.Combine(dir, "log"));
        try
        {
            Vault vault = new(dir); // 保管库
            LineStore lines = new(dir, vault); // 线路库
            ResidentialRoundTrip(check, lines, dir);
            PolicyNeverChoosable(check, lines);
            CheckResetsOnRefresh(check, lines);
            ChainConfig(check, lines);
            StaleCheckDropped(check, lines);
            ResidentialSecretsRedacted(check, lines);
            TamperedBackupKeys(check, lines, vault);
            FailedImportKeepsVault(check, dir);
            SourceRemoval(check, dir);
            ResidentialRemoval(check, lines, vault, dir);
            ResidentialCheckPlan(check, lines);
            ChainApply(check);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    /// <summary>随机串：首尾是固定字母（行首尾的空白会被裁掉，不算账密内容）。</summary>
    /// <param name="random">随机数。</param>
    /// <param name="allowColon">能不能含冒号（第一种写法的用户名不能含）。</param>
    /// <returns>至少 10 个字符的串。</returns>
    private static string Secret(Random random, bool allowColon)
    {
        string[] pool = allowColon ? Alphabet : Alphabet.Where(a => a != ":").ToArray(); // 字符池
        string middle = string.Concat(Enumerable.Range(0, random.Next(8, 20)).Select(_ => pool[random.Next(pool.Length)])); // 中间
        return "P" + middle + "q";
    }

    /// <summary>四种写法随机账密往返；列表、导入结果、日志里都没有明文密码。</summary>
    /// <param name="check">登记检查。</param>
    /// <param name="lines">线路库。</param>
    /// <param name="dir">临时目录（读日志用）。</param>
    private static void ResidentialRoundTrip(Action<string, bool> check, LineStore lines, string dir)
    {
        Random random = new(20261211); // 固定种子
        int bad = 0; // 往返失败数
        int leaks = 0; // 泄露数
        string first = ""; // 第一个失败
        List<string> passwords = []; // 全部密码
        for (int i = 0; i < 200; i++)
        {
            string user = Secret(random, allowColon: false); // 用户名
            string pass = Secret(random, allowColon: true); // 密码
            string host = $"h{i}.example.com"; // 主机
            int port = 1000 + i; // 端口
            string eu = Uri.EscapeDataString(user); // 编码用户名
            string ep = Uri.EscapeDataString(pass); // 编码密码
            (string line, string type)[] forms =
            [
                ($"{host}:{port}:{user}:{pass}", "socks5"),
                ($"socks5://{eu}:{ep}@{host}:{port}", "socks5"),
                ($"http://{eu}:{ep}@{host}:{port}", "http"),
                ($"{eu}:{ep}@{host}:{port}", "socks5"),
            ]; // 四种写法
            for (int f = 0; f < forms.Length; f++)
            {
                ResidentialEntry? entry = ResidentialParser.ParseLine(forms[f].line); // 解析
                if (entry is null || entry.User != user || entry.Password != pass || entry.Host != host || entry.Port != port || entry.Type != forms[f].type)
                {
                    bad++;
                    first = first.Length == 0 ? $"第 {i} 组、第 {f + 1} 种写法" : first;
                }
            }

            passwords.Add(pass);
            JsonObject result = lines.ImportResidential(forms[i % 4].line, "direct", null, 1); // 导入一条
            if (result.ToJsonString().Contains(pass, StringComparison.Ordinal))
            {
                leaks++;
            }
        }

        string listing = lines.List().ToJsonString(); // 列表输出
        string log = File.ReadAllText(Path.Combine(dir, "log", "guard.log")); // 日志
        leaks += passwords.Count(p => listing.Contains(p, StringComparison.Ordinal) || log.Contains(p, StringComparison.Ordinal));
        check($"住宅 IP 四种写法随机账密往返一致（{first}）", bad == 0);
        check("住宅 IP 密码不出现在列表、导入结果、日志里", leaks == 0);

        JsonObject one = lines.List()["nodes"]!.AsArray().OfType<JsonObject>().First(n => n["tag"] is not null); // 一个住宅节点
        NodeDef node = lines.GetNode(one["id"]!.GetValue<string>());
        check("住宅节点从保管库取回账密", node.Mihomo["username"] is not null && node.Mihomo["password"] is not null);
        check("列表里的住宅节点只有打码用户名", one["userMask"]!.GetValue<string>().EndsWith("***") && one["tag"]!.GetValue<string>() == "住宅");
    }

    /// <summary>策略组、内置出口、伪装成节点的策略组名，都不会出现在列表和可检测节点里。</summary>
    /// <param name="check">登记检查。</param>
    /// <param name="lines">线路库。</param>
    private static void PolicyNeverChoosable(Action<string, bool> check, LineStore lines)
    {
        string yaml = """
            proxies:
              - {name: real-1, type: socks5, server: 203.0.113.1, port: 1080}
              - {name: real-2, type: socks5, server: 203.0.113.2, port: 1081}
              - {name: "♻️ 自动选择", type: url-test, server: 203.0.113.3, port: 1}
              - {name: sel, type: select, server: 203.0.113.3, port: 1}
              - {name: fb, type: fallback, server: 203.0.113.3, port: 1}
              - {name: lb, type: load-balance, server: 203.0.113.3, port: 1}
              - {name: rl, type: relay, server: 203.0.113.3, port: 1}
              - {name: "🔯 故障转移", type: socks5, server: 203.0.113.4, port: 1082}
              - {name: "负载均衡", type: socks5, server: 203.0.113.5, port: 1083}
            proxy-groups:
              - {name: g1, type: select, proxies: [real-1]}
            """; // 订阅内容
        lines.Import("策略组测试", null, yaml, 1);
        JsonObject all = lines.List(); // 列表
        string source = all["sources"]!.AsArray().OfType<JsonObject>().First(s => s["name"]!.GetValue<string>() == "策略组测试")["id"]!.GetValue<string>(); // 来源 id
        string[] listed = all["nodes"]!.AsArray().OfType<JsonObject>().Where(n => n["source"]!.GetValue<string>() == source).Select(n => n["name"]!.GetValue<string>()).ToArray(); // 列出的
        string[] targets = lines.CheckTargets(source).Select(t => t.Name).ToArray(); // 可检测的
        check("策略组不进节点列表（只剩 real-1、real-2）", listed.OrderBy(x => x).SequenceEqual(["real-1", "real-2"]));
        check("策略组不进可检测节点", targets.OrderBy(x => x).SequenceEqual(["real-1", "real-2"]));
    }

    /// <summary>检测结果能写进去，刷新（重新导入）后回到待检测。</summary>
    /// <param name="check">登记检查。</param>
    /// <param name="lines">线路库。</param>
    private static void CheckResetsOnRefresh(Action<string, bool> check, LineStore lines)
    {
        string yaml = "proxies:\n  - {name: r-1, type: socks5, server: 203.0.113.9, port: 1080}\n"; // 订阅内容
        lines.Import("重置测试", null, yaml, 1);
        JsonObject Node() => lines.List()["nodes"]!.AsArray().OfType<JsonObject>().First(n => n["name"]!.GetValue<string>() == "r-1");
        string id = Node()["id"]!.GetValue<string>(); // 节点 id
        lines.SetCheck(id, new JsonObject { ["state"] = "passed", ["score"] = 90 });
        bool passed = Node()["check"]!["state"]!.GetValue<string>() == "passed"; // 已合格
        lines.SetCheck(id, new JsonObject { ["state"] = "passed",
            ["exit"] = new JsonObject { ["ip"] = "203.0.113.11", ["timezone"] = "Asia/Tokyo" } });
        lines.GetNode(id, out var first);
        lines.SetCheck(id, new JsonObject { ["state"] = "running" });
        lines.SetCheck(id, new JsonObject { ["state"] = "running" }); // 短暂故障重试
        lines.GetNode(id, out var retry);
        check("重测保留时区但不能当作合格节点", first == ("203.0.113.11", "Asia/Tokyo") && retry == first
            && !GuardCore.IsQualifiedNode(Node()));
        lines.Import("重置测试", null, yaml, 1); // 内容一样的再导入，等同刷新
        lines.GetNode(id, out var refreshed);
        check("刷新后同名节点不继承旧时区", refreshed == default);
        check("检测结果写入后能读到", passed);
        check("刷新订阅后检测结果回到待检测", Node()["check"]!["state"]!.GetValue<string>() == "pending");
        lines.SetCheck("不存在的节点", new JsonObject { ["state"] = "passed" });
        check("给不存在的节点写检测结果不报错", true);
    }

    /// <summary>链式住宅节点：配置里 dialer-proxy 指向机场节点，机场节点单独成一条代理。</summary>
    /// <param name="check">登记检查。</param>
    /// <param name="lines">线路库。</param>
    private static void ChainConfig(Action<string, bool> check, LineStore lines)
    {
        JsonArray list = lines.List()["nodes"]!.AsArray(); // 节点
        string airport = list.OfType<JsonObject>().First(n => n["name"]!.GetValue<string>() == "real-1")["id"]!.GetValue<string>(); // 机场节点
        lines.ImportResidential("chain.example.com:9000:chainuser:chain-pass-123", "chain", airport, 1);
        string id = lines.List()["nodes"]!.AsArray().OfType<JsonObject>().First(n => n["name"]!.GetValue<string>() == "住宅 chain.example.com:9000")["id"]!.GetValue<string>(); // 住宅节点
        NodeDef node = lines.GetNode(id);
        JsonObject config = MihomoConfig.Build(node.Mihomo, 7000, "u", "p", "Ethernet");
        JsonArray proxies = config["proxies"]!.AsArray(); // 代理列表
        JsonObject exit = proxies[0]!.AsObject(); // 出口（住宅）
        JsonObject hop = proxies[1]!.AsObject(); // 前一跳（机场）
        check("链式配置有两个代理", proxies.Count == 2);
        check("住宅节点的 dialer-proxy 指向机场节点", exit["dialer-proxy"]!.GetValue<string>() == hop["name"]!.GetValue<string>());
        check("机场节点是 real-1 的服务器并绑物理网卡", hop["server"]!.GetValue<string>() == "203.0.113.1" && hop["interface-name"]!.GetValue<string>() == "Ethernet");
        check("链式时住宅节点自己不绑网卡", exit["interface-name"] is null);
        check("链式的内部字段不留在代理里", exit["airlite-chain"] is null);

        JsonObject directNode = lines.List()["nodes"]!.AsArray().OfType<JsonObject>().First(n => n["tag"] is not null && n["mode"]!.GetValue<string>() == "direct"); // 直连住宅
        JsonObject directConfig = MihomoConfig.Build(lines.GetNode(directNode["id"]!.GetValue<string>()).Mihomo, 7000, "u", "p");
        check("直连住宅只有一个代理且没有 dialer-proxy", directConfig["proxies"]!.AsArray().Count == 1 && directConfig["proxies"]![0]!["dialer-proxy"] is null);
    }

    /// <summary>起一个本机假订阅服务：路径 /ok 返回一个节点，/empty 返回 0 个节点，其余返回 500。</summary>
    /// <param name="stop">停止信号。</param>
    /// <returns>监听器和端口。</returns>
    private static (TcpListener Listener, int Port) StartFeed(CancellationToken stop)
    {
        TcpListener listener = new(IPAddress.Loopback, 0); // 监听器
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port; // 端口
        _ = Task.Run(async () =>
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    using TcpClient client = await listener.AcceptTcpClientAsync(stop);
                    using NetworkStream stream = client.GetStream();
                    byte[] buffer = new byte[4096]; // 请求头缓冲
                    string head = string.Empty; // 已读请求头
                    while (!head.Contains("\r\n\r\n"))
                    {
                        int n = await stream.ReadAsync(buffer, stop); // 读到的字节
                        if (n == 0)
                        {
                            break;
                        }

                        head += Encoding.ASCII.GetString(buffer, 0, n);
                    }

                    string path = head.Split(' ').ElementAtOrDefault(1) ?? "/"; // 请求路径
                    (string status, string body) = path.StartsWith("/ok") ? ("200 OK", "proxies:\n  - {name: f-1, type: socks5, server: 203.0.113.50, port: 1080}\n")
                        : path.StartsWith("/empty") ? ("200 OK", "proxies: []\n") : ("500 Internal Server Error", "boom"); // 状态和内容
                    byte[] bytes = Encoding.UTF8.GetBytes(body); // 内容字节
                    await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n"), stop);
                    await stream.WriteAsync(bytes, stop);
                }
            }
            catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException or IOException or SocketException)
            {
                // 测试结束，停服务
            }
        });
        return (listener, port);
    }

    /// <summary>导入失败（HTTP 500、0 个节点）不留痕：保管库键数、来源清单、旧链接都不变；成功才写保管库。</summary>
    /// <param name="check">登记检查。</param>
    /// <param name="dir">临时目录。</param>
    private static void FailedImportKeepsVault(Action<string, bool> check, string dir)
    {
        string root = Path.Combine(dir, "feed"); // 独立数据目录
        Vault vault = new(root); // 保管库
        LineStore lines = new(root, vault); // 线路库
        using CancellationTokenSource stop = new(); // 停服务
        (TcpListener listener, int port) = StartFeed(stop.Token); // 假订阅
        try
        {
            string good = $"http://127.0.0.1:{port}/ok?token=good-token-1"; // 能用的链接
            Random random = new(20261212); // 固定种子
            int leaked = 0; // 失败后保管库或来源清单有变化的次数
            for (int i = 0; i < 40; i++)
            {
                string name = $"新来源{random.Next(1000)}_{i}"; // 随机来源名
                int keys = vault.List().Count; // 失败前键数
                string sources = lines.List()["sources"]!.ToJsonString(); // 失败前来源清单
                string bad = $"http://127.0.0.1:{port}/{(i % 2 == 0 ? "boom" : "empty")}?token=bad-token-{i}"; // 失败链接
                try
                {
                    lines.Import(name, bad, null, 1);
                    leaked++;
                }
                catch (InvalidDataException) when (i % 2 == 1)
                {
                    // 200 但没有可用节点。
                }
                catch (HttpRequestException error) when (i % 2 == 0 && error.StatusCode == HttpStatusCode.InternalServerError)
                {
                    // 服务端 500 必须保留结构化状态码，管道才能给出对应的中文提示。
                }

                leaked += vault.List().Count != keys || lines.List()["sources"]!.ToJsonString() != sources ? 1 : 0;
            }

            check("订阅下载失败或 0 节点：保管库和来源清单一个字都不变（新来源不留孤儿键）", leaked == 0);

            lines.Import("旧链接来源", good, null, 1);
            JsonObject source = lines.List()["sources"]!.AsArray().OfType<JsonObject>().First(s => s["name"]!.GetValue<string>() == "旧链接来源"); // 来源
            string key = source["vault"]!.GetValue<string>(); // 保管库键
            check("导入成功后订阅链接在保管库里", vault.Get(key) == good);
            int failed = 0; // 失败后旧链接被改的次数
            for (int i = 0; i < 10; i++)
            {
                try
                {
                    lines.Import("旧链接来源", $"http://127.0.0.1:{port}/{(i % 2 == 0 ? "boom" : "empty")}?token=bad-{i}", null, 1);
                    failed++;
                }
                catch (InvalidDataException) when (i % 2 == 1)
                {
                    // 200 但没有可用节点。
                }
                catch (HttpRequestException error) when (i % 2 == 0 && error.StatusCode == HttpStatusCode.InternalServerError)
                {
                    // 服务端 500 必须保留结构化状态码，管道才能给出对应的中文提示。
                }

                failed += vault.Get(key) == good ? 0 : 1;
            }

            check("已有来源重新导入失败：旧的好链接不被覆盖，之后刷新仍用好链接", failed == 0 && lines.Refresh("旧链接来源", 1)["nodes"]!.GetValue<int>() == 1);
        }
        finally
        {
            stop.Cancel();
            listener.Stop();
        }
    }

    /// <summary>刷新后节点定义变了，刷新前开始的检测迟到的结果被丢掉；带新版本号的照常写入。</summary>
    /// <param name="check">登记检查。</param>
    /// <param name="lines">线路库。</param>
    private static void StaleCheckDropped(Action<string, bool> check, LineStore lines)
    {
        string Yaml(string extra) => $"proxies:\n  - {{name: stale-1, type: socks5, server: 203.0.113.60, port: 1080{extra}}}\n"; // 订阅内容
        lines.Import("过期测试", null, Yaml(""), 1);
        (string id, _, _, string version) = lines.CheckTargets(null).First(t => t.Name == "stale-1"); // 检测开始时的节点和版本
        lines.Import("过期测试", null, Yaml(", username: changed"), 1); // 刷新：id 不变、定义变了
        JsonObject Node() => lines.List()["nodes"]!.AsArray().OfType<JsonObject>().First(n => n["name"]!.GetValue<string>() == "stale-1");
        bool dropped = !lines.SetCheck(id, new JsonObject { ["state"] = "passed" }, version); // 旧版本结果
        check("刷新前开始的检测迟到的结果被丢掉，节点仍是待检测", dropped && Node()["check"]!["state"]!.GetValue<string>() == "pending");
        string fresh = lines.CheckTargets(null).First(t => t.Name == "stale-1").Version; // 新版本
        check("带新版本号的结果正常写入", lines.SetCheck(id, new JsonObject { ["state"] = "passed" }, fresh) && Node()["check"]!["state"]!.GetValue<string>() == "passed");
    }

    /// <summary>住宅用户名登记进日志脱敏表。</summary>
    /// <param name="check">登记检查。</param>
    /// <param name="lines">线路库。</param>
    private static void ResidentialSecretsRedacted(Action<string, bool> check, LineStore lines)
    {
        string user = "UserZq" + Guid.NewGuid().ToString("N")[..10]; // 唯一用户名
        lines.ImportResidential($"redact.example.com:9100:{user}:Pw{Guid.NewGuid():N}", "direct", null, 1);
        check("住宅用户名登记进日志脱敏表", Log.Redact($"连接失败 {user}") != $"连接失败 {user}");
    }

    /// <summary>被篡改的备份（住宅节点的保管库键指向别人的条目）恢复后，删住宅节点不会删掉无关的保管库条目；被覆盖来源的旧键清理掉。</summary>
    /// <param name="check">登记检查。</param>
    /// <param name="lines">线路库。</param>
    /// <param name="vault">保管库。</param>
    private static void TamperedBackupKeys(Action<string, bool> check, LineStore lines, Vault vault)
    {
        vault.Put("cpa:front-key", "apikey", "front-key-secret-value", null, 1);
        string oldId = "0ld50000"; // 旧来源 id
        lines.Restore(JsonNode.Parse($$"""[{"id":"{{oldId}}","name":"被覆盖来源","kind":"subscription","vault":"sub:{{oldId}}"}]""")!.AsArray(), []);
        vault.Put(LineStore.VaultKey(oldId), "subscription", "http://old.example.com/sub?token=oldoldold", null, 1);
        JsonArray sources = JsonNode.Parse("""
            [{"id":"residential","name":"住宅 IP","kind":"residential","vault":null},
             {"id":"feedface","name":"被覆盖来源","kind":"subscription","vault":"cpa:front-key"}]
            """)!.AsArray(); // 篡改的来源
        JsonArray nodes = JsonNode.Parse("""
            [{"id":"res-deadbeef","source":"residential","name":"住宅 evil","type":"socks5","server":"evil.example.com","port":1,"transport":6,
              "mihomo":{"name":"住宅 evil","type":"socks5","server":"evil.example.com","port":1},"tag":"住宅","mode":"direct","vault":"cpa:front-key","userMask":"e***"}]
            """)!.AsArray(); // 篡改的节点
        lines.Restore(sources, nodes);
        lines.RemoveResidential("res-deadbeef", 1);
        check("篡改备份里住宅节点指向别人的保管库键：删节点不会删掉无关条目", vault.Get("cpa:front-key") == "front-key-secret-value");
        check("恢复覆盖已有来源后，旧来源的 sub: 键被清理", vault.Get(LineStore.VaultKey(oldId)) is null);
        JsonObject restored = lines.List()["sources"]!.AsArray().OfType<JsonObject>().First(s => s["id"]!.GetValue<string>() == "feedface"); // 恢复后的来源
        check("恢复后来源的保管库键按来源 id 重算", restored["vault"]!.GetValue<string>() == LineStore.VaultKey("feedface"));
    }

    /// <summary>
    /// 删除住宅 IP 的规律（随机 300 组）：删后节点和保管库里的账密都没了、日志不出现明文；有账号用着就必拒绝，且节点和账密原封不动；
    /// 账号放手之后又能删。
    /// </summary>
    /// <param name="check">登记检查。</param>
    /// <param name="lines">线路库。</param>
    /// <param name="vault">保管库。</param>
    /// <param name="dir">临时目录（读日志用）。</param>
    private static void ResidentialRemoval(Action<string, bool> check, LineStore lines, Vault vault, string dir)
    {
        Random random = new(20261212); // 固定种子
        HashSet<string> usedNodes = []; // 被账号占用的节点
        Dictionary<string, string> users = []; // 节点 id → 占用它的账号名
        lines.NodeUsers = id => users.TryGetValue(id, out string? name) ? [name] : [];
        int removeBad = 0; // 删除后账密还在的组数
        int refuseBad = 0; // 被占用却删掉了的组数
        int released = 0; // 放手后删不掉的组数
        string passwords = ""; // 所有随机密码（查日志用）
        for (int i = 0; i < 300; i++)
        {
            string pass = "Pw" + Guid.NewGuid().ToString("N"); // 唯一密码
            passwords += pass + "\n";
            lines.ImportResidential($"rm{i}.example.com:{2000 + i}:user{i}:{pass}", "direct", null, 1);
            string id = lines.List()["nodes"]!.AsArray().OfType<JsonObject>().First(n => n["name"]!.GetValue<string>() == $"住宅 rm{i}.example.com:{2000 + i}")["id"]!.GetValue<string>(); // 节点 id
            string key = LineStore.ResidentialKey(id); // 保管库键
            bool busy = random.Next(2) == 0; // 是否被账号占用
            if (busy)
            {
                users[id] = $"账号{i}";
                bool refused = false; // 是否被拒绝
                try
                {
                    lines.RemoveResidential(id, 1);
                }
                catch (InvalidOperationException error)
                {
                    refused = error.Message.Contains($"账号{i}");
                }

                bool intact = vault.Get(key) is not null && lines.GetNode(id).Server == $"rm{i}.example.com"; // 拒绝后账密和节点原封不动
                refuseBad += refused && intact ? 0 : 1;
                users.Remove(id);
                released += lines.RemoveResidential(id, 1) ? 0 : 1;
            }
            else
            {
                lines.RemoveResidential(id, 1);
            }

            bool gone = vault.Get(key) is null && lines.List()["nodes"]!.AsArray().OfType<JsonObject>().All(n => n["id"]!.GetValue<string>() != id); // 删净
            removeBad += gone ? 0 : 1;
        }

        string logText = File.ReadAllText(Directory.GetFiles(dir, "*.log", SearchOption.AllDirectories).OrderBy(f => f).First()); // 日志
        check($"删除后节点和保管库账密都没了（300 组随机，违反 {removeBad}）", removeBad == 0);
        check($"被账号用着的住宅 IP 删除必拒绝且账密不动（违反 {refuseBad}）", refuseBad == 0);
        check($"账号放手后能删（违反 {released}）", released == 0);
        check("删除流程的日志里没有任何密码明文", passwords.Split('\n', StringSplitOptions.RemoveEmptyEntries).All(p => !logText.Contains(p)));
    }

    /// <summary>
    /// 住宅 IP 的检测计划（随机 200 组直连/链式）：每条都在完整检测的目标里（和普通节点同一条流水线），计划包含普通节点的全部项目；
    /// 链式的再多前置节点可用、出口不是前置节点两项。
    /// </summary>
    /// <param name="check">登记检查。</param>
    /// <param name="lines">线路库。</param>
    private static void ResidentialCheckPlan(Action<string, bool> check, LineStore lines)
    {
        Random random = new(20261213); // 固定种子
        string airport = lines.List()["nodes"]!.AsArray().OfType<JsonObject>().First(n => n["name"]!.GetValue<string>() == "real-1")["id"]!.GetValue<string>(); // 机场节点
        IReadOnlyList<string> ordinary = NodeCheckPlan.For(false); // 普通节点的计划
        int planBad = 0; // 计划缺项的组数
        int targetBad = 0; // 没进检测目标的组数
        for (int i = 0; i < 200; i++)
        {
            bool chain = random.Next(2) == 0; // 链式
            lines.ImportResidential($"plan{i}.example.com:{4000 + i}:u{i}:p{i}", chain ? "chain" : "direct", chain ? airport : null, 1);
            JsonObject node = lines.List()["nodes"]!.AsArray().OfType<JsonObject>().First(n => n["name"]!.GetValue<string>() == $"住宅 plan{i}.example.com:{4000 + i}"); // 住宅节点
            IReadOnlyList<string> plan = NodeCheckPlan.For(node); // 它的计划
            bool ok = ordinary.All(plan.Contains) && plan.Contains(NodeCheckPlan.ChainFrontId) == chain && plan.Contains(NodeCheckPlan.ChainExitId) == chain; // 计划对
            planBad += ok ? 0 : 1;
            targetBad += lines.CheckTargets(null).Any(t => t.Id == node["id"]!.GetValue<string>()) && (lines.ChainFront(node["id"]!.GetValue<string>()) is not null) == chain ? 0 : 1;
        }

        check($"住宅检测计划含普通节点全部项目，链式再加前置两项（200 组，违反 {planBad}）", planBad == 0);
        check($"住宅节点都在完整检测目标里，链式的前置节点查得到（违反 {targetBad}）", targetBad == 0);
    }

    /// <summary>
    /// 链式住宅并入前置链路项的规律（随机 500 组）：前置节点没通过 = 必不合格；出口等于前置节点出口 IP = 必不合格；
    /// 前置通过、出口不同、Claude 全过 = 合格；前置项一定出现在检测项里。
    /// </summary>
    /// <param name="check">登记检查。</param>
    private static void ChainApply(Action<string, bool> check)
    {
        Random random = new(20261214); // 固定种子
        int bad = 0; // 违反的组数
        for (int i = 0; i < 500; i++)
        {
            bool frontPassed = random.Next(2) == 0; // 前置节点通过
            bool sameIp = random.Next(2) == 0; // 出口等于前置出口
            JsonObject front = new() { ["state"] = frontPassed ? "passed" : "failed", ["reason"] = "x", ["exit"] = new JsonObject { ["ip"] = "198.51.100.7", ["asn"] = "AS1" } }; // 前置检测记录
            ExitInfo exit = new(sameIp ? "198.51.100.7" : "203.0.113." + random.Next(1, 250), "US", "AS2", "t"); // 链式后的出口
            JsonArray items = new(new JsonObject { ["id"] = "a", ["state"] = "ok" }); // Claude 检测页全过
            (JsonArray? merged, bool? claude, string? kind, string why) = GuardCore.ApplyChain(items, true, null, "ok", "前置", front, exit);
            JsonObject record = GuardCore.NodeCheckRecord(claude, merged, kind, why, exit, 90); // 结论
            bool passed = record["state"]!.GetValue<string>() == "passed"; // 合格
            bool hasFront = merged!.OfType<JsonObject>().Any(m => m["id"]?.GetValue<string>() == NodeCheckPlan.ChainFrontId); // 有前置项
            bad += passed == (frontPassed && !sameIp) && hasFront ? 0 : 1;
        }

        check($"链式住宅：前置没通过或出口就是前置 IP 必不合格（500 组，违反 {bad}）", bad == 0);
    }
}
