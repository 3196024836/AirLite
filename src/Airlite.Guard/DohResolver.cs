using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace Airlite.Guard;

/// <summary>
/// 节点域名预解析（§5.2）：Guard 用 DoH（RFC 8484，服务器写成 IP，不经过系统 DNS 和本机代理）把节点域名解析成 IPv4，
/// 再把节点钉到这个 IP 上（WFP 放行按 IP 开）。浏览器和 Mihomo 都不做本地 DNS。
/// </summary>
internal sealed class DohResolver : IDisposable
{
    // 非公网 IPv4 段（RFC 6890 等）：节点落在这些段里，流量就会进本机（宿主 Clash 的端口、fake-ip 198.18/15）或局域网，
    // 出口不再由节点决定。
    private static readonly (uint Network, int Bits)[] NonPublic =
    [
        (0x00000000, 8), // 0.0.0.0/8 本网络
        (0x0A000000, 8), // 10/8 私网
        (0x64400000, 10), // 100.64/10 运营商级 NAT（也是 Tailscale 段）
        (0x7F000000, 8), // 127/8 回环
        (0xA9FE0000, 16), // 169.254/16 链路本地
        (0xAC100000, 12), // 172.16/12 私网
        (0xC0000000, 24), // 192.0.0/24 协议分配
        (0xC0000200, 24), // 192.0.2/24 文档
        (0xC0586300, 24), // 192.88.99/24 6to4 中继（已废弃）
        (0xC0A80000, 16), // 192.168/16 私网
        (0xC6120000, 15), // 198.18/15 测评段（Clash fake-ip 默认就在这里）
        (0xC6336400, 24), // 198.51.100/24 文档
        (0xCB007100, 24), // 203.0.113/24 文档
        (0xE0000000, 4), // 224/4 组播
        (0xF0000000, 4), // 240/4 保留（含 255.255.255.255 广播）
    ];

    private readonly IReadOnlyList<string> servers; // DoH 服务器
    private readonly bool allowLocal; // 是否允许非公网节点（只给测试策略和开发实例：假机场在 127.0.0.1）
    private readonly HttpClient http = new(new SocketsHttpHandler { UseProxy = false })
    {
        Timeout = TimeSpan.FromSeconds(5),
    }; // 直连客户端

    /// <summary>创建解析器。</summary>
    /// <param name="servers">DoH 地址列表（按顺序尝试）。</param>
    /// <param name="allowLocal">是否允许解析出非公网地址（正式运行必须为 false）。</param>
    public DohResolver(IReadOnlyList<string> servers, bool allowLocal)
    {
        this.servers = servers;
        this.allowLocal = allowLocal;
    }

    /// <summary>释放。</summary>
    public void Dispose() => http.Dispose();

    /// <summary>解析成一个公网 IPv4。本身就是 IP 时直接核对；不接受 IPv6（工作区禁用 IPv6）。</summary>
    /// <param name="host">域名或 IP。</param>
    /// <returns>IPv4 地址。</returns>
    public IPAddress Resolve(string host)
    {
        if (IPAddress.TryParse(host.Trim('[', ']'), out IPAddress? literal))
        {
            return literal.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                ? RequirePublic(literal, allowLocal)
                : throw new InvalidDataException("节点是 IPv6 地址，工作区不走 IPv6");
        }

        List<string> errors = []; // 每个服务器的失败原因
        foreach (string server in servers)
        {
            try
            {
                List<IPAddress> answers = Query(server, host); // 结果
                if (answers.Count > 0)
                {
                    return RequirePublic(answers[0], allowLocal);
                }

                errors.Add($"{server}: 无 A 记录");
            }
            catch (Exception error) when (error is HttpRequestException or TaskCanceledException or InvalidDataException)
            {
                errors.Add($"{server}: {error.Message}");
            }
        }

        throw new InvalidDataException($"节点域名解析失败：{string.Join("；", errors)}");
    }

    /// <summary>是不是公网单播 IPv4（不在 <see cref="NonPublic"/> 任何一段里）。</summary>
    /// <param name="address">IPv4 地址。</param>
    /// <returns>是公网返回 true。</returns>
    internal static bool IsPublicV4(IPAddress address)
    {
        uint value = BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes()); // 地址数值
        return !NonPublic.Any(r => value >> (32 - r.Bits) == r.Network >> (32 - r.Bits));
    }

    /// <summary>节点地址必须是公网：否则 Mihomo 会被放行连进本机或局域网，出口不由节点决定。</summary>
    /// <param name="address">IPv4 地址。</param>
    /// <param name="allowLocal">是否允许非公网（测试策略）。</param>
    /// <returns>原地址。</returns>
    internal static IPAddress RequirePublic(IPAddress address, bool allowLocal) =>
        allowLocal || IsPublicV4(address)
            ? address
            : throw new InvalidDataException($"节点地址 {address} 不是公网地址（本机、局域网或保留段），不放行：出口会绕过节点");

    /// <summary>发一次 DoH POST 查询 A 记录。</summary>
    /// <param name="server">DoH 地址。</param>
    /// <param name="host">域名。</param>
    /// <returns>A 记录。</returns>
    private List<IPAddress> Query(string server, string host)
    {
        using ByteArrayContent body = new(BuildQuery(host)); // 请求体
        body.Headers.ContentType = new MediaTypeHeaderValue("application/dns-message");
        using HttpRequestMessage request = new(HttpMethod.Post, server) { Content = body }; // 请求
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/dns-message"));
        using HttpResponseMessage response = http.Send(request); // 响应
        response.EnsureSuccessStatusCode();
        byte[] answer = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult(); // 应答
        return ParseAnswers(answer);
    }

    /// <summary>构造 DNS 查询报文（ID 0，递归，A/IN）。</summary>
    /// <param name="host">域名。</param>
    /// <returns>报文。</returns>
    internal static byte[] BuildQuery(string host)
    {
        using MemoryStream stream = new(); // 报文
        stream.Write([0, 0, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0]);
        foreach (string label in host.TrimEnd('.').Split('.'))
        {
            byte[] bytes = Encoding.ASCII.GetBytes(new IdnMapping().GetAscii(label)); // 标签
            if (bytes.Length is 0 or > 63)
            {
                throw new InvalidDataException("域名格式不对");
            }

            stream.WriteByte((byte)bytes.Length);
            stream.Write(bytes);
        }

        stream.Write([0, 0, 1, 0, 1]);
        return stream.ToArray();
    }

    /// <summary>解析应答里的 A 记录。</summary>
    /// <param name="message">应答报文。</param>
    /// <returns>地址列表。</returns>
    internal static List<IPAddress> ParseAnswers(byte[] message)
    {
        if (message.Length < 12)
        {
            throw new InvalidDataException("DNS 应答太短");
        }

        int rcode = message[3] & 0x0F; // 应答码
        if (rcode != 0)
        {
            throw new InvalidDataException($"DNS 应答码 {rcode}");
        }

        int questions = BinaryPrimitives.ReadUInt16BigEndian(message.AsSpan(4)); // 问题数
        int answers = BinaryPrimitives.ReadUInt16BigEndian(message.AsSpan(6)); // 回答数
        int offset = 12; // 读取位置
        for (int i = 0; i < questions; i++)
        {
            offset = SkipName(message, offset) + 4;
        }

        List<IPAddress> result = []; // 结果
        for (int i = 0; i < answers; i++)
        {
            offset = SkipName(message, offset);
            int type = BinaryPrimitives.ReadUInt16BigEndian(message.AsSpan(offset)); // 记录类型
            int length = BinaryPrimitives.ReadUInt16BigEndian(message.AsSpan(offset + 8)); // 数据长度
            offset += 10;
            if (type == 1 && length == 4)
            {
                result.Add(new IPAddress(message.AsSpan(offset, 4)));
            }

            offset += length;
        }

        return result;
    }

    /// <summary>跳过一个（可能压缩的）域名。</summary>
    /// <param name="message">报文。</param>
    /// <param name="offset">起点。</param>
    /// <returns>域名之后的位置。</returns>
    private static int SkipName(byte[] message, int offset)
    {
        while (true)
        {
            byte length = message[offset]; // 标签长度
            if (length == 0)
            {
                return offset + 1;
            }

            if ((length & 0xC0) == 0xC0)
            {
                return offset + 2;
            }

            offset += length + 1;
        }
    }
}
