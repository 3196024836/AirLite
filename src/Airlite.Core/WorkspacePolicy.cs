namespace Airlite.Core;

/// <summary>审批只对当前配置和当前一轮证据有效；浏览器与 API 共用失效信号。</summary>
public sealed class WorkspacePolicy
{
    /// <summary>一次完整验收必须覆盖的检查项。</summary>
    public enum Check { SystemFilter, ProcessBoundary, ApprovedRoute, Dns, Https, Bypass, GatewayBoundary }

    /// <summary>两种在同一防护链内运行的客户端。</summary>
    public enum Channel { Browser, Api }

    /// <summary>工作区的放行状态。</summary>
    public enum Phase { Locked, Checking, Ready }

    /// <summary>只供界面读取的状态快照。</summary>
    public sealed record Snapshot(Guid? Profile, long Revision, Phase State, bool ApiEnabled, string Reason);

    /// <summary>已获准请求的取消信号；锁定或切代后必须关闭该请求。</summary>
    public sealed record Lease(Guid Profile, long Revision, CancellationToken Revoked);

    private static readonly Check[] RequiredChecks = Enum.GetValues<Check>(); // 必检项不能被输入省略。
    private readonly object _sync = new(); // 串行化放行、失效和手动开关。
    private Snapshot _current = new(null, 0, Phase.Locked, false, "尚未验收");
    private CancellationTokenSource? _browser;
    private CancellationTokenSource? _api;

    /// <summary>读取当前状态，不触发探测。</summary>
    public Snapshot Status { get { lock (_sync) return _current; } }

    /// <summary>开启一轮新验收，同时取消之前所有业务。</summary>
    /// <param name="profile">要验收的配置 ID。</param>
    /// <returns>只可提交给本轮的版本号。</returns>
    public long Begin(Guid profile)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(profile, Guid.Empty);
        return Transition(profile, Phase.Checking, "正在验收", keepProfile: false);
    }

    /// <summary>提交当前配置的一轮检查；缺项、失败和迟到结果都不能放行。</summary>
    /// <param name="revision">Begin 返回的版本号。</param>
    /// <param name="evidence">本轮所有检查的通过状态。</param>
    /// <returns>仅在本轮被放行时返回 true。</returns>
    public bool Complete(long revision, IReadOnlyDictionary<Check, bool> evidence)
    {
        lock (_sync)
        {
            if (_current.Revision != revision || _current.State != Phase.Checking) return false;
            foreach (var check in RequiredChecks)
            {
                if (evidence.TryGetValue(check, out var pass) && pass) continue;
                _current = _current with { State = Phase.Locked, Reason = $"检查未通过：{check}" };
                return false;
            }

            _browser = new();
            _current = _current with { State = Phase.Ready, Reason = "本轮验收通过" };
            return true;
        }
    }

    /// <summary>关闭两类入口并撤销所有在途请求；不会自行重开。</summary>
    /// <param name="reason">界面可显示的非敏感原因。</param>
    public void Lock(string reason) => Transition(null, Phase.Locked, reason, keepProfile: true);

    /// <summary>只在已验收工作区开启 API；关闭时不打断浏览器。</summary>
    /// <param name="enabled">用户手动设置的状态。</param>
    /// <returns>开关是否生效。</returns>
    public bool SetApi(bool enabled)
    {
        lock (_sync)
        {
            if (enabled && _current.State != Phase.Ready) return false;
            if (enabled == _current.ApiEnabled) return true;
            Revoke(_api);
            _api = enabled ? new() : null;
            _current = _current with { ApiEnabled = enabled };
        }

        return true;
    }

    /// <summary>读取指定入口的放行信号；锁定时不创建租约。</summary>
    /// <param name="channel">请求所属入口。</param>
    /// <returns>当前租约，或 null 表示禁止。</returns>
    public Lease? Acquire(Channel channel)
    {
        lock (_sync)
        {
            if (_current.State != Phase.Ready || _current.Profile is not Guid profile) return null;
            var cancellation = channel switch { Channel.Browser => _browser, Channel.Api => _api, _ => null };
            return cancellation is null ? null : new(profile, _current.Revision, cancellation.Token);
        }
    }

    /// <summary>仅关闭同一轮验收，不让旧超时覆盖新配置。</summary>
    /// <param name="revision">出错的验收版本。</param>
    /// <param name="reason">内部固定原因。</param>
    internal void Reject(long revision, string reason)
    {
        lock (_sync)
        {
            if (_current.Revision == revision && _current.State == Phase.Checking)
            {
                _current = _current with { State = Phase.Locked, Reason = reason };
            }
        }
    }

    /// <summary>在同一临界区切换代次并标记两个旧入口的令牌。</summary>
    /// <param name="profile">新配置。</param>
    /// <param name="phase">新状态。</param>
    /// <param name="reason">脱敏原因。</param>
    /// <param name="keepProfile">是否保留旧配置 ID。</param>
    /// <returns>新版本号。</returns>
    private long Transition(Guid? profile, Phase phase, string reason, bool keepProfile)
    {
        lock (_sync)
        {
            var revision = checked(_current.Revision + 1);
            _current = new(keepProfile ? _current.Profile : profile, revision, phase, false, reason);
            Revoke(_browser);
            Revoke(_api);
            _browser = _api = null;
            return revision;
        }
    }

    /// <summary>同步标记令牌，异步执行回调；坏回调不能阻止另一入口锁定。</summary>
    /// <param name="source">已与新请求分离的旧入口信号。</param>
    private static void Revoke(CancellationTokenSource? source)
    {
        if (source is not null)
        {
            _ = ObserveAsync(source.CancelAsync());
        }
    }

    /// <summary>观察回调异常，不转发可能包含业务数据的原始异常。</summary>
    /// <param name="callbacks">取消回调的任务。</param>
    /// <returns>所有回调结束后完成。</returns>
    private static async Task ObserveAsync(Task callbacks)
    {
        try { await callbacks.ConfigureAwait(false); }
        catch (Exception) when (callbacks.IsFaulted) { }
    }
}

/// <summary>为每轮验收设置截止时间，并隔离先前配置的迟到结果。</summary>
public sealed class ReadinessRunner(WorkspacePolicy policy)
{
    /// <summary>运行注入的检查；检查超时或异常时保持锁定。</summary>
    /// <param name="profile">被检查的配置。</param>
    /// <param name="probe">产出这一轮完整证据的检查函数。</param>
    /// <param name="timeout">本轮总时限。</param>
    /// <param name="cancellationToken">调用方取消信号。</param>
    /// <returns>本轮是否通过。</returns>
    public async Task<bool> RunAsync(Guid profile,
        Func<CancellationToken, Task<IReadOnlyDictionary<WorkspacePolicy.Check, bool>>> probe,
        TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var token = deadline.Token; // 迟到的检查仍可读取同一个令牌。
        var revision = policy.Begin(profile);
        try
        {
            token.ThrowIfCancellationRequested();
            var evidence = await Task.Run(() => probe(token), token).WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return policy.Complete(revision, evidence);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            policy.Reject(revision, cancellationToken.IsCancellationRequested ? "验收已取消" : "验收超时");
            return false;
        }
        catch (Exception)
        {
            policy.Reject(revision, "验收异常");
            return false;
        }
    }
}

