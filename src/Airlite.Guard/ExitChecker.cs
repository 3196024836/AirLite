using System.Net;
using System.Text.Json.Nodes;

namespace Airlite.Guard;

/// <summary>一个出口查询端点。</summary>
/// <param name="Kind">格式：cf-trace（ip=/loc= 文本）或 ipinfo（JSON：ip/country/org）。</param>
/// <param name="Url">地址。</param>
internal sealed record ExitEndpoint(string Kind, string Url);

/// <summary>一次出口查询结果。</summary>
/// <param name="Ip">出口 IP。</param>
/// <param name="Country">国家/地区两位代码。</param>
/// <param name="Asn">ASN（如 AS13335，cf-trace 没有）。</param>
/// <param name="Source">端点地址。</param>
/// <param name="Timezone">IANA 时区（ipinfo 才有）。</param>
internal sealed record ExitInfo(string Ip, string? Country, string? Asn, string Source, string? Timezone = null);

/// <summary>
/// 出口核对（§8）：Guard 自己通过本工作区的 Mihomo 入口（带口令）去问出口查询端点。
/// 完整核对要两个独立端点结果一致；快速探测只问第一个端点。每次都新建连接，免得复用旧隧道看不到出口变化。
/// </summary>
internal sealed class ExitChecker : IDisposable
{
    private readonly IReadOnlyList<ExitEndpoint> endpoints; // 端点
    private readonly HttpClient http; // 走工作区入口的客户端

    /// <summary>创建核对器。</summary>
    /// <param name="port">工作区入口端口。</param>
    /// <param name="user">入口用户名。</param>
    /// <param name="password">入口密码。</param>
    /// <param name="endpoints">端点（至少 2 个）。</param>
    public ExitChecker(ushort port, string user, string password, IReadOnlyList<ExitEndpoint> endpoints)
    {
        this.endpoints = endpoints;
        WebProxy proxy = new($"http://127.0.0.1:{port}") { Credentials = new NetworkCredential(user, password) }; // 入口
        http = new HttpClient(new SocketsHttpHandler
        {
            Proxy = proxy,
            UseProxy = true,
            PooledConnectionLifetime = TimeSpan.Zero,
            AllowAutoRedirect = false,
        });
        http.DefaultRequestHeaders.UserAgent.ParseAdd("AirLite-ExitCheck/1");
    }

    /// <summary>释放。</summary>
    public void Dispose() => http.Dispose();

    /// <summary>快速探测：只问第一个端点。</summary>
    /// <param name="timeout">超时。</param>
    /// <returns>结果。</returns>
    public ExitInfo Probe(TimeSpan timeout) => Fetch(endpoints[0], timeout);

    /// <summary>完整核对：问前两个端点，IP 必须一致；国家取有的那个，两个都有就要一致。</summary>
    /// <param name="timeout">每个端点的超时。</param>
    /// <returns>合并后的结果。</returns>
    public ExitInfo Full(TimeSpan timeout)
    {
        ExitInfo first = Fetch(endpoints[0], timeout); // 端点一
        ExitInfo second = Fetch(endpoints[1], timeout); // 端点二
        if (first.Ip != second.Ip)
        {
            throw new ExitMismatchException($"两个出口端点结果不一致：{first.Ip} / {second.Ip}");
        }

        if (first.Country is not null && second.Country is not null
            && !first.Country.Equals(second.Country, StringComparison.OrdinalIgnoreCase))
        {
            throw new ExitMismatchException($"两个出口端点国家不一致：{first.Country} / {second.Country}");
        }

        return new ExitInfo(first.Ip, first.Country ?? second.Country, first.Asn ?? second.Asn, $"{first.Source} + {second.Source}",
            first.Timezone ?? second.Timezone);
    }

    /// <summary>问一个端点。</summary>
    /// <param name="endpoint">端点。</param>
    /// <param name="timeout">超时。</param>
    /// <returns>结果。</returns>
    private ExitInfo Fetch(ExitEndpoint endpoint, TimeSpan timeout)
    {
        using CancellationTokenSource cancel = new(timeout); // 超时
        using HttpRequestMessage request = new(HttpMethod.Get, endpoint.Url); // 请求
        request.Headers.ConnectionClose = true;
        using HttpResponseMessage response = http.Send(request, cancel.Token); // 响应
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"出口端点 HTTP {(int)response.StatusCode}");
        }

        string body = response.Content.ReadAsStringAsync(cancel.Token).GetAwaiter().GetResult(); // 内容
        return endpoint.Kind switch
        {
            "cf-trace" => ParseTrace(body, endpoint.Url),
            "ipinfo" => ParseIpInfo(body, endpoint.Url),
            _ => throw new InvalidDataException($"未知出口端点格式：{endpoint.Kind}"),
        };
    }

    /// <summary>解析 cdn-cgi/trace 文本。</summary>
    /// <param name="body">内容。</param>
    /// <param name="source">来源。</param>
    /// <returns>结果。</returns>
    internal static ExitInfo ParseTrace(string body, string source)
    {
        Dictionary<string, string> fields = body.Split('\n')
            .Select(line => line.Trim().Split('=', 2))
            .Where(pair => pair.Length == 2)
            .GroupBy(pair => pair[0])
            .ToDictionary(group => group.Key, group => group.First()[1]); // 字段
        string ip = fields.GetValueOrDefault("ip") ?? throw new InvalidDataException("trace 没有 ip");
        return new ExitInfo(Normalize(ip), fields.GetValueOrDefault("loc")?.ToUpperInvariant(), null, source);
    }

    /// <summary>解析 ipinfo JSON（org 形如 "AS13335 Cloudflare"）。</summary>
    /// <param name="body">内容。</param>
    /// <param name="source">来源。</param>
    /// <returns>结果。</returns>
    internal static ExitInfo ParseIpInfo(string body, string source)
    {
        JsonObject json = JsonNode.Parse(body)!.AsObject(); // JSON
        string ip = json["ip"]?.GetValue<string>() ?? throw new InvalidDataException("ipinfo 没有 ip");
        string? org = json["org"]?.GetValue<string>(); // 运营商
        string? asn = org is not null && org.StartsWith("AS", StringComparison.Ordinal) ? org.Split(' ')[0] : null; // ASN
        return new ExitInfo(Normalize(ip), json["country"]?.GetValue<string>()?.ToUpperInvariant(), asn, source,
            json["timezone"]?.GetValue<string>());
    }

    /// <summary>IP 规范化（校验格式）。</summary>
    /// <param name="ip">文本。</param>
    /// <returns>规范 IP 文本。</returns>
    private static string Normalize(string ip) =>
        IPAddress.TryParse(ip.Trim(), out IPAddress? address) ? address.ToString() : throw new InvalidDataException($"出口 IP 格式不对：{ip}");
}

/// <summary>出口不一致（安全类）。</summary>
/// <param name="message">说明。</param>
internal sealed class ExitMismatchException(string message) : Exception(message);
