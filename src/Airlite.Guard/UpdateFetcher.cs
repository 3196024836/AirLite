using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Airlite.Guard;

/// <summary>更新走哪条线路。</summary>
internal enum UpdateVia
{
    /// <summary>Guard 自己直连 GitHub（默认）。</summary>
    Direct,

    /// <summary>经合格且没被账号占用的订阅节点（直连被墙、系统代理也没开时的出路，不限节点国家）。</summary>
    Node,
}

/// <summary>
/// 更新下载器（路线二、三）：控制台被 WFP 限制只能走本机代理，系统代理没开或 TUN 模式时更新会失败；
/// Guard 不受限制，替控制台去 GitHub 取东西。只访问白名单域名（每一跳重定向都核对），
/// 下载写进数据目录下的 update 文件夹，边下边算 SHA-256，匹配才改成正式文件名，支持取消和进度查询。
/// 直连也被墙时可以 via=node：向 <see cref="IUpdateNodeLines"/> 要一条临时线路（合格且没被账号占用的节点，不限国家，按 id 排序，失败换下一个），
/// 经它的本机入口取东西；白名单、逐跳核对、SHA-256、大小上限一概不变，用完立刻关掉临时线路。
/// 本类不依赖 GuardCore（线路由接口提供）；命令分发见 pipe-cases.txt。
/// </summary>
internal sealed class UpdateFetcher : IDisposable
{
    /// <summary>允许访问的域名。</summary>
    private static readonly string[] AllowedHosts =
    [
        "github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com", "api.github.com",
    ]; // 域名白名单

    /// <summary>安装包文件名格式。</summary>
    private static readonly Regex NameRegex = new(@"^AirLite-Setup-[A-Za-z0-9._+\-]+\.exe$", RegexOptions.Compiled); // 文件名格式

    /// <summary>64 位十六进制。</summary>
    private static readonly Regex HexRegex = new("^[0-9a-fA-F]{64}$", RegexOptions.Compiled); // SHA-256 格式

    /// <summary>安装包大小硬上限（500MB）。</summary>
    private const long HardMaxBytes = 500L * 1024 * 1024; // 大小上限

    /// <summary>小请求正文上限（1MB）。</summary>
    private const long SmallMaxBytes = 1024 * 1024; // 小请求上限

    /// <summary>最多跟随的重定向次数。</summary>
    private const int MaxHops = 6; // 重定向上限

    /// <summary>一次更新最多试几个节点。</summary>
    private const int MaxNodeTries = 3; // 节点尝试上限

    /// <summary>经节点取小东西的整体超时（含开线路，毫秒）。</summary>
    private const int NodeFetchTimeoutMs = 120_000; // 节点小请求整体超时

    /// <summary>取完东西后临时线路多留多久（毫秒）：一次检查更新会连发几个小请求，留一会儿免得每个请求都重新开线路。</summary>
    private const int NodeIdleMs = 20_000; // 线路空闲保留时间

    /// <summary>按数据目录取共享实例（Guard 里只需要一个，命令分发用）。</summary>
    private static UpdateFetcher? shared; // 共享实例

    /// <summary>共享实例的锁。</summary>
    private static readonly object SharedLock = new(); // 共享实例锁

    /// <summary>HTTP 客户端（不自动跟随重定向，不走系统代理）。</summary>
    private readonly HttpClient http; // HTTP 客户端

    /// <summary>下载文件夹（数据目录下的 update）。</summary>
    private readonly string directory; // 下载文件夹

    /// <summary>是否允许 http://127.0.0.1（仅开发模式，见 <see cref="For"/>）。</summary>
    private readonly bool allowLoopback; // 允许本机地址

    /// <summary>临时节点线路的提供方；null 表示这个下载器不支持经节点。</summary>
    private readonly IUpdateNodeLines? nodes; // 节点线路提供方

    /// <summary>同一时间只开一条临时节点线路。</summary>
    private readonly SemaphoreSlim nodeGate = new(1, 1); // 节点线路闸

    /// <summary>小请求之间保留的节点线路（受 gate 保护）。</summary>
    private NodeLine? cached; // 保留的线路

    /// <summary>保留线路的空闲定时器（受 gate 保护）。</summary>
    private Timer? idle; // 空闲定时器

    /// <summary>状态锁。</summary>
    private readonly object gate = new(); // 状态锁

    /// <summary>当前任务的取消源。</summary>
    private CancellationTokenSource? cts; // 取消源

    /// <summary>当前任务。</summary>
    private Task? running; // 当前任务

    /// <summary>状态：idle / downloading / verifying / done / failed / cancelled。</summary>
    private string state = "idle"; // 状态

    /// <summary>已下载字节。</summary>
    private long bytes; // 已下载字节

    /// <summary>总字节（未知为 0）。</summary>
    private long total; // 总字节

    /// <summary>失败原因（中文）。</summary>
    private string error = ""; // 失败原因

    /// <summary>完成后的文件路径。</summary>
    private string path = ""; // 文件路径

    /// <summary>创建下载器。</summary>
    /// <param name="dataDir">Guard 数据目录；下载文件放在其下的 update 文件夹。</param>
    /// <param name="allowLoopback">是否允许 http://127.0.0.1 地址（仅开发模式，默认关）。</param>
    /// <param name="nodes">临时节点线路的提供方；null 时 via=node 直接报错。</param>
    public UpdateFetcher(string dataDir, bool allowLoopback = false, IUpdateNodeLines? nodes = null)
    {
        directory = Path.Combine(dataDir, "update");
        this.allowLoopback = allowLoopback;
        this.nodes = nodes;
        http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(10) })
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
    }

    /// <summary>取共享实例（第一次调用时按数据目录创建）。</summary>
    /// <param name="dataDir">Guard 数据目录。</param>
    /// <param name="devMode">Guard 是否运行在开发模式：只有开发模式才允许 http://127.0.0.1 地址（本机测试源）；正式运行永远不允许。</param>
    /// <param name="nodes">临时节点线路的提供方。</param>
    /// <returns>共享实例。</returns>
    public static UpdateFetcher For(string dataDir, bool devMode, IUpdateNodeLines nodes)
    {
        lock (SharedLock)
        {
            return shared ??= new UpdateFetcher(dataDir, devMode, nodes);
        }
    }

    /// <summary>小请求：取一段文本（版本跳转、校验文件、发布说明）。</summary>
    /// <param name="url">地址（必须在白名单域名内）。</param>
    /// <param name="follow">是否跟随重定向；false 时遇到跳转直接返回 Location。</param>
    /// <param name="via">走哪条线路。</param>
    /// <returns>status、location、text；连不上抛 <see cref="InvalidOperationException"/>（消息是中文原因）。</returns>
    public async Task<JsonObject> FetchAsync(string url, bool follow, UpdateVia via = UpdateVia.Direct)
    {
        CheckHost(url);
        if (via == UpdateVia.Direct)
        {
            using CancellationTokenSource limit = new(TimeSpan.FromSeconds(30)); // 整体超时
            return await FetchOnceAsync(http, url, follow, limit.Token).ConfigureAwait(false);
        }

        using CancellationTokenSource total = new(NodeFetchTimeoutMs); // 经节点的整体超时（含开线路、换节点）
        try
        {
            return await OnNodesAsync((client, token) => FetchOnceAsync(client, url, follow, token), keep: true, total.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (total.IsCancellationRequested)
        {
            throw new InvalidOperationException("经节点取更新信息超时");
        }
    }

    /// <summary>用指定客户端取一段文本（逐跳核对白名单）。</summary>
    /// <param name="client">客户端（直连的或经节点的）。</param>
    /// <param name="url">地址。</param>
    /// <param name="follow">是否跟随重定向。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>status、location、text。</returns>
    private async Task<JsonObject> FetchOnceAsync(HttpClient client, string url, bool follow, CancellationToken token)
    {
        string current = url; // 当前地址
        for (int hop = 0; hop < MaxHops; hop++)
        {
            CheckHost(current);
            using HttpResponseMessage response = await SendAsync(client, current, token).ConfigureAwait(false); // 响应
            int code = (int)response.StatusCode; // 状态码
            if (IsRedirect(response, current, out string next))
            {
                if (!follow)
                {
                    return new JsonObject { ["status"] = code, ["location"] = next, ["text"] = "" };
                }

                current = next;
                continue;
            }

            string text = ""; // 正文
            if (response.Content.Headers.ContentLength is null or <= SmallMaxBytes)
            {
                text = await ReadTextAsync(response, current, token).ConfigureAwait(false);
                if (text.Length > SmallMaxBytes)
                {
                    text = text[..(int)SmallMaxBytes];
                }
            }

            return new JsonObject { ["status"] = code, ["location"] = null, ["text"] = text };
        }

        throw new InvalidOperationException($"{HostOf(url)} 重定向次数过多");
    }

    /// <summary>开始后台下载（同一时间只能有一个任务）。</summary>
    /// <param name="url">安装包地址（白名单域名）。</param>
    /// <param name="name">安装包文件名（AirLite-Setup-*.exe）。</param>
    /// <param name="sha256">期望的 SHA-256。</param>
    /// <param name="maxBytes">大小上限，超过 500MB 一律按 500MB。</param>
    /// <param name="via">走哪条线路。</param>
    /// <returns>当前状态。</returns>
    public JsonObject Start(string url, string name, string sha256, long maxBytes, UpdateVia via = UpdateVia.Direct)
    {
        CheckHost(url);
        if (via == UpdateVia.Node && nodes is null)
        {
            throw new InvalidOperationException("这个 Guard 没有节点线路可用");
        }

        if (!NameRegex.IsMatch(name))
        {
            throw new InvalidDataException("安装包文件名不合法");
        }

        if (!HexRegex.IsMatch(sha256))
        {
            throw new InvalidDataException("缺少有效的 SHA-256");
        }

        long cap = maxBytes is > 0 and < HardMaxBytes ? maxBytes : HardMaxBytes; // 实际上限
        lock (gate)
        {
            if (running is { IsCompleted: false })
            {
                throw new InvalidOperationException("已有更新下载在进行");
            }

            Directory.CreateDirectory(directory);
            TightenAcl(directory);
            foreach (string old in Directory.GetFiles(directory)) // 清掉上次留下的
            {
                try
                {
                    File.Delete(old);
                }
                catch (IOException)
                {
                    // 被占用就留着
                }
            }

            cts?.Dispose();
            cts = new CancellationTokenSource();
            CancellationToken token = cts.Token; // 取消令牌
            state = "downloading";
            bytes = 0;
            total = 0;
            error = "";
            path = "";
            running = Task.Run(() => DownloadAsync(url, name, sha256.ToLowerInvariant(), cap, via, token));
        }

        return Status();
    }

    /// <summary>当前下载状态。</summary>
    /// <returns>state、bytes、total、error、path。</returns>
    public JsonObject Status()
    {
        lock (gate)
        {
            return new JsonObject { ["state"] = state, ["bytes"] = bytes, ["total"] = total, ["error"] = error, ["path"] = path };
        }
    }

    /// <summary>取消当前下载（没有任务时什么也不做）；返回时 .part 已由下载任务清理。</summary>
    /// <returns>取消后的状态。</returns>
    public JsonObject Cancel()
    {
        Task? task; // 要等的任务
        lock (gate)
        {
            cts?.Cancel();
            task = running;
        }

        try
        {
            task?.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
            // 任务内部已把异常转成状态
        }

        return Status();
    }

    /// <summary>释放资源并取消任务。</summary>
    public void Dispose()
    {
        Cancel();
        http.Dispose();
        cts?.Dispose();
        ReleaseCached();
        idle?.Dispose();
    }

    /// <summary>后台下载主体：跟随重定向、边下边算哈希、校验、改名。</summary>
    /// <param name="url">地址。</param>
    /// <param name="name">文件名。</param>
    /// <param name="sha256">期望哈希（小写）。</param>
    /// <param name="cap">大小上限。</param>
    /// <param name="via">走哪条线路。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>任务。</returns>
    private async Task DownloadAsync(string url, string name, string sha256, long cap, UpdateVia via, CancellationToken token)
    {
        string finalPath = Path.Combine(directory, name); // 正式文件
        string partPath = finalPath + ".part"; // 临时文件
        try
        {
            if (via == UpdateVia.Direct)
            {
                Log.Write($"更新线路：Guard 直连（下载 {name}）");
                await DownloadOnceAsync(http, url, partPath, sha256, cap, token).ConfigureAwait(false);
            }
            else
            {
                await OnNodesAsync(async (client, attempt) =>
                {
                    await DownloadOnceAsync(client, url, partPath, sha256, cap, attempt).ConfigureAwait(false);
                    return true;
                }, keep: false, token).ConfigureAwait(false);
            }

            File.Move(partPath, finalPath, true);
            lock (gate)
            {
                path = finalPath;
                state = "done";
            }
        }
        catch (OperationCanceledException)
        {
            TryDelete(partPath);
            lock (gate)
            {
                state = "cancelled";
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or HttpRequestException or IOException or UnauthorizedAccessException)
        {
            TryDelete(partPath);
            Log.Write($"更新下载失败：{Log.Redact(ex.Message)}");
            lock (gate)
            {
                error = ex is HttpRequestException ? $"连不上 {HostOf(url)}" : ex.Message;
                state = "failed";
            }
        }
    }

    /// <summary>用指定客户端下载一次：跟随重定向（逐跳核对）、边下边算哈希、校验；通过时 .part 文件就是完整安装包。</summary>
    /// <param name="client">客户端（直连的或经节点的）。</param>
    /// <param name="url">地址。</param>
    /// <param name="partPath">临时文件路径。</param>
    /// <param name="sha256">期望哈希（小写）。</param>
    /// <param name="cap">大小上限。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>任务。</returns>
    private async Task DownloadOnceAsync(HttpClient client, string url, string partPath, string sha256, long cap, CancellationToken token)
    {
        lock (gate)
        {
            bytes = 0;
            total = 0;
            state = "downloading";
        }

        string current = url; // 当前地址
        HttpResponseMessage? response = null; // 最终响应
        for (int hop = 0; hop < MaxHops && response is null; hop++)
        {
            CheckHost(current);
            HttpResponseMessage candidate = await SendAsync(client, current, token).ConfigureAwait(false); // 本跳响应
            if (IsRedirect(candidate, current, out string next))
            {
                candidate.Dispose();
                current = next;
                continue;
            }

            response = candidate;
        }

        if (response is null)
        {
            throw new InvalidOperationException($"{HostOf(url)} 重定向次数过多");
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"{HostOf(current)} {Reason((int)response.StatusCode)}");
            }

            long length = response.Content.Headers.ContentLength ?? 0; // 声明长度
            if (length > cap)
            {
                throw new InvalidOperationException("安装包超过大小上限");
            }

            lock (gate)
            {
                total = length;
            }

            using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); // 哈希计算器
            await using Stream input = await OpenBodyAsync(response, current, token).ConfigureAwait(false); // 网络流
            await using FileStream output = new(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true); // 临时文件流
            byte[] buffer = new byte[81920]; // 读缓冲
            long done = 0; // 已下载
            while (true)
            {
                int read = await ReadBodyAsync(input, buffer, current, token).ConfigureAwait(false); // 本次读到
                if (read == 0)
                {
                    break;
                }

                done += read;
                if (done > cap)
                {
                    throw new InvalidOperationException("安装包超过大小上限");
                }

                hash.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                lock (gate)
                {
                    bytes = done;
                }
            }

            lock (gate)
            {
                state = "verifying";
            }

            await output.FlushAsync(token).ConfigureAwait(false);
            string actual = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(); // 实际哈希
            if (actual != sha256)
            {
                throw new InvalidDataException("安装包校验失败（文件可能被篡改或下载不完整），已删除");
            }
        }
    }

    /// <summary>发一次 GET（只读响应头），网络故障转成带域名的中文原因（<see cref="RouteFaultException"/>）。</summary>
    /// <param name="client">客户端。</param>
    /// <param name="url">地址。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>响应，调用方负责释放。</returns>
    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string url, CancellationToken token)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, url); // 请求
        request.Headers.TryAddWithoutValidation("User-Agent", "AirLite-Guard-Updater");
        try
        {
            return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            throw new RouteFaultException($"连不上 {HostOf(url)}");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new RouteFaultException($"{HostOf(url)} 连接超时");
        }
    }

    /// <summary>读小请求正文；网络中断算线路故障。</summary>
    /// <param name="response">响应。</param>
    /// <param name="current">本跳地址。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>正文。</returns>
    private static async Task<string> ReadTextAsync(HttpResponseMessage response, string current, CancellationToken token)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or HttpIOException)
        {
            throw new RouteFaultException($"从 {HostOf(current)} 读取中断");
        }
    }

    /// <summary>打开下载正文流；网络中断算线路故障。</summary>
    /// <param name="response">响应。</param>
    /// <param name="current">本跳地址。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>正文流。</returns>
    private static async Task<Stream> OpenBodyAsync(HttpResponseMessage response, string current, CancellationToken token)
    {
        try
        {
            return await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or HttpIOException)
        {
            throw new RouteFaultException($"从 {HostOf(current)} 读取中断");
        }
    }

    /// <summary>读一块下载内容；网络中断算线路故障（本地写盘的 IO 错误不算）。</summary>
    /// <param name="input">网络流。</param>
    /// <param name="buffer">缓冲。</param>
    /// <param name="current">本跳地址。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>读到的字节数。</returns>
    private static async Task<int> ReadBodyAsync(Stream input, byte[] buffer, string current, CancellationToken token)
    {
        try
        {
            return await input.ReadAsync(buffer, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or HttpIOException)
        {
            throw new RouteFaultException($"从 {HostOf(current)} 读取中断");
        }
    }

    /// <summary>在候选节点上依次试 <paramref name="work"/>，第一个成功的为准；线路故障换下一个节点（最多 <see cref="MaxNodeTries"/> 个）。
    /// 每个节点只开一条临时线路；<paramref name="keep"/> 为 true 时成功后线路再保留一小会儿（连发的小请求共用），否则立刻关掉。
    /// 任何结束方式（成功、失败、取消）都不留下没人管的临时线路。</summary>
    /// <typeparam name="T">结果类型。</typeparam>
    /// <param name="work">拿到只走节点线路的客户端后要做的事；线路出问题时抛 <see cref="RouteFaultException"/>。</param>
    /// <param name="keep">成功后是否保留线路。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>work 的结果。</returns>
    private async Task<T> OnNodesAsync<T>(Func<HttpClient, CancellationToken, Task<T>> work, bool keep, CancellationToken token)
    {
        IUpdateNodeLines provider = nodes ?? throw new InvalidOperationException("这个 Guard 没有节点线路可用"); // 线路提供方
        await nodeGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            NodeLine? held = TakeCached(); // 之前保留的线路
            List<UpdateNodeCandidate> candidates = provider.Candidates().ToList(); // 当前可用节点
            if (held is not null && candidates.All(c => c.Id != held.Node.Id))
            {
                held.Dispose(); // 保留的线路对应的节点已经不能用了（被账号选走、检测结论变了）
                held = null;
            }

            if (candidates.Count == 0)
            {
                throw new InvalidOperationException("没有可用于更新的节点（需要通过完整检测、且没被账号使用的节点）");
            }

            if (held is not null)
            {
                candidates = [.. candidates.Where(c => c.Id == held.Node.Id), .. candidates.Where(c => c.Id != held.Node.Id)]; // 保留的线路先用
            }

            string lastReason = ""; // 上一个节点失败的原因
            foreach (UpdateNodeCandidate candidate in candidates.Take(MaxNodeTries))
            {
                token.ThrowIfCancellationRequested();
                NodeLine? line = held is not null && held.Node.Id == candidate.Id ? held : null; // 本节点的线路
                string label = $"{candidate.Name}（{candidate.Country ?? "未知国家"}）"; // 日志里的节点称呼
                try
                {
                    if (line is null)
                    {
                        Log.Write($"更新线路：经节点 {label}：建立临时线路");
                        line = await OpenLineAsync(provider, candidate, token).ConfigureAwait(false);
                    }

                    T result = await work(line.Http, token).ConfigureAwait(false); // 结果
                    Log.Write($"更新线路：经节点 {label}：成功");
                    if (keep)
                    {
                        Keep(line);
                    }
                    else
                    {
                        line.Dispose();
                    }

                    return result;
                }
                catch (RouteFaultException ex)
                {
                    line?.Dispose();
                    lastReason = ex.Message;
                    Log.Write($"更新线路：经节点 {label}：失败：{Log.Redact(ex.Message)}");
                }
                catch
                {
                    line?.Dispose(); // 取消或本节点以外的错误：线路照样收掉
                    throw;
                }

                if (ReferenceEquals(line, held))
                {
                    held = null;
                }
            }

            throw new InvalidOperationException($"经节点更新失败：{lastReason}");
        }
        finally
        {
            nodeGate.Release();
        }
    }

    /// <summary>为一个节点开临时线路；没开成算线路故障。</summary>
    /// <param name="provider">线路提供方。</param>
    /// <param name="candidate">节点。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>线路。</returns>
    private static async Task<NodeLine> OpenLineAsync(IUpdateNodeLines provider, UpdateNodeCandidate candidate, CancellationToken token)
    {
        try
        {
            return new NodeLine(candidate, await provider.OpenAsync(candidate, token).ConfigureAwait(false));
        }
        catch (InvalidOperationException ex) when (ex is not RouteFaultException)
        {
            throw new RouteFaultException(ex.Message);
        }
    }

    /// <summary>取走保留的线路（没有为 null）并停掉空闲定时器。</summary>
    /// <returns>线路。</returns>
    private NodeLine? TakeCached()
    {
        lock (gate)
        {
            idle?.Dispose();
            idle = null;
            NodeLine? line = cached; // 保留的线路
            cached = null;
            return line;
        }
    }

    /// <summary>保留一条线路，空闲 <see cref="NodeIdleMs"/> 毫秒后自动关掉。</summary>
    /// <param name="line">线路。</param>
    private void Keep(NodeLine line)
    {
        lock (gate)
        {
            cached?.Dispose();
            idle?.Dispose();
            cached = line;
            idle = new Timer(_ => ReleaseCached(), null, NodeIdleMs, Timeout.Infinite);
        }
    }

    /// <summary>关掉保留的线路（没有就什么也不做）。</summary>
    private void ReleaseCached() => TakeCached()?.Dispose();

    /// <summary>一条已通的临时节点线路：租约加只走它的客户端；释放时一起收掉。</summary>
    /// <param name="node">节点。</param>
    /// <param name="lease">租约。</param>
    private sealed class NodeLine(UpdateNodeCandidate node, UpdateNodeLease lease) : IDisposable
    {
        /// <summary>节点。</summary>
        public UpdateNodeCandidate Node { get; } = node;

        /// <summary>只走这条线路的客户端。</summary>
        public HttpClient Http { get; } = lease.CreateClient();

        /// <inheritdoc />
        public void Dispose()
        {
            Http.Dispose();
            lease.Dispose();
        }
    }

    /// <summary>线路本身出的问题（连不上、超时、读取中断、临时线路没开成）：经节点时会换下一个节点再试。</summary>
    /// <param name="message">中文原因。</param>
    private sealed class RouteFaultException(string message) : InvalidOperationException(message);

    /// <summary>响应是不是重定向；是则给出下一跳绝对地址。</summary>
    /// <param name="response">响应。</param>
    /// <param name="current">本跳地址。</param>
    /// <param name="next">下一跳地址。</param>
    /// <returns>是重定向返回 true。</returns>
    private static bool IsRedirect(HttpResponseMessage response, string current, out string next)
    {
        next = "";
        int code = (int)response.StatusCode; // 状态码
        if (code is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
        {
            next = new Uri(new Uri(current), location).AbsoluteUri;
            return true;
        }

        return false;
    }

    /// <summary>核对地址：https 且域名在白名单（测试开关打开时允许本机 http）。</summary>
    /// <param name="url">地址。</param>
    private void CheckHost(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            throw new InvalidDataException("地址格式不对");
        }

        if (allowLoopback && uri.Scheme == Uri.UriSchemeHttp && uri.Host == "127.0.0.1")
        {
            return;
        }

        if (uri.Scheme != Uri.UriSchemeHttps || !AllowedHosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"不允许访问 {uri.Host}（只允许 GitHub 的发布域名）");
        }
    }

    /// <summary>取地址里的域名；解析不了返回原文。</summary>
    /// <param name="url">地址。</param>
    /// <returns>域名。</returns>
    private static string HostOf(string url) => Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ? uri.Host : url;

    /// <summary>状态码翻成一句中文原因。</summary>
    /// <param name="code">HTTP 状态码。</param>
    /// <returns>原因。</returns>
    private static string Reason(int code) => code switch
    {
        403 or 429 => $"限流（HTTP {code}）",
        404 => "找不到文件（HTTP 404）",
        >= 500 => $"服务出错（HTTP {code}）",
        _ => $"返回 HTTP {code}",
    };

    /// <summary>设置下载文件夹的权限：SYSTEM、管理员、Guard 自身完全控制，登录用户只读（控制台要读安装包，但不能改）。</summary>
    /// <param name="folder">文件夹。</param>
    private static void TightenAcl(string folder)
    {
        DirectoryInfo info = new(folder); // 文件夹
        DirectorySecurity security = new(); // 新权限表
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit; // 子项继承
        foreach (SecurityIdentifier sid in new[]
        {
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            WindowsIdentity.GetCurrent().User!,
        }) // 完全控制的身份
        {
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        }

        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
        info.SetAccessControl(security);
    }

    /// <summary>尽力删除文件，失败忽略。</summary>
    /// <param name="file">文件路径。</param>
    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (IOException)
        {
            // 删不掉就留着，下次开始下载时会清理
        }
        catch (UnauthorizedAccessException)
        {
            // 同上
        }
    }
}
