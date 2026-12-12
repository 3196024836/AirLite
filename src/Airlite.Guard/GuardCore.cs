using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

using Microsoft.Win32.SafeHandles;

using Airlite.Core.Lines;
using Airlite.Guard.Wfp;

namespace Airlite.Guard;

/// <summary>工作区状态（§7.1）。</summary>
internal enum GuardState
{
    Locked, // 锁定：无放行、无联网进程
    Verifying, // 验收中（本机各项检测）
    Checking, // Claude 检测中：线路已通、浏览器只开检测页，租约照常
    Open, // 已放行
}

/// <summary>锁定原因的类别（§7.1）：环境类可直接重新进入，安全类必须用户先确认。</summary>
internal enum LockClass
{
    Environment, // 环境类
    Security, // 安全类
}

/// <summary>要在工作区 Job 里启动的一个受管程序。</summary>
/// <param name="Role">角色（决定路径）。</param>
/// <param name="Arguments">命令行参数。</param>
internal sealed record LaunchItem(ProgramRole Role, string Arguments);

/// <summary>
/// Guard 核心：多个联网工作区并行（阶段 3）。每个打开的工作区是一个会话，各有自己的状态、锁定原因、
/// 联网部分（Mihomo Job + 动态放行）、15 s 租约、出口探测线程和自动复验；一个会话出事只锁它自己。
/// 全局事件（网络变化、睡眠）锁全部会话；规则被篡改时锁全部会话并挂全局警报，确认前不许打开或复验。
/// 所有状态修改在 sync 锁内完成；锁定顺序遵循 §5.1：先结束联网进程，再撤放行。
/// 多工作区靠路径视图（§4.2）区分 WFP App ID：会话占一个槽位，只放行该槽位的浏览器内核和 Mihomo。
/// </summary>
internal sealed partial class GuardCore : IDisposable, IRelayHost
{
    private const int LeaseMs = 15_000; // 放行租约
    private const int RenewIntervalMs = 2_000; // 探测线程续租间隔
    private const int WatchdogIntervalMs = 250; // 看门线程检查间隔
    private const int RuleFreshMs = 3_000; // 规则核对结果有效期（超过不续租）
    private const int SlowTearDownMs = 1_000; // 收拾联网部分超过这么久就在日志里写明慢在哪
    private const int ProbeIntervalMs = 2_000; // 出口快速探测间隔
    private const int ProbeFailLimit = 2; // 连续失败几次锁定
    private const int ProbeFailLimitChecking = 4; // Claude 检测中连续失败几次锁定：检测页本身在占这条线路，探测更容易超时（浏览器仍只能走本线路，不会直连）
    private const int VerifyTimeoutMs = 8_000; // 验收时每个端点的超时
    internal const int MihomoListenTimeoutMs = 15_000; // 等 Mihomo 开始监听的上限：电脑忙时它要好几秒；真起不来会先退出，不用等满
    private const int GracefulCloseMs = 10_000; // 等浏览器正常退出的上限，超时强杀
    private const int SharedMaxParallel = 8; // 没配路径视图时最多同时打开的工作区数
    private const string RawId = "test"; // 阶段 1 测试入口用的会话 id
    private static readonly string[] StepIds = ["rules", "nic", "line", "exit", "claude"]; // 进入检测的步骤（顺序即流水线）

    private readonly GuardPolicy policy; // 策略
    private readonly PortPlan ports; // 端口划分
    private readonly bool wfpEnabled; // 是否管理 WFP（开发模式可关）
    private readonly bool launchAsConsoleUser; // 服务模式：以控制台用户身份启动业务进程
    private readonly WfpRules? rules; // 持久规则
    private readonly ActiveKeySet activeKeys = new(); // 合法动态放行键
    private readonly object sync = new(); // 状态锁
    private readonly CancellationTokenSource stop = new(); // 停止信号
    private readonly ManualResetEventSlim probeGate = new(true); // 探测线程闸门：关闭即模拟“卡死”
    private readonly Thread probeThread; // 探测（续租）线程
    private readonly Thread watchdogThread; // 租约看门线程
    private readonly DohResolver resolver; // 节点预解析
    private readonly Dictionary<string, Session> sessions = []; // 打开中的会话（按工作区 id）
    private readonly List<Session> closingSessions = []; // 正在正常退出的会话（等浏览器把 Cookie 等写盘）
    private readonly Dictionary<string, Task> closingTasks = []; // 各工作区的收尾任务；重开前等它结束
    private readonly HashSet<string> opening = []; // 用户正在点「打开浏览器」的工作区：等上一个会话收尾期间，后台不许给它开只开线路或检测会话

    private WfpWatch? watch; // 规则看守
    private string? alertReason; // 全局警报（规则篡改）；非空时不许打开或复验
    private string uiTheme = "light"; // 控制台当前主题（dark / light）：启动浏览器外壳时带上，外壳轮询 browser.state 时跟着换
    private long version; // 证据版本号：任何事件加一
    private long openSequence; // 会话打开序号（兼容字段取最早的会话）
    private bool envFault; // 测试：模拟环境检测一直不通过（test.envFault）
    private int lineRetryMs = 5000; // 反代线路自动重试间隔（翻倍，封顶 EnvGate.MaxBackoffMs）
    private string idleReason = "服务启动，等待验收"; // 没有会话时显示的原因
    private string networkSnapshot = ""; // 最近的网络快照
    private readonly Dictionary<string, JsonObject> lastStops = []; // 各工作区最近一次熔断（原因、类别、是否待确认）
    private Process? consoleProcess; // 已登记的控制台进程：它退出 = 全部熔断
    private const int ConsoleExitGraceMs = 3000; // 嵌入的浏览器退出后，等控制台进程退出信号的最长时间

    /// <summary>创建核心（不启动线程）。</summary>
    /// <param name="policy">策略。</param>
    /// <param name="wfpEnabled">是否管理 WFP。</param>
    /// <param name="launchAsConsoleUser">是否以控制台用户身份启动业务进程。</param>
    /// <param name="ports">端口划分（正式版 / 开发实例），见 <see cref="PortPlan.For"/>。</param>
    /// <param name="usageUrl">用量接口（正式版固定官方地址；只有开发实例能换成本机假接口）。</param>
    public GuardCore(GuardPolicy policy, bool wfpEnabled, bool launchAsConsoleUser, PortPlan ports, string usageUrl = RelayHost.DefaultUsageUrl)
    {
        this.policy = policy;
        this.ports = ports;
        this.wfpEnabled = wfpEnabled;
        this.launchAsConsoleUser = launchAsConsoleUser;
        rules = wfpEnabled ? new WfpRules(policy) : null;
        Vault = new Vault(policy.DataDir);
        Settings = new SettingsStore(policy.DataDir, ports);
        Lines = new LineStore(policy.DataDir, Vault) { ExitMode = () => Settings.ExitPolicy };
        Workspaces = new WorkspaceStore(policy.DataDir) { ExitMode = () => Settings.ExitPolicy };
        Settings.MigrateExitPolicy(Workspaces);
        Lines.NodeUsers = AccountsUsingNode; // 删住宅 IP 前查有没有账号在用（GuardCore.NodeCheck.cs）
        env.SetEnabled(Settings.Get()["protectionEnabled"]!.GetValue<bool>());
        Relay = new RelayHost(policy, wfpEnabled, launchAsConsoleUser, activeKeys, Vault, Settings, this) { UsageUrl = usageUrl };
        Migration = new Migration(this);
        Backups = new Backup(this, policy.DataDir);
        resolver = new DohResolver(policy.DohServers, allowLocal: !wfpEnabled || policy.TestMode); // 正式运行只认公网节点
        probeThread = new Thread(ProbeLoop) { IsBackground = true, Name = "lease-probe" };
        watchdogThread = new Thread(WatchdogLoop) { IsBackground = true, Name = "lease-watchdog" };
    }

    public Vault Vault { get; } // 保管库
    public LineStore Lines { get; } // 线路库
    public WorkspaceStore Workspaces { get; } // 工作区库
    public SettingsStore Settings { get; } // 设置
    public RelayHost Relay { get; } // 反代（阶段 4）
    public Migration Migration { get; } // AirLock 迁移（阶段 5）
    public Backup Backups { get; } // 加密备份与恢复（阶段 6）
    public string PipeName { get; set; } = PipeServer.DefaultName; // 浏览器外壳连回来的管道名

    /// <summary>最多同时打开几个工作区：配了路径视图就是槽位数。</summary>
    public int MaxParallel => policy.SlotCount > 0 ? policy.SlotCount : SharedMaxParallel;

    /// <summary>启动：核对规则（不完整则安全锁定并修复）、开启看守和各线程、订阅网络变化。一律从锁定开始。</summary>
    public void Start()
    {
        Log.Write($"Guard 启动：pid={Environment.ProcessId} wfp={wfpEnabled} 用户会话启动={launchAsConsoleUser} 策略={policy.Version} 视图槽位={policy.SlotCount}");
        Vault.RegisterSecretsForRedaction();
        if (rules is not null)
        {
            watch = new WfpWatch(rules, activeKeys, OnTamper, why => InvalidateEnvironment("rules", why));
            RuleReport report = watch.RepairNow(); // 启动时核对并补齐（首次安装后也走这里）
            Log.Write($"启动核对：预期 {rules.Specs.Count}，存在 {report.Present}（开机 {report.BootTimePresent}），完整={report.Intact}");
            watch.Start();
        }

        networkSnapshot = NetworkSnapshot();
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        probeThread.Start();
        watchdogThread.Start();
        Relay.Start();
        Backups.Start();
        StartAutoEnable();
        envTimer = new Timer(_ => OnRecheckTimer());
        try
        {
            RunChecks(); // 启动即自动检测环境；没过会按退避自动重检
        }
        catch (Exception error)
        {
            Log.Write($"启动检测出错：{Log.Redact(error.Message)}");
            ScheduleRecheck(EnvGate.MinBackoffMs);
        }
    }

    /// <summary>停止：关闭全部工作区、停看守和线程。</summary>
    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        envTimer?.Dispose();
        autoTimer?.Dispose();
        lock (sync)
        {
            StopNodeQueueLocked("服务停止");
            foreach (Session session in sessions.Values.ToList())
            {
                CloseSessionLocked(session, "服务停止", graceful: false);
            }
        }

        Backups.Dispose();
        Relay.Dispose(); // 工作区已全部停下：停 CPA、读回令牌、删明文
        stop.Cancel();
        probeGate.Set();
        watch?.Dispose();
        resolver.Dispose();
    }

    /// <summary>阶段 1 测试入口：开放行、建 Job、启动受管进程、给 15 s 租约（会话 id 固定为 test，不自动复验）。</summary>
    /// <param name="permits">放行请求。</param>
    /// <param name="launch">要启动的程序。</param>
    /// <returns>启动结果（PID、放行键）。</returns>
    public JsonObject Open(PermitRequest permits, IReadOnlyList<LaunchItem> launch)
    {
        lock (sync)
        {
            RequireOpenable();
            if (sessions.TryGetValue(RawId, out Session? old))
            {
                if (old.State != GuardState.Locked)
                {
                    throw new InvalidOperationException("测试会话已打开");
                }

                sessions.Remove(RawId);
            }

            Session raw = new(RawId, new JsonObject(), 0, "", "", null, 0, ++openSequence); // 测试会话
            sessions[RawId] = raw;
            raw.State = GuardState.Verifying;
            long openVersion = ++version; // 本次打开的版本号
            NetPart opened = new(openVersion); // 联网部分
            raw.Net = opened;
            try
            {
                // 二进制校验：哈希钉不符是安全类事件。
                foreach (LaunchItem item in launch)
                {
                    VerifyBinary(policy.Single(item.Role));
                }

                // 顺序：先放行再启动，业务进程第一条连接就能命中放行。
                opened.Job = new JobHost((pid, abnormal) => OnJobExit(raw, openVersion, pid, abnormal));
                if (wfpEnabled)
                {
                    opened.Permits = new WfpPermits(policy, permits, activeKeys);
                }

                using SafeAccessTokenHandle? token = launchAsConsoleUser ? UserSession.ConsoleUserToken() : null; // 用户令牌
                foreach (LaunchItem item in launch)
                {
                    string path = policy.Single(item.Role).Path; // 受管路径
                    int pid = opened.Job.Launch(path, item.Arguments, token); // 新进程
                    opened.Processes.Add((item.Role, pid));
                    Log.Write($"启动受管进程：{item.Role} pid={pid} {path} {item.Arguments}");
                }

                EnterOpenLocked(raw);
                Log.Write($"测试会话已放行：版本 {version}，放行 {opened.Permits?.Added.Count ?? 0} 条，租约 {LeaseMs} ms");
                return new JsonObject
                {
                    ["version"] = version,
                    ["pids"] = ProcessesJson(opened),
                    ["permits"] = PermitsJson(opened),
                };
            }
            catch (Exception error)
            {
                LockLocked(raw, error is SecurityException ? LockClass.Security : LockClass.Environment, "process", $"打开失败：{error.Message}");
                throw;
            }
        }
    }

    /// <summary>打开一个工作区（正式流程）：占一个视图槽位、分配入口端口和口令、开始验收；首次通过后启动浏览器。</summary>
    /// <param name="id">工作区 id。</param>
    /// <param name="browserTest">测试模式下给浏览器外壳的测试参数（可空）。</param>
    /// <param name="parentHwnd">控制台里放浏览器的容器窗口句柄（0 = 浏览器自己开顶层窗口）。</param>
    /// <param name="theme">控制台当前主题（dark / light；null = 不变）。</param>
    /// <returns>工作区状态。</returns>
    public JsonObject OpenWorkspace(string id, JsonObject? browserTest, long parentHwnd = 0, string? theme = null)
    {
        lock (sync)
        {
            if (theme is not null)
            {
                uiTheme = CheckTheme(theme);
            }

            opening.Add(id); // 等收尾期间，后台的反代线路、定期重检、自动开启都不许抢先给它开会话（否则又占回槽位）
        }

        try
        {
            for (int round = 1; ; round++)
            {
                if (OpenWorkspaceOnce(id, browserTest, parentHwnd, round) is { } opened)
                {
                    return opened;
                }
            }
        }
        finally
        {
            lock (sync)
            {
                opening.Remove(id);
            }
        }
    }

    /// <summary>
    /// 打开一次：先等这个工作区上一次关闭的收尾（浏览器写盘、占着槽位），再开会话。
    /// 碰上只开线路、后台检测的会话就收掉；它的浏览器内核还在收尾时返回 null，由调用方等收尾后再来一轮。
    /// </summary>
    /// <param name="id">工作区 id。</param>
    /// <param name="browserTest">浏览器测试参数（可空）。</param>
    /// <param name="parentHwnd">放浏览器的容器窗口句柄。</param>
    /// <param name="round">第几轮（只有第 1 轮会因为刚收掉的会话还在收尾而要求重来）。</param>
    /// <returns>工作区状态；null = 刚收掉的会话还在收尾，等它结束再来一轮。</returns>
    private JsonObject? OpenWorkspaceOnce(string id, JsonObject? browserTest, long parentHwnd, int round)
    {
        Task previous; // 上一次关闭的收尾
        lock (sync)
        {
            RequireEnvironmentLocked(); // 先看闸门：环境没过就当场拒绝，不先等上一个浏览器收尾（等完时自动重检可能已经过了，拒绝就变成了放行）
            previous = closingTasks.GetValueOrDefault(id) ?? Task.CompletedTask;
        }

        previous.Wait(GracefulCloseMs + 3000); // 上一个浏览器还在写盘时先等它，避免同一资料目录被两个内核同时打开，也等它把槽位让出来
        lock (sync)
        {
            if (import?.Workspace == id)
            {
                throw new InvalidOperationException("这个工作区正在导入浏览资料，导完再打开");
            }
        }

        JsonObject config = Workspaces.Get(id); // 工作区配置
        if (config["status"]?.GetValue<string>() == "discarded")
        {
            throw new InvalidOperationException("这个工作区已放弃，先恢复再打开");
        }

        if (config["nodeId"]?.GetValue<string>() is not { Length: > 0 })
        {
            throw new InvalidOperationException("工作区还没选节点");
        }

        lock (sync)
        {
            if (sessions.TryGetValue(id, out Session? existing))
            {
                if (!existing.LineOnly)
                {
                    return SessionJson(existing);
                }

                if (existing.State == GuardState.Open && !existing.Probe && existing.Net is not null &&
                    existing.BrowserJob is null && browserTest is null && existing.Exit is not null &&
                    existing.Config["nodeId"]?.GetValue<string>() == config["nodeId"]?.GetValue<string>() &&
                    existing.LeaseDeadline > Environment.TickCount64 && existing.ProbeFailures == 0)
                {
                    RequireOpenable();
                    existing.LineOnly = false;
                    existing.ParentHwnd = parentHwnd;
                    existing.Config = config;
                    try
                    {
                        BeginClaudeLocked(existing);
                        Relay.Changed();
                    }
                    catch
                    {
                        LockLocked(existing, LockClass.Environment, "claude-check", "启动 Claude 检测失败，请重新检测");
                        throw;
                    }
                    return SessionJson(existing);
                }

                if (existing.NeedsAck)
                {
                    existing.ParentHwnd = parentHwnd;
                    existing.LineOnly = false; // 线路因安全事件停着：留着原因等确认，确认后复验时按浏览器模式走
                    return SessionJson(existing);
                }

                CloseSessionLocked(existing, "改为打开浏览器"); // 收掉只开线路或后台检测的会话，按浏览器模式从头检测（含现场 Claude 检测）
                if (round == 1 && closingTasks.TryGetValue(id, out Task? closing) && !closing.IsCompleted)
                {
                    return null; // 后台检测的浏览器内核还在收尾、占着槽位和资料目录：等它结束再开
                }
            }

            RequireOpenable();
            if (lastStops.GetValueOrDefault(id) is { } stopped && stopped["needsAck"]?.GetValue<bool>() == true)
            {
                throw new InvalidOperationException($"上次是因为安全事件停下的，先确认再进入：{stopped["reason"]}");
            }

            return SessionJson(StartSessionLocked(id, config, browserTest, parentHwnd, lineOnly: false));
        }
    }

    /// <summary>新建会话并开始进入检测（调用方持有 sync，已做过 RequireOpenable 和安全事件确认检查）。</summary>
    /// <param name="id">工作区 id。</param>
    /// <param name="config">工作区配置。</param>
    /// <param name="browserTest">浏览器测试参数（可空）。</param>
    /// <param name="parentHwnd">控制台里放浏览器的容器窗口（0 = 顶层窗口）。</param>
    /// <param name="lineOnly">只开线路（反代用，不开浏览器）。</param>
    /// <param name="probe">只做 Claude 检测（首页「重新检测」）：浏览器内核后台无窗口，判完就关。</param>
    /// <param name="nodeCheck">节点检测会话（不属于任何账号）。</param>
    /// <param name="updateLine">更新专用线路（同时是节点检测会话；线路通了就进入 Open，不做 Claude 检测，也不写节点检测结论）。</param>
    /// <returns>新会话。</returns>
    private Session StartSessionLocked(string id, JsonObject config, JsonObject? browserTest, long parentHwnd, bool lineOnly, bool probe = false,
        bool nodeCheck = false, bool updateLine = false)
    {
        if (lineOnly && opening.Contains(id))
        {
            throw new InvalidOperationException("用户正在打开这个账号的浏览器，后台线路和检测让路"); // 后台调用方都接这个异常、只记日志
        }

        // 视图槽位（用完会抛：必须在清掉上次停下记录之前，免得待确认的安全事件被抹掉）。
        // 节点检测会话固定走公共路径（槽位 0）：不带账号资料、Mihomo 每会话独立口令，不跟账号抢视图槽位，并发数由 nodeCheckParallel 单独管。
        if (!nodeCheck) config["exitPolicy"] = Settings.ExitPolicy;
        int slot = nodeCheck ? 0 : PickSlot();
        ushort port = PickPort(); // 入口端口
        lastStops.Remove(id);
        Session session = new(id, config, port, RandomToken(12), RandomToken(24), policy.ExitEndpoints, slot, ++openSequence)
        {
            BrowserTest = browserTest,
            ParentHwnd = parentHwnd,
            LineOnly = lineOnly,
            Probe = probe,
            NodeCheck = nodeCheck,
            UpdateLine = updateLine,
        }; // 新会话
        sessions[id] = session;
        ChangeFeed.Bump();
        if (config["relay"]?["enabled"]?.GetValue<bool>() == true && Relay.Configured)
        {
            // 反代入口：同一 Mihomo 的第二个端口，一次性账号只给 CPA（03 §7.1）。全局开关随时可开，不用重进。
            session.RelayPort = PickPort();
            session.RelayUser = RandomToken(12);
            session.RelayPassword = RandomToken(24);
            Log.AddSecret(session.RelayPassword);
        }

        Log.AddSecret(session.Password);
        string mode = updateLine ? "，更新专用临时线路（只开线路，不做 Claude 检测）" : probe ? "，只做 Claude 检测（后台无窗口）" : lineOnly ? "，只开线路给反代用" : ""; // 打开方式
        Log.Write($"打开工作区 {id}（{config["name"]}）{mode}：槽位 {slot}，入口端口 {port}"
            + (session.RelayPort != 0 ? $"，反代入口 {session.RelayPort}" : ""));
        WsEvent(session, "info", probe ? "首页重新检测：走专属线路做 Claude 检测（不开浏览器窗口）"
            : lineOnly ? "自动打开专属线路（反代用，不开浏览器）" : "打开工作区");
        new Thread(() => ExitLoop(session)) { IsBackground = true, Name = $"exit-probe-{id}" }.Start();
        StartVerifyLocked(session, "opening", lineOnly ? "只开线路：正在逐项检测" : "进入工作区：正在逐项检测");
        return session;
    }

    /// <summary>反代线路对齐（Guard 统一裁决，幂等）：该开的账号只开专属线路（不开浏览器），不该开的只开线路会话关掉。
    /// 该开 = 反代总开关开、装了反代程序、账号自己开了反代且绑了 Claude 账号、没放弃、选了节点、已确认出口绑定、上次停下不是安全事件，
    /// 并且环境闸门通过、无警报、规则完整（和手动打开同一个 RequireOpenable）。见 docs/09 “只开线路模式”。</summary>
    /// <param name="why">触发原因（写日志）。</param>
    public void SyncRelayLines(string why)
    {
        HashSet<string> bound = Relay.BoundWorkspaces(); // 绑了 Claude 账号的工作区（先取：锁顺序 gate → sync）
        lock (sync)
        {
            bool relayOn = RelayAllowed && Relay.Configured && Settings.Get()["relayEnabled"]?.GetValue<bool>() == true; // 开关和放行条件同时成立
            List<string> opened = []; // 本次打开的
            foreach (Session line in sessions.Values.Where(s => s.LineOnly && !s.Probe).ToList()) // 只检测的会话判完自己关
            {
                JsonObject? now = TryGetWorkspace(line.Id); // 当前配置
                if (!relayOn || !bound.Contains(line.Id) || now is null || !LineWanted(now)
                    || now["nodeId"]?.GetValue<string>() != line.Config["nodeId"]?.GetValue<string>()
                    || now["exitPolicy"]?.GetValue<string>() != line.Config["exitPolicy"]?.GetValue<string>())
                {
                    CloseSessionLocked(line, "反代不再需要这条线路（或换了节点、出口策略）");
                }
                else if (line.State == GuardState.Locked && !line.NeedsAck && line.Kind != "claude-check")
                {
                    CloseSessionLocked(line, "重试打开线路"); // 上次检测没通过（环境类）：收掉，下面重新开
                }
            }

            if (!relayOn)
            {
                return;
            }

            try
            {
                RequireOpenable();
            }
            catch (InvalidOperationException error)
            {
                Log.Write($"反代线路暂不打开（{why}）：{error.Message}");
                return;
            }

            foreach (string id in bound.Where(i => !sessions.ContainsKey(i) && import?.Workspace != i))
            {
                if (TryGetWorkspace(id) is { } config && LineWanted(config) && lastStops.GetValueOrDefault(id)?["needsAck"]?.GetValue<bool>() != true)
                {
                    try
                    {
                        StartSessionLocked(id, config, null, 0, lineOnly: true);
                        opened.Add(id);
                    }
                    catch (InvalidOperationException error)
                    {
                        Log.Write($"反代线路 {id} 暂不打开（{why}）：{error.Message}"); // 槽位或端口用完：这个账号没线路就不出网，别的账号照开
                    }
                }
            }

            if (opened.Count > 0)
            {
                Log.Write($"反代线路自动打开（{why}）：{string.Join("、", opened)}");
            }
        }
    }

    /// <summary>首页「重新检测」里的 Claude 检测（claude.recheck，Guard 统一裁决）：每个选了节点、确认过出口的账号各开一个只检测会话。
    /// 和进入浏览器同一条流水线——走它自己的订阅线路、核对出口、开 P1（只放行本槽位的浏览器内核连本会话 Mihomo），
    /// 浏览器内核在后台无窗口地打开检测页，读数交 Guard 判定；判完就关，结论和各项读数记进工作区（claudeLast）。
    /// 浏览器开着的账号沿用它进入时的现场检测，不重复测；有待确认安全事件、没确认出口的跳过并说明原因。</summary>
    /// <returns>{ started[], skipped[{ name, why }] }。</returns>
    /// <param name="only">只测这个账号（账号详情页的“检测”；空 = 全部）。</param>
    public JsonObject ClaudeRecheck(string? only = null)
    {
        // 单账号刚完成上轮检测时，浏览器还在收尾。只等它自己的槽位，不占用全局锁。
        if (only is not null)
        {
            Task? previous;
            lock (sync)
            {
                RequireOpenable();
                previous = closingTasks.GetValueOrDefault(only);
            }

            previous?.Wait(GracefulCloseMs + 3000);
        }

        JsonArray started = []; // 开始检测的账号
        JsonArray skipped = []; // 跳过的账号和原因
        lock (sync)
        {
            RequireOpenable();
            foreach (JsonObject space in Workspaces.List().Select(w => w!.AsObject()).Where(w => w["status"]?.GetValue<string>() != "discarded" && (only is null || w["id"]?.GetValue<string>() == only)))
            {
                string id = space["id"]!.GetValue<string>(); // 工作区 id
                string name = space["name"]?.GetValue<string>() ?? id; // 名字
                string? why = space["nodeId"]?.GetValue<string>() is not { Length: > 0 } ? "没选节点"
                    : lastStops.GetValueOrDefault(id)?["needsAck"]?.GetValue<bool>() == true ? "有待确认的安全事件"
                    : import?.Workspace == id ? "正在导入资料" : null; // 不能测的原因
                if (why is null && sessions.TryGetValue(id, out Session? existing))
                {
                    why = existing.Probe ? "正在检测"
                        : !existing.LineOnly ? "浏览器开着：用进入时的现场检测结果"
                        : existing.NeedsAck ? "有待确认的安全事件" : null;
                    if (why is null)
                    {
                        CloseSessionLocked(existing, "首页重新做 Claude 检测（测完自动重开线路）"); // 反代线路：测完由 SyncRelayLines 重开
                    }
                }

                if (why is null && closingTasks.GetValueOrDefault(id) is { IsCompleted: false })
                {
                    why = "上一次检测正在收尾，稍后再试";
                }

                if (why is null && TryGetWorkspace(id) is { } config)
                {
                    try
                    {
                        StartSessionLocked(id, config, null, 0, lineOnly: true, probe: true);
                        started.Add(name);
                        continue;
                    }
                    catch (InvalidOperationException error)
                    {
                        why = error.Message; // 槽位或端口用完
                    }
                }

                skipped.Add(new JsonObject { ["name"] = name, ["why"] = why ?? "账号已删除" });
            }
        }

        Log.Write($"首页重新做 Claude 检测：开始 {started.Count} 个，跳过 {skipped.Count} 个");
        return new JsonObject { ["started"] = started, ["skipped"] = skipped };
    }

    /// <summary>读工作区配置；已删除的返回 null。</summary>
    /// <param name="id">工作区 id。</param>
    /// <returns>配置或 null。</returns>
    private JsonObject? TryGetWorkspace(string id)
    {
        try
        {
            return Workspaces.Get(id);
        }
        catch (Exception error) when (error is KeyNotFoundException or FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>开 P1（只放行本槽位的浏览器内核连本会话 Mihomo；调用方持有 sync，出口核对已通过）。已开过的不重复开。</summary>
    /// <param name="session">会话。</param>
    private void OpenBrowserPermitLocked(Session session)
    {
        if (wfpEnabled && session.Net is { BrowserPermit: null } net)
        {
            net.BrowserPermit = new WfpPermits(policy, new PermitRequest(session.Port, [], false, 0,
                BrowserToMihomo: true, MihomoAccept: false, Slot: session.Slot), activeKeys);
        }
    }

    /// <summary>账号配置上该不该开专属线路：账号开关开着、自己开了反代、没放弃、选了节点、已确认出口绑定（首次确认必须人来点）。</summary>
    /// <param name="config">工作区配置。</param>
    /// <returns>是否该开。</returns>
    private static bool LineWanted(JsonObject config) =>
        IsEnabled(config) && config["relay"]?["enabled"]?.GetValue<bool>() == true && config["status"]?.GetValue<string>() != "discarded"
        && config["nodeId"]?.GetValue<string>() is { Length: > 0 } && config["expectedExit"] is JsonObject;

    /// <summary>反代线路非安全原因停了：排一次自动重检（通过后 SyncRelayLines 重开），间隔 5 s 起翻倍、60 s 封顶。调用方持有 sync。</summary>
    /// <param name="why">原因。</param>
    private void ScheduleLineRetryLocked(string why)
    {
        Log.Write($"反代线路 {lineRetryMs} ms 后自动重试：{why}");
        ScheduleRecheck(lineRetryMs);
        lineRetryMs = Math.Min(lineRetryMs * 2, EnvGate.MaxBackoffMs);
    }

    /// <summary>重新检测：只用于进入时没通过、停在原地的工作区；运行中的工作区要先退出再进入。</summary>
    /// <param name="id">工作区 id（可空：只有一个会话时用它）。</param>
    /// <returns>工作区状态。</returns>
    public JsonObject Reverify(string? id, bool showCheckPage = false)
    {
        lock (sync)
        {
            Session session = Find(id); // 会话
            RequireOpenable();
            if (session.NeedsAck)
            {
                throw new InvalidOperationException($"这个工作区有待确认的安全事件：{session.Reason}");
            }

            if (session.State != GuardState.Locked)
            {
                throw new InvalidOperationException("工作区正在检测或已进入；要重新检测请先退出");
            }

            if (showCheckPage && (session.Kind != "claude-check" || session.LineOnly || session.Probe))
                throw new InvalidOperationException("只有浏览器检测未通过时可以重新检测并打开检测页");
            session.Navigate = showCheckPage ? Settings.Get()["claudeCheckUrl"]?.GetValue<string>() ?? ClaudeCheck.DefaultUrl : null;
            StartVerifyLocked(session, "opening", "重新检测");
            return SessionJson(session);
        }
    }

    /// <summary>关闭工作区：锁定联网部分、让浏览器正常退出（等它把 Cookie 写盘再返回）。</summary>
    /// <param name="id">工作区 id（可空：只有一个会话时用它）。</param>
    /// <param name="why">原因。</param>
    public void CloseWorkspace(string? id, string why)
    {
        Task finishing; // 收尾任务
        lock (sync)
        {
            Session session = Find(id); // 会话
            CloseSessionLocked(session, why);
            finishing = closingTasks.GetValueOrDefault(session.Id) ?? Task.CompletedTask;
        }

        finishing.Wait(GracefulCloseMs + 3000); // 等浏览器正常退出后再回复，调用方此后重开不会撞上资料目录
    }

    /// <summary>用户手动停止一个工作区：熔断（断网、关浏览器），要用时重新进入。</summary>
    /// <param name="id">工作区 id。</param>
    /// <returns>状态。</returns>
    public JsonObject LockWorkspace(string id)
    {
        lock (sync)
        {
            KillLocked(Find(id), LockClass.Environment, "user", "你手动停止了这个工作区");
            return Status();
        }
    }

    /// <summary>熔断全部会话（任何线程可调用，幂等）：断网、关浏览器，必须重新走完整检测才能进入。</summary>
    /// <param name="lockClass">类别。</param>
    /// <param name="kind">原因代号。</param>
    /// <param name="why">原因。</param>
    public void LockAll(LockClass lockClass, string kind, string why)
    {
        lock (sync)
        {
            foreach (Session session in sessions.Values.ToList())
            {
                KillLocked(session, lockClass, kind, why);
            }
        }
    }

    /// <summary>用户手动停止全部。</summary>
    public void LockByUser() => LockAll(LockClass.Environment, "user", "你手动停止了全部工作区");

    /// <summary>系统睡眠/唤醒（服务电源事件）：两种都熔断全部（睡眠前的检测结果醒来后不再可信）。</summary>
    /// <param name="suspending">true 睡眠，false 唤醒。</param>
    public void OnPower(bool suspending)
    {
        Log.Write(suspending ? "系统睡眠" : "系统唤醒");
        InvalidateEnvironment(suspending ? "sleep" : "wake", suspending ? "电脑进入睡眠" : "电脑从睡眠中唤醒，正在自动重新检测");
    }

    /// <summary>登记控制台进程（console.attach）：它退出或崩溃时熔断全部工作区。只认一个，后登记的替换先登记的。</summary>
    /// <param name="pid">控制台 PID。</param>
    /// <returns>结果。</returns>
    public JsonObject AttachConsole(int pid)
    {
        Process process = Process.GetProcessById(pid); // 控制台进程
        lock (sync)
        {
            if (consoleProcess is { } old)
            {
                old.EnableRaisingEvents = false;
                old.Exited -= OnConsoleExited;
                old.Dispose();
            }

            consoleProcess = process;
            process.Exited += OnConsoleExited;
            process.EnableRaisingEvents = true;
            Log.Write($"控制台已登记：pid={pid}");
            return new JsonObject { ["consolePid"] = pid };
        }
    }

    /// <summary>控制台退出：熔断全部。清登记和熔断在同一把锁里做完，
    /// 免得浏览器退出处理插在中间、把会话当成“浏览器已关闭”收掉（那样就丢了“控制台关闭了”这条上次断开记录）。</summary>
    /// <param name="sender">退出的进程。</param>
    /// <param name="args">参数。</param>
    private void OnConsoleExited(object? sender, EventArgs args)
    {
        lock (sync)
        {
            if (!ReferenceEquals(sender, consoleProcess))
            {
                return;
            }

            consoleProcess = null;
            Log.Write("控制台已退出");
            LockAll(LockClass.Environment, "console", "控制台关闭了");
        }
    }

    /// <summary>浏览器交来的 Claude 检测读数（browser.claudeCheck）：只在 Checking 状态、只认本会话的浏览器。</summary>
    /// <param name="clientPid">浏览器外壳 PID。</param>
    /// <param name="readings">读数。</param>
    /// <returns>判定结果。</returns>
    public JsonObject ClaudeCheckReport(int clientPid, JsonObject readings)
    {
        lock (sync)
        {
            Session session = sessions.Values.FirstOrDefault(s => s.BrowserPid == clientPid && clientPid != 0)
                ?? throw new InvalidOperationException("不是工作区的浏览器");
            if (session.State != GuardState.Checking)
            {
                return new JsonObject { ["accepted"] = false };
            }

            string? corrected = ZonePolicy.Correction(Text(readings, "timezone"), Text(readings, "timezoneDetail"),
                session.BrowserZone ?? string.Empty, session.Config["timezone"]?.GetValue<string>(), session.ZoneRetried); // 检测页报出的 Claude 出口时区
            if (corrected is not null)
            {
                // 时区跟 Claude 出口对齐：浏览器改用检测页报出的时区再测一次（不动电脑时区）。一轮只改一次，免得来回跳。
                session.ZoneRetried = true;
                session.BrowserZoneIp = session.Exit?.Ip;
                session.ZoneCorrected = corrected;
                session.BrowserZone = corrected;
                SetStep(session, "claude", "running", $"时区自动对齐到 Claude 出口 {corrected}，重新检测");
                WsEvent(session, "info", $"浏览器时区自动改成 Claude 出口的时区 {corrected}（电脑时区不动）");
                Log.Write($"{session.Id} 时区对齐到 Claude 出口 {corrected}，重测");
                long checkGeneration = session.Generation; // 本次检测代号
                session.CheckTimer?.Dispose();
                session.CheckTimer = new Timer(_ => OnCheckTimeout(session, checkGeneration), null, ClaudeCheck.TimeoutMs, Timeout.Infinite);
                return new JsonObject { ["accepted"] = true, ["retry"] = true, ["timezone"] = corrected };
            }

            int minScore = Settings.Get()["claudeMinScore"]?.GetValue<int>() ?? ClaudeCheck.DefaultMinScore; // 最低分
            (bool? passed, JsonArray items) = ClaudeCheck.Evaluate(readings, session.Exit?.Ip, minScore);
            session.ClaudeItems = items;
            session.ClaudePassed = passed;
            session.ClaudeScore = readings["score"] is JsonValue scoreValue && scoreValue.TryGetValue(out int scoreNumber) ? scoreNumber : null;
            string summary = ClaudeCheck.Summary(passed, items); // 结论
            Log.Write($"{session.Id} {summary}");
            SetStep(session, "claude", passed == true ? "ok" : passed == false ? "fail" : "undetermined", passed == true ? $"{items.Count} 项全部通过" : summary); // 先收尾这一步，下面记下的步骤才是最终状态
            if (session.Exit is { } checkedExit && !session.NodeCheck)
            {
                // 记下这次的结论和各项读数（首页逐项显示）；通过时记出口（只开线路据此沿用），明确没通过就作废旧的通过记录。
                session.Config = Workspaces.RecordClaudeCheck(session.Id, passed, checkedExit.Ip, items, summary, StepsJson(session));
            }

            if (passed == true)
            {
                WsEvent(session, "info", summary);
                session.CheckTimer?.Dispose();
                session.CheckTimer = null;
                BindOnPassLocked(session);
                if (session.Probe)
                {
                    FinishProbeLocked(session, "Claude 检测通过");
                    return new JsonObject { ["accepted"] = true, ["passed"] = passed, ["items"] = items.DeepClone(), ["closed"] = session.NodeCheck };
                }

                EnterOpenLocked(session);
                WsEvent(session, "info", $"已进入：出口 {session.Exit?.Ip} {session.Exit?.Country}");
            }
            else
            {
                LockLocked(session, LockClass.Environment, "claude-check", summary);
            }

            return new JsonObject { ["accepted"] = true, ["passed"] = passed, ["items"] = items.DeepClone(), ["closed"] = session.NodeCheck };
        }
    }

    /// <summary>取读数里的文本（不是字符串时为 null）。</summary>
    private static string? Text(JsonObject readings, string key) =>
        readings[key] is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    /// <summary>Claude 检测通过后（调用方持有 sync）：第一次进入就自动记住这个出口（节点是建账号时选的，不用再确认）；
    /// 时区按检测页改正过的，随绑定一起记下，下次同一出口直接用。</summary>
    /// <param name="session">会话。</param>
    private void BindOnPassLocked(Session session)
    {
        if (session.NodeCheck || session.Exit is not { } exit)
        {
            return;
        }

        if (session.PendingBind is not null)
        {
            // 新绑定要记住这次实际通过的自动时区，不能又写回通用端点的时区。
            bool manual = ZonePolicy.Valid(session.Config["timezone"]?.GetValue<string>());
            Workspaces.Bind(session.Id, !manual && session.BrowserZoneIp == exit.Ip && session.BrowserZone is { } zone ? exit with { Timezone = zone } : exit);
            session.PendingBind = null;
            WsHistory(session, exit, session.Config["expectedExit"] is null ? "Claude 检测通过，自动绑定" : "已确认新出口并通过复检，更新绑定");
            WsEvent(session, "info", session.Config["exitPolicy"]?.GetValue<string>() == "variable"
                ? $"当前出口 {exit.Ip}，允许轮换" : $"已记住固定出口 {exit.Ip}，变化时自动停下");
            Log.Write($"工作区 {session.Id} 出口已自动绑定：{exit.Ip} {exit.Country} {exit.Asn}");
        }
        else if (session.BrowserZoneIp == exit.Ip && session.ZoneCorrected is { } zone)
        {
            Workspaces.SetBoundZone(session.Id, exit.Ip, zone);
        }
        else
        {
            return;
        }

        session.Config = Workspaces.Get(session.Id);
    }

    /// <summary>兼容入口：有全局警报先确认警报；否则只有一个会话待确认时确认它。</summary>
    /// <returns>结果说明。</returns>
    public string Ack()
    {
        lock (sync)
        {
            if (alertReason is not null)
            {
                return AckAlertLocked();
            }

            List<Session> waiting = sessions.Values.Where(s => s.NeedsAck).ToList(); // 待确认的会话
            return waiting.Count switch
            {
                0 => "无需确认",
                1 => AckLocked(waiting[0]),
                _ => throw new InvalidOperationException("有多个工作区待确认，请指定 id"),
            };
        }
    }

    /// <summary>用户确认一个工作区的安全类锁定（出口变了、被篡改等）。</summary>
    /// <param name="id">工作区 id。</param>
    /// <returns>结果说明。</returns>
    public string AckWorkspace(string id)
    {
        lock (sync)
        {
            if (sessions.TryGetValue(id, out Session? session))
            {
                return AckLocked(session);
            }

            if (lastStops.GetValueOrDefault(id) is { } stopped && stopped["needsAck"]?.GetValue<bool>() == true)
            {
                stopped["needsAck"] = false;
                version++;
                ChangeFeed.Bump();
                Workspaces.AppendEvent(id, "info", "你确认了上次的安全事件");
                return "已确认，可以重新进入";
            }

            return "无需确认";
        }
    }

    /// <summary>立即修复规则。</summary>
    /// <returns>修复后的核对结果。</returns>
    public JsonObject Repair()
    {
        if (watch is null)
        {
            throw new InvalidOperationException("开发模式未启用 WFP，没有规则可修");
        }

        return watch.RepairNow().ToJson();
    }

    /// <summary>测试开关：让探测线程挂起（不退出）或恢复。</summary>
    /// <param name="hang">true 挂起。</param>
    public void SetProbeHang(bool hang)
    {
        Log.Write(hang ? "测试：探测线程挂起" : "测试：探测线程恢复");
        if (hang)
        {
            probeGate.Reset();
        }
        else
        {
            probeGate.Set();
        }
    }

    /// <summary>有没有工作区（含测试会话）打开、正在关闭，或在导入资料。备份恢复要求都没有。</summary>
    /// <returns>是否有。</returns>
    public bool HasActiveWorkspace()
    {
        lock (sync)
        {
            return sessions.Count > 0 || closingSessions.Count > 0 || import is not null;
        }
    }

    /// <summary>工作区是否打开中（有会话或正在关闭）。</summary>
    /// <param name="id">工作区 id。</param>
    /// <returns>是否。</returns>
    public bool IsOpen(string id)
    {
        lock (sync)
        {
            return sessions.TryGetValue(id, out Session? session) && !session.LineOnly || closingSessions.Any(s => s.Id == id); // 只开线路的不算（改设置后 SyncRelayLines 按新配置收掉重开）
        }
    }

    /// <summary>当前状态快照：全局部分 + 每个打开的工作区；顶层另带最早会话的字段，兼容阶段 1/2 的测试脚本。</summary>
    /// <returns>状态 JSON。</returns>
    public JsonObject Status()
    {
        lock (sync)
        {
            Session? primary = sessions.Values.Where(s => !s.NodeCheck).OrderBy(s => s.Sequence).FirstOrDefault(); // 兼容字段取的会话
            JsonObject status = new()
            {
                ["guardPid"] = Environment.ProcessId,
                ["policy"] = policy.Version,
                ["wfp"] = wfpEnabled,
                ["version"] = version,
                ["maxParallel"] = MaxParallel,
                ["slots"] = policy.SlotCount,
                ["alert"] = alertReason is null ? null : new JsonObject { ["reason"] = alertReason, ["hint"] = Hint("rules") },
                ["probeHung"] = !probeGate.IsSet,
                ["lastStops"] = new JsonObject(lastStops.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value.DeepClone()))),
                ["consoleAttached"] = consoleProcess is not null,
                ["env"] = EnvironmentJson(),
                ["workspaces"] = new JsonArray(sessions.Values.Where(s => !s.Raw && !s.NodeCheck).OrderBy(s => s.Sequence)
                    .Select(s => (JsonNode)SessionJson(s)).ToArray()),
                ["state"] = (primary?.State ?? GuardState.Locked).ToString(),
                ["lockClass"] = primary is null ? LockClass.Environment.ToString()
                    : primary.State == GuardState.Locked ? primary.LockClass.ToString() : null,
                ["reason"] = primary is null ? alertReason ?? idleReason : primary.State == GuardState.Open ? null : primary.Reason,
                ["needsAck"] = alertReason is not null || (primary?.NeedsAck ?? false),
                ["changedAt"] = (primary?.ChangedAt ?? DateTime.Now).ToString("O"),
                ["leaseRemainingMs"] = primary?.State == GuardState.Open ? primary.LeaseDeadline - Environment.TickCount64 : null,
                ["lastRenewAgoMs"] = primary?.State == GuardState.Open ? Environment.TickCount64 - primary.LastRenewTicks : null,
            }; // 状态
            if (primary?.Net is { } net)
            {
                status["pids"] = ProcessesJson(net);
                status["permits"] = PermitsJson(net);
            }

            if (primary is { Raw: false })
            {
                status["session"] = SessionJson(primary);
            }

            if (watch?.LastReport is { } report)
            {
                status["rules"] = report.ToJson();
                status["rulesCheckedAgoMs"] = Environment.TickCount64 - watch.LastCheckTicks;
            }

            return status;
        }
    }

    /// <summary>浏览器外壳启动时取会话参数（只给本会话的浏览器外壳）。</summary>
    /// <param name="id">工作区 id。</param>
    /// <param name="clientPid">浏览器外壳 PID。</param>
    /// <returns>会话参数。</returns>
    public JsonObject BrowserSession(string id, int clientPid)
    {
        lock (sync)
        {
            if (!sessions.TryGetValue(id, out Session? session) || session.BrowserPid != clientPid)
            {
                throw new InvalidOperationException("不是本工作区的浏览器");
            }

            string folder = SessionDir(session); // 会话目录（节点检测是临时目录）
            JsonObject config = session.Config; // 配置
            session.BrowserZoneIp = session.Exit?.Ip; // 出口可变时，不能把旧时区写到新 IP 名下
            JsonObject? exit = config["expectedExit"] as JsonObject; // 绑定出口
            string? country = session.Exit?.Country ?? exit?["country"]?.GetValue<string>(); // 国家（按本次核对到的出口）
            ManagedProgram? kernel = session.Slot > 0
                ? policy.Programs.FirstOrDefault(p => p.Role == ProgramRole.Browser && p.Slot == session.Slot)
                : null; // 本槽位的浏览器内核（视图）
            string? runtimeDir = kernel is not null
                ? Path.GetDirectoryName(kernel.Path)
                : policy.BrowserRuntimeDir; // 运行时目录：用本槽位的视图，WFP 才认得出是哪个工作区
            JsonObject data = new()
            {
                ["name"] = config["name"]?.GetValue<string>(),
                ["color"] = config["color"]?.GetValue<string>(),
                ["proxyPort"] = session.Port,
                ["proxyUser"] = session.User,
                ["proxyPass"] = session.Password,
                ["userDataDir"] = Path.Combine(folder, "browser"),
                ["downloadsDir"] = Path.Combine(folder, "downloads"),
                ["runtimeDir"] = runtimeDir,
                ["language"] = config["language"]?.GetValue<string>() ?? Locale.LanguageOf(country),
                ["timezone"] = session.BrowserZone = ZonePolicy.Pick(config["timezone"]?.GetValue<string>(), session.ZoneCorrected,
                    session.Exit?.Ip, session.Exit?.Timezone, session.NodeCheck ? null : exit?["ip"]?.GetValue<string>(),
                    exit?["timezone"]?.GetValue<string>(), country, session.NodeZone),
                ["homeUrl"] = config["homeUrl"]?.GetValue<string>() ?? "about:blank",
                ["checkUrl"] = Settings.Get()["claudeCheckUrl"]?.GetValue<string>() ?? ClaudeCheck.DefaultUrl,
                ["checkTimeoutMs"] = ClaudeCheck.TimeoutMs,
            }; // 参数
            foreach ((string key, JsonNode? value) in session.BrowserTest ?? [])
            {
                data[key] = value?.DeepClone();
            }

            return data;
        }
    }

    /// <summary>控制台换了主题：记下来，各浏览器外壳下次轮询 browser.state 时跟着换。</summary>
    /// <param name="theme">dark 或 light。</param>
    /// <returns>{ theme }。</returns>
    public JsonObject SetUiTheme(string theme)
    {
        lock (sync)
        {
            uiTheme = CheckTheme(theme);
            return new JsonObject { ["theme"] = uiTheme };
        }
    }

    /// <summary>主题只认 dark / light（它会拼进浏览器外壳的命令行，不收任意文本）。</summary>
    /// <param name="theme">主题。</param>
    /// <returns>原值。</returns>
    internal static string CheckTheme(string theme)
    {
        return theme is "dark" or "light" ? theme : throw new InvalidDataException("theme 只能是 dark 或 light");
    }

    /// <summary>浏览器外壳轮询的状态（只含显示需要的字段）。</summary>
    /// <param name="clientPid">浏览器外壳 PID。</param>
    /// <returns>状态。</returns>
    public JsonObject BrowserState(int clientPid)
    {
        lock (sync)
        {
            if (closingSessions.Any(s => s.BrowserPid == clientPid))
            {
                return new JsonObject { ["state"] = "Closed", ["reason"] = "工作区已关闭" }; // 外壳收到后自己正常退出
            }

            Session? session = sessions.Values.FirstOrDefault(s => s.BrowserPid == clientPid); // 本外壳的会话
            if (session is null)
            {
                return new JsonObject { ["state"] = "Locked", ["reason"] = "工作区已关闭", ["lockClass"] = "Environment" };
            }

            return new JsonObject
            {
                ["state"] = session.State.ToString(),
                ["kind"] = session.State == GuardState.Open ? null : session.Kind,
                ["reason"] = session.State == GuardState.Open ? null : session.Reason,
                ["hint"] = session.State == GuardState.Open ? null : Hint(session.Kind),
                ["lockClass"] = session.State == GuardState.Locked ? session.LockClass.ToString() : null,
                ["needsAck"] = session.NeedsAck || alertReason is not null,
                ["claudeItems"] = session.ClaudeItems?.DeepClone(),
                ["exitIp"] = session.Exit?.Ip,
                ["exitCountry"] = session.Exit?.Country,
                ["relay"] = session.RelayPort != 0,
                ["navigate"] = TakeNavigate(session),
                ["theme"] = uiTheme,
            };
        }
    }

    /// <summary>取走待打开的地址（只在 Open 时交出去）。</summary>
    /// <param name="session">会话。</param>
    /// <returns>地址或 null。</returns>
    private static string? TakeNavigate(Session session)
    {
        if (session.State != GuardState.Open || session.Navigate is not { } url)
        {
            return null;
        }

        session.Navigate = null;
        return url;
    }

    /// <inheritdoc />
    public List<RelayRoute> RelayRoutes()
    {
        lock (sync)
        {
            if (!RelayAllowed)
            {
                return [];
            }

            return sessions.Values.Where(s => s.RelayPort != 0 && s.State == GuardState.Open && s.Net is not null)
                .Select(s => new RelayRoute(s.Id, s.Config["name"]?.GetValue<string>(), s.RelayPort, s.RelayUser!, s.RelayPassword!,
                    s.Config["timezone"]?.GetValue<string>() ?? s.Exit?.Timezone, s.Exit?.Ip))
                .ToList();
        }
    }

    /// <inheritdoc />
    public string? WorkspaceName(string id)
    {
        try
        {
            return Workspaces.Get(id)["name"]?.GetValue<string>() ?? id;
        }
        catch (Exception error) when (error is KeyNotFoundException or ArgumentException or InvalidDataException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public void Navigate(string id, string url)
    {
        lock (sync)
        {
            if (sessions.GetValueOrDefault(id) is not { State: GuardState.Open } session)
            {
                return;
            }

            session.Navigate = url;
            if (session.BrowserJob is null)
            {
                session.ParentHwnd = 0; // 浏览器关着：单独开一个窗口
                LaunchBrowserLocked(session);
            }
        }
    }

    /// <inheritdoc />
    public bool IsWorkspaceBrowser(string id, int pid)
    {
        lock (sync)
        {
            return pid != 0 && sessions.GetValueOrDefault(id)?.BrowserPid == pid;
        }
    }

    /// <summary>是否为某个会话（含正在关闭的）的浏览器外壳 PID。</summary>
    /// <param name="pid">PID。</param>
    /// <returns>是否。</returns>
    public bool IsSessionBrowser(int pid)
    {
        lock (sync)
        {
            return pid != 0 && (sessions.Values.Any(s => s.BrowserPid == pid) || closingSessions.Any(s => s.BrowserPid == pid) || import?.Pid == pid);
        }
    }

    /// <summary>节点连通检测：DoH 解析 + TCP 连接节点端口（UDP 节点不测）。只说明“连得上”，不代表出口合格。</summary>
    /// <param name="ids">节点 id（空 = 全部）。</param>
    /// <returns>每个节点的结果。</returns>
    public JsonObject TestNodes(IReadOnlyList<string>? ids)
    {
        List<string> targets = ids is { Count: > 0 } ? [.. ids]
            : Lines.List()["nodes"]!.AsArray().Select(n => n!["id"]!.GetValue<string>()).ToList(); // 要测的节点
        JsonObject?[] results = new JsonObject?[targets.Count]; // 结果
        Parallel.For(0, targets.Count, new ParallelOptions { MaxDegreeOfParallelism = 8 }, index =>
        {
            string id = targets[index]; // 节点 id
            long started = Environment.TickCount64; // 起始时刻
            try
            {
                NodeDef node = Lines.GetNode(id); // 节点
                if (node.Transport == 17)
                {
                    results[index] = new JsonObject { ["id"] = id, ["ok"] = null, ["ms"] = null, ["detail"] = "UDP 节点不做 TCP 检测" };
                    return;
                }

                DialPlan dial = NodePin.PinForDial(node, resolver.Resolve); // 实际直连的一跳（链式住宅是前置节点，不是住宅服务器）
                using TcpClient client = new(dial.Address.AddressFamily); // 试连
                if (!client.ConnectAsync(dial.Address, dial.Port).Wait(3_000))
                {
                    throw new TimeoutException("3 秒内连不上");
                }

                results[index] = new JsonObject { ["id"] = id, ["ok"] = true, ["ms"] = Environment.TickCount64 - started, ["detail"] = "连得上" };
            }
            catch (Exception error)
            {
                string message = error is AggregateException { InnerException: { } inner } ? inner.Message : error.Message; // 说明
                results[index] = new JsonObject { ["id"] = id, ["ok"] = false, ["ms"] = null, ["detail"] = Log.Redact(message) };
            }
        });
        return new JsonObject { ["items"] = new JsonArray(results.Select(r => (JsonNode?)r).ToArray()) };
    }

    /// <summary>
    /// 收集检测项：服务、规则、程序文件、路径视图、保管库、线路、数据目录、网络、各工作区。
    /// blocking = 这一项没过就锁死全部（环境闸门看它）；其余只提示。
    /// </summary>
    /// <returns>检测项列表。</returns>
    private JsonArray CollectChecks()
    {
        JsonArray items = []; // 检测项
        void Add(string name, bool ok, string detail, string? fix = null, bool blocking = false) =>
            items.Add(new JsonObject { ["name"] = name, ["ok"] = ok, ["detail"] = detail, ["fix"] = ok ? null : fix, ["blocking"] = blocking });

        Add("Guard 服务", true, $"运行中（pid {Environment.ProcessId}，{(wfpEnabled ? "正式模式" : "开发模式")}）");
        if (watch?.LastReport is { } report)
        {
            Add("防护规则", report.Intact, report.Intact ? $"完整（{report.Present} 条，开机规则 {report.BootTimePresent} 条）"
                : $"缺 {report.Missing.Count}、被改 {report.Changed.Count}、外来 {report.Foreign.Count}", "点「修复规则」；修好后确认警报", true);
        }
        else if (wfpEnabled)
        {
            Add("防护规则", false, "规则还没核对完", "稍等，会自动重新检测", true); // 正式模式下没核对完不放行
        }
        else
        {
            Add("防护规则", false, "开发模式没有启用 WFP，断网保护只靠代理口令", "正式安装后由 Guard 服务管理规则");
        }

        lock (sync)
        {
            Add("安全警报", alertReason is null, alertReason ?? "没有", "确认不是你自己改的规则后，点「确认」", true);
        }

        List<string> badPrograms = []; // 有问题的受管程序
        foreach (ManagedProgram program in policy.Programs)
        {
            try
            {
                VerifyBinary(program);
            }
            catch (Exception error)
            {
                badPrograms.Add($"{Path.GetFileName(program.Path)}（槽位 {program.Slot}）：{error.Message}");
            }
        }

        Add("程序文件", badPrograms.Count == 0, badPrograms.Count == 0 ? $"{policy.Programs.Count} 个都在且校验通过" : string.Join("；", badPrograms),
            "重新运行安装脚本恢复程序文件", true);
        Add("路径视图", policy.SlotCount > 0, policy.SlotCount > 0 ? $"{policy.SlotCount} 个槽位，各工作区的浏览器和代理在防火墙里互相分开"
            : "没配路径视图：多个工作区共用一套程序路径，只靠代理口令隔开", "正式安装会创建路径视图");
        try
        {
            int count = Vault.List().Count; // 条数
            Add("保管库", true, $"能解密，{count} 条");
        }
        catch (Exception error)
        {
            Add("保管库", false, Log.Redact(error.Message), "保管库只能在这台电脑上解开；换过电脑要从备份恢复", true);
        }

        JsonObject lines = Lines.List(); // 线路
        int nodeCount = lines["nodes"]!.AsArray().Count; // 节点数
        Add("线路", nodeCount > 0, $"{lines["sources"]!.AsArray().Count} 个来源，{nodeCount} 个节点", "去「订阅」页粘贴订阅链接导入");
        try
        {
            string probe = Path.Combine(policy.DataDir, ".write-test"); // 试写文件
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            Add("数据目录", true, policy.DataDir);
        }
        catch (Exception error)
        {
            Add("数据目录", false, error.Message, "检查磁盘空间和目录权限", true);
        }

        (bool uplink, string uplinkDetail) = Uplink(); // 本机链路
        Add("本机网络", uplink, uplinkDetail, "检查 Wi‑Fi 或网线；恢复后会自动重新检测", true);
        lock (sync)
        {
            if (envFault)
            {
                Add("测试故障", false, "测试打开了环境故障（test.envFault）", "关掉测试故障", true);
            }

            foreach (Session session in sessions.Values.Where(s => !s.Raw && !s.NodeCheck).OrderBy(s => s.Sequence))
            {
                string name = $"工作区「{session.Config["name"]?.GetValue<string>()}」"; // 显示名
                bool ok = session.State == GuardState.Open; // 是否正常
                Add(name, ok, ok ? $"已放行，出口 {session.Exit?.Ip} {session.Exit?.Country}" : $"{StateText(session)}：{session.Reason}",
                    Hint(session.Kind));
            }
        }

        return items;
    }

    /// <summary>前置条件：环境检测已通过、无全局警报、规则完整。</summary>
    private void RequireOpenable(bool nodeDiagnostic = false)
    {
        if (!nodeDiagnostic || !env.DiagnosticsPassed)
        {
            RequireEnvironmentLocked();
        }

        if (alertReason is not null)
        {
            throw new InvalidOperationException($"有未确认的安全警报：{alertReason}");
        }

        if (watch is not null && watch.LastReport?.Intact != true)
        {
            throw new InvalidOperationException("规则不完整，拒绝放行");
        }
    }

    /// <summary>按 id 找会话；id 为空且只有一个会话时用它（兼容旧脚本）。调用方持有 sync。</summary>
    /// <param name="id">工作区 id。</param>
    /// <returns>会话。</returns>
    private Session Find(string? id)
    {
        if (id is not null)
        {
            return sessions.TryGetValue(id, out Session? session) ? session : throw new InvalidOperationException($"工作区 {id} 没有打开");
        }

        return sessions.Count == 1 ? sessions.Values.First()
            : throw new InvalidOperationException(sessions.Count == 0 ? "没有打开的工作区" : "有多个打开的工作区，请指定 id");
    }

    /// <summary>确认全局警报（调用方持有 sync）：规则必须已完整；被警报锁住的工作区重新验收。</summary>
    /// <returns>结果说明。</returns>
    private string AckAlertLocked()
    {
        if (watch is not null && watch.LastReport?.Intact != true)
        {
            throw new InvalidOperationException("规则仍不完整，不能确认");
        }

        Log.Write($"全局警报已被确认：{alertReason}");
        alertReason = null;
        version++;
        ChangeFeed.Bump();
        foreach (Session session in sessions.Values.Where(s => s.AlertLocked).ToList())
        {
            session.AlertLocked = false;
            session.NeedsAck = false;
            WsEvent(session, "info", "安全警报已确认");
            if (!session.Raw)
            {
                StartVerifyLocked(session, "opening", "安全警报确认后重新检测");
            }
        }

        return "已确认";
    }

    /// <summary>仅接受本会话刚核对出的候选出口，确认只对下一轮完整检测有效。</summary>
    public JsonObject AcceptExit(string id, string previousIp, string candidateIp)
    {
        lock (sync)
        {
            Session session = Find(id);
            if (session.State != GuardState.Locked || !session.NeedsAck || session.Kind != "exit-changed" ||
                session.AlertLocked || session.CandidateExit is not { } candidate || candidate.Ip != candidateIp ||
                session.Config["expectedExit"]?["ip"]?.GetValue<string>() != previousIp)
            {
                throw new InvalidOperationException("出口状态已变化，请重新核对后再确认");
            }

            AckLocked(session, candidate);
            return SessionJson(session);
        }
    }

    /// <summary>确认一个会话的安全类锁定（调用方持有 sync）。规则仍不完整或有全局警报时拒绝。</summary>
    /// <param name="session">会话。</param>
    /// <returns>结果说明。</returns>
    private string AckLocked(Session session, ExitInfo? confirmed = null)
    {
        if (!session.NeedsAck)
        {
            return "无需确认";
        }

        RequireOpenable();
        session.NeedsAck = false;
        session.AlertLocked = false;
        session.LockClass = LockClass.Environment;
        version++;
        ChangeFeed.Bump();
        session.ChangedAt = DateTime.Now;
        Log.Write($"工作区 {session.Id} 的安全类锁定已被确认");
        WsEvent(session, "info", "你确认了安全事件");
        if (!session.Raw)
        {
            StartVerifyLocked(session, "opening", "安全事件确认后重新检测", confirmed);
        }

        return "已确认";
    }

    /// <summary>开始一次验收（调用方持有 sync）：先锁掉该会话现有联网部分，再在新线程里做慢操作。</summary>
    /// <param name="session">会话。</param>
    /// <param name="kind">原因代号。</param>
    /// <param name="why">触发原因。</param>
    private void StartVerifyLocked(Session session, string kind, string why, ExitInfo? confirmed = null)
    {
        TearDownNetworkLocked(session);
        session.CheckTimer?.Dispose();
        session.CheckTimer = null;
        session.ZoneRetried = false;
        session.CandidateExit = null;
        session.PendingBind = null; // 出口一步会重新核对
        session.Steps.Clear();
        foreach (string step in StepIds)
        {
            session.Steps[step] = new JsonObject { ["id"] = step, ["state"] = "pending", ["detail"] = null };
        }

        session.ClaudeItems = null;
        session.State = GuardState.Verifying;
        session.Kind = kind;
        session.Reason = why;
        version++;
        ChangeFeed.Bump();
        session.ChangedAt = DateTime.Now;
        long generation = ++session.Generation; // 本次验收代号
        Log.Write($"开始验收：{session.Id}（{why}）");
        new Thread(() => Verify(session, generation, confirmed)) { IsBackground = true, Name = $"verify-{session.Id}" }.Start();
    }

    /// <summary>进入检测（流水线）：规则 → 物理网卡 → 线路（预解析节点、起绑定网卡的 Mihomo）→ 出口（两端点核对 + 连接路径）
    /// → Claude 检测（开 P1、进 Checking，浏览器只开检测页，结果由 <see cref="ClaudeCheckReport"/> 判定）。
    /// 任何一步不过都停在原地（断网、浏览器留着显示原因），不自动重试。</summary>
    /// <param name="session">会话。</param>
    /// <param name="generation">验收代号（不是最新就放弃结果）。</param>
    private void Verify(Session session, long generation, ExitInfo? confirmed)
    {
        long started = Environment.TickCount64; // 起始时刻
        string running = "rules"; // 正在做的步骤（异常时标失败）

        bool Step(string id, string state, string? detail)
        {
            lock (sync)
            {
                if (!IsCurrent(session, generation))
                {
                    return false;
                }

                running = id;
                SetStep(session, id, state, detail);
                return true;
            }
        }

        try
        {
            // 1. 规则
            if (!Step("rules", "running", null))
            {
                return;
            }

            lock (sync)
            {
                RequireOpenable(session.NodeCheck && !session.UpdateLine);
            }

            if (!Step("rules", "ok", wfpEnabled ? "防护规则完整" : "开发模式：未启用 WFP"))
            {
                return;
            }

            // 2. 物理网卡
            if (!Step("nic", "running", null))
            {
                return;
            }

            NodeDef node = Lines.GetNode(session.Config["nodeId"]!.GetValue<string>(), out var nodeZone); // 节点
            bool loopbackNode = IPAddress.TryParse(node.Server, out IPAddress? literal) && IPAddress.IsLoopback(literal); // 本机测试节点
            PhysicalNic? nic = loopbackNode ? null : NetPath.PickPhysical(); // 绑定的物理网卡
            string? outerTun = NetPath.OuterTunName(); // 外层 TUN（只提示，不改它）
            string nicDetail = nic is null ? "本机测试节点，不绑定网卡" : $"{nic.Name}（{nic.Address}）";
            if (outerTun is not null)
            {
                nicDetail += $"；外层 {outerTun} 占着默认路由，已绕开";
            }

            if (!Step("nic", "ok", nicDetail))
            {
                return;
            }

            // 3. 线路
            if (!Step("line", "running", null))
            {
                return;
            }

            DialPlan dial = NodePin.PinForDial(node, resolver.Resolve); // 钉 IP（链式时前一跳也钉，Mihomo 只直连前一跳）
            IPAddress address = dial.Address; // Mihomo 唯一直连的地址（放行和路径核对都按它）
            JsonObject pinned = dial.Pinned; // 钉 IP 的节点
            string encoded = MihomoConfig.Encode(MihomoConfig.Build(pinned, session.Port, session.User, session.Password, nic?.Name,
                session.RelayPort != 0 ? (session.RelayPort, session.RelayUser!, session.RelayPassword!) : null)); // 配置
            ManagedProgram mihomo = policy.ForSlot(ProgramRole.Mihomo, session.Slot); // 本槽位的 Mihomo
            VerifyBinary(mihomo);
            string runDir = Path.Combine(SessionDir(session), "mihomo"); // Mihomo 工作目录
            Directory.CreateDirectory(runDir);
            int mihomoPid; // 本次 Mihomo 进程
            lock (sync)
            {
                if (!IsCurrent(session, generation))
                {
                    return;
                }

                session.Nic = nic;
                session.NodeAddress = address;
                long openVersion = ++version; // 本次联网部分版本
                NetPart opened = new(openVersion); // 联网部分
                session.Net = opened;
                opened.Job = new JobHost((pid, abnormal) => OnJobExit(session, openVersion, pid, abnormal));
                if (wfpEnabled)
                {
                    opened.Permits = new WfpPermits(policy, new PermitRequest(session.Port,
                        [new ApprovedNode(address, dial.Port, dial.Transport)], session.RelayPort != 0, 0, BrowserToMihomo: false, Slot: session.Slot,
                        RelayPort: session.RelayPort), activeKeys);
                }

                using SafeAccessTokenHandle? token = launchAsConsoleUser ? UserSession.ConsoleUserToken() : null; // 用户令牌
                int pid = opened.Job.Launch(mihomo.Path, $"-d \"{runDir}\"", token,
                    new Dictionary<string, string> { [MihomoConfig.EnvName] = encoded },
                    Path.Combine(runDir, "mihomo.log")); // Mihomo 自己的告警（拨号失败等）留在工作目录，出口核对失败时可查；口令走环境变量不进日志
                opened.Processes.Add((ProgramRole.Mihomo, pid));
                mihomoPid = pid;
                Log.Write($"启动 Mihomo：{session.Id} pid={pid} {mihomo.Path} 入口 127.0.0.1:{session.Port} 节点 {NodeDef.RedactedSummary(node)} → {address} 网卡 {nic?.Name ?? "（不绑定）"}");
            }

            WaitForListener(session.Port, MihomoListenTimeoutMs, mihomoPid);
            if (session.RelayPort != 0)
            {
                WaitForListener(session.RelayPort, MihomoListenTimeoutMs, mihomoPid);
            }

            if (!Step("line", "ok", $"节点 {address}"))
            {
                return;
            }

            // 4. 出口
            if (!Step("exit", "running", null))
            {
                return;
            }

            bool variable = session.Config["exitPolicy"]?.GetValue<string>() == "variable";
            TimeSpan timeout = TimeSpan.FromMilliseconds(VerifyTimeoutMs);
            ExitInfo exit = variable ? session.Checker!.Probe(timeout)
                : session.NodeCheck && !session.UpdateLine ? session.Checker!.SampleFixed(timeout, session.Cancel.Token)
                : session.Checker!.Full(timeout);
            if (!variable && !session.NodeCheck)
            {
                string nodeId = session.Config["nodeId"]!.GetValue<string>();
                JsonObject? sample = Lines.List()["nodes"]!.AsArray().OfType<JsonObject>()
                    .FirstOrDefault(n => n["id"]?.GetValue<string>() == nodeId)?["check"] as JsonObject;
                if (sample?["state"]?.GetValue<string>() != "passed" || sample["stableIp"]?.GetValue<bool>() != true ||
                    sample["exit"]?["ip"]?.GetValue<string>() is not { Length: > 0 } sampledIp)
                    throw new ExitMismatchException("缺少稳定出口记录，请先在订阅页完整检测，或选择「出口可变」");
                ExitChecker.RequireStable(sampledIp, exit.Ip);
            }
            Log.Write($"出口核对：{session.Id} {exit.Ip} {exit.Country} {exit.Asn}，用时 {Environment.TickCount64 - started} ms");
            string? pathProblem = PathProblem(session); // 连接路径

            lock (sync)
            {
                if (!IsCurrent(session, generation))
                {
                    return;
                }

                if (pathProblem is not null)
                {
                    SetStep(session, "exit", "fail", pathProblem);
                    LockLocked(session, LockClass.Security, "path", pathProblem);
                    return;
                }

                if (session.NodeCheck)
                {
                    // 节点检测：这次核对到的出口就是基准（浏览器语言、时区按它；检测中出口一变就判不合格）
                    session.Config["expectedExit"] = new JsonObject
                    {
                        ["ip"] = exit.Ip, ["country"] = exit.Country, ["asn"] = exit.Asn, ["timezone"] = exit.Timezone,
                    };
                }

                (WorkspaceStore.ExitVerdict verdict, string? exitNote) = WorkspaceStore.DecideExit(session.Config, exit, confirmed); // 出口结论
                bool firstEntry = verdict == WorkspaceStore.ExitVerdict.FirstBind; // 第一次进入：还没绑定出口
                if (firstEntry && session.LineOnly && !session.Probe)
                {
                    const string NotYet = "这个账号还没通过 Claude 检测，先在账号详情做一次检测"; // 只开线路做不了现场检测
                    SetStep(session, "exit", "fail", NotYet);
                    LockLocked(session, LockClass.Environment, "claude-check", NotYet);
                    return;
                }

                if (verdict == WorkspaceStore.ExitVerdict.Lock)
                {
                    if ((!session.LineOnly || session.Probe) && !session.NodeCheck && !session.Raw &&
                        session.Config["exitPolicy"]?.GetValue<string>() == "fixed-ip" &&
                        session.Config["expectedExit"]?["ip"]?.GetValue<string>() is { Length: > 0 } oldIp && oldIp != exit.Ip)
                    {
                        session.CandidateExit = exit;
                    }

                    WsHistory(session, exit, exitNote!);
                    SetStep(session, "exit", "fail", exitNote);
                    LockLocked(session, LockClass.Security, "exit-changed", exitNote!);
                    return;
                }

                bool rebind = verdict == WorkspaceStore.ExitVerdict.Rebind;
                session.NodeZone = nodeZone;
                if (session.BrowserZoneIp != exit.Ip) session.ZoneCorrected = null; // 复检换出口，不能带上次的修正
                session.PendingBind = firstEntry || rebind ? exit : null; // 只有通过最后一步才写入
                session.Exit = exit;
                session.LastFullTicks = Environment.TickCount64;
                session.ProbeFailures = 0;
                string? prior = session.Config["expectedExit"]?["ip"]?.GetValue<string>();
                string note = rebind ? "已确认新出口，全部通过后改绑" : firstEntry ? "首次检测，全部通过后记住" :
                    prior != exit.Ip ? $"原出口 {prior}，新出口符合策略" : "符合绑定";
                WsHistory(session, exit, note);
                SetStep(session, "exit", "ok", $"{exit.Ip} {exit.Country}（{note}）");
                if (session.UpdateLine)
                {
                    // 5''. 更新专用线路：线路和出口都通了就够，不做 Claude 检测；Open 之后由更新下载器用，用完它自己关。
                    EnterOpenLocked(session);
                    Log.Write($"更新临时线路已通：{session.Id}（出口 {exit.Country}，用时 {Environment.TickCount64 - started} ms）");
                    session.UpdateReady.TrySetResult(null);
                    return;
                }

                if (session.LineOnly && !session.Probe)
                {
                    // 5'. 只开线路：没有浏览器做不了现场检测，沿用浏览器模式下同一出口 IP 的通过记录；IP 不同就锁定（docs/09 只开线路模式）。
                    string? passedIp = session.Config["claudePassed"]?["ip"]?.GetValue<string>(); // 上次 Claude 检测通过时的出口
                    bool expired = PassAgeMinutes(session.Config) is not { } age || age >= ClaudePassTtlMinutes; // 通过记录过期（有效期见 GuardCore.Accounts.cs）
                    if (passedIp is null || !variable && passedIp != exit.Ip || expired)
                    {
                        string why = passedIp is null ? "这个账号还没在浏览器里通过过 Claude 检测，先用浏览器进一次"
                            : !variable && passedIp != exit.Ip ? $"出口 {exit.Ip} 和上次 Claude 检测通过时（{passedIp}）不同，先用浏览器进一次重新检测"
                            : $"Claude 检测结果已超过 {ClaudePassTtlMinutes} 分钟有效期，要重新检测"; // 原因
                        SetStep(session, "claude", "fail", why);
                        session.ClaudeIpMismatch = passedIp is not null && passedIp != exit.Ip && !expired; // 只是 IP 对不上：锁线路、不停用账号
                        LockLocked(session, LockClass.Environment, "claude-check", why);
                        return;
                    }

                    SetStep(session, "claude", "ok", variable ? "沿用有效期内的浏览器检测结果（出口可变）" : $"沿用浏览器检测结果（出口 {exit.Ip} 相同）");
                    EnterOpenLocked(session);
                    Log.Write($"工作区 {session.Id} 只开线路已通过（出口 {exit.Ip} {exit.Country}，用时 {Environment.TickCount64 - started} ms），反代可用");
                    WsEvent(session, "info", $"专属线路已开（反代用）：出口 {exit.Ip} {exit.Country}");
                    return;
                }

                running = "claude";
                BeginClaudeLocked(session);
            }
        }
        catch (Exception error)
        {
            Log.Write($"工作区 {session.Id} 检测出错的原文：{ErrorChain(error)}"); // 给人看的原因是白话归类，原文留在日志里查根因
            if (MihomoWarnings(session) is { Length: > 0 } warnings)
            {
                Log.Write($"工作区 {session.Id} Mihomo 最近的告警：{warnings}"); // 502 之类是 Mihomo 拨号失败的结果，真正原因只在它自己的日志里，下次启动会被覆盖
            }

            lock (sync)
            {
                if (!IsCurrent(session, generation))
                {
                    return;
                }

                bool security = error is SecurityException or ExitMismatchException; // 是否安全类
                string text = error is ExitMismatchException
                    ? $"固定出口核对未通过：{Log.Redact(error.Message)}"
                    : security ? Log.Redact(error.Message) : ProbeErrorText(error); // 原因
                SetStep(session, running, "fail", text);
                string kind = error is ExitMismatchException ? "exit-ip" : security ? "tampered" : running == "nic" ? "nic" : "verify"; // 原因代号
                LockLocked(session, security ? LockClass.Security : LockClass.Environment, kind, $"检测没通过：{text}");
            }
        }
    }

    // 冷启动和已连接线路只共用这一个现场检测入口，不能把历史记录当成这次检测。
    private void BeginClaudeLocked(Session session)
    {
        session.ClaudePassed = null;
        session.ClaudeItems = null;
        session.ZoneRetried = false;
        // 5. Claude 检测：开 P1（只放行本槽位的浏览器内核），进入 Checking，浏览器只开检测页。
        OpenBrowserPermitLocked(session);
        SetStep(session, "claude", "running", "正在打开检测页");
        session.State = GuardState.Checking;
        session.Kind = "checking";
        session.Reason = "本机检测已通过，正在做 Claude 检测";
        version++;
        ChangeFeed.Bump();
        session.ChangedAt = DateTime.Now;
        session.LeaseDeadline = Environment.TickCount64 + LeaseMs;
        session.LastRenewTicks = Environment.TickCount64;
        long checkGeneration = session.Generation; // 本次检测代号
        session.CheckTimer = new Timer(_ => OnCheckTimeout(session, checkGeneration), null, ClaudeCheck.TimeoutMs, Timeout.Infinite);
        Log.Write($"工作区 {session.Id} 专属线路已连接，开始 Claude 检测");
        if (session.BrowserJob is null)
        {
            LaunchBrowserLocked(session);
        }
    }

    /// <summary>Claude 检测超时：浏览器在时限内没交读数 = 无法判定，不放行。</summary>
    /// <param name="session">会话。</param>
    /// <param name="generation">进入 Checking 时的代号。</param>
    private void OnCheckTimeout(Session session, long generation)
    {
        lock (sync)
        {
            if (!IsCurrent(session, generation) || session.State != GuardState.Checking)
            {
                return;
            }

            string why = $"Claude 检测无法判定：{ClaudeCheck.TimeoutMs / 1000} 秒内没读到检测页的结果"; // 原因
            SetStep(session, "claude", "undetermined", why);
            LockLocked(session, LockClass.Environment, "claude-check", why);
        }
    }

    /// <summary>设置一步的状态（调用方持有 sync）。</summary>
    /// <param name="session">会话。</param>
    /// <param name="id">步骤。</param>
    /// <param name="state">pending / running / ok / fail / undetermined。</param>
    /// <param name="detail">说明。</param>
    private void SetStep(Session session, string id, string state, string? detail)
    {
        session.Steps[id] = new JsonObject { ["id"] = id, ["state"] = state, ["detail"] = detail };
        version++;
        ChangeFeed.Bump();
        session.ChangedAt = DateTime.Now;
    }

    /// <summary>核对 Mihomo 到节点的连接是不是从绑定的物理网卡出去的（不持锁调用）。</summary>
    /// <param name="session">会话。</param>
    /// <returns>问题说明；没问题（或不需要核对）为 null。</returns>
    private string? PathProblem(Session session)
    {
        PhysicalNic? nic; // 网卡
        IPAddress? node; // 节点
        int pid; // Mihomo PID
        lock (sync)
        {
            nic = session.Nic;
            node = session.NodeAddress;
            pid = session.Net?.Processes.FirstOrDefault(p => p.Role == ProgramRole.Mihomo).Pid ?? 0;
        }

        if (nic is null || node is null || pid == 0)
        {
            return null;
        }

        (int _, List<string> wrong) = NetPath.CheckConnections(pid, node, nic.Address);
        return wrong.Count == 0 ? null : $"线路没从物理网卡 {nic.Name}（{nic.Address}）出去，实际本机地址 {string.Join("、", wrong.Distinct())}：可能被外层代理接管";
    }

    /// <summary>一个会话的出口探测线程：Checking/Open 时每 2 s 快速探测一次（并核对连接路径），失败立即重试；
    /// 连续 2 次失败、连接没走物理网卡都会熔断；固定模式还要核对 IP 和定时复查绑定。会话关闭后线程结束。</summary>
    /// <param name="session">会话。</param>
    private void ExitLoop(Session session)
    {
        CancellationToken token = session.Cancel.Token; // 会话结束信号
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(token, stop.Token); // 会话或服务结束
        while (!linked.IsCancellationRequested)
        {
            long generation; // 本轮代号
            bool variable;
            bool fullDue; // 是否该做完整核对
            lock (sync)
            {
                bool open = session.State is GuardState.Open or GuardState.Checking; // 线路是否在用
                generation = session.Generation;
                variable = session.Config["exitPolicy"]?.GetValue<string>() == "variable";
                fullDue = open && Environment.TickCount64 - session.LastFullTicks >= policy.FullCheckIntervalMs;
                if (!open)
                {
                    generation = -1;
                }
            }

            if (generation < 0)
            {
                linked.Token.WaitHandle.WaitOne(ProbeIntervalMs / 4);
                continue;
            }

            bool failed = false; // 本轮是否失败
            try
            {
                ExitInfo probe = session.Checker!.Probe(); // 快速探测（超时按本线路实测延迟定）
                ExitInfo? full = !variable && fullDue && probe.Ip == session.Exit?.Ip
                    ? session.Checker.Full(TimeSpan.FromMilliseconds(VerifyTimeoutMs))
                    : null; // 完整核对
                string? pathProblem = PathProblem(session); // 连接路径
                lock (sync)
                {
                    if (!IsCurrent(session, generation) || session.State is not (GuardState.Open or GuardState.Checking))
                    {
                        continue;
                    }

                    session.ProbeFailures = 0;
                    if (pathProblem is not null)
                    {
                        KillLocked(session, LockClass.Security, "path", pathProblem);
                    }
                    else if (variable)
                    {
                        // 可变模式仍核对实际连接路径和连通性；轮换本身不是断线。
                        session.Exit = probe;
                        session.LastFullTicks = Environment.TickCount64;
                    }
                    else if (probe.Ip != session.Exit?.Ip)
                    {
                        WsHistory(session, probe, "运行中变化");
                        KillLocked(session, LockClass.Environment, "exit-ip", $"出口 IP 从 {session.Exit?.Ip} 变成了 {probe.Ip}");
                    }
                    else if (full is not null)
                    {
                        session.LastFullTicks = Environment.TickCount64;
                        // 首次绑定或改绑尚在检测中：同本轮待绑定出口比较，不拿旧配置误杀，也不允许再次漂移。
                        string? mismatch = session.PendingBind is { } pending
                            ? pending.Ip == full.Ip && pending.Country == full.Country && pending.Asn == full.Asn ? null : "检测期间出口再次变化"
                            : WorkspaceStore.CheckPolicy(session.Config, full); // 不符原因
                        if (mismatch is not null || full.Ip != session.Exit?.Ip || full.Country != session.Exit?.Country)
                        {
                            WsHistory(session, full, "运行中漂移");
                            KillLocked(session, LockClass.Security, "exit-changed",
                                mismatch ?? $"出口从 {session.Exit?.Ip} {session.Exit?.Country} 变成了 {full.Ip} {full.Country}");
                        }
                    }
                }
            }
            catch (ExitMismatchException error)
            {
                lock (sync)
                {
                    if (IsCurrent(session, generation))
                    {
                        KillLocked(session, LockClass.Security, "exit-changed", error.Message);
                    }
                }
            }
            catch (Exception error) when (error is not ObjectDisposedException || !linked.IsCancellationRequested)
            {
                failed = true;
                lock (sync)
                {
                    if (IsCurrent(session, generation) && session.State is GuardState.Open or GuardState.Checking)
                    {
                        session.ProbeFailures++;
                        Log.Write($"出口探测失败：{session.Id} 第 {session.ProbeFailures} 次：{Log.Redact(error.Message)}");
                        int limit = session.State == GuardState.Checking ? ProbeFailLimitChecking : ProbeFailLimit; // 本状态的上限
                        if (session.ProbeFailures >= limit)
                        {
                            KillLocked(session, LockClass.Environment, "node-down", $"节点连续 {limit} 次查不到出口（{ProbeErrorText(error)}）");
                        }
                    }
                }
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            if (!failed)
            {
                linked.Token.WaitHandle.WaitOne(ProbeIntervalMs);
            }
        }
    }

    /// <summary>启动浏览器外壳（独立 Job，锁定不杀；外壳退出 = 关闭工作区）。调用方持有 sync。</summary>
    /// <param name="session">会话。</param>
    private void LaunchBrowserLocked(Session session)
    {
        try
        {
            ManagedProgram host = policy.Single(ProgramRole.BrowserHost); // 浏览器外壳
            VerifyBinary(host);
            session.BrowserJob = new JobHost((pid, _) => OnBrowserExit(session, pid));
            using SafeAccessTokenHandle? token = launchAsConsoleUser ? UserSession.ConsoleUserToken() : null; // 用户令牌
            string parent = session.Probe ? " --hidden" // 只做检测：后台无窗口
                : session.ParentHwnd != 0 ? $" --parent {session.ParentHwnd}" : ""; // 嵌进控制台
            session.BrowserPid = session.BrowserJob.Launch(host.Path, $"--workspace {session.Id} --pipe {PipeName}{parent} --theme {uiTheme}", token);
            Log.Write($"启动浏览器外壳：{session.Id} pid={session.BrowserPid}");
        }
        catch (Exception error)
        {
            session.BrowserJob?.Dispose();
            session.BrowserJob = null;
            LockLocked(session, error is SecurityException ? LockClass.Security : LockClass.Environment, "browser", $"浏览器启动失败：{error.Message}");
        }
    }

    /// <summary>浏览器外壳退出：关闭该工作区。</summary>
    /// <param name="session">会话。</param>
    /// <param name="pid">退出的 PID。</param>
    private void OnBrowserExit(Session session, int pid)
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            if (ConsoleTookBrowserDown(session, pid))
            {
                return; // 交给 OnConsoleExited 统一熔断，记“控制台关闭了”
            }

            lock (sync)
            {
                if (sessions.GetValueOrDefault(session.Id) != session || session.BrowserPid != pid)
                {
                    return;
                }

                if (session.RelayPort != 0 && session.State == GuardState.Open && session.BrowserJob is { } job)
                {
                    // 开了反代的工作区：只结束浏览器，联网部分和反代照常（03 第 6 条）。
                    session.BrowserJob = null;
                    session.BrowserPid = 0;
                    session.LineOnly = true; // 从此按只开线路处理（反代不需要了就由 SyncRelayLines 关）
                    closingTasks[session.Id] = Task.Run(() => FinishBrowser(session.Id, job));
                    Log.Write($"工作区 {session.Id} 的浏览器已关闭，反代照常运行");
                    WsEvent(session, "info", "浏览器已关闭，反代照常运行");
                    return;
                }

                CloseSessionLocked(session, "浏览器已关闭");
            }
        });
    }

    /// <summary>嵌在控制台里的浏览器退出，是不是因为控制台没了。
    /// 控制台被强杀时系统先连带销毁它的窗口（浏览器发现容器没了就自己退出），进程退出信号随后才到，
    /// 两个退出事件谁先到不确定；浏览器先到时等一下控制台，确认是控制台走了就让控制台那边处理。</summary>
    /// <param name="session">会话。</param>
    /// <param name="pid">退出的浏览器 PID。</param>
    /// <returns>true = 控制台也已退出（不在这里关会话）。</returns>
    private bool ConsoleTookBrowserDown(Session session, int pid)
    {
        Process? console; // 已登记的控制台
        lock (sync)
        {
            if (session.ParentHwnd == 0 || sessions.GetValueOrDefault(session.Id) != session || session.BrowserPid != pid)
            {
                return false;
            }

            console = consoleProcess;
        }

        try
        {
            return console is not null && console.WaitForExit(ConsoleExitGraceMs);
        }
        catch (InvalidOperationException)
        {
            return false; // 期间换了登记、旧进程对象已释放
        }
    }

    /// <summary>关闭会话（调用方持有 sync）：先锁定联网部分（撤放行），再结束浏览器。
    /// 正常关闭时让浏览器外壳自己退出，内核把 Cookie、localStorage 写盘后再收 Job；超时才强杀。
    /// 直接 TerminateJobObject 会丢掉还没写盘的 Cookie 和 localStorage（阶段 2 资料隔离测试实测）。</summary>
    /// <param name="session">会话。</param>
    /// <param name="why">原因。</param>
    /// <param name="graceful">是否等浏览器正常退出；服务停止时为 false。</param>
    private void CloseSessionLocked(Session session, string why, bool graceful = true)
    {
        sessions.Remove(session.Id);
        ChangeFeed.Bump();
        session.CheckTimer?.Dispose();
        session.CheckTimer = null;
        LockLocked(session, LockClass.Environment, "closed", why);
        session.Generation++;
        session.Cancel.Cancel();
        session.Checker?.Dispose();
        if (session.UpdateLine)
        {
            session.UpdateReady.TrySetResult(why); // 还在等线路通的更新下载器：没通就关了，带原因返回（已通则无效）
        }

        if (session.NodeCheck)
        {
            CloseNodeCheckLocked(session, why); // 收尾任务在 sync 释放后才读 closingTasks，下面登记的浏览器收尾它等得到
        }
        else
        {
            idleReason = why;
        }

        if (!session.Raw)
        {
            WsEvent(session, "info", $"工作区已关闭：{why}");
        }

        if (graceful && session.BrowserJob is not null)
        {
            closingSessions.Add(session);
            closingTasks[session.Id] = Task.Run(() => FinishClose(session, why));
            return;
        }

        session.BrowserJob?.TerminateAll(2000);
        session.BrowserJob?.Dispose();
        Log.Write($"工作区 {session.Id} 已关闭：{why}");
    }

    /// <summary>节点检测会话关闭的收口（调用方持有 sync）：还没结论的记“没测完”，然后排收尾。</summary>
    /// <param name="session">会话。</param>
    /// <param name="why">原因。</param>
    private void CloseNodeCheckLocked(Session session, string why)
    {
        RecordNodeCheckLocked(session, null, why);
        AfterNodeCheckClosedLocked(session);
    }

    /// <summary>撤销联网后在锁外回收临时浏览器；账号浏览器仍等待正常退出写盘。</summary>
    /// <param name="closing">要收尾的会话。</param>
    /// <param name="why">原因。</param>
    private async Task FinishClose(Session closing, string why)
    {
        JobHost job = closing.BrowserJob!; // 浏览器 Job
        // 节点检测已经在最终响应中通知外壳关闭。给 WebView2 留出释放文件句柄的时间，
        // 不能直接杀掉整个 Job，否则临时目录会一直被占用。账号仍留足原有的写盘时间。
        int graceMs = closing.NodeCheck && !closing.UpdateLine ? 2000 : GracefulCloseMs;
        long deadline = Environment.TickCount64 + graceMs;
        while (job.ActiveProcesses() > 0 && Environment.TickCount64 < deadline)
        {
            await Task.Delay(100).ConfigureAwait(false);
        }

        bool clean = job.ActiveProcesses() == 0;
        if (!clean) job.TerminateAll(2000);
        string result = clean ? "浏览器自己退出" : $"浏览器{graceMs / 1000} 秒内未退出，已强制结束";
        job.Dispose();
        lock (sync)
        {
            closingSessions.Remove(closing);
        }

        Log.Write($"工作区 {closing.Id} 已关闭：{why}（{result}）");
        if (!closing.NodeCheck && !stop.IsCancellationRequested)
        {
            SyncRelayLines("视图槽位空出"); // 收尾期间槽位一直占着（如首页检测刚判完），空出来才轮得到反代线路重开；不持 sync 调（锁顺序 gate → sync）
        }
    }

    /// <summary>只收浏览器（不持锁）：等内核写完盘退出，超时强杀。</summary>
    /// <param name="id">工作区 id。</param>
    /// <param name="job">浏览器 Job。</param>
    private static void FinishBrowser(string id, JobHost job)
    {
        long deadline = Environment.TickCount64 + GracefulCloseMs; // 截止时刻
        while (job.ActiveProcesses() > 0 && Environment.TickCount64 < deadline)
        {
            Thread.Sleep(100);
        }

        if (job.ActiveProcesses() > 0)
        {
            job.TerminateAll(2000);
        }

        job.Dispose();
        Log.Write($"工作区 {id} 的浏览器已收尾");
    }

    /// <summary>进入 Open 并开始租约（调用方持有 sync）。</summary>
    /// <param name="session">会话。</param>
    private void EnterOpenLocked(Session session)
    {
        session.State = GuardState.Open;
        session.Kind = null;
        session.Reason = "";
        version++;
        ChangeFeed.Bump();
        session.ChangedAt = DateTime.Now;
        session.LeaseDeadline = Environment.TickCount64 + LeaseMs;
        session.LastRenewTicks = Environment.TickCount64;
        if (session.RelayPort != 0)
        {
            lineRetryMs = 5000; // 反代线路通了：重试间隔复位
        }

        Relay.Changed();
    }

    /// <summary>锁定一个会话（调用方已持有 sync）：先结束联网进程，再撤放行；浏览器留着显示原因。只用于进入检测没通过，不自动重试。</summary>
    /// <param name="session">会话。</param>
    /// <param name="newClass">类别。</param>
    /// <param name="kind">原因代号（决定界面上的人话说明）。</param>
    /// <param name="why">原因。</param>
    private void LockLocked(Session session, LockClass newClass, string kind, string why)
    {
        bool wasActive = session.Net is not null || session.State != GuardState.Locked; // 是否真的有东西要锁

        // 已锁定且无联网部分：只在升级为安全类时更新原因，不覆盖已有的安全原因。
        if (!wasActive)
        {
            if (newClass == LockClass.Security && !session.NeedsAck)
            {
                session.NeedsAck = true;
                session.AlertLocked = kind == "rules";
                session.LockClass = LockClass.Security;
                session.Kind = kind;
                session.Reason = why;
                version++;
                ChangeFeed.Bump();
                session.ChangedAt = DateTime.Now;
                Log.Write($"安全类锁定：{session.Id} {why}");
                WsEvent(session, "error", $"安全锁定：{why}");
            }

            return;
        }

        session.Generation++;
        session.CheckTimer?.Dispose();
        session.CheckTimer = null;
        TearDownNetworkLocked(session);
        if (!session.Probe)
        {
            AutoDisableLocked(session, kind, why); // 账号自己的问题：联网部分撤完之后再停用账号（界面看到“已停用”时连接一定已经没了）
        }

        session.State = GuardState.Locked;
        session.PendingBind = null; // 第一次进入没走完就锁了：不记这个出口，下次重新核对
        session.LockClass = session.NeedsAck ? LockClass.Security : newClass;
        if (!session.NeedsAck || newClass == LockClass.Security)
        {
            session.Kind = kind;
            session.Reason = why;
        }

        if (newClass == LockClass.Security && !session.NeedsAck)
        {
            session.NeedsAck = true;
            session.AlertLocked = kind == "rules";
        }

        version++;
        ChangeFeed.Bump();
        session.ChangedAt = DateTime.Now;
        Log.Write($"锁定 {session.Id}（{newClass}）：{why}");
        if (!session.Raw && kind != "closed")
        {
            WsEvent(session, newClass == LockClass.Security ? "error" : "warn", $"锁定：{why}");
        }

        if (session.Probe && (!session.NeedsAck || session.NodeCheck) && kind != "closed")
        {
            FinishProbeLocked(session, why); // 只检测的会话没通过（环境类）：记下原因就关，不自动重试
            return;
        }

        if (session.LineOnly && newClass == LockClass.Environment && !session.NeedsAck && kind is not ("closed" or "claude-check" or "user" or "console"))
        {
            ScheduleLineRetryLocked($"{session.Id} {why}"); // 只开线路检测没通过（环境类）：稍后自动重检、重开
        }
    }

    /// <summary>只检测的会话判完了（调用方持有 sync）：还没交读数就没通过的（线路、出口、超时）也记一笔，然后关掉会话；
    /// 开着反代的账号由 SyncRelayLines 按新结论重开线路（通过 = 沿用这次的出口；没通过 = 锁着等处理）。</summary>
    /// <param name="session">会话。</param>
    /// <param name="why">结论。</param>
    private void FinishProbeLocked(Session session, string why)
    {
        if (session.NodeCheck)
        {
            RecordNodeCheckLocked(session, session.Kind, why); // 节点检测：结论写到节点上，不碰任何账号
            CloseSessionLocked(session, session.UpdateLine ? $"更新线路没建成：{why}" : $"节点检测完成：{why}");
            return;
        }

        if (session.ClaudeItems is null)
        {
            JsonObject? record = TryRecordClaudeLocked(session, why); // 没读到检测页：只记原因
            session.Config = record ?? session.Config;
        }

        ApplyProbeVerdictLocked(session, why); // 为启用而测：通过就启用；没通过而账号开着：停用
        CloseSessionLocked(session, $"Claude 检测完成：{why}");
        ThreadPool.QueueUserWorkItem(_ => SyncRelayLines("Claude 检测完成")); // 锁顺序 gate → sync：不在 sync 里调
    }

    /// <summary>记一次没读到检测页的检测结论（无法判定，不改旧的通过记录）。</summary>
    /// <param name="session">会话。</param>
    /// <param name="why">原因。</param>
    /// <returns>更新后的配置；工作区已删除时为 null。</returns>
    private JsonObject? TryRecordClaudeLocked(Session session, string why)
    {
        try
        {
            return Workspaces.RecordClaudeCheck(session.Id, null, session.Exit?.Ip, [], why, StepsJson(session));
        }
        catch (Exception error) when (error is KeyNotFoundException or FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>熔断一个会话（调用方持有 sync）：断网、停 Mihomo、关浏览器（先正常关保住 Cookie，10 秒不退再强杀），会话移除；
    /// WFP 持久拦截不动。记下原因，安全类要用户确认后才能重新进入（规则篡改由全局警报管，不重复要求）。</summary>
    /// <param name="session">会话。</param>
    /// <param name="lockClass">类别。</param>
    /// <param name="kind">原因代号。</param>
    /// <param name="why">原因。</param>
    private void KillLocked(Session session, LockClass lockClass, string kind, string why)
    {
        if (sessions.GetValueOrDefault(session.Id) != session)
        {
            return;
        }

        bool carryAck = session.NeedsAck && !session.AlertLocked; // 之前已有待确认的安全事件
        bool needsAck = carryAck || lockClass == LockClass.Security && kind != "rules"; // 是否要确认
        RecordNodeCheckLocked(session, kind, why); // 节点检测会话：检测中出事 = 结论（非检测会话不做事）
        if (!session.Raw && !session.NodeCheck)
        {
            lastStops[session.Id] = new JsonObject
            {
                ["kind"] = carryAck && lockClass != LockClass.Security ? session.Kind : kind,
                ["lockClass"] = (needsAck ? LockClass.Security : lockClass).ToString(),
                ["reason"] = carryAck && lockClass != LockClass.Security ? session.Reason : why,
                ["at"] = DateTime.Now.ToString("O"),
                ["needsAck"] = needsAck,
            };
            WsEvent(session, lockClass == LockClass.Security ? "error" : "warn", $"已熔断：{why}");
        }

        Log.Write($"熔断 {session.Id}（{lockClass}/{kind}）：{why}");
        CloseSessionLocked(session, $"熔断：{why}");
        if (!session.Probe)
        {
            AutoDisableLocked(session, kind, why); // 账号自己的问题：线路和反代通道先随会话收掉，再停用账号
        }

        if (session.RelayPort != 0 && !needsAck && lockClass == LockClass.Environment && kind is not ("user" or "console"))
        {
            ScheduleLineRetryLocked($"{session.Id} {why}"); // 反代线路断了（环境类）：重检通过后 SyncRelayLines 自动重开
        }
    }

    /// <summary>运行中出事（调用方持有 sync）：Checking/Open 熔断；还在检测或已停住的只锁定。</summary>
    /// <param name="session">会话。</param>
    /// <param name="lockClass">类别。</param>
    /// <param name="kind">原因代号。</param>
    /// <param name="why">原因。</param>
    private void IncidentLocked(Session session, LockClass lockClass, string kind, string why)
    {
        if (session.State is GuardState.Open or GuardState.Checking && !session.Raw)
        {
            KillLocked(session, lockClass, kind, why);
        }
        else
        {
            LockLocked(session, lockClass, kind, why);
        }
    }

    /// <summary>收拾一个会话的联网部分（调用方持有 sync）：Job 全部结束后才关放行会话（§5.1 关停顺序）。</summary>
    /// <param name="session">会话。</param>
    private void TearDownNetworkLocked(Session session)
    {
        if (session.Net is not { } current)
        {
            return;
        }

        long t0 = Environment.TickCount64; // 各步计时：持着 sync 做的系统调用慢了要留下证据
        bool exited = current.Job?.TerminateAll(2000) ?? true; // 联网进程是否全部退出
        long t1 = Environment.TickCount64;
        current.Job?.Dispose();
        long t2 = Environment.TickCount64;
        current.BrowserPermit?.Dispose();
        current.Permits?.Dispose();
        long t3 = Environment.TickCount64;
        session.Net = null;
        Relay.Changed(); // 入口已死、P4 已撤；反代随后停用绑这个工作区的账号
        string slow = t3 - t0 > SlowTearDownMs ? $"（慢：结束进程 {t1 - t0} ms，释放 Job {t2 - t1} ms，撤放行 {t3 - t2} ms）" : ""; // 慢在哪
        Log.Write($"联网部分已收拾：{session.Id} 进程全部退出={exited}，放行已撤销{slow}");
    }

    /// <summary>网络变化：快照真的变了（地址、网关、DNS、默认路由——含外层开关 TUN）才算，立即熔断全部会话。</summary>
    /// <param name="sender">来源。</param>
    /// <param name="args">参数。</param>
    private void OnNetworkChanged(object? sender, EventArgs args)
    {
        string current = NetworkSnapshot(); // 新快照
        lock (sync)
        {
            if (current == networkSnapshot)
            {
                return;
            }

            networkSnapshot = current;
        }

        InvalidateEnvironment("network", "电脑的网络变了（网卡、地址、网关、DNS 或默认路由），正在自动重新检测");
    }

    /// <summary>测试开关：按“网络快照已变”走一遍网络变化处理（开发验收用，真实换网要人工配合）。</summary>
    public void SimulateNetworkChange()
    {
        Log.Write("测试：模拟网络变化");
        lock (sync)
        {
            networkSnapshot = "simulated-" + Environment.TickCount64;
        }

        OnNetworkChanged(null, EventArgs.Empty);
    }

    /// <summary>网络快照：所有已连接非回环网卡的 IPv4 地址、网关、DNS 服务器，加默认路由签名。</summary>
    /// <returns>快照文本。</returns>
    private static string NetworkSnapshot()
    {
        try
        {
            return string.Join("|", NetPath.EachNic<string>(NetPath.AllInterfaces(), n =>
                {
                    if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    {
                        return null;
                    }

                    IPInterfaceProperties properties = n.GetIPProperties(); // 网卡属性
                    IEnumerable<string> addresses = properties.UnicastAddresses
                        .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                        .Select(a => a.Address.ToString()); // IPv4 地址
                    IEnumerable<string> gateways = properties.GatewayAddresses
                        .Where(g => g.Address.AddressFamily == AddressFamily.InterNetwork)
                        .Select(g => "gw" + g.Address); // 网关
                    IEnumerable<string> dns = properties.DnsAddresses.Select(d => "dns" + d); // DNS 服务器
                    return $"{n.Id}:{string.Join(",", addresses.Concat(gateways).Concat(dns).Order())}";
                })
                .Order()) + "|routes:" + NetPath.DefaultRouteSignature();
        }
        catch (InvalidOperationException)
        {
            return "";
        }
    }

    /// <summary>规则被外部改：挂全局警报、安全锁定全部会话，然后修复规则。</summary>
    /// <param name="why">原因。</param>
    private void OnTamper(string why)
    {
        Log.Write($"检测到规则篡改：{why}");
        lock (sync)
        {
            alertReason ??= why;
            version++;
            ChangeFeed.Bump();
            foreach (Session session in sessions.Values.ToList())
            {
                IncidentLocked(session, LockClass.Security, "rules", why);
            }
        }

        Relay.SyncNow(); // 全局警报生效，先撤反代，再修复
        RuleReport report = watch!.RepairNow(); // 修复结果
        Log.Write($"规则修复完成：完整={report.Intact}，存在 {report.Present}");
    }

    /// <summary>Job 成员退出：联网部分任何受管进程意外退出即锁定该会话（转到线程池，避免在完成端口线程里释放 Job）。</summary>
    /// <param name="session">会话。</param>
    /// <param name="openVersion">该 Job 所属的打开版本。</param>
    /// <param name="pid">退出的 PID。</param>
    /// <param name="abnormal">是否异常退出。</param>
    private void OnJobExit(Session session, long openVersion, int pid, bool abnormal)
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            lock (sync)
            {
                if (session.Net?.Version != openVersion || !session.Net.Processes.Any(p => p.Pid == pid))
                {
                    return;
                }

                IncidentLocked(session, LockClass.Environment, "process", $"这个工作区的 Mihomo 退出了（pid={pid}{(abnormal ? "，异常" : "")}）");
            }
        });
    }

    /// <summary>探测线程：每 2 s 检查规则完整、各会话联网进程存活，通过才给该会话续租。闸门关闭时整个线程卡住（测试用）。</summary>
    private void ProbeLoop()
    {
        while (!stop.IsCancellationRequested)
        {
            probeGate.Wait(stop.Token);
            lock (sync)
            {
                bool rulesFresh = watch is null || (watch.LastReport?.Intact == true
                    && Environment.TickCount64 - watch.LastCheckTicks <= RuleFreshMs); // 规则完整且核对结果新鲜
                foreach (Session session in sessions.Values)
                {
                    bool processesAlive = session.Net?.Job is { } job && job.ActiveProcesses() >= session.Net.Processes.Count; // 进程都在
                    if (session.State is GuardState.Open or GuardState.Checking && rulesFresh && processesAlive)
                    {
                        session.LeaseDeadline = Environment.TickCount64 + LeaseMs;
                        session.LastRenewTicks = Environment.TickCount64;
                    }
                }
            }

            stop.Token.WaitHandle.WaitOne(RenewIntervalMs);
        }
    }

    /// <summary>看门线程：哪个会话的租约到期没续就锁定哪个（环境类）。睡眠唤醒后租约必然过期，也走这里。</summary>
    private void WatchdogLoop()
    {
        while (!stop.Token.WaitHandle.WaitOne(WatchdogIntervalMs))
        {
            long asked = Environment.TickCount64; // 开始等 sync 的时刻
            lock (sync)
            {
                long now = Environment.TickCount64; // 拿到 sync 的时刻
                foreach (Session session in sessions.Values.Where(s => s.State is GuardState.Open or GuardState.Checking).ToList())
                {
                    switch (LeaseLogic.Judge(session.LeaseDeadline, asked, now))
                    {
                        case LeaseVerdict.Lapsed:
                            IncidentLocked(session, LockClass.Environment, "lease", "放行租约到期（Guard 自检没按时完成或系统挂起）");
                            break;
                        case LeaseVerdict.Starved:
                            // 租约是在看门线程等 sync 时过的期：探测线程也卡在同一把锁上，不是自检失败。给它一个续租周期补上；
                            // 真卡死的话宽限一过，下一轮（没在等锁）照样熔断。
                            session.LeaseDeadline = now + LeaseLogic.GraceMs(RenewIntervalMs);
                            Log.Write($"{session.Id} 租约在等锁的 {now - asked} ms 里到期：宽限一个续租周期，交给自检重新判断");
                            break;
                    }
                }
            }
        }
    }

    /// <summary>会话和代号是否仍是最新（调用方持有 sync）。</summary>
    /// <param name="session">会话。</param>
    /// <param name="generation">代号。</param>
    /// <returns>是否最新。</returns>
    private bool IsCurrent(Session session, long generation) =>
        sessions.GetValueOrDefault(session.Id) == session && session.Generation == generation;

    /// <summary>等 Mihomo 入口开始监听。</summary>
    /// <param name="port">端口。</param>
    /// <param name="timeoutMs">超时。</param>
    /// <param name="pid">Mihomo 进程 id：它先退出了就不再等。</param>
    internal static void WaitForListener(ushort port, int timeoutMs, int pid)
    {
        long deadline = Environment.TickCount64 + timeoutMs; // 截止
        while (Environment.TickCount64 < deadline)
        {
            if (HasExited(pid))
            {
                throw new InvalidOperationException($"Mihomo 启动后没开始监听就退出了（入口 {port}）");
            }

            try
            {
                using TcpClient client = new(); // 试连
                client.Connect(IPAddress.Loopback, port);
                return;
            }
            catch (SocketException)
            {
                Thread.Sleep(100);
            }
        }

        throw new TimeoutException($"Mihomo 入口 {port} 在 {timeoutMs} ms 内没有开始监听");
    }

    /// <summary>进程是否已经退出（查不到也算退出；没权限查时当它还在）。</summary>
    /// <param name="pid">进程 id。</param>
    /// <returns>是否已退出。</returns>
    private static bool HasExited(int pid)
    {
        try
        {
            using Process process = Process.GetProcessById(pid); // 进程
            return process.HasExited;
        }
        catch (ArgumentException)
        {
            return true;
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <summary>挑一个空闲的视图槽位（正在关闭、浏览器还在写盘的会话也占着槽位）。调用方持有 sync。</summary>
    /// <returns>槽位；没配视图时为 0。</returns>
    private int PickSlot()
    {
        int open = sessions.Values.Count(s => !s.Raw && !s.NodeCheck); // 已开的账号工作区数（节点检测另算并发）
        if (policy.SlotCount == 0)
        {
            return open < SharedMaxParallel ? 0 : throw new InvalidOperationException($"最多同时打开 {SharedMaxParallel} 个工作区");
        }

        HashSet<int> used = [.. sessions.Values.Concat(closingSessions).Select(s => s.Slot)]; // 已占槽位
        for (int slot = 1; slot <= policy.SlotCount; slot++)
        {
            if (!used.Contains(slot))
            {
                return slot;
            }
        }

        throw new InvalidOperationException($"最多同时打开 {policy.SlotCount} 个工作区（路径视图槽位已用完）");
    }

    /// <summary>在 Mihomo 保留端口段里随机挑一个当前没人监听、也没分给别的会话的端口。调用方持有 sync。</summary>
    /// <returns>端口。</returns>
    private ushort PickPort()
    {
        PortReservation range = ports.Entrance; // 端口段
        HashSet<int> used = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Select(e => e.Port).ToHashSet(); // 已占用
        used.UnionWith(sessions.Values.Select(s => (int)s.Port));
        used.UnionWith(sessions.Values.Select(s => (int)s.RelayPort));
        int[] free = Enumerable.Range(range.Low, range.High - range.Low + 1).Where(p => !used.Contains(p)).ToArray(); // 空闲
        return free.Length > 0 ? (ushort)free[RandomNumberGenerator.GetInt32(free.Length)] : throw new InvalidOperationException("入口端口段已满");
    }

    /// <summary>随机口令（字母数字）。</summary>
    /// <param name="length">长度。</param>
    /// <returns>口令。</returns>
    private static string RandomToken(int length) =>
        RandomNumberGenerator.GetString("abcdefghijkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789", length);

    /// <summary>异常链原文（类型 + 打码后的消息，逐层 InnerException），只进日志。</summary>
    /// <param name="error">异常。</param>
    /// <returns>一行文字。</returns>
    private static string ErrorChain(Exception error)
    {
        List<string> parts = []; // 每层一段
        for (Exception? e = error; e is not null && parts.Count < 5; e = e.InnerException)
        {
            string extra = e switch
            {
                HttpRequestException http => $" [{http.HttpRequestError}]",
                System.Net.Sockets.SocketException socket => $" [{socket.SocketErrorCode}]",
                _ => "",
            }; // 分类码
            parts.Add($"{e.GetType().Name}{extra}: {Log.Redact(e.Message)}");
        }

        return string.Join(" ← ", parts);
    }

    /// <summary>工作区 Mihomo 日志里最近几条告警/错误（脱敏），没有就返回空串。</summary>
    /// <param name="session">会话。</param>
    /// <returns>用 " | " 连起来的告警。</returns>
    private string MihomoWarnings(Session session)
    {
        try
        {
            string path = Path.Combine(SessionDir(session), "mihomo", "mihomo.log"); // Mihomo 输出
            using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); // Mihomo 还开着它
            using StreamReader reader = new(stream);
            string[] lines = reader.ReadToEnd().Split('\n')
                .Where(line => line.Contains("level=warning", StringComparison.Ordinal) || line.Contains("level=error", StringComparison.Ordinal))
                .TakeLast(3).Select(line => Log.Redact(line.Trim())).ToArray(); // 最近几条
            return string.Join(" | ", lines);
        }
        catch (IOException)
        {
            return "";
        }
        catch (UnauthorizedAccessException)
        {
            return "";
        }
    }

    /// <summary>出口探测失败的白话原因（锁定原因给人看）。</summary>
    /// <param name="error">探测异常。</param>
    /// <returns>白话原因。</returns>
    internal static string ProbeErrorText(Exception error) => error switch
    {
        OperationCanceledException or TimeoutException => "超时没有回应",
        HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError } => "连不上",
        HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } => "加密连接没建立起来（节点线路不稳或被干扰）",
        HttpRequestException { HttpRequestError: HttpRequestError.ProxyTunnelError } => "节点没接通（代理隧道没建立起来）",
        HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } => "域名解析失败",
        HttpRequestException { StatusCode: { } code } when (int)code is 502 or 503 or 504 =>
            $"出口查询返回 {(int)code}，暂时无法核对出口，请用原线路重试",
        HttpRequestException { StatusCode: { } code } => $"出口查询返回 {(int)code}",
        HttpRequestException { InnerException: IOException } or IOException => "连接中途断了（节点线路不稳）",
        HttpRequestException => "请求没发出去（节点线路中断）",
        NetworkInformationException network => $"读网卡或网络信息时系统出错（错误码 {network.ErrorCode}），点「重新检测」再试；一直这样请把日志发给开发者",
        _ => Log.Redact(error.Message),
    };

    /// <summary>状态的中文短语。</summary>
    /// <param name="session">会话。</param>
    /// <returns>短语。</returns>
    private static string StateText(Session session) => session.State switch
    {
        GuardState.Open => "已放行",
        GuardState.Verifying => "检测中",
        GuardState.Checking => "Claude 检测中",
        _ => session.NeedsAck ? "要你处理" : "已锁定",
    };

    /// <summary>原因的人话说明：发生了什么、AirLite 做了什么、要不要你动手。</summary>
    /// <param name="kind">原因代号。</param>
    /// <returns>说明；没有原因时为 null。</returns>
    internal static string? Hint(string? kind) => kind switch
    {
        "opening" => "正在逐项检测：规则、网卡、线路、出口，最后是 Claude 检测。",
        "checking" => "本机检测都过了，正在用工作区自己的线路打开 Claude 检测页，读完结果才放你进去。",
        "claude-check" => "Claude 检测未通过，已断开线路。请查看失败项并重试，检测通过后才能打开网页。",
        "exit-changed" => "出口与绑定策略不符，连接已停止。请核对节点和出口；重新检测不会更改原绑定。",
        "exit-ip" => "出口 IP 变了。为防风控已经停下，重新进入会再做一遍完整检测。",
        "path" => "线路没从物理网卡直接出去，可能被外层代理（如 Clash 的 TUN）接管。已经停下；确认后重新进入。",
        "nic" => "没找到可用的物理网卡（要有网线或 Wi‑Fi，虚拟网卡不算）。连好网后点「重新检测」。",
        "node-down" => "节点连不上或查不到出口，已经停下，不会走直连。去「线路」换个节点再进。",
        "network" => "电脑的网络变了（换 Wi‑Fi、拔网线、DNS 或 VPN/TUN 变化等）。已经停下，重新进入会再做一遍完整检测。",
        "sleep" => "电脑睡眠了，已经停下。",
        "wake" => "电脑从睡眠中醒来，已经停下。重新进入会再做一遍完整检测。",
        "console" => "控制台关闭了，所有工作区都已停下。",
        "user" => "你手动停下的。",
        "lease" => "Guard 自检没按时完成（电脑卡顿或刚唤醒），已经停下。",
        "rules" => "防护规则被别的程序改过。AirLite 已停下所有工作区并修好规则。确认不是你自己改的后点「确认」。",
        "process" => "这个工作区的代理程序意外退出，已经停下。",
        "verify" => "检测没通过（节点不可用或查不到出口）。换个节点或稍后点「重新检测」。",
        "tampered" => "程序文件校验不对，可能被替换了。请重新安装 AirLite，然后确认。",
        "browser" => "浏览器没能启动。点「重新检测」再试；还不行去「检测与修复」。",
        "closed" => "工作区已关闭。",
        null => null,
        _ => "已断网保护。",
    };

    /// <summary>会话状态（不含口令）。调用方持有 sync。</summary>
    /// <param name="session">会话。</param>
    /// <returns>JSON。</returns>
    private static JsonObject SessionJson(Session session) => new()
    {
        ["id"] = session.Id,
        ["workspace"] = session.Id,
        ["name"] = session.Config["name"]?.GetValue<string>(),
        ["color"] = session.Config["color"]?.GetValue<string>(),
        ["slot"] = session.Slot,
        ["state"] = session.State.ToString(),
        ["lockClass"] = session.State == GuardState.Locked ? session.LockClass.ToString() : null,
        ["kind"] = session.State == GuardState.Open ? null : session.Kind,
        ["reason"] = session.State == GuardState.Open ? null : session.Reason,
        ["hint"] = session.State == GuardState.Open ? null : Hint(session.Kind),
        ["needsAck"] = session.NeedsAck,
        ["steps"] = new JsonArray(StepIds.Select(id => session.Steps.GetValueOrDefault(id)?.DeepClone()
            ?? new JsonObject { ["id"] = id, ["state"] = "pending", ["detail"] = null }).ToArray()),
        ["claudeItems"] = session.ClaudeItems?.DeepClone(),
        ["nic"] = session.Nic is null ? null : new JsonObject { ["name"] = session.Nic.Name, ["address"] = session.Nic.Address.ToString() },
        ["port"] = session.Port,
        ["browserPid"] = session.BrowserPid == 0 ? null : session.BrowserPid,
        ["lineOnly"] = session.LineOnly,
        ["probe"] = session.Probe, // 只做 Claude 检测（首页重新检测，后台无窗口）
        ["relay"] = session.RelayPort != 0, // 这个会话开了反代入口（登录 Claude 授权要用）
        ["exit"] = ExitJson(session.Exit),
        ["candidateExit"] = ExitJson(session.CandidateExit),
        ["firstEntry"] = session.PendingBind is not null && session.Config["expectedExit"] is null, // 第一次进入：Claude 检测通过就自动记住出口（不用你确认）
        ["expectedExit"] = session.Config["expectedExit"]?.DeepClone(),
        ["exitPolicy"] = session.Config["exitPolicy"]?.GetValue<string>(),
        ["changedAt"] = session.ChangedAt.ToString("O"),
        ["leaseRemainingMs"] = session.State is GuardState.Open or GuardState.Checking ? session.LeaseDeadline - Environment.TickCount64 : null,
    };

    /// <summary>出口转 JSON。</summary>
    /// <param name="exit">出口（可空）。</param>
    /// <returns>JSON 或 null。</returns>
    private static JsonObject? ExitJson(ExitInfo? exit) => exit is null ? null : new JsonObject
    {
        ["ip"] = exit.Ip, ["country"] = exit.Country, ["asn"] = exit.Asn, ["timezone"] = exit.Timezone,
    };

    /// <summary>校验受管程序的哈希钉（未配置则只校验文件存在）。</summary>
    /// <param name="program">受管程序。</param>
    private static void VerifyBinary(ManagedProgram program)
    {
        if (!File.Exists(program.Path))
        {
            throw new FileNotFoundException("受管程序不存在", program.Path);
        }

        if (string.IsNullOrEmpty(program.Sha256))
        {
            return;
        }

        using FileStream stream = File.OpenRead(program.Path); // 程序文件
        string actual = Convert.ToHexString(SHA256.HashData(stream)); // 实际哈希
        if (!actual.Equals(program.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new SecurityException($"二进制校验失败：{program.Path}");
        }
    }

    /// <summary>进程列表转 JSON。</summary>
    /// <param name="opened">联网部分。</param>
    /// <returns>数组。</returns>
    private static JsonArray ProcessesJson(NetPart opened) =>
        new(opened.Processes.Select(p => (JsonNode)new JsonObject { ["role"] = p.Role.ToString(), ["pid"] = p.Pid }).ToArray());

    /// <summary>放行列表转 JSON。</summary>
    /// <param name="opened">联网部分。</param>
    /// <returns>放行数组。</returns>
    private static JsonArray PermitsJson(NetPart opened) =>
        new((opened.Permits?.Added ?? []).Concat(opened.BrowserPermit?.Added ?? []).Select(p => (JsonNode)new JsonObject
        {
            ["key"] = p.Key.ToString(), ["name"] = p.Name,
        }).ToArray());

    /// <summary>联网部分：Mihomo Job + 放行。锁定时整体销毁。</summary>
    /// <param name="version">打开时的版本号。</param>
    private sealed class NetPart(long version)
    {
        public long Version { get; } = version; // 打开版本
        public JobHost? Job { get; set; } // Job
        public WfpPermits? Permits { get; set; } // P2/P3（阶段 1 测试入口时是全部）
        public WfpPermits? BrowserPermit { get; set; } // P1：出口核对通过后才开
        public List<(ProgramRole Role, int Pid)> Processes { get; } = []; // 受管进程
    }

    /// <summary>工作区会话：从打开到浏览器关闭，跨越多次锁定/复验；状态、原因、租约都是它自己的。</summary>
    private sealed class Session
    {
        /// <summary>创建会话。</summary>
        /// <param name="id">工作区 id。</param>
        /// <param name="config">配置快照。</param>
        /// <param name="port">入口端口。</param>
        /// <param name="user">入口用户名。</param>
        /// <param name="password">入口密码。</param>
        /// <param name="endpoints">出口查询端点；null 表示阶段 1 测试会话（没有出口核对）。</param>
        /// <param name="slot">路径视图槽位。</param>
        /// <param name="sequence">打开序号。</param>
        public Session(string id, JsonObject config, ushort port, string user, string password, IReadOnlyList<ExitEndpoint>? endpoints,
            int slot, long sequence)
        {
            Id = id;
            Config = config;
            Port = port;
            User = user;
            Password = password;
            Slot = slot;
            Sequence = sequence;
            Checker = endpoints is null ? null : new ExitChecker(port, user, password, endpoints);
        }

        public string Id { get; } // 工作区 id
        public JsonObject Config { get; set; } // 配置快照（绑定后刷新）
        public ushort Port { get; } // 入口端口
        public string User { get; } // 入口用户名
        public string Password { get; } // 入口密码
        public int Slot { get; } // 路径视图槽位
        public long Sequence { get; } // 打开序号
        public bool Raw => Checker is null; // 是否阶段 1 测试会话
        public ExitChecker? Checker { get; } // 出口核对器
        public CancellationTokenSource Cancel { get; } = new(); // 会话结束信号（停出口探测线程）
        public JsonObject? BrowserTest { get; init; } // 浏览器测试参数
        public JobHost? BrowserJob { get; set; } // 浏览器 Job
        public int BrowserPid { get; set; } // 浏览器外壳 PID
        public NetPart? Net { get; set; } // 联网部分
        public GuardState State { get; set; } = GuardState.Locked; // 状态
        public LockClass LockClass { get; set; } = LockClass.Environment; // 锁定类别
        public string? Kind { get; set; } // 原因代号
        public string Reason { get; set; } = ""; // 原因
        public bool NeedsAck { get; set; } // 安全类锁定待确认
        public bool AlertLocked { get; set; } // 是被全局警报锁的（确认警报后自动复验）
        public DateTime ChangedAt { get; set; } = DateTime.Now; // 最近状态变化
        public long LeaseDeadline { get; set; } // 租约截止（TickCount64）
        public long LastRenewTicks { get; set; } // 最近续租时刻
        public Timer? CheckTimer { get; set; } // Claude 检测超时定时器
        public long ParentHwnd { get; set; } // 控制台里放浏览器的容器窗口
        public bool LineOnly { get; set; } // 只开线路（反代用，不开浏览器）
        public bool Probe { get; set; } // 只做 Claude 检测：浏览器内核后台无窗口，判完就关（同时也是 LineOnly）
        public bool NodeCheck { get; init; } // 节点完整检测会话：不属于任何账号，临时目录，结论写到节点上（同时也是 Probe）
        public TaskCompletionSource<string?> UpdateReady { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously); // 更新线路：通了 = null，没通就关了 = 原因
        public bool UpdateLine { get; init; } // 更新专用线路：借用节点检测会话的隔离方式（同时也是 NodeCheck），但不写节点检测结论，通了就 Open 给更新下载器用
        public bool NodeRecorded { get; set; } // 节点检测结论已记
        public bool? ClaudePassed { get; set; } // Claude 检测页结论
        public int? ClaudeScore { get; set; } // 纯净度分数
        public bool ClaudeIpMismatch { get; set; } // 只开线路锁在 Claude 这一步的原因是出口 IP 和通过记录不同（不停用账号，见 AutoDisables）
        public string? EnableOnPass { get; set; } // 为启用账号而测：通过后由谁启用（"user" / "auto"），null = 普通复验
        public ushort RelayPort { get; set; } // 反代入口端口（0 = 没开）
        public string? RelayUser { get; set; } // 反代入口用户名
        public string? RelayPassword { get; set; } // 反代入口密码
        public string? Navigate { get; set; } // 待浏览器打开的地址（取一次即清）
        public Dictionary<string, JsonObject> Steps { get; } = []; // 进入检测各步骤
        public JsonArray? ClaudeItems { get; set; } // Claude 检测各项
        public PhysicalNic? Nic { get; set; } // 绑定的物理网卡
        public IPAddress? NodeAddress { get; set; } // 节点 IP
        public ExitInfo? Exit { get; set; } // 当前出口
        public ExitInfo? CandidateExit { get; set; } // 本轮固定 IP 核对失败的实际出口，未授权使用
        public ExitInfo? PendingBind { get; set; } // 第一次进入核对到的出口：Claude 检测通过就自动绑定（不再要你确认）
        public (string? Ip, string? Zone) NodeZone { get; set; } // 当前节点上次通过的时区，仅同出口可用
        public string? ZoneCorrected { get; set; } // 按检测页改正过的浏览器时区（本会话内有效，通过后随绑定记下）
        public bool ZoneRetried { get; set; } // 这一轮 Claude 检测已改正过一次时区
        public string? BrowserZoneIp { get; set; } // 选择或修正浏览器时区时的出口
        public string? BrowserZone { get; set; } // 浏览器当前用的时区
        public int ProbeFailures { get; set; } // 快速探测连续失败次数
        public long Generation { get; set; } // 代号：每次验收/锁定加一，旧线程的结果作废
        public long LastFullTicks { get; set; } // 最近完整核对时刻
    }
}

/// <summary>按出口国家推语言和时区（工作区没手动指定、出口端点也没给时区时用）。</summary>
internal static class Locale
{
    private static readonly Dictionary<string, (string Language, string Timezone)> Table = new(StringComparer.OrdinalIgnoreCase)
    {
        ["CN"] = ("zh-CN", "Asia/Shanghai"), ["HK"] = ("zh-HK", "Asia/Hong_Kong"), ["TW"] = ("zh-TW", "Asia/Taipei"),
        ["MO"] = ("zh-HK", "Asia/Macau"), ["JP"] = ("ja-JP", "Asia/Tokyo"), ["KR"] = ("ko-KR", "Asia/Seoul"),
        ["SG"] = ("en-SG", "Asia/Singapore"), ["US"] = ("en-US", "America/New_York"), ["CA"] = ("en-CA", "America/Toronto"),
        ["GB"] = ("en-GB", "Europe/London"), ["DE"] = ("de-DE", "Europe/Berlin"), ["FR"] = ("fr-FR", "Europe/Paris"),
        ["NL"] = ("nl-NL", "Europe/Amsterdam"), ["AU"] = ("en-AU", "Australia/Sydney"), ["IN"] = ("en-IN", "Asia/Kolkata"),
        ["TH"] = ("th-TH", "Asia/Bangkok"), ["VN"] = ("vi-VN", "Asia/Ho_Chi_Minh"), ["MY"] = ("ms-MY", "Asia/Kuala_Lumpur"),
        ["PH"] = ("en-PH", "Asia/Manila"), ["ID"] = ("id-ID", "Asia/Jakarta"), ["RU"] = ("ru-RU", "Europe/Moscow"),
        ["TR"] = ("tr-TR", "Europe/Istanbul"), ["AE"] = ("en-AE", "Asia/Dubai"), ["BR"] = ("pt-BR", "America/Sao_Paulo"),
    }; // 国家 → 语言、时区

    /// <summary>国家对应的语言。</summary>
    /// <param name="country">两位代码（可空）。</param>
    /// <returns>语言标签，未知时 en-US。</returns>
    public static string LanguageOf(string? country) =>
        country is not null && Table.TryGetValue(country, out var entry) ? entry.Language : "en-US";

    /// <summary>国家对应的时区。</summary>
    /// <param name="country">两位代码（可空）。</param>
    /// <returns>IANA 时区，未知时 UTC。</returns>
    public static string TimezoneOf(string? country) =>
        country is not null && Table.TryGetValue(country, out var entry) ? entry.Timezone : "UTC";
}

/// <summary>安全类失败（如二进制校验不符）。</summary>
/// <param name="message">说明。</param>
internal sealed class SecurityException(string message) : Exception(message);
