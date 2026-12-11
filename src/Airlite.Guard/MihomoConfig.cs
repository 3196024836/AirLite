using System.Text;
using System.Text.Json.Nodes;

namespace Airlite.Guard;

/// <summary>
/// 生成工作区 Mihomo 配置（§5.4）：只有一个入口（127.0.0.1 上的 mixed 端口，带随机用户名密码）、只有一个已钉 IP 的节点、
/// 规则只有 MATCH；DNS、IPv6、TUN、局域网、外部控制器、GEO 数据全关。配置只在内存里，用环境变量交给 Mihomo，不落盘、不进命令行。
/// </summary>
internal static class MihomoConfig
{
    public const string EnvName = "CLASH_CONFIG_STRING"; // Mihomo 读取配置的环境变量（base64）
    public const string NodeName = "airlite-node"; // 配置里出口节点的名字
    public const string ChainName = "airlite-chain"; // 住宅链式时，前一跳（机场节点）的名字

    /// <summary>生成配置 JSON（JSON 也是合法 YAML）。</summary>
    /// <param name="pinnedNode">已钉 IP 的节点定义。</param>
    /// <param name="port">入口端口。</param>
    /// <param name="user">入口用户名。</param>
    /// <param name="password">入口密码。</param>
    /// <param name="interfaceName">出站绑定的物理网卡名（null = 不绑定，只用于本机测试节点）。</param>
    /// <param name="relay">反代入口（阶段 4，03 §7.1）：端口 + 一次性用户名密码；null = 不开。</param>
    /// <returns>配置。</returns>
    public static JsonObject Build(JsonObject pinnedNode, ushort port, string user, string password, string? interfaceName = null,
        (ushort Port, string User, string Password)? relay = null)
    {
        JsonObject node = pinnedNode.DeepClone().AsObject(); // 节点副本
        node["name"] = NodeName;
        node.Remove("interface-name"); // 节点自带的绑定一律作废，只认顶层
        node.Remove("dialer-proxy"); // 前一跳只由下面的链式字段决定
        JsonObject? chain = null; // 住宅链式的前一跳（机场节点）
        if (node[LineStore.ChainKey] is JsonObject hop)
        {
            node.Remove(LineStore.ChainKey);
            chain = hop.DeepClone().AsObject();
            chain["name"] = ChainName;
            chain.Remove("interface-name");
            chain.Remove("dialer-proxy");
            node["dialer-proxy"] = ChainName; // 住宅节点的连接经机场节点出去
        }
        JsonObject config = new()
        {
            ["mixed-port"] = port,
            ["bind-address"] = "127.0.0.1",
            ["allow-lan"] = false,
            ["authentication"] = new JsonArray($"{user}:{password}"),
            ["skip-auth-prefixes"] = new JsonArray(),
            ["mode"] = "rule",
            ["log-level"] = "warning",
            ["ipv6"] = false,
            ["unified-delay"] = false,
            ["tcp-concurrent"] = false,
            ["find-process-mode"] = "off",
            ["geodata-mode"] = false,
            ["geo-auto-update"] = false,
            ["dns"] = new JsonObject { ["enable"] = false, ["ipv6"] = false },
            ["tun"] = new JsonObject { ["enable"] = false },
            ["profile"] = new JsonObject { ["store-selected"] = false, ["store-fake-ip"] = false },
            ["proxies"] = chain is null ? new JsonArray(node) : new JsonArray(node, chain),
            ["rules"] = new JsonArray($"MATCH,{NodeName}"),
        }; // 配置
        if (relay is { } r)
        {
            // 反代专用入口：同一节点，单独端口和账号，浏览器那边的账号不能用在这里。
            config["listeners"] = new JsonArray(new JsonObject
            {
                ["name"] = "airlite-relay",
                ["type"] = "mixed",
                ["listen"] = "127.0.0.1",
                ["port"] = r.Port,
                ["users"] = new JsonArray(new JsonObject { ["username"] = r.User, ["password"] = r.Password }),
                ["proxy"] = NodeName,
            });
        }

        if (interfaceName is not null)
        {
            config["interface-name"] = interfaceName; // 出站走物理网卡，绕开外层 TUN（D13）
            if (chain is null)
            {
                node["interface-name"] = interfaceName;
            }
            else
            {
                chain["interface-name"] = interfaceName; // 链式：只有第一跳（机场节点）直接走物理网卡
            }
        }

        return config;
    }

    /// <summary>编码成环境变量值（base64）。</summary>
    /// <param name="config">配置。</param>
    /// <returns>base64 文本。</returns>
    public static string Encode(JsonObject config) => Convert.ToBase64String(Encoding.UTF8.GetBytes(config.ToJsonString()));
}
