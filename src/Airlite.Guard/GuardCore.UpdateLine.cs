// GuardCore.UpdateLine.cs — 更新专用线路：把“合格且没被账号占用的订阅节点”临时开成一条只开线路的隔离会话，给更新下载器走（UpdateFetcher via=node）。
using System.Net;
using System.Text.Json.Nodes;

namespace Airlite.Guard;

/// <summary>可用于更新的节点（合格、没被任何账号占用）。</summary>
/// <param name="Id">节点 id。</param>
/// <param name="Name">节点名字（写日志用）。</param>
/// <param name="Country">出口国家两位代码；没有为 null（不参与选择，只写日志）。</param>
internal sealed record UpdateNodeCandidate(string Id, string Name, string? Country);

/// <summary>更新专用线路的提供方（GuardCore 实现；单元测试可换成假的）。</summary>
internal interface IUpdateNodeLines
{
    /// <summary>当前可用于更新的节点，按 id 稳定排序。</summary>
    /// <returns>候选节点。</returns>
    IReadOnlyList<UpdateNodeCandidate> Candidates();

    /// <summary>为一个节点开临时线路，等线路通了才返回。</summary>
    /// <param name="node">候选节点。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>租约；用完必须释放（释放即关掉临时线路）。</returns>
    /// <exception cref="InvalidOperationException">线路没开成（消息是中文原因）。</exception>
    Task<UpdateNodeLease> OpenAsync(UpdateNodeCandidate node, CancellationToken token);
}

/// <summary>一条临时线路的租约：本机入口端口和会话口令；释放时关掉整条线路。</summary>
internal sealed class UpdateNodeLease : IDisposable
{
    /// <summary>入口端口。</summary>
    private readonly ushort port; // 入口端口

    /// <summary>入口用户名。</summary>
    private readonly string user; // 用户名

    /// <summary>入口密码。</summary>
    private readonly string password; // 密码

    /// <summary>关线路的动作（只执行一次）。</summary>
    private Action? close; // 关线路

    /// <summary>创建租约。</summary>
    /// <param name="port">入口端口。</param>
    /// <param name="user">入口用户名。</param>
    /// <param name="password">入口密码。</param>
    /// <param name="close">关线路的动作。</param>
    public UpdateNodeLease(ushort port, string user, string password, Action close)
    {
        this.port = port;
        this.user = user;
        this.password = password;
        this.close = close;
    }

    /// <summary>造一个只走这条线路的 HTTP 客户端（任何地址都不绕过代理；不自动重定向，调用方逐跳核对）。</summary>
    /// <returns>客户端，调用方负责释放。</returns>
    public HttpClient CreateClient()
    {
        LeaseProxy proxy = new(new Uri($"http://127.0.0.1:{port}"), new NetworkCredential(user, password)); // 本机入口
        return new HttpClient(new SocketsHttpHandler
        {
            Proxy = proxy,
            UseProxy = true,
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.Zero,
            ConnectTimeout = TimeSpan.FromSeconds(15),
        })
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
    }

    /// <summary>关掉临时线路（重复调用只关一次）。</summary>
    public void Dispose() => Interlocked.Exchange(ref close, null)?.Invoke();

    /// <summary>永远走指定入口的代理：和 WebProxy 不同，不会因为目标是本机地址就绕过（更新流量绝不能悄悄直连）。</summary>
    /// <param name="address">代理地址。</param>
    /// <param name="credentials">代理口令。</param>
    private sealed class LeaseProxy(Uri address, ICredentials credentials) : IWebProxy
    {
        /// <inheritdoc />
        public ICredentials? Credentials { get; set; } = credentials;

        /// <inheritdoc />
        public Uri GetProxy(Uri destination) => address;

        /// <inheritdoc />
        public bool IsBypassed(Uri host) => false;
    }
}

internal sealed partial class GuardCore : IUpdateNodeLines
{
    /// <summary>等临时线路通的最长时间（含启动 Mihomo 和出口核对）。</summary>
    private const int UpdateLineWaitMs = 60_000;

    /// <summary>更新临时线路的目录根（和节点检测目录分开：开始节点检测会清掉那边的目录，不能误伤在用的更新线路）。</summary>
    private string UpdateLineRoot => Path.Combine(policy.DataDir, "updateline");

    /// <summary>挑出可用于更新的节点（纯函数）：合格（通过完整检测的固定节点）、没被任何账号占用、不是住宅 IP（按流量计费、是给账号当身份用的，不拿来下 200MB 安装包）；不看国家；按 id 稳定排序。</summary>
    /// <param name="nodes">lines.list 里的节点。</param>
    /// <param name="usedByAccount">节点是否被账号占用。</param>
    /// <returns>候选节点。</returns>
    internal static List<UpdateNodeCandidate> PickUpdateNodes(IEnumerable<JsonObject> nodes, Func<string, bool> usedByAccount) =>
        nodes.Where(n => n["id"]?.GetValue<string>() is { Length: > 0 } id && IsQualifiedNode(n) && !usedByAccount(id)
                && n["source"]?.GetValue<string>() != LineStore.ResidentialSourceId)
            .Select(n => new UpdateNodeCandidate(n["id"]!.GetValue<string>(), n["name"]?.GetValue<string>() ?? "?",
                n["check"]?["exit"]?["country"]?.GetValue<string>()))
            .OrderBy(c => c.Id, StringComparer.Ordinal).ToList();

    /// <inheritdoc />
    public IReadOnlyList<UpdateNodeCandidate> Candidates()
    {
        JsonObject[] nodes = Lines.List()["nodes"]!.AsArray().OfType<JsonObject>().ToArray(); // 全部节点
        return PickUpdateNodes(nodes, id => AccountsUsingNode(id).Count > 0);
    }

    /// <inheritdoc />
    public async Task<UpdateNodeLease> OpenAsync(UpdateNodeCandidate node, CancellationToken token)
    {
        Session session; // 临时会话
        lock (sync)
        {
            if (Candidates().All(c => c.Id != node.Id)) // 开线路的同一把锁里再核对一次：账号选用节点也要拿这把锁
            {
                throw new InvalidOperationException("这个节点现在不能用于更新（刚被账号选用，或检测结论变了）");
            }

            RequireOpenable();
            if (!sessions.Values.Any(s => s.UpdateLine))
            {
                DeleteDirRetry(UpdateLineRoot, patienceMs: 0); // 没有更新线路在用：清掉上次崩溃留下的临时目录
            }

            string id = $"update-{RandomToken(10)}"; // 临时会话 id（不是账号）
            JsonObject config = new()
            {
                ["id"] = id,
                ["name"] = $"更新线路：{node.Name}",
                ["nodeId"] = node.Id,
                ["exitPolicy"] = "fixed-ip",
            }; // 临时配置（只在内存里）
            session = StartSessionLocked(id, config, null, 0, lineOnly: true, probe: true, nodeCheck: true, updateLine: true);
        }

        string? failure; // 没开成的原因（null = 通了）
        try
        {
            failure = await session.UpdateReady.Task.WaitAsync(TimeSpan.FromMilliseconds(UpdateLineWaitMs), token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            CloseUpdateLine(session, "临时线路等太久没通");
            throw new InvalidOperationException($"节点 {node.Name} 的临时线路 {UpdateLineWaitMs / 1000} 秒内没通");
        }
        catch (OperationCanceledException)
        {
            CloseUpdateLine(session, "更新取消，收掉临时线路");
            throw;
        }

        if (failure is not null)
        {
            throw new InvalidOperationException($"节点 {node.Name}：{Log.Redact(failure)}");
        }

        return new UpdateNodeLease(session.Port, session.User, session.Password, () => CloseUpdateLine(session, "更新结束，收掉临时线路"));
    }

    /// <summary>关掉更新临时线路（会话已被别处关掉就什么也不做）。</summary>
    /// <param name="session">临时会话。</param>
    /// <param name="why">原因。</param>
    private void CloseUpdateLine(Session session, string why)
    {
        lock (sync)
        {
            if (sessions.GetValueOrDefault(session.Id) == session)
            {
                CloseSessionLocked(session, why);
            }
        }
    }
}
