using System.Collections.Concurrent;
using System.Diagnostics;

using static Airlite.Guard.Wfp.WfpNative;

namespace Airlite.Guard.Wfp;

/// <summary>
/// 规则看守：订阅 WFP 过滤器变更（快速发现删改），并每秒全量核对一次（兜底开机过滤器等订阅看不到的变化）。
/// 发现问题调用 onTamper（安全类），WFP 本身不可用调用 onUnavailable（环境类）。所有检查在同一个工作线程串行执行。
/// </summary>
internal sealed class WfpWatch : IDisposable
{
    private const int PeriodMs = 1000; // 全量核对周期

    private readonly WfpRules rules; // 预期规则
    private readonly ActiveKeySet activeKeys; // 合法动态键
    private readonly Action<string> onTamper; // 规则被外部改：安全类锁定 + 修复
    private readonly Action<string> onUnavailable; // WFP 不可用：环境类锁定
    private readonly HashSet<Guid> expectedKeys; // 预期持久/开机规则键
    private readonly Dictionary<Guid, string> names; // 键 → 规则名
    private readonly BlockingCollection<FilterChange> changes = new(); // 订阅回调排队
    private readonly CancellationTokenSource stop = new(); // 停止信号
    private readonly Thread worker; // 工作线程
    private readonly FilterChangeCallback callback; // 回调委托：必须持有引用，防止被回收

    private WfpEngine? engine; // 看守用的引擎会话
    private IntPtr subscription; // 订阅句柄

    public RuleReport? LastReport { get; private set; } // 最近一次全量核对
    public long LastCheckTicks { get; private set; } // 最近一次核对完成的 Environment.TickCount64

    /// <summary>创建看守（不启动）。</summary>
    /// <param name="rules">预期规则。</param>
    /// <param name="activeKeys">合法动态键。</param>
    /// <param name="onTamper">规则被外部改时的处理。</param>
    /// <param name="onUnavailable">WFP 不可用时的处理。</param>
    public WfpWatch(WfpRules rules, ActiveKeySet activeKeys, Action<string> onTamper, Action<string> onUnavailable)
    {
        this.rules = rules;
        this.activeKeys = activeKeys;
        this.onTamper = onTamper;
        this.onUnavailable = onUnavailable;
        expectedKeys = [.. rules.Specs.Select(s => s.Key)];
        names = rules.Specs.ToDictionary(s => s.Key, s => s.Name);
        callback = OnChange;
        worker = new Thread(Run) { IsBackground = true, Name = "wfp-watch" };
    }

    /// <summary>启动工作线程。</summary>
    public void Start() => worker.Start();

    /// <summary>停止看守并取消订阅。</summary>
    public void Dispose()
    {
        stop.Cancel();
        worker.Join(3000);
        CloseEngine();
    }

    /// <summary>用看守自己的会话做一次修复（在看守线程外调用也安全：修复走独立会话）。</summary>
    /// <returns>修复后的核对结果。</returns>
    public RuleReport RepairNow()
    {
        using WfpEngine repairEngine = new(dynamic: false, "AirLite repair"); // 修复会话
        RuleReport report = rules.Repair(repairEngine, activeKeys); // 修复结果
        LastReport = report;
        return report;
    }

    /// <summary>工作线程：处理订阅事件，并按周期全量核对。</summary>
    private void Run()
    {
        long nextCheck = 0; // 下次全量核对时刻
        while (!stop.IsCancellationRequested)
        {
            try
            {
                // 会话失效（含 BFE 重启）后重建并重新订阅。
                if (engine is null)
                {
                    OpenEngine();
                }

                // 有事件先处理事件，没有就等到下次核对。
                int wait = (int)Math.Max(0, nextCheck - Environment.TickCount64); // 等待毫秒
                if (changes.TryTake(out FilterChange change, wait, stop.Token))
                {
                    HandleChange(change);
                    continue;
                }

                FullCheck();
                nextCheck = Environment.TickCount64 + PeriodMs;
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception error)
            {
                Log.Write($"规则看守出错：{error.Message}");
                CloseEngine();
                onUnavailable($"WFP 不可用：{error.Message}");
                stop.Token.WaitHandle.WaitOne(500);
            }
        }
    }

    /// <summary>订阅回调：只排队，不在 BFE 回调线程里调 WFP。</summary>
    /// <param name="context">未用。</param>
    /// <param name="change">变更。</param>
    private void OnChange(IntPtr context, in FilterChange change)
    {
        changes.Add(change);
    }

    /// <summary>判断一条变更是否属于外部篡改。</summary>
    /// <param name="change">变更。</param>
    private void HandleChange(FilterChange change)
    {
        bool expected = expectedKeys.Contains(change.FilterKey); // 预期的持久/开机规则

        // 删除：删的是 Guard 的规则（持久、开机或还没开始撤销的放行）就是篡改。
        if (change.ChangeType == ChangeDelete)
        {
            if (expected || activeKeys.IsLive(change.FilterKey))
            {
                string name = names.GetValueOrDefault(change.FilterKey, $"动态放行 {change.FilterKey}"); // 规则名
                onTamper($"规则被删除：{name}");
            }

            return;
        }

        // 新增：不是 Guard 加的、却挂在 AirLite 子层/提供者下，就是外来规则。
        if (change.ChangeType == ChangeAdd && !expected && !activeKeys.IsAllowed(change.FilterKey))
        {
            WfpFilterInfo? filter = engine!.GetFilter(change.FilterId); // 新过滤器
            if (filter is not null && (filter.SubLayer == WfpRules.SubLayerKey || filter.Provider == WfpRules.ProviderKey))
            {
                onTamper($"AirLite 子层出现外来规则：{filter.Name} key={filter.Key}");
            }
        }
    }

    /// <summary>全量核对。</summary>
    private void FullCheck()
    {
        Stopwatch watch = Stopwatch.StartNew(); // 核对耗时
        RuleReport report = rules.Inspect(engine!, activeKeys); // 核对结果
        LastReport = report;
        LastCheckTicks = Environment.TickCount64;
        if (!report.Intact)
        {
            onTamper($"规则不完整：缺失 {report.Missing.Count}、被改 {report.Changed.Count}、外来 {report.Foreign.Count}"
                + $"（{string.Join("；", report.Missing.Concat(report.Changed).Concat(report.Foreign.Select(f => f.Name)).Take(4))}）");
        }

        if (watch.ElapsedMilliseconds > 500)
        {
            Log.Write($"规则核对耗时偏长：{watch.ElapsedMilliseconds} ms");
        }
    }

    /// <summary>打开引擎并订阅全部过滤器变更。</summary>
    private void OpenEngine()
    {
        engine = new WfpEngine(dynamic: false, "AirLite watch");
        FilterSubscription request = new() { Flags = NotifyOnAdd | NotifyOnDelete }; // 不带模板：全部过滤器
        WfpEngine.Check(FwpmFilterSubscribeChanges0(engine.Handle, in request, callback, IntPtr.Zero, out subscription),
            "FwpmFilterSubscribeChanges0");
    }

    /// <summary>取消订阅并关闭会话。</summary>
    private void CloseEngine()
    {
        if (engine is null)
        {
            return;
        }

        if (subscription != IntPtr.Zero)
        {
            FwpmFilterUnsubscribeChanges0(engine.Handle, subscription);
            subscription = IntPtr.Zero;
        }

        engine.Dispose();
        engine = null;
    }
}
