using System.Net;
using System.Text.Json.Nodes;

namespace Airlite.Core.Lines;

/// <summary>一个已校验的线路节点：基本信息加完整的 Mihomo proxy 定义。</summary>
/// <param name="Name">节点名，与 Mihomo 定义里的 name 一致。</param>
/// <param name="Type">协议类型，如 vless、ss。</param>
/// <param name="Server">服务器域名或 IP。</param>
/// <param name="Port">端口，1–65535。</param>
/// <param name="Transport">传输层：6 为 TCP，17 为 UDP。</param>
/// <param name="Mihomo">完整的 Mihomo proxy 定义，字段名与 Mihomo 文档一致。</param>
public sealed record NodeDef(string Name, string Type, string Server, ushort Port, byte Transport, JsonObject Mihomo)
{
    /// <summary>按协议类型判断传输层：hysteria、hysteria2、tuic、wireguard 走 UDP，其余走 TCP。</summary>
    /// <param name="type">协议类型。</param>
    /// <returns>17 为 UDP，6 为 TCP。</returns>
    public static byte TransportOf(string type) => (byte)(type is "hysteria" or "hysteria2" or "tuic" or "wireguard" ? 17 : 6);

    /// <summary>生成给界面和日志用的脱敏摘要，不含密码、uuid 和完整地址。</summary>
    /// <param name="node">要摘要的节点。</param>
    /// <returns>形如 <c>vless · hk-01 · *.example.com:443/TCP</c> 的文字。</returns>
    public static string RedactedSummary(NodeDef node)
    {
        var proto = node.Transport == 17 ? "UDP" : "TCP"; // 传输层名称
        return $"{node.Type} · {node.Name} · {MaskHost(node.Server)}:{node.Port}/{proto}";
    }

    /// <summary>脱敏服务器地址：域名只留最后两段，IP 只留首段。</summary>
    /// <param name="server">原始服务器地址。</param>
    /// <returns>脱敏后的地址。</returns>
    private static string MaskHost(string server)
    {
        var raw = server.Trim('[', ']'); // 去掉 IPv6 方括号
        if (IPAddress.TryParse(raw, out var ip))
        {
            var text = ip.ToString(); // 标准化后的 IP 文本
            return ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                ? text[..text.IndexOf('.')] + ".*"
                : text[..text.IndexOf(':')] + ":*";
        }

        var labels = raw.Split('.', StringSplitOptions.RemoveEmptyEntries); // 域名各段
        return labels.Length <= 2 ? "*." + raw : "*." + string.Join('.', labels[^2..]);
    }
}
