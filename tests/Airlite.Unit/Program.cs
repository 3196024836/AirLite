using System.Net;
using System.Text;
using System.Text.Json.Nodes;

using Airlite.Core.Lines;

// 极简断言：不引入测试框架，失败时退出码为 1。
var passed = 0; // 通过项数
var failed = 0; // 失败项数

/// <summary>记录一项断言。</summary>
void Check(string name, bool ok)
{
    if (ok)
    {
        passed++;
    }
    else
    {
        failed++;
        Console.WriteLine($"[失败] {name}");
    }
}

/// <summary>运行一组测试，未处理的异常算失败。</summary>
void Run(string name, Action body)
{
    try
    {
        body();
    }
    catch (Exception e)
    {
        failed++;
        Console.WriteLine($"[异常] {name}: {e.GetType().Name} {e.Message}");
    }
}

string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)); // 标准 Base64（带填充）
string B64Url(string s) => B64(s).TrimEnd('=').Replace('+', '-').Replace('/', '_'); // URL-safe 无填充

// 全部是编造的假数据
const string Uuid = "11111111-2222-3333-4444-555555555555"; // 假 uuid
const string Pw = "PwSecret1"; // 假密码
const string Host = "node1.secret-host.example"; // 假域名

Run("ss SIP002 + obfs 插件", () =>
{
    var r = LineParser.Parse($"ss://{B64Url("aes-256-gcm:" + Pw)}@{Host}:8388/?plugin=obfs-local%3Bobfs%3Dhttp%3Bobfs-host%3Dbing.com#SS%20One");
    Check("ss1 节点数", r.Nodes.Count == 1 && r.Rejected.Count == 0);
    var n = r.Nodes[0];
    Check("ss1 名称 URL 解码", n.Name == "SS One");
    Check("ss1 cipher/password", n.Mihomo["cipher"]!.ToString() == "aes-256-gcm" && n.Mihomo["password"]!.ToString() == Pw);
    Check("ss1 obfs 映射", n.Mihomo["plugin"]!.ToString() == "obfs" && n.Mihomo["plugin-opts"]!["mode"]!.ToString() == "http" && n.Mihomo["plugin-opts"]!["host"]!.ToString() == "bing.com");
    Check("ss1 TCP", n.Transport == 6 && n.Port == 8388);
});

Run("ss SIP002 明文 + v2ray-plugin", () =>
{
    var r = LineParser.Parse($"ss://chacha20-ietf-poly1305:{Pw}@{Host}:443?plugin=v2ray-plugin%3Btls%3Bhost%3Dcdn.example.org%3Bpath%3D%2Fws#SS Two");
    var n = r.Nodes.Single();
    Check("ss2 v2ray-plugin", n.Mihomo["plugin"]!.ToString() == "v2ray-plugin" && n.Mihomo["plugin-opts"]!["tls"]!.GetValue<bool>() && n.Mihomo["plugin-opts"]!["path"]!.ToString() == "/ws");
});

Run("ss 老式整段 base64", () =>
{
    var r = LineParser.Parse($"ss://{B64($"aes-128-gcm:{Pw}@{Host}:9000")}#Old%20Style");
    var n = r.Nodes.Single();
    Check("ss 老式 server/port/name", n.Server == Host && n.Port == 9000 && n.Name == "Old Style" && n.Mihomo["password"]!.ToString() == Pw);
});

Run("vmess JSON", () =>
{
    var json = $"{{\"v\":\"2\",\"ps\":\"vm-1\",\"add\":\"{Host}\",\"port\":\"443\",\"id\":\"{Uuid}\",\"aid\":\"0\",\"scn\":\"auto\",\"net\":\"ws\",\"host\":\"cdn.example.org\",\"path\":\"/p\",\"tls\":\"tls\",\"sni\":\"sni.example.org\"}}";
    var n = LineParser.Parse("vmess://" + B64(json)).Nodes.Single();
    Check("vmess 基本", n.Type == "vmess" && n.Port == 443 && n.Mihomo["uuid"]!.ToString() == Uuid && n.Name == "vm-1");
    Check("vmess ws/tls", n.Mihomo["network"]!.ToString() == "ws" && n.Mihomo["ws-opts"]!["headers"]!["Host"]!.ToString() == "cdn.example.org" && n.Mihomo["tls"]!.GetValue<bool>() && n.Mihomo["servername"]!.ToString() == "sni.example.org");
    Check("vmess 端口是数字", n.Mihomo["port"]!.GetValueKind() == System.Text.Json.JsonValueKind.Number);
});

Run("vless reality / ws / grpc", () =>
{
    var r = LineParser.Parse(string.Join("\n",
        $"vless://{Uuid}@{Host}:443?encryption=none&security=reality&type=tcp&flow=xtls-rprx-vision&sni=www.example.org&fp=chrome&pbk=PUBKEYabc&sid=0a1b#vl-reality",
        $"vless://{Uuid}@{Host}:443?security=tls&type=ws&path=%2Fw&host=h.example.org&sni=s.example.org#vl-ws",
        $"vless://{Uuid}@{Host}:443?security=tls&type=grpc&serviceName=gsvc#vl-grpc"));
    Check("vless 3 个", r.Nodes.Count == 3 && r.Rejected.Count == 0);
    var a = r.Nodes[0].Mihomo;
    Check("vless reality", a["flow"]!.ToString() == "xtls-rprx-vision" && a["reality-opts"]!["public-key"]!.ToString() == "PUBKEYabc" && a["reality-opts"]!["short-id"]!.ToString() == "0a1b" && a["client-fingerprint"]!.ToString() == "chrome");
    Check("vless ws", r.Nodes[1].Mihomo["ws-opts"]!["path"]!.ToString() == "/w" && r.Nodes[1].Mihomo["servername"]!.ToString() == "s.example.org");
    Check("vless grpc", r.Nodes[2].Mihomo["grpc-opts"]!["grpc-service-name"]!.ToString() == "gsvc");
});

Run("其余 URI 各一例", () =>
{
    var r = LineParser.Parse(string.Join("\n",
        $"trojan://{Pw}@{Host}:443?sni=t.example.org&allowInsecure=1#tro",
        $"hysteria2://{Pw}@{Host}:8443?sni=h.example.org&obfs=salamander&obfs-password=ob1&insecure=1#hy2a",
        $"hy2://{Pw}@{Host}:8443#hy2b",
        $"tuic://{Uuid}:{Pw}@{Host}:443?congestion_control=bbr&udp_relay_mode=native&alpn=h3&sni=t.example.org#tu",
        $"socks5://user1:{Pw}@{Host}:1080#s5",
        $"socks://{Host}:1081#s5b",
        $"http://user1:{Pw}@{Host}:8080#ht",
        $"https://user1:{Pw}@{Host}:8443#hts",
        $"anytls://{Pw}@{Host}:443?sni=a.example.org&insecure=1#at"));
    Check("各类 9 个且无拒绝", r.Nodes.Count == 9 && r.Rejected.Count == 0);
    var byName = r.Nodes.ToDictionary(n => n.Name);
    Check("trojan", byName["tro"].Mihomo["skip-cert-verify"]!.GetValue<bool>() && byName["tro"].Mihomo["sni"]!.ToString() == "t.example.org" && byName["tro"].Transport == 6);
    Check("hysteria2 UDP", byName["hy2a"].Transport == 17 && byName["hy2a"].Mihomo["obfs"]!.ToString() == "salamander" && byName["hy2a"].Mihomo["obfs-password"]!.ToString() == "ob1");
    Check("hy2 别名", byName["hy2b"].Type == "hysteria2");
    Check("tuic", byName["tu"].Transport == 17 && byName["tu"].Mihomo["uuid"]!.ToString() == Uuid && byName["tu"].Mihomo["password"]!.ToString() == Pw && byName["tu"].Mihomo["congestion-controller"]!.ToString() == "bbr");
    Check("socks5", byName["s5"].Mihomo["username"]!.ToString() == "user1" && byName["s5b"].Type == "socks5");
    Check("http/https", byName["ht"].Type == "http" && byName["hts"].Mihomo["tls"]!.GetValue<bool>());
    Check("anytls", byName["at"].Mihomo["password"]!.ToString() == Pw);
});

Run("Base64 订阅（带/不带填充，标准/URL-safe）", () =>
{
    var plain = string.Join("\n", $"trojan://{Pw}@{Host}:443#a", $"trojan://{Pw}@{Host}:444#b?"); // 第二行 ? 让长度不同
    var std = B64(plain); // 带填充
    var url = B64Url(plain); // 不带填充
    Check("b64 带填充", LineParser.Parse(std).Nodes.Count == 2);
    Check("b64 无填充 url-safe", LineParser.Parse(url).Nodes.Count == 2);
    var wrapped = string.Join("\r\n", Enumerable.Range(0, (std.Length + 39) / 40).Select(i => std.Substring(i * 40, Math.Min(40, std.Length - i * 40))));
    Check("b64 折行", LineParser.Parse(wrapped).Nodes.Count == 2);
    foreach (var extra in new[] { "x", "xy", "xyz" })
    {
        Check($"b64 填充变体 {extra}", LineParser.Parse(B64($"trojan://{Pw}@{Host}:443#{extra}")).Nodes.Single().Name == extra);
    }
});

const string Block = $$"""
    port: 7890
    mixed-port: 7891
    proxy-groups:
      - {name: g, type: select, proxies: [a]}
    rules:
      - MATCH,DIRECT
    dns: {enable: true}
    tun: {enable: true}
    listeners: []
    proxy-providers: {}
    rule-providers: {}
    proxies:
      - name: blk-trojan
        type: trojan
        server: {{Host}}
        port: 443
        password: {{Pw}}
        udp: true
        skip-cert-verify: false
        alpn: [h2, http/1.1]
        dialer-proxy: other
      - name: blk-vless
        type: vless
        server: 203.0.113.9
        port: 443
        uuid: {{Uuid}}
        tls: true
        servername: s.example.org
        reality-opts:
          public-key: PUB
          short-id: 01234567
        network: ws
        ws-opts:
          path: /x
          headers:
            Host: h.example.org
      - name: blk-wg
        type: wireguard
        server: {{Host}}
        port: 51820
    """; // 块式 YAML，含各种应忽略的顶层键

Run("YAML 块式", () =>
{
    var r = LineParser.Parse(Block);
    Check("块式节点数", r.Nodes.Count == 2);
    Check("块式 wireguard 被拒", r.Rejected.Count == 1 && r.Rejected[0].Contains("不支持的类型"));
    foreach (var k in new[] { "port", "mixed-port", "proxy-groups", "rules", "dns", "tun", "listeners", "proxy-providers", "rule-providers" })
    {
        Check($"忽略键 {k}", r.Ignored.Any(s => s.Contains("顶层键 " + k)));
    }

    Check("dialer-proxy 被删并记录", r.Ignored.Any(s => s.Contains("dialer-proxy")) && r.Nodes[0].Mihomo["dialer-proxy"] is null);
    var t = r.Nodes[0].Mihomo;
    Check("类型保持", t["port"]!.GetValueKind() == System.Text.Json.JsonValueKind.Number && t["udp"]!.GetValueKind() == System.Text.Json.JsonValueKind.True && t["skip-cert-verify"]!.GetValueKind() == System.Text.Json.JsonValueKind.False && t["alpn"] is JsonArray { Count: 2 });
    var v = r.Nodes[1].Mihomo;
    Check("嵌套保留", v["reality-opts"]!["short-id"]!.ToString() == "01234567" && v["ws-opts"]!["headers"]!["Host"]!.ToString() == "h.example.org");
    Check("Rejected/Ignored 无敏感内容", NoSecrets(r));
});

Run("YAML 流式", () =>
{
    var y = $$"""
        proxies:
          - {name: f1, type: ss, server: {{Host}}, port: 8388, cipher: aes-256-gcm, password: {{Pw}} }
          - {name: f2, type: hysteria2, server: {{Host}}, port: 443, password: {{Pw}}, sni: a.example.org}
          - {name: f3, type: ss, server: {{Host}}, port: 70000, cipher: aes-256-gcm, password: {{Pw}} }
          - {name: f4, type: vless, server: {{Host}}, port: 443}
          - {name: f5, type: trojan, server: "", port: 443, password: {{Pw}} }
          - {name: f6, type: ss, server: {{Host}}, port: 1, cipher: aes-256-gcm, password: 123456 }
        """;
    var r = LineParser.Parse(y);
    Check("流式 通过 3 个", r.Nodes.Select(n => n.Name).SequenceEqual(["f1", "f2", "f6"]));
    Check("流式 拒绝 3 个", r.Rejected.Count == 3);
    Check("数字密码转字符串", r.Nodes[2].Mihomo["password"]!.GetValueKind() == System.Text.Json.JsonValueKind.String);
    Check("hysteria2 UDP", r.Nodes[1].Transport == 17);
    Check("流式 Rejected 无敏感内容", NoSecrets(r));
});

Run("拒绝与脱敏", () =>
{
    var r = LineParser.Parse(string.Join("\n",
        $"vless://{Uuid}@{Host}:0?security=tls#p0",
        $"trojan://@{Host}:443#nopw",
        $"vless://{Uuid}@{Host}?security=tls#noport",
        $"vless://{Uuid}@:443#nohost",
        $"wireguard://{Pw}@{Host}:443#x",
        $"vless://{Uuid}@{Host}:443?security=reality#nopbk",
        $"ss://!!!notbase64!!!{Pw}"));
    Check("全部拒绝", r.Nodes.Count == 0 && r.Rejected.Count == 7);
    Check("拒绝文字不含敏感内容", NoSecrets(r));
    Check("拒绝文字有序号", r.Rejected[0].StartsWith("第 1 个节点（类型 vless）"));
});

Run("同名后缀", () =>
{
    var r = LineParser.Parse(string.Join("\n", $"trojan://{Pw}@{Host}:443#dup", $"trojan://{Pw}@{Host}:444#dup", $"trojan://{Pw}@{Host}:445#dup"));
    Check("同名 #2 #3", r.Nodes.Select(n => n.Name).SequenceEqual(["dup", "dup #2", "dup #3"]) && r.Nodes[2].Mihomo["name"]!.ToString() == "dup #3");
});

Run("NodePin", () =>
{
    var ip = IPAddress.Parse("198.51.100.7"); // 假 IP
    var ws = LineParser.Parse($"vless://{Uuid}@{Host}:443?security=tls&type=ws&path=%2Fw#v").Nodes.Single();
    var p = NodePin.Pin(ws, ip);
    Check("pin server/servername/ws Host", p["server"]!.ToString() == "198.51.100.7" && p["servername"]!.ToString() == Host && p["ws-opts"]!["headers"]!["Host"]!.ToString() == Host);
    Check("pin 不改原节点", ws.Mihomo["server"]!.ToString() == Host && ws.Mihomo["servername"] is null);
    var keep = LineParser.Parse($"vless://{Uuid}@{Host}:443?security=tls&type=ws&host=keep.example.org&sni=keep2.example.org#v").Nodes.Single();
    var pk = NodePin.Pin(keep, ip);
    Check("pin 不覆盖显式值", pk["servername"]!.ToString() == "keep2.example.org" && pk["ws-opts"]!["headers"]!["Host"]!.ToString() == "keep.example.org");
    var tro = NodePin.Pin(LineParser.Parse($"trojan://{Pw}@{Host}:443#t").Nodes.Single(), ip);
    Check("pin trojan sni", tro["sni"]!.ToString() == Host);
    var vmNoTls = NodePin.Pin(LineParser.Parse($"vless://{Uuid}@{Host}:443#v").Nodes.Single(), ip);
    Check("无 tls 不加 servername", vmNoTls["servername"] is null);
    var ss = NodePin.Pin(LineParser.Parse($"ss://aes-256-gcm:{Pw}@{Host}:443?plugin=v2ray-plugin%3Btls#s").Nodes.Single(), ip);
    Check("pin ss 插件 host", ss["plugin-opts"]!["host"]!.ToString() == Host);
    var byIp = LineParser.Parse($"trojan://{Pw}@203.0.113.9:443#i").Nodes.Single();
    var pi = NodePin.Pin(byIp, ip);
    Check("原为 IP 只换 server 不加 sni", pi["sni"] is null && pi["server"]!.ToString() == "198.51.100.7");
    var h2 = NodePin.Pin(LineParser.Parse($"vmess://{B64($"{{\"ps\":\"m\",\"add\":\"{Host}\",\"port\":443,\"id\":\"{Uuid}\",\"net\":\"h2\",\"tls\":\"tls\"}}")}").Nodes.Single(), ip);
    Check("pin h2 host + vmess servername", h2["h2-opts"]!["host"]![0]!.ToString() == Host && h2["servername"]!.ToString() == Host);
});

Run("脱敏摘要", () =>
{
    var n = LineParser.Parse($"vless://{Uuid}@hk.example.com:443?security=tls#hk-01").Nodes.Single();
    Check("摘要域名", NodeDef.RedactedSummary(n) == "vless · hk-01 · *.example.com:443/TCP");
    var i = LineParser.Parse($"hy2://{Pw}@203.0.113.9:8443#u").Nodes.Single();
    Check("摘要 IP/UDP", NodeDef.RedactedSummary(i) == "hysteria2 · u · 203.*:8443/UDP");
});

Run("输入上限", () =>
{
    var big = new string('a', 4 * 1024 * 1024 + 1);
    var r = LineParser.Parse(big);
    Check("超大输入被拒", r.Nodes.Count == 0 && r.Rejected.Count == 1);
    var many = string.Join("\n", Enumerable.Range(1, 2005).Select(i => $"trojan://{Pw}@{Host}:443#n{i}"));
    var m = LineParser.Parse(many);
    Check("节点上限 2000", m.Nodes.Count == 2000 && m.Rejected.Count == 1);
    Check("空输入/乱码", LineParser.Parse("   ").Nodes.Count == 0 && LineParser.Parse("hello world").Rejected.Count == 1);
});

Console.WriteLine($"通过 {passed} 项，失败 {failed} 项");
return failed == 0 ? 0 : 1;

/// <summary>检查拒绝与忽略文字里没有任何假密码、uuid、server。</summary>
bool NoSecrets(ParseResult r) => r.Rejected.Concat(r.Ignored).All(s =>
    !s.Contains(Pw) && !s.Contains(Uuid) && !s.Contains("secret-host") && !s.Contains("203.0.113.9") && !s.Contains("PUB"));
