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
    private long slowestMs; // 成功查询里最慢的一次（毫秒）

    /// <summary>快速探测超时下限（毫秒）：快节点 3 秒内一定回得来。</summary>
    internal const int ProbeTimeoutMinMs = 3_000;

    /// <summary>快速探测超时上限（毫秒）：再慢就当节点不通。</summary>
    internal const int ProbeTimeoutMaxMs = 12_000;

    /// <summary>按实测延迟定的快速探测超时：最慢一次成功查询的 4 倍，夹在 3–12 秒之间。
    /// 每次探测都新建隧道（TCP + TLS 握手全走一遍），慢节点在浏览器同时加载检测页时一次要 2–3 秒，固定 3 秒会把好节点判成不通。</summary>
    public TimeSpan ProbeTimeout => TimeSpan.FromMilliseconds(ProbeTimeoutFor(Interlocked.Read(ref slowestMs)));

    /// <summary>由最慢一次成功查询的用时算探测超时。</summary>
    /// <param name="slowestMs">最慢一次成功查询（毫秒，0 = 还没有）。</param>
    /// <returns>超时（毫秒）。</returns>
    internal static int ProbeTimeoutFor(long slowestMs) => (int)Math.Clamp(slowestMs * 4, ProbeTimeoutMinMs, ProbeTimeoutMaxMs);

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

    /// <summary>快速探测，超时按本线路实测延迟定（见 <see cref="ProbeTimeout"/>）。</summary>
    /// <returns>结果。</returns>
    public ExitInfo Probe() => Probe(ProbeTimeout);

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

    /// <summary>固定模式的订阅筛选：先核对两个独立站点，稍后再用新连接复测。</summary>
    internal ExitInfo SampleFixed(TimeSpan timeout, CancellationToken cancel)
    {
        ExitInfo baseline = Full(timeout);
        if (cancel.WaitHandle.WaitOne(650)) throw new OperationCanceledException(cancel);
        RequireStable(baseline.Ip, Probe(timeout).Ip);
        return baseline;
    }

    internal static void RequireStable(string expected, string actual)
    {
        if (expected != actual) throw new ExitMismatchException($"出口 IP 发生变化：{expected} → {actual}，不适合固定模式");
    }

    /// <summary>问一个端点。</summary>
    /// <param name="endpoint">端点。</param>
    /// <param name="timeout">超时。</param>
    /// <returns>结果。</returns>
    private ExitInfo Fetch(ExitEndpoint endpoint, TimeSpan timeout)
    {
        using CancellationTokenSource cancel = new(timeout); // 超时
        long started = Environment.TickCount64; // 开始时刻
        using HttpRequestMessage request = new(HttpMethod.Get, endpoint.Url); // 请求
        request.Headers.ConnectionClose = true;
        using HttpResponseMessage response = http.Send(request, cancel.Token); // 响应
        if (!response.IsSuccessStatusCode)
        {
            // 带上状态码：不带的话 ProbeErrorText 认不出，会把“端点回了 502”说成“请求没发出去”
            throw new HttpRequestException($"出口端点 HTTP {(int)response.StatusCode}", null, response.StatusCode);
        }

        string body = response.Content.ReadAsStringAsync(cancel.Token).GetAwaiter().GetResult(); // 内容
        RecordLatency(Environment.TickCount64 - started);
        return endpoint.Kind switch
        {
            "cf-trace" => ParseTrace(body, endpoint.Url),
            "ipinfo" => ParseIpInfo(body, endpoint.Url),
            _ => throw new InvalidDataException($"未知出口端点格式：{endpoint.Kind}"),
        };
    }

    /// <summary>记下一次成功查询的用时（只留最慢的）。</summary>
    /// <param name="ms">用时（毫秒）。</param>
    private void RecordLatency(long ms)
    {
        long seen = Interlocked.Read(ref slowestMs); // 当前最慢
        while (ms > seen)
        {
            long was = Interlocked.CompareExchange(ref slowestMs, ms, seen); // 换之前的值
            if (was == seen)
            {
                return;
            }

            seen = was;
        }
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
