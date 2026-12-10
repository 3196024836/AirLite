using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Airlite.Core.Lines;

/// <summary>节点格式错误；消息只含固定的脱敏原因。</summary>
/// <param name="message">脱敏的中文原因。</param>
internal sealed class NodeFormatException(string message) : Exception(message);

/// <summary>把单行节点 URI 转成 Mihomo proxy 定义。</summary>
internal static class UriNodeParser
{
    /// <summary>拆开后的 URI 各部分。</summary>
    /// <param name="Scheme">协议名（小写）。</param>
    /// <param name="Body">去掉片段和查询后的剩余部分。</param>
    /// <param name="UserInfo">@ 之前的部分（已 URL 解码）。</param>
    /// <param name="Host">主机。</param>
    /// <param name="Port">端口，无效为 0。</param>
    /// <param name="Query">查询参数（不分大小写，已解码）。</param>
    /// <param name="Fragment">#片段（已解码），即节点名。</param>
    private sealed record Parts(string Scheme, string Body, string UserInfo, string Host, int Port,
        Dictionary<string, string> Query, string Fragment);

    /// <summary>把 URI 协议名映射成 Mihomo type。</summary>
    /// <param name="scheme">URI 协议名。</param>
    /// <returns>Mihomo 的 type 名。</returns>
    public static string TypeLabel(string scheme) => scheme.ToLowerInvariant() switch
    {
        "hy2" => "hysteria2",
        "socks" => "socks5",
        "https" => "http",
        var s => s.Length > 16 ? "?" : s,
    };

    /// <summary>解析一行节点 URI。</summary>
    /// <param name="line">一行 URI，已去首尾空白。</param>
    /// <returns>Mihomo proxy 定义（尚未校验 server、port、凭据）。</returns>
    /// <exception cref="NodeFormatException">协议不支持或格式错误。</exception>
    public static JsonObject Parse(string line)
    {
        var schemeEnd = line.IndexOf("://", StringComparison.Ordinal); // 协议名结束位置
        var scheme = line[..schemeEnd].ToLowerInvariant(); // 协议名
        return scheme switch
        {
            "ss" => ParseSs(line),
            "vmess" => ParseVmess(line),
            "vless" => ParseVless(Split(line)),
            "trojan" => ParseTrojan(Split(line)),
            "hysteria2" or "hy2" => ParseHysteria2(Split(line)),
            "tuic" => ParseTuic(Split(line)),
            "socks5" or "socks" => ParseSocks(Split(line)),
            "http" or "https" => ParseHttp(Split(line)),
            "anytls" => ParseAnyTls(Split(line)),
            _ => throw new NodeFormatException("不支持的协议"),
        };
    }

    /// <summary>尝试解码 Base64（标准或 URL-safe，有无填充均可）。</summary>
    /// <param name="text">Base64 文本，可含空白。</param>
    /// <returns>解码后的 UTF-8 文本；失败返回 null。</returns>
    public static string? TryDecodeBase64(string text)
    {
        var sb = new StringBuilder(text.Length); // 清理后的 Base64
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c) || c == '=')
            {
                continue;
            }

            sb.Append(c switch { '-' => '+', '_' => '/', _ => c });
        }

        if (sb.Length == 0 || sb.Length % 4 == 1)
        {
            return null;
        }

        sb.Append('=', (4 - sb.Length % 4) % 4);
        try
        {
            return new UTF8Encoding(false, true).GetString(Convert.FromBase64String(sb.ToString()));
        }
        catch (Exception e) when (e is FormatException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>拆分 URI。</summary>
    /// <param name="uri">完整 URI。</param>
    /// <returns>各部分；主机端口格式错误时 Host 为空或 Port 为 0。</returns>
    private static Parts Split(string uri)
    {
        var schemeEnd = uri.IndexOf("://", StringComparison.Ordinal); // 协议名结束位置
        var scheme = uri[..schemeEnd].ToLowerInvariant(); // 协议名
        var rest = uri[(schemeEnd + 3)..]; // 协议名之后的部分
        var fragment = ""; // 节点名
        var hash = rest.IndexOf('#'); // 片段起点
        if (hash >= 0)
        {
            fragment = Unescape(rest[(hash + 1)..]);
            rest = rest[..hash];
        }

        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // 查询参数
        var q = rest.IndexOf('?'); // 查询起点
        if (q >= 0)
        {
            foreach (var pair in rest[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('='); // 键值分隔
                query[Unescape(eq < 0 ? pair : pair[..eq])] = eq < 0 ? "" : Unescape(pair[(eq + 1)..]);
            }

            rest = rest[..q];
        }

        var body = rest; // 剩余部分（ss 老式写法要用）
        var slash = rest.IndexOf('/'); // 路径起点
        if (slash >= 0)
        {
            rest = rest[..slash];
        }

        var at = rest.LastIndexOf('@'); // 用户信息结束
        var userInfo = at >= 0 ? Unescape(rest[..at]) : ""; // 用户信息
        var hostPort = rest[(at + 1)..]; // 主机端口
        string host; // 主机
        string portText; // 端口文本
        if (hostPort.StartsWith('['))
        {
            var close = hostPort.IndexOf(']'); // IPv6 结束括号
            if (close < 0)
            {
                throw new NodeFormatException("地址格式错误");
            }

            host = hostPort[1..close];
            portText = hostPort[(close + 1)..].TrimStart(':');
        }
        else
        {
            var colon = hostPort.LastIndexOf(':'); // 端口分隔
            host = colon < 0 ? hostPort : hostPort[..colon];
            portText = colon < 0 ? "" : hostPort[(colon + 1)..];
        }

        _ = int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var port); // 无效端口得 0
        return new Parts(scheme, body, userInfo, host, port, query, fragment);
    }

    /// <summary>URL 解码；非法转义时原样返回。</summary>
    /// <param name="s">待解码文本。</param>
    /// <returns>解码结果。</returns>
    private static string Unescape(string s)
    {
        try
        {
            return Uri.UnescapeDataString(s);
        }
        catch (UriFormatException)
        {
            return s;
        }
    }

    /// <summary>创建节点骨架。</summary>
    /// <param name="p">URI 各部分。</param>
    /// <param name="type">Mihomo type。</param>
    /// <returns>含 name、type、server、port 的对象。</returns>
    private static JsonObject Base(Parts p, string type) => new()
    {
        ["name"] = p.Fragment,
        ["type"] = type,
        ["server"] = p.Host,
        ["port"] = p.Port,
    };

    /// <summary>非空才写入字符串字段。</summary>
    /// <param name="o">目标对象。</param>
    /// <param name="key">键名。</param>
    /// <param name="value">值。</param>
    private static void Put(JsonObject o, string key, string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            o[key] = value;
        }
    }

    /// <summary>取查询参数，没有则返回空串。</summary>
    /// <param name="p">URI 各部分。</param>
    /// <param name="keys">候选键名，按顺序取第一个非空的。</param>
    /// <returns>参数值。</returns>
    private static string Q(Parts p, params string[] keys)
    {
        foreach (var k in keys)
        {
            if (p.Query.TryGetValue(k, out var v) && v.Length > 0)
            {
                return v;
            }
        }

        return "";
    }

    /// <summary>判断查询参数是否为真（1 或 true）。</summary>
    /// <param name="p">URI 各部分。</param>
    /// <param name="keys">候选键名。</param>
    /// <returns>为真则 true。</returns>
    private static bool Flag(Parts p, params string[] keys) => Q(p, keys) is "1" or "true" or "True";

    /// <summary>把逗号分隔的 alpn 写成数组。</summary>
    /// <param name="o">目标对象。</param>
    /// <param name="alpn">逗号分隔文本。</param>
    private static void PutAlpn(JsonObject o, string alpn)
    {
        if (alpn.Length > 0)
        {
            var arr = new JsonArray(); // alpn 数组
            foreach (var a in alpn.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                arr.Add(a.Trim());
            }

            o["alpn"] = arr;
        }
    }

    /// <summary>按传输类型写入 network 与对应选项。</summary>
    /// <param name="o">目标对象。</param>
    /// <param name="net">传输类型：tcp、ws、grpc、h2、http。</param>
    /// <param name="host">Host 头。</param>
    /// <param name="path">路径。</param>
    /// <param name="service">grpc 服务名。</param>
    /// <param name="headerType">伪装类型，tcp 配 http 时走 http 传输。</param>
    private static void ApplyTransport(JsonObject o, string net, string host, string path, string service, string headerType)
    {
        switch (net.ToLowerInvariant())
        {
            case "" or "tcp" or "raw":
                if (headerType == "http")
                {
                    ApplyHttp(o, host, path);
                }

                break;
            case "http":
                ApplyHttp(o, host, path);
                break;
            case "ws" or "websocket":
                o["network"] = "ws";
                var ws = new JsonObject(); // ws 选项
                Put(ws, "path", path);
                if (host.Length > 0)
                {
                    ws["headers"] = new JsonObject { ["Host"] = host };
                }

                if (ws.Count > 0)
                {
                    o["ws-opts"] = ws;
                }

                break;
            case "grpc":
                o["network"] = "grpc";
                if (service.Length > 0)
                {
                    o["grpc-opts"] = new JsonObject { ["grpc-service-name"] = service };
                }

                break;
            case "h2":
                o["network"] = "h2";
                var h2 = new JsonObject(); // h2 选项
                if (host.Length > 0)
                {
                    h2["host"] = new JsonArray(host);
                }

                Put(h2, "path", path);
                if (h2.Count > 0)
                {
                    o["h2-opts"] = h2;
                }

                break;
            default:
                throw new NodeFormatException("不支持的传输方式");
        }
    }

    /// <summary>写入 http 伪装传输。</summary>
    /// <param name="o">目标对象。</param>
    /// <param name="host">Host 头。</param>
    /// <param name="path">路径。</param>
    private static void ApplyHttp(JsonObject o, string host, string path)
    {
        o["network"] = "http";
        var http = new JsonObject { ["method"] = "GET", ["path"] = new JsonArray(path.Length > 0 ? path : "/") }; // http 选项
        if (host.Length > 0)
        {
            http["headers"] = new JsonObject { ["Host"] = new JsonArray(host) };
        }

        o["http-opts"] = http;
    }

    /// <summary>解析 ss:// （SIP002 与老式整段 Base64 两种）。</summary>
    /// <param name="line">完整 URI。</param>
    /// <returns>Mihomo 定义。</returns>
    private static JsonObject ParseSs(string line)
    {
        var p = Split(line); // 先按通用格式拆
        string method, password, host; // 加密方法、密码、主机
        int port; // 端口
        if (p.Body.Contains('@'))
        {
            // SIP002：userinfo 是 base64(method:pass) 或明文 method:pass
            var user = p.UserInfo; // 用户信息
            if (!user.Contains(':'))
            {
                user = TryDecodeBase64(user) ?? throw new NodeFormatException("凭据编码错误");
            }

            var c = user.IndexOf(':'); // 方法与密码分隔
            if (c < 0)
            {
                throw new NodeFormatException("凭据格式错误");
            }

            (method, password, host, port) = (user[..c], user[(c + 1)..], p.Host, p.Port);
        }
        else
        {
            // 老式：整段 base64(method:pass@host:port)
            var decoded = TryDecodeBase64(p.Body.TrimEnd('/')) ?? throw new NodeFormatException("整段编码错误"); // 解码内容
            var at = decoded.LastIndexOf('@'); // 凭据与地址分隔
            var c = decoded.IndexOf(':'); // 方法与密码分隔
            if (at < 0 || c < 0 || c > at)
            {
                throw new NodeFormatException("凭据格式错误");
            }

            var inner = Split("ss://" + decoded[(at + 1)..]); // 复用地址拆分
            (method, password, host, port) = (decoded[..c], decoded[(c + 1)..at], inner.Host, inner.Port);
        }

        var o = Base(p with { Host = host, Port = port }, "ss"); // 节点
        o["cipher"] = method;
        o["password"] = password;
        var plugin = Q(p, "plugin"); // plugin 参数
        if (plugin.Length > 0)
        {
            ApplySsPlugin(o, plugin);
        }

        return o;
    }

    /// <summary>映射 ss 的 plugin 参数。</summary>
    /// <param name="o">目标对象。</param>
    /// <param name="plugin">形如 obfs-local;obfs=http;obfs-host=x 的值。</param>
    private static void ApplySsPlugin(JsonObject o, string plugin)
    {
        var parts = plugin.Split(';', StringSplitOptions.RemoveEmptyEntries); // 插件名与参数
        var kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // 插件参数
        foreach (var part in parts.Skip(1))
        {
            var eq = part.IndexOf('='); // 键值分隔
            kv[eq < 0 ? part : part[..eq]] = eq < 0 ? "" : part[(eq + 1)..];
        }

        string Get(string key) => kv.TryGetValue(key, out var v) ? v : ""; // 取参数

        var opts = new JsonObject(); // plugin-opts
        switch (parts.Length > 0 ? parts[0] : "")
        {
            case "obfs-local" or "simple-obfs" or "obfs":
                o["plugin"] = "obfs";
                Put(opts, "mode", Get("obfs"));
                Put(opts, "host", Get("obfs-host"));
                break;
            case "v2ray-plugin":
                o["plugin"] = "v2ray-plugin";
                opts["mode"] = Get("mode").Length > 0 ? Get("mode") : "websocket";
                if (kv.ContainsKey("tls"))
                {
                    opts["tls"] = true;
                }

                Put(opts, "host", Get("host"));
                Put(opts, "path", Get("path"));
                if (kv.ContainsKey("mux"))
                {
                    opts["mux"] = true;
                }

                break;
            default:
                throw new NodeFormatException("不支持的 ss 插件");
        }

        o["plugin-opts"] = opts;
    }

    /// <summary>解析 vmess://（Base64 JSON，v2rayN 格式）。</summary>
    /// <param name="line">完整 URI。</param>
    /// <returns>Mihomo 定义。</returns>
    private static JsonObject ParseVmess(string line)
    {
        var json = TryDecodeBase64(line[8..].Split('#')[0].Trim()) ?? throw new NodeFormatException("编码错误"); // JSON 文本
        var j = JsonNode.Parse(json) as JsonObject ?? throw new NodeFormatException("内容不是 JSON 对象"); // v2rayN 对象
        string S(string key) => j[key] is JsonValue v ? v.ToString() : ""; // 取字符串字段

        _ = int.TryParse(S("port"), NumberStyles.None, CultureInfo.InvariantCulture, out var port); // 端口可能是字符串
        _ = int.TryParse(S("aid"), NumberStyles.None, CultureInfo.InvariantCulture, out var aid); // alterId
        var o = new JsonObject
        {
            ["name"] = S("ps"),
            ["type"] = "vmess",
            ["server"] = S("add"),
            ["port"] = port,
            ["uuid"] = S("id"),
            ["alterId"] = aid,
            ["cipher"] = S("scy").Length > 0 ? S("scy") : "auto",
        };
        ApplyTransport(o, S("net"), S("host"), S("path"), S("path"), S("type"));
        if (S("tls") == "tls")
        {
            o["tls"] = true;
            Put(o, "servername", S("sni"));
            PutAlpn(o, S("alpn"));
        }

        Put(o, "client-fingerprint", S("fp"));
        return o;
    }

    /// <summary>解析 vless://。</summary>
    /// <param name="p">URI 各部分。</param>
    /// <returns>Mihomo 定义。</returns>
    private static JsonObject ParseVless(Parts p)
    {
        var o = Base(p, "vless"); // 节点
        o["uuid"] = p.UserInfo;
        var security = Q(p, "security").ToLowerInvariant(); // 安全类型
        ApplyTransport(o, Q(p, "type"), Q(p, "host"), Q(p, "path"), Q(p, "serviceName"), Q(p, "headerType"));
        Put(o, "flow", Q(p, "flow"));
        if (security is "tls" or "reality")
        {
            o["tls"] = true;
            Put(o, "servername", Q(p, "sni"));
            Put(o, "client-fingerprint", Q(p, "fp"));
            PutAlpn(o, Q(p, "alpn"));
            if (Flag(p, "allowInsecure", "insecure"))
            {
                o["skip-cert-verify"] = true;
            }
        }

        if (security == "reality")
        {
            if (Q(p, "pbk").Length == 0)
            {
                throw new NodeFormatException("reality 缺少公钥");
            }

            var reality = new JsonObject { ["public-key"] = Q(p, "pbk") }; // reality 选项
            Put(reality, "short-id", Q(p, "sid"));
            o["reality-opts"] = reality;
        }
        else if (security is not ("" or "none" or "tls"))
        {
            throw new NodeFormatException("不支持的 security");
        }

        return o;
    }

    /// <summary>解析 trojan://。</summary>
    /// <param name="p">URI 各部分。</param>
    /// <returns>Mihomo 定义。</returns>
    private static JsonObject ParseTrojan(Parts p)
    {
        var o = Base(p, "trojan"); // 节点
        o["password"] = p.UserInfo;
        Put(o, "sni", Q(p, "sni", "peer"));
        PutAlpn(o, Q(p, "alpn"));
        Put(o, "client-fingerprint", Q(p, "fp"));
        if (Flag(p, "allowInsecure", "insecure"))
        {
            o["skip-cert-verify"] = true;
        }

        ApplyTransport(o, Q(p, "type"), Q(p, "host"), Q(p, "path"), Q(p, "serviceName"), Q(p, "headerType"));
        return o;
    }

    /// <summary>解析 hysteria2:// 与 hy2://。</summary>
    /// <param name="p">URI 各部分。</param>
    /// <returns>Mihomo 定义。</returns>
    private static JsonObject ParseHysteria2(Parts p)
    {
        var o = Base(p, "hysteria2"); // 节点
        o["password"] = p.UserInfo;
        Put(o, "sni", Q(p, "sni"));
        PutAlpn(o, Q(p, "alpn"));
        Put(o, "ports", Q(p, "mport"));
        Put(o, "obfs", Q(p, "obfs"));
        Put(o, "obfs-password", Q(p, "obfs-password"));
        if (Flag(p, "insecure", "allowInsecure"))
        {
            o["skip-cert-verify"] = true;
        }

        return o;
    }

    /// <summary>解析 tuic://（uuid:password@host:port）。</summary>
    /// <param name="p">URI 各部分。</param>
    /// <returns>Mihomo 定义。</returns>
    private static JsonObject ParseTuic(Parts p)
    {
        var o = Base(p, "tuic"); // 节点
        var c = p.UserInfo.IndexOf(':'); // uuid 与密码分隔
        o["uuid"] = c < 0 ? p.UserInfo : p.UserInfo[..c];
        if (c >= 0)
        {
            o["password"] = p.UserInfo[(c + 1)..];
        }

        Put(o, "sni", Q(p, "sni"));
        PutAlpn(o, Q(p, "alpn"));
        Put(o, "congestion-controller", Q(p, "congestion_control", "congestion-controller"));
        Put(o, "udp-relay-mode", Q(p, "udp_relay_mode", "udp-relay-mode"));
        if (Flag(p, "allow_insecure", "allowInsecure", "insecure"))
        {
            o["skip-cert-verify"] = true;
        }

        if (Flag(p, "disable_sni"))
        {
            o["disable-sni"] = true;
        }

        return o;
    }

    /// <summary>解析 socks5:// 与 socks://。</summary>
    /// <param name="p">URI 各部分。</param>
    /// <returns>Mihomo 定义。</returns>
    private static JsonObject ParseSocks(Parts p)
    {
        var o = Base(p, "socks5"); // 节点
        ApplyUserPass(o, p.UserInfo);
        return o;
    }

    /// <summary>解析 http:// 与 https:// 代理节点。</summary>
    /// <param name="p">URI 各部分。</param>
    /// <returns>Mihomo 定义。</returns>
    private static JsonObject ParseHttp(Parts p)
    {
        var o = Base(p, "http"); // 节点
        ApplyUserPass(o, p.UserInfo);
        if (p.Scheme == "https")
        {
            o["tls"] = true;
        }

        return o;
    }

    /// <summary>解析 anytls://。</summary>
    /// <param name="p">URI 各部分。</param>
    /// <returns>Mihomo 定义。</returns>
    private static JsonObject ParseAnyTls(Parts p)
    {
        var o = Base(p, "anytls"); // 节点
        o["password"] = p.UserInfo;
        Put(o, "sni", Q(p, "sni"));
        PutAlpn(o, Q(p, "alpn"));
        Put(o, "client-fingerprint", Q(p, "fp"));
        if (Flag(p, "insecure", "allowInsecure"))
        {
            o["skip-cert-verify"] = true;
        }

        return o;
    }

    /// <summary>把 user:pass 写入 username、password。</summary>
    /// <param name="o">目标对象。</param>
    /// <param name="userInfo">用户信息。</param>
    private static void ApplyUserPass(JsonObject o, string userInfo)
    {
        if (userInfo.Length == 0)
        {
            return;
        }

        var c = userInfo.IndexOf(':'); // 用户名与密码分隔
        Put(o, "username", c < 0 ? userInfo : userInfo[..c]);
        if (c >= 0)
        {
            Put(o, "password", userInfo[(c + 1)..]);
        }
    }
}
