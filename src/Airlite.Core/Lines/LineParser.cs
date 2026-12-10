using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Airlite.Core.Lines;

/// <summary>线路导入的解析结果；Ignored 与 Rejected 的文字已脱敏。</summary>
/// <param name="Nodes">通过校验的节点。</param>
/// <param name="Ignored">被忽略的内容说明（顶层键、绕路字段等）。</param>
/// <param name="Rejected">被拒绝的内容及原因。</param>
public sealed record ParseResult(List<NodeDef> Nodes, List<string> Ignored, List<string> Rejected);

/// <summary>把 Clash/Mihomo YAML、Base64 订阅或明文 URI 列表解析成节点；只做离线解析，不联网。</summary>
public static partial class LineParser
{
    private const int MaxBytes = 4 * 1024 * 1024; // 输入上限 4 MB
    private const int MaxNodes = 2000; // 节点数上限

    private static readonly HashSet<string> SupportedTypes = new(StringComparer.Ordinal)
    {
        "vless", "vmess", "trojan", "ss", "ssr", "hysteria", "hysteria2", "tuic", "socks5", "http", "anytls",
    }; // 支持的节点类型

    private static readonly string[] ForbiddenKeys = ["dialer-proxy", "interface-name", "routing-mark"]; // 会让节点绕路的字段

    private static readonly HashSet<string> StringKeys = new(StringComparer.Ordinal)
    {
        "name", "type", "server", "password", "uuid", "username", "sni", "servername", "auth-str", "auth_str",
        "auth", "obfs", "obfs-password", "cipher", "flow", "network", "plugin", "protocol", "client-fingerprint",
    }; // 必须是字符串的顶层字段（YAML 里纯数字会被读成数字）

    /// <summary>匹配以 scheme:// 开头的行。</summary>
    /// <returns>正则。</returns>
    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9+.\-]*://")]
    private static partial Regex UriStart();

    /// <summary>匹配 YAML 顶层键。</summary>
    /// <returns>正则。</returns>
    [GeneratedRegex(@"(?m)^[A-Za-z][\w\-]*\s*:(\s|$)")]
    private static partial Regex YamlKey();

    /// <summary>自动识别格式并解析。</summary>
    /// <param name="content">用户给出的文本，可以是 YAML、Base64 或明文 URI 列表。</param>
    /// <returns>节点和脱敏的忽略、拒绝说明；不会抛出格式错误。</returns>
    public static ParseResult Parse(string content)
    {
        var r = new ParseResult([], [], []); // 结果
        if (Encoding.UTF8.GetByteCount(content) > MaxBytes)
        {
            r.Rejected.Add("输入超过 4 MB 上限，已拒绝");
            return r;
        }

        var text = content.TrimStart('\uFEFF').Trim(); // 去掉 BOM 与首尾空白
        if (text.Length == 0)
        {
            r.Rejected.Add("输入为空");
            return r;
        }

        ParseText(text, true, r, new HashSet<string>(StringComparer.Ordinal));
        return r;
    }

    /// <summary>判断格式并分派。</summary>
    /// <param name="text">已去空白的文本。</param>
    /// <param name="allowBase64">是否还允许按 Base64 解一层。</param>
    /// <param name="r">结果。</param>
    /// <param name="names">已用节点名。</param>
    private static void ParseText(string text, bool allowBase64, ParseResult r, HashSet<string> names)
    {
        var lines = text.Split('\n'); // 按行
        if (lines.Any(l => UriStart().IsMatch(l.Trim())))
        {
            ParseUris(lines, r, names);
        }
        else if (YamlKey().IsMatch(text))
        {
            ParseYaml(text, r, names);
        }
        else if (allowBase64 && UriNodeParser.TryDecodeBase64(text) is { } decoded)
        {
            ParseText(decoded.TrimStart('\uFEFF').Trim(), false, r, names);
        }
        else
        {
            r.Rejected.Add("无法识别的格式（不是 YAML、URI 列表或 Base64）");
        }
    }

    /// <summary>解析明文 URI 列表。</summary>
    /// <param name="lines">各行文本。</param>
    /// <param name="r">结果。</param>
    /// <param name="names">已用节点名。</param>
    private static void ParseUris(string[] lines, ParseResult r, HashSet<string> names)
    {
        var index = 0; // 第几个节点（从 1 起）
        foreach (var raw in lines)
        {
            var line = raw.Trim(); // 当前行
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            index++;
            if (r.Nodes.Count >= MaxNodes)
            {
                r.Rejected.Add($"节点数超过 {MaxNodes} 上限，第 {index} 个起未导入");
                return;
            }

            var m = UriStart().Match(line); // 协议匹配
            if (!m.Success)
            {
                r.Rejected.Add($"第 {index} 个节点：无法识别的行");
                continue;
            }

            var label = UriNodeParser.TypeLabel(m.Value[..^3]); // 类型标签
            try
            {
                Accept(index, UriNodeParser.Parse(line), r, names);
            }
            catch (NodeFormatException e)
            {
                r.Rejected.Add($"第 {index} 个节点（类型 {label}）：{e.Message}");
            }
            catch (Exception e) when (e is FormatException or ArgumentException or JsonException or InvalidOperationException)
            {
                r.Rejected.Add($"第 {index} 个节点（类型 {label}）：格式错误");
            }
        }
    }

    /// <summary>解析 Clash/Mihomo YAML，只取 proxies。</summary>
    /// <param name="text">YAML 文本。</param>
    /// <param name="r">结果。</param>
    /// <param name="names">已用节点名。</param>
    private static void ParseYaml(string text, ParseResult r, HashSet<string> names)
    {
        YamlMappingNode root; // 顶层映射
        try
        {
            var stream = new YamlStream(); // YAML 流
            stream.Load(new StringReader(text));
            root = stream.Documents.Count > 0 ? stream.Documents[0].RootNode as YamlMappingNode ?? throw new FormatException() : throw new FormatException();
        }
        catch (Exception e) when (e is YamlException or FormatException or ArgumentException)
        {
            r.Rejected.Add("YAML 解析失败");
            return;
        }

        YamlSequenceNode? proxies = null; // proxies 列表
        foreach (var kv in root.Children)
        {
            var key = (kv.Key as YamlScalarNode)?.Value ?? "?"; // 顶层键名
            if (key == "proxies")
            {
                proxies = kv.Value as YamlSequenceNode;
            }
            else
            {
                r.Ignored.Add($"已忽略顶层键 {(key.Length > 40 ? "?" : key)}");
            }
        }

        if (proxies is null)
        {
            r.Rejected.Add("YAML 中没有 proxies 列表");
            return;
        }

        var index = 0; // 第几个节点（从 1 起）
        foreach (var item in proxies.Children)
        {
            index++;
            if (r.Nodes.Count >= MaxNodes)
            {
                r.Rejected.Add($"节点数超过 {MaxNodes} 上限，第 {index} 个起未导入");
                return;
            }

            try
            {
                if (item is not YamlMappingNode || ToJson(item, 0) is not JsonObject o)
                {
                    r.Rejected.Add($"第 {index} 个节点：不是映射");
                    continue;
                }

                Accept(index, o, r, names);
            }
            catch (Exception e) when (e is FormatException or ArgumentException or InvalidOperationException)
            {
                r.Rejected.Add($"第 {index} 个节点：格式错误");
            }
        }
    }

    /// <summary>把 YAML 节点原样转成 JSON：数字、布尔保持原类型，嵌套保留。</summary>
    /// <param name="node">YAML 节点。</param>
    /// <param name="depth">当前嵌套深度。</param>
    /// <returns>对应的 JSON 节点。</returns>
    private static JsonNode? ToJson(YamlNode node, int depth)
    {
        if (depth > 32)
        {
            throw new FormatException();
        }

        switch (node)
        {
            case YamlScalarNode s:
                var v = s.Value ?? ""; // 标量文本
                if (s.Style != ScalarStyle.Plain)
                {
                    return JsonValue.Create(v);
                }

                if (v is "" or "~" or "null" or "Null" or "NULL")
                {
                    return null;
                }

                if (v is "true" or "True" or "TRUE")
                {
                    return JsonValue.Create(true);
                }

                if (v is "false" or "False" or "FALSE")
                {
                    return JsonValue.Create(false);
                }

                // 前导 0 的数字（如 short-id）保持字符串，避免丢信息
                var plainNumber = !(v.Length > 1 && v[0] == '0' && char.IsDigit(v[1])) && !(v.StartsWith("-0") && v.Length > 2 && char.IsDigit(v[2])); // 是否允许当数字
                if (plainNumber && Regex.IsMatch(v, @"^-?\d+$") && long.TryParse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l))
                {
                    return JsonValue.Create(l);
                }

                if (plainNumber && Regex.IsMatch(v, @"^-?\d+\.\d+$") && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                {
                    return JsonValue.Create(d);
                }

                return JsonValue.Create(v);
            case YamlSequenceNode q:
                var arr = new JsonArray(); // 数组
                foreach (var c in q.Children)
                {
                    arr.Add(ToJson(c, depth + 1));
                }

                return arr;
            case YamlMappingNode m:
                var obj = new JsonObject(); // 对象
                foreach (var kv in m.Children)
                {
                    obj[(kv.Key as YamlScalarNode)?.Value ?? throw new FormatException()] = ToJson(kv.Value, depth + 1);
                }

                return obj;
            default:
                throw new FormatException();
        }
    }

    /// <summary>校验一个节点并加入结果：类型、绕路字段、server、port、凭据、重名。</summary>
    /// <param name="index">节点序号（从 1 起）。</param>
    /// <param name="o">Mihomo 定义。</param>
    /// <param name="r">结果。</param>
    /// <param name="names">已用节点名。</param>
    private static void Accept(int index, JsonObject o, ParseResult r, HashSet<string> names)
    {
        var type = (o["type"] as JsonValue)?.ToString().ToLowerInvariant() ?? ""; // 节点类型
        var label = Regex.IsMatch(type, @"^[a-z0-9\-]{1,16}$") ? type : "?"; // 可安全展示的类型名
        if (!SupportedTypes.Contains(type))
        {
            r.Rejected.Add($"第 {index} 个节点（类型 {label}）：不支持的类型");
            return;
        }

        o["type"] = type;
        foreach (var key in ForbiddenKeys)
        {
            if (o.Remove(key))
            {
                r.Ignored.Add($"第 {index} 个节点（类型 {type}）：已删除绕路字段 {key}");
            }
        }

        foreach (var key in StringKeys)
        {
            if (o[key] is JsonValue jv && jv.GetValueKind() is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
            {
                o[key] = jv.GetValueKind() switch { JsonValueKind.True => "true", JsonValueKind.False => "false", _ => jv.ToString() };
            }
        }

        if (o["reality-opts"] is JsonObject ro && ro["short-id"] is JsonValue sid && sid.GetValueKind() == JsonValueKind.Number)
        {
            ro["short-id"] = sid.ToString();
        }

        var reason = Validate(o, type); // 不合格原因
        if (reason is not null)
        {
            r.Rejected.Add($"第 {index} 个节点（类型 {type}）：{reason}");
            return;
        }

        var server = o["server"]!.ToString(); // 服务器
        var port = ushort.Parse(o["port"]!.ToString(), CultureInfo.InvariantCulture); // 端口
        o["server"] = server;
        o["port"] = (int)port;

        var name = o["name"]?.ToString() ?? ""; // 节点名
        if (name.Length == 0)
        {
            name = $"{type}-{index}";
        }

        var unique = name; // 去重后的名字
        for (var n = 2; !names.Add(unique); n++)
        {
            unique = $"{name} #{n}";
        }

        o["name"] = unique;
        r.Nodes.Add(new NodeDef(unique, type, server, port, (byte)(type is "hysteria" or "hysteria2" or "tuic" or "wireguard" ? 17 : 6), o));
    }

    /// <summary>检查 server、port 和类型必需的凭据字段。</summary>
    /// <param name="o">Mihomo 定义。</param>
    /// <param name="type">节点类型。</param>
    /// <returns>不合格原因（不含任何节点内容）；合格返回 null。</returns>
    private static string? Validate(JsonObject o, string type)
    {
        if (Text(o, "server").Length == 0)
        {
            return "缺少 server";
        }

        if (!int.TryParse(Text(o, "port"), NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
        {
            return "端口无效（需为 1–65535）";
        }

        string[] required = type switch
        {
            "vless" or "vmess" or "tuic" => ["uuid"],
            "trojan" or "hysteria2" or "anytls" => ["password"],
            "ss" => ["cipher", "password"],
            "ssr" => ["cipher", "password", "protocol", "obfs"],
            _ => [],
        }; // 必需字段
        foreach (var key in required)
        {
            if (Text(o, key).Length == 0)
            {
                return $"缺少必需字段 {key}";
            }
        }

        if (type == "hysteria" && Text(o, "auth-str").Length + Text(o, "auth_str").Length + Text(o, "auth").Length == 0)
        {
            return "缺少必需字段 auth-str";
        }

        return null;
    }

    /// <summary>取字段的文本值，缺失返回空串。</summary>
    /// <param name="o">对象。</param>
    /// <param name="key">键名。</param>
    /// <returns>文本值。</returns>
    private static string Text(JsonObject o, string key) => o[key] is JsonValue v ? v.ToString().Trim() : "";
}
