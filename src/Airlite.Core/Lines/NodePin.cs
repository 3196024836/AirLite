using System.Net;
using System.Text.Json.Nodes;

namespace Airlite.Core.Lines;

/// <summary>把节点固定到某个 IP，同时保留 TLS 和传输层需要的原域名。</summary>
public static class NodePin
{
    /// <summary>住宅链式时，前一跳（机场节点）的 Mihomo 定义在节点定义里的字段名。</summary>
    public const string ChainKey = "airlite-chain";

    /// <summary>
    /// 给 Mihomo 用的完整钉 IP 方案：节点自己钉 IP；住宅链式时前一跳（机场节点）也钉 IP，
    /// 并且 Mihomo 真正直连的是前一跳，所以放行和路径核对都要用前一跳的地址、端口、传输层。
    /// </summary>
    /// <param name="node">节点（链式时 Mihomo 定义里带 <see cref="ChainKey"/>）。</param>
    /// <param name="resolve">域名解析（Guard 用 DoH，不经本机 DNS）。</param>
    /// <returns>钉好 IP 的定义和 Mihomo 唯一直连的目标。</returns>
    public static DialPlan PinForDial(NodeDef node, Func<string, IPAddress> resolve)
    {
        IPAddress address = resolve(node.Server); // 节点 IP
        JsonObject pinned = Pin(node, address); // 钉 IP 的节点
        if (pinned[ChainKey] is not JsonObject hop)
        {
            return new DialPlan(pinned, address, node.Port, node.Transport);
        }

        string hopType = hop["type"]?.GetValue<string>() ?? throw new InvalidDataException("链式前一跳缺 type"); // 前一跳类型
        string hopServer = hop["server"]?.GetValue<string>() ?? throw new InvalidDataException("链式前一跳缺 server"); // 前一跳地址
        ushort hopPort = ushort.TryParse(hop["port"]?.ToString(), out ushort parsed) && parsed > 0
            ? parsed : throw new InvalidDataException("链式前一跳端口不对"); // 前一跳端口
        NodeDef hopNode = new(hop["name"]?.GetValue<string>() ?? "chain", hopType, hopServer, hopPort, NodeDef.TransportOf(hopType), hop); // 前一跳
        IPAddress hopAddress = resolve(hopServer); // 前一跳 IP
        pinned[ChainKey] = Pin(hopNode, hopAddress);
        return new DialPlan(pinned, hopAddress, hopPort, hopNode.Transport);
    }

    /// <summary>返回 Mihomo 定义的副本，server 换成指定 IP；原 server 是域名时补齐 sni、servername、Host 等。</summary>
    /// <param name="node">原节点。</param>
    /// <param name="address">要固定的 IP。</param>
    /// <returns>新的 Mihomo 定义，不修改原节点。</returns>
    public static JsonObject Pin(NodeDef node, IPAddress address)
    {
        var o = (JsonObject)node.Mihomo.DeepClone(); // 副本
        o["server"] = address.ToString();
        if (IPAddress.TryParse(node.Server.Trim('[', ']'), out _))
        {
            return o; // 原本就是 IP，只复制
        }

        var domain = node.Server; // 要保留的原域名
        switch (node.Type)
        {
            case "trojan" or "hysteria2" or "tuic" or "anytls" or "hysteria":
                SetIfMissing(o, "sni", domain);
                break;
            case "vless" or "vmess":
                if (o["tls"]?.ToString() == "true" || o["reality-opts"] is not null)
                {
                    SetIfMissing(o, "servername", domain);
                }

                break;
            case "http" or "socks5":
                if (o["tls"]?.ToString() == "true")
                {
                    SetIfMissing(o, "sni", domain);
                }

                break;
            case "ss":
                if (HasValue(o["plugin"]) && o["plugin"]!.ToString() is "obfs" or "v2ray-plugin")
                {
                    SetIfMissing(Obj(o, "plugin-opts"), "host", domain);
                }

                break;
        }

        PinTransportHost(o, domain);
        return o;
    }

    /// <summary>按 network 补齐 ws、http、h2 的 Host。</summary>
    /// <param name="o">Mihomo 定义副本。</param>
    /// <param name="domain">原域名。</param>
    private static void PinTransportHost(JsonObject o, string domain)
    {
        switch (o["network"]?.ToString())
        {
            case "ws":
                SetHeaderHost(Obj(Obj(o, "ws-opts"), "headers"), domain, false);
                break;
            case "http":
                SetHeaderHost(Obj(Obj(o, "http-opts"), "headers"), domain, true);
                break;
            case "h2":
                var h2 = Obj(o, "h2-opts"); // h2 选项
                if (!HasValue(h2["host"]))
                {
                    h2["host"] = new JsonArray(domain);
                }

                break;
        }
    }

    /// <summary>headers 里没有 Host（不分大小写）时写入。</summary>
    /// <param name="headers">headers 对象。</param>
    /// <param name="domain">原域名。</param>
    /// <param name="asArray">http-opts 的 Host 是数组。</param>
    private static void SetHeaderHost(JsonObject headers, string domain, bool asArray)
    {
        foreach (var kv in headers)
        {
            if (string.Equals(kv.Key, "host", StringComparison.OrdinalIgnoreCase) && HasValue(kv.Value))
            {
                return; // 已显式设置，不覆盖
            }
        }

        headers["Host"] = asArray ? new JsonArray(domain) : domain;
    }

    /// <summary>取子对象，没有（或不是对象）就新建。</summary>
    /// <param name="parent">父对象。</param>
    /// <param name="key">键名。</param>
    /// <returns>子对象。</returns>
    private static JsonObject Obj(JsonObject parent, string key)
    {
        if (parent[key] is JsonObject existing)
        {
            return existing;
        }

        var created = new JsonObject(); // 新建的子对象
        parent[key] = created;
        return created;
    }

    /// <summary>键缺失或为空时才写入。</summary>
    /// <param name="o">目标对象。</param>
    /// <param name="key">键名。</param>
    /// <param name="value">要写入的值。</param>
    private static void SetIfMissing(JsonObject o, string key, string value)
    {
        if (!HasValue(o[key]))
        {
            o[key] = value;
        }
    }

    /// <summary>判断节点是否有实际内容（非 null、非空串、非空数组）。</summary>
    /// <param name="n">待判断节点。</param>
    /// <returns>有内容为 true。</returns>
    private static bool HasValue(JsonNode? n) => n switch
    {
        null => false,
        JsonArray a => a.Count > 0,
        JsonValue v => v.ToString().Length > 0,
        _ => true,
    };
}

/// <summary>Mihomo 的钉 IP 方案。</summary>
/// <param name="Pinned">钉好 IP 的 Mihomo 节点定义（链式时前一跳也已钉 IP）。</param>
/// <param name="Address">Mihomo 唯一直连的地址（链式时是前一跳）。</param>
/// <param name="Port">直连端口。</param>
/// <param name="Transport">直连传输层：6 TCP，17 UDP。</param>
public sealed record DialPlan(JsonObject Pinned, IPAddress Address, ushort Port, byte Transport);
