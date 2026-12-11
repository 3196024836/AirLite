using System.IO;
using System.Net;
using System.Text;

namespace AirLite.Gui.Cloud;

/// <summary>一次小请求的回复（任何 HTTP 状态都算回复；只有连不上才抛异常）。</summary>
/// <param name="Status">HTTP 状态码。</param>
/// <param name="Location">重定向地址（绝对地址）；没有跳转为 null。</param>
/// <param name="Text">正文文本（仅 2xx 时读取，最多 1MB）。</param>
/// <param name="Host">最后一跳的域名，用来写诊断。</param>
internal sealed record RouteReply(int Status, string? Location, string Text, string Host);

/// <summary>更新的一条线路：能取小文本，也能下载大文件。线路失败抛带域名的 <see cref="CloudException"/>。</summary>
internal interface IUpdateRoute
{
    /// <summary>线路名（写进诊断）。</summary>
    string Name { get; }

    /// <summary>取一段小文本。</summary>
    /// <param name="url">地址。</param>
    /// <param name="follow">是否跟随重定向；false 时遇到跳转返回 Location。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>回复。</returns>
    Task<RouteReply> GetAsync(string url, bool follow, CancellationToken token);

    /// <summary>下载大文件。</summary>
    /// <param name="url">地址。</param>
    /// <param name="fileName">文件名。</param>
    /// <param name="sha256">期望哈希（路线自己可以顺便核对，Updater 还会再核对一次）。</param>
    /// <param name="maxBytes">大小上限。</param>
    /// <param name="targetDir">本机目标目录（Guard 线路不用，文件在 Guard 目录里）。</param>
    /// <param name="progress">进度（已下载、总量），可为 null。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>下载好的文件路径（未必是最终文件名）。</returns>
    Task<string> DownloadAsync(
        string url, string fileName, string sha256, long maxBytes, string targetDir, IProgress<(long Done, long Total)>? progress, CancellationToken token);
}

/// <summary>线路一：控制台自己的 HttpClient（走系统代理）。手动跟随重定向，每一跳都检查地址，诊断里能写出具体哪个域名出了问题。</summary>
internal sealed class HttpUpdateRoute : IUpdateRoute
{
    /// <summary>最多跟随的重定向次数。</summary>
    private const int MaxHops = 6; // 重定向上限

    /// <summary>小文本最大字节数。</summary>
    private const long MaxTextBytes = 1024 * 1024; // 小文本上限

    /// <summary>HTTP 客户端（必须关闭自动重定向）。</summary>
    private readonly HttpClient _http; // HTTP 客户端

    /// <summary>地址是否允许。</summary>
    private readonly Func<string, bool> _isAllowed; // 地址检查

    /// <summary>User-Agent。</summary>
    private readonly string _userAgent; // 请求标识

    /// <summary>创建线路。</summary>
    /// <param name="http">HTTP 客户端（AllowAutoRedirect 必须为 false）。</param>
    /// <param name="isAllowed">地址检查函数（每一跳都用）。</param>
    /// <param name="userAgent">User-Agent。</param>
    public HttpUpdateRoute(HttpClient http, Func<string, bool> isAllowed, string userAgent)
    {
        _http = http;
        _isAllowed = isAllowed;
        _userAgent = userAgent;
    }

    /// <summary>线路名。</summary>
    public string Name => "代理线路";

    /// <summary>状态码翻成一句中文原因（给诊断用）。</summary>
    /// <param name="code">HTTP 状态码。</param>
    /// <returns>原因，例如“限流（HTTP 403）”。</returns>
    public static string Reason(int code) => code switch
    {
        403 or 429 => $"限流（HTTP {code}）",
        404 => "找不到文件（HTTP 404）",
        >= 500 => $"服务出错（HTTP {code}）",
        _ => $"返回 HTTP {code}",
    };

    /// <inheritdoc />
    public async Task<RouteReply> GetAsync(string url, bool follow, CancellationToken token)
    {
        using HttpResponseMessage response = await SendHopsAsync(url, follow, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false); // 响应
        int code = (int)response.StatusCode; // 状态码
        string host = response.RequestMessage?.RequestUri?.Host ?? HostOf(url); // 最后一跳域名
        if (IsRedirect(response))
        {
            return new RouteReply(code, new Uri(response.RequestMessage!.RequestUri!, response.Headers.Location!).AbsoluteUri, string.Empty, host);
        }

        string text = string.Empty; // 正文
        if (response.IsSuccessStatusCode && response.Content.Headers.ContentLength is null or <= MaxTextBytes)
        {
            try
            {
                text = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
            {
                throw new CloudException($"连不上 {host}", ex);
            }
        }

        return new RouteReply(code, null, text, host);
    }

    /// <inheritdoc />
    public async Task<string> DownloadAsync(
        string url, string fileName, string sha256, long maxBytes, string targetDir, IProgress<(long Done, long Total)>? progress, CancellationToken token)
    {
        Directory.CreateDirectory(targetDir);
        string partPath = Path.Combine(targetDir, fileName + ".part"); // 临时文件
        try
        {
            using HttpResponseMessage response = await SendHopsAsync(url, true, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false); // 响应
            string host = response.RequestMessage?.RequestUri?.Host ?? HostOf(url); // 最后一跳域名
            if (!response.IsSuccessStatusCode)
            {
                throw new CloudException($"{host} {Reason((int)response.StatusCode)}");
            }

            long total = response.Content.Headers.ContentLength ?? 0; // 总量
            if (total > maxBytes)
            {
                throw new CloudException("安装包超过 500MB，已拒绝下载。");
            }

            await using Stream input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false); // 网络流
            await using FileStream output = new(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true); // 临时文件流
            byte[] buffer = new byte[81920]; // 读缓冲
            long done = 0; // 已下载字节
            while (true)
            {
                int read; // 本次读到的字节
                try
                {
                    read = await input.ReadAsync(buffer, token).ConfigureAwait(false);
                }
                catch (IOException ex)
                {
                    throw new CloudException($"{host} 下载中断", ex);
                }

                if (read == 0)
                {
                    break;
                }

                done += read;
                if (done > maxBytes)
                {
                    throw new CloudException("安装包超过 500MB，已中止下载。");
                }

                await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                progress?.Report((done, total));
            }

            progress?.Report((done, total > 0 ? total : done));
            return partPath;
        }
        catch
        {
            TryDelete(partPath);
            throw;
        }
    }

    /// <summary>发请求并手动跟随重定向（follow 为 true 时）；每一跳都检查地址，网络故障转成带域名的中文异常。</summary>
    /// <param name="url">起始地址。</param>
    /// <param name="follow">是否跟随重定向。</param>
    /// <param name="option">读取方式。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>最后一跳的响应，调用方负责释放。</returns>
    private async Task<HttpResponseMessage> SendHopsAsync(string url, bool follow, HttpCompletionOption option, CancellationToken token)
    {
        string current = url; // 当前地址
        for (int hop = 0; hop < MaxHops; hop++)
        {
            if (!_isAllowed(current))
            {
                throw new CloudException($"{HostOf(current)} 不是安全的 https 地址，已拒绝。");
            }

            HttpResponseMessage response; // 本跳响应
            using (HttpRequestMessage request = CloudHttp.CreateRequest(HttpMethod.Get, current, _userAgent, "*/*")) // 本跳请求
            {
                try
                {
                    response = await _http.SendAsync(request, option, token).ConfigureAwait(false);
                }
                catch (HttpRequestException ex)
                {
                    throw new CloudException($"连不上 {HostOf(current)}", ex);
                }
                catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
                {
                    throw new CloudException($"{HostOf(current)} 连接超时", ex);
                }
            }

            if (!follow || !IsRedirect(response))
            {
                return response;
            }

            Uri next = new(response.RequestMessage!.RequestUri!, response.Headers.Location!); // 下一跳
            response.Dispose();
            current = next.AbsoluteUri;
        }

        throw new CloudException($"{HostOf(url)} 重定向次数过多");
    }

    /// <summary>响应是不是带 Location 的重定向。</summary>
    /// <param name="response">响应。</param>
    /// <returns>是返回 true。</returns>
    private static bool IsRedirect(HttpResponseMessage response)
    {
        return response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect && response.Headers.Location is not null;
    }

    /// <summary>取地址里的域名；解析不了返回原文。</summary>
    /// <param name="url">地址。</param>
    /// <returns>域名。</returns>
    internal static string HostOf(string url) => Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ? uri.Host : url;

    /// <summary>尽力删除文件，失败忽略。</summary>
    /// <param name="path">文件路径。</param>
    internal static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // 删不掉就留着，下次下载会覆盖
        }
        catch (UnauthorizedAccessException)
        {
            // 同上
        }
    }
}

/// <summary>
/// 通过 Guard 取（Guard 不受 WFP 限制，系统代理没开或 TUN 模式也能用）。
/// 直连版是线路二；经节点版是线路三：Guard 临时开一条经合格订阅节点的隔离线路，直连被墙时也能更新。
/// </summary>
internal sealed class GuardUpdateRoute : IUpdateRoute
{
    /// <summary>与 Guard 通信的通道。</summary>
    private readonly IGuardUpdateChannel _channel; // Guard 通道

    /// <summary>是否经订阅节点。</summary>
    private readonly bool _viaNode; // 经节点

    /// <summary>创建线路。</summary>
    /// <param name="channel">Guard 通道。</param>
    /// <param name="viaNode">true = 经订阅节点的临时线路，false = Guard 直连。</param>
    public GuardUpdateRoute(IGuardUpdateChannel channel, bool viaNode = false)
    {
        _channel = channel;
        _viaNode = viaNode;
    }

    /// <summary>线路名（出现在失败说明和进度里，诊断时能看出走的哪条）。</summary>
    public string Name => _viaNode ? "Guard 节点线路" : "Guard 线路";

    /// <inheritdoc />
    public async Task<RouteReply> GetAsync(string url, bool follow, CancellationToken token)
    {
        GuardFetchResult result = await _channel.FetchAsync(url, follow, _viaNode, token).ConfigureAwait(false); // Guard 的回复
        string host = result.Location is not null ? HttpUpdateRoute.HostOf(result.Location) : HttpUpdateRoute.HostOf(url); // 域名
        return new RouteReply(result.Status, result.Location, result.Text, host);
    }

    /// <inheritdoc />
    public async Task<string> DownloadAsync(
        string url, string fileName, string sha256, long maxBytes, string targetDir, IProgress<(long Done, long Total)>? progress, CancellationToken token)
    {
        InlineProgress<GuardDownloadTick> relay = new(t => progress?.Report((t.BytesDone, t.BytesTotal))); // 转发进度
        return await _channel.DownloadAsync(url, fileName, sha256, maxBytes, _viaNode, relay, token).ConfigureAwait(false);
    }
}
