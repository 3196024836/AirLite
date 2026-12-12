// GuardCore.NodeCheck.cs — 节点完整检测（v0.5）：每个节点临时开一个隔离环境（自己的 Mihomo + 后台无窗口浏览器、全新资料目录），
// 走完和进账号一样的检测流水线（规则 → 网卡 → 线路 → 出口 → Claude 检测页全部项目），测完整个目录删掉。
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Airlite.Core.Lines;

namespace Airlite.Guard;

/// <summary>
/// 节点完整检测。合格 = 基础检测（线路通、出口查得到、连接路径正常、运行中出口不变）全过，并且 Claude 检测页每一项都是“通过”。
/// 只有合格的节点能被账号选用（界面只列合格节点；Guard 在建账号、换节点时也复核）。
/// 检测会话不属于任何账号：不写账号事件和出口历史、不自动停用账号、不进反代线路，判完就关。
/// </summary>
internal sealed partial class GuardCore
{
    /// <summary>同时检测的节点数上限（每个要一个 Mihomo 和一个后台浏览器内核，约 400 MB 内存）。</summary>
    internal const int NodeCheckParallelMax = 6;

    private const long NodeBudget = 400L << 20; // 一个浏览器内核和线路的内存预算
    private const long SystemReserve = 1L << 30; // 给系统和前台应用留出 1 GiB
    private int nodeCheckParallel = 2; // 只在每轮开头采样；本轮收尾和重试沿用

    /// <summary>Windows MEMORYSTATUSEX，只读取可用物理内存；其余字段保留 ABI 空间。</summary>
    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct MemoryStatus
    {
        [FieldOffset(0)] public uint Length; // 结构字节数
        [FieldOffset(16)] public long AvailablePhysical; // 可用物理内存字节数
    }

    /// <summary>查询系统当前的内存状态。</summary>
    /// <param name="status">长度已设置的内存状态。</param>
    /// <returns>查询是否成功。</returns>
    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    /// <summary>采样系统可用物理内存，不把 Guard 的 GC 堆预算当成全机内存。</summary>
    /// <returns>字节数；查询失败返回零。</returns>
    internal static long AvailablePhysicalBytes()
    {
        MemoryStatus status = new() { Length = (uint)Marshal.SizeOf<MemoryStatus>() }; // 本轮快照
        return GlobalMemoryStatusEx(ref status) ? status.AvailablePhysical : 0;
    }

    /// <summary>每两核一个槽位，同时受本轮可用内存限制。</summary>
    /// <param name="cores">逻辑核数。</param>
    /// <param name="memoryBytes">当前可用物理内存字节数。</param>
    /// <returns>并发数，范围 2 到 6。</returns>
    internal static int NodeCheckParallelFor(int cores, long memoryBytes)
    {
        long byMemory = (Math.Max(memoryBytes, SystemReserve) - SystemReserve) / NodeBudget; // 扣除系统余量
        return (int)Math.Clamp(Math.Min(cores / 2, byMemory), 2, NodeCheckParallelMax);
    }

    /// <summary>槽位被占满时多久再试（毫秒）。</summary>
    private const int NodeCheckRetryMs = 10_000;

    /// <summary>算节点自己问题的原因代号：这些出事判节点不合格；其余（本机环境、规则、关闭）只算“没测完”。</summary>
    private static readonly HashSet<string> NodeFaultKinds = ["claude-check", "verify", "path", "exit-ip", "exit-changed", "node-down", "process"];

    /// <summary>排队等测的节点（id、名字），受 sync 保护。</summary>
    private readonly List<(string NodeId, string Name, string Version, int Attempt, long ReadyAt)> nodeQueue = [];

    /// <summary>正在测的检测会话 id → 节点名字，受 sync 保护。</summary>
    private readonly Dictionary<string, string> nodeActive = [];

    /// <summary>正在测的检测会话 id → 节点 id，受 sync 保护（链式住宅要等前置节点测完才开始）。</summary>
    private readonly Dictionary<string, string> nodeActiveNodes = [];

    /// <summary>已经测完、还在收尾（等浏览器退出、删临时目录）的检测会话 id：它们的目录不算“上次没删干净”。</summary>
    private readonly HashSet<string> nodeCleaning = [];

    /// <summary>本轮节点总数、已测完数、合格数，受 sync 保护。</summary>
    private int nodeTotal, nodeDone, nodePassed;

    /// <summary>本轮被本机环境打断的原因（null = 没打断），受 sync 保护。</summary>
    private string? nodeAborted;

    /// <summary>排队的节点为什么还没开始（槽位满等，null = 没在等），受 sync 保护。</summary>
    private string? nodeWaiting;

    /// <summary>槽位满或等待短暂故障恢复时的单次唤醒定时器。</summary>
    private Timer? nodeRetry;

    /// <summary>检测会话的临时目录根。</summary>
    private string NodeCheckRoot => Path.Combine(policy.DataDir, "nodecheck");

    /// <summary>开始一轮节点完整检测（lines.check）。</summary>
    /// <param name="source">只测这个订阅来源的节点；null 测全部。</param>
    /// <returns>{ total }。</returns>
    public JsonObject StartNodeCheck(string? source)
    {
        bool preflight;
        long generation;
        lock (sync)
        {
            generation = env.Generation;
            preflight = !env.Enabled && !env.DiagnosticsPassed;
        }

        if (preflight)
        {
            RunChecks(); // 只做隔离节点预检；不修改防护开关
        }

        lock (sync)
        {
            if (generation != env.Generation)
            {
                throw new InvalidOperationException("预检期间环境已变化，本轮已取消，请重新检测");
            }

            RequireOpenable(nodeDiagnostic: true);
            if (nodeQueue.Count > 0 || nodeActive.Count > 0)
            {
                throw new InvalidOperationException("正在检测节点，等这一轮测完再点");
            }

            IReadOnlyList<(string Id, string Name, string Source, string Version)> targets = Lines.CheckTargets(source); // 要测的节点
            if (targets.Count == 0)
            {
                throw new InvalidOperationException("没有可检测的节点（自动选择、负载均衡这类策略组不算）：先导入订阅");
            }

            DeleteStaleNodeDirs();
            nodeDone = 0;
            nodePassed = 0;
            nodeAborted = null;
            nodeWaiting = null;
            foreach ((string id, string name, string _, string version) in WithChainFronts(targets))
            {
                nodeQueue.Add((id, name, version, 1, 0));
            }

            long available = AvailablePhysicalBytes(); // 只采一次，日志和调度使用相同数据
            int cores = Environment.ProcessorCount;
            nodeCheckParallel = NodeCheckParallelFor(cores, available);
            Log.Write($"节点完整检测开始：{nodeQueue.Count} 个节点，同时测 {nodeCheckParallel} 个"
                + $"（{cores} 逻辑核，每 2 核一个；可用物理内存 {available >> 20} MiB，预留 {SystemReserve >> 20} MiB，每个 {NodeBudget >> 20} MiB，范围 2–{NodeCheckParallelMax}）");
            PumpNodeChecksLocked();
            return new JsonObject { ["total"] = nodeTotal };
        }
    }

    /// <summary>
    /// 要测的节点里有链式住宅，就把它的前置节点（机场节点）也排进来并排在前面：前置链路要先测，住宅的结论要用到它的出口。
    /// 同时把本轮总数更新成含前置节点的数。
    /// </summary>
    /// <param name="targets">要测的节点。</param>
    /// <returns>前置节点在前、去重后的节点。</returns>
    private IReadOnlyList<(string Id, string Name, string Source, string Version)> WithChainFronts(IReadOnlyList<(string Id, string Name, string Source, string Version)> targets)
    {
        List<(string Id, string Name, string Source, string Version)> all = []; // 含前置的清单
        foreach ((string Id, string Name, string Source, string Version) target in targets)
        {
            if (Lines.ChainFront(target.Id) is { } front && all.All(t => t.Id != front.Id) && targets.All(t => t.Id != front.Id))
            {
                all.Add((front.Id, front.Name, "", front.Version)); // 前置节点
            }
        }

        all.AddRange(targets);
        nodeTotal = all.Count;
        return all;
    }

    /// <summary>用着这个节点的账号名（删住宅 IP 前的核对；已丢弃的账号不算）。</summary>
    /// <param name="nodeId">节点 id。</param>
    /// <returns>账号名。</returns>
    private IReadOnlyList<string> AccountsUsingNode(string nodeId) =>
        Workspaces.List().OfType<JsonObject>()
            .Where(w => w["nodeId"]?.GetValue<string>() == nodeId && w["status"]?.GetValue<string>() != "discarded")
            .Select(w => w["name"]?.GetValue<string>() ?? w["id"]?.GetValue<string>() ?? "?").ToList();

    /// <summary>节点检测进度（lines.checkStatus）。</summary>
    /// <returns>{ running, done, total, passed, current[], aborted }。</returns>
    public JsonObject NodeCheckStatus()
    {
        lock (sync)
        {
            return new JsonObject
            {
                ["running"] = nodeQueue.Count > 0 || nodeActive.Count > 0,
                ["done"] = nodeDone,
                ["total"] = nodeTotal,
                ["passed"] = nodePassed,
                ["current"] = new JsonArray(nodeActive.Values.Select(n => (JsonNode)n).ToArray()),
                ["queued"] = new JsonArray(nodeQueue.Select(q => (JsonNode)q.NodeId).ToArray()), // 排队中的节点（界面逐个显示“排队”）
                ["active"] = new JsonArray(nodeActiveNodes.Values.Select(n => (JsonNode)n).ToArray()), // 正在测的节点
                ["live"] = LiveNodeSteps(), // 正在测的节点各走到哪一步
                ["aborted"] = nodeAborted,
                ["waiting"] = nodeQueue.Count > 0 ? nodeWaiting : null, // 排队卡住的原因（界面写在排队的节点上）
            };
        }
    }

    /// <summary>
    /// 一次检测的结论（纯函数，单元测试直接测）：Claude 检测页给了“全部通过”并且每一项都是 ok 才算合格；
    /// 任何一项不是 ok、或线路/出口/路径这类节点自己的问题 = 不合格；本机环境打断 = 没测完（pending，下次再测）。
    /// </summary>
    /// <param name="claudePassed">Claude 检测页结论（null = 无法判定或没读到）。</param>
    /// <param name="items">检测页各项（可空）。</param>
    /// <param name="kind">停下的原因代号（通过时为 null 或 checking）。</param>
    /// <param name="why">结论说明。</param>
    /// <param name="exit">出口（可空）。</param>
    /// <param name="score">纯净度分数（可空）。</param>
    /// <returns>check 记录：state、at、score、reason、items、exit。</returns>
    internal static JsonObject NodeCheckRecord(bool? claudePassed, JsonArray? items, string? kind, string why, ExitInfo? exit, int? score)
    {
        bool allOk = items is { Count: > 0 } && items.All(i => i?["state"]?.GetValue<string>() == "ok"); // 每一项都通过
        bool nodeFault = claudePassed is not null || items is { Count: > 0 } || kind is not null && NodeFaultKinds.Contains(kind); // 读到了检测页或是节点自己的问题
        string state = claudePassed == true && allOk ? "passed" : nodeFault ? "failed" : "pending"; // 结论
        JsonObject record = new()
        {
            ["state"] = state,
            ["at"] = DateTime.Now.ToString("O"),
            ["score"] = score,
            ["reason"] = state == "passed" ? "基础检测和 Claude 检测页全部项目通过" : state == "pending" ? $"没测完：{why}" : why,
            ["items"] = items?.DeepClone() ?? new JsonArray(),
        }; // 记录
        if (exit is not null)
        {
            JsonObject endpoint = new() { ["ip"] = exit.Ip, ["country"] = exit.Country, ["asn"] = exit.Asn }; // 只记通过的时区
            if (state == "passed" && ZonePolicy.Valid(exit.Timezone))
            {
                endpoint["timezone"] = exit.Timezone;
            }
            record["exit"] = endpoint;
        }

        return record;
    }

    /// <summary>
    /// 链式住宅的前置链路检测（纯函数，单元测试直接测）。两项并进检测项：前置节点本身通过完整检测；链式后的出口不是前置节点的 IP（也不和它同一 ASN），
    /// 否则说明链没生效、出去的还是机场的 IP，不是住宅。前置节点没通过就整条不合格。本机环境打断而没测完的（没读到任何项）保持没测完。
    /// </summary>
    /// <param name="items">Claude 检测页各项（可空）。</param>
    /// <param name="claudePassed">Claude 检测页结论。</param>
    /// <param name="kind">停下的原因代号。</param>
    /// <param name="why">结论说明。</param>
    /// <param name="frontName">前置节点名字。</param>
    /// <param name="frontCheck">前置节点最近一次检测记录（null = 没测过）。</param>
    /// <param name="exit">住宅链式后的出口（可空）。</param>
    /// <returns>并入前置项之后的检测项、结论、原因代号、说明。</returns>
    internal static (JsonArray? Items, bool? ClaudePassed, string? Kind, string Why) ApplyChain(
        JsonArray? items, bool? claudePassed, string? kind, string why, string frontName, JsonObject? frontCheck, ExitInfo? exit)
    {
        string frontState = frontCheck?["state"]?.GetValue<string>() ?? "pending"; // 前置节点状态
        string? frontIp = frontCheck?["exit"]?["ip"]?.GetValue<string>(); // 前置节点自己的出口 IP
        string? frontAsn = frontCheck?["exit"]?["asn"]?.GetValue<string>(); // 前置节点自己的出口 ASN
        bool frontOk = frontState == "passed"; // 前置节点合格
        JsonArray merged = items is null ? [] : (JsonArray)items.DeepClone(); // 合并后的检测项
        merged.Add(PlanItem(NodeCheckPlan.ChainFrontId, "前置节点可用", frontOk ? "ok" : "fail",
            frontOk ? $"前置节点「{frontName}」已通过完整检测" : $"前置节点「{frontName}」{(frontState == "failed" ? "没通过完整检测：" + frontCheck?["reason"]?.GetValue<string>() : "还没通过检测")}"));
        string? exitProblem = null; // 出口问题
        if (exit is not null && frontOk && frontIp is not null)
        {
            exitProblem = exit.Ip == frontIp ? $"出口 {exit.Ip} 就是前置节点的 IP，链式没生效，出去的不是住宅"
                : exit.Asn is not null && exit.Asn == frontAsn ? $"出口 {exit.Ip} 和前置节点同一 ASN（{exit.Asn}），不像住宅 IP" : null;
            merged.Add(PlanItem(NodeCheckPlan.ChainExitId, "出口是住宅而不是前置节点", exitProblem is null ? "ok" : "fail",
                exitProblem ?? $"出口 {exit.Ip}（{exit.Asn}）和前置节点出口 {frontIp}（{frontAsn}）不同"));
        }

        if (!frontOk)
        {
            return (merged, false, "node-down", $"前置节点「{frontName}」不可用，链式住宅不合格");
        }

        if (exitProblem is not null)
        {
            return (merged, false, "exit-ip", exitProblem);
        }

        bool aborted = claudePassed is null && items is not { Count: > 0 } && (kind is null || !NodeFaultKinds.Contains(kind)); // 本机环境打断，没测到
        return aborted ? (items, claudePassed, kind, why) : (merged, claudePassed, kind, why);
    }

    /// <summary>一条检测项（和 Claude 检测页的项同一结构：id、title、state、evidence）。</summary>
    /// <param name="id">项 id。</param>
    /// <param name="title">项名。</param>
    /// <param name="state">ok 或 fail。</param>
    /// <param name="evidence">依据。</param>
    /// <returns>检测项。</returns>
    private static JsonObject PlanItem(string id, string title, string state, string evidence) =>
        new() { ["id"] = id, ["title"] = title, ["state"] = state, ["evidence"] = evidence };

    internal JsonObject ChangeSettings(JsonObject changes)
    {
        lock (sync)
        {
            if (changes["defaultExitPolicy"]?.GetValue<string>() is not { } mode || mode == Settings.ExitPolicy)
                return Settings.Set(changes);
            if (nodeQueue.Count > 0 || nodeActive.Count > 0 || sessions.Values.Any(s => s.Probe))
                throw new InvalidOperationException("正在检测，请等本轮结束后再切换出口模式。");
            if (sessions.Values.Any(s => !s.LineOnly && s.State != GuardState.Locked))
                throw new InvalidOperationException("请先关闭打开的浏览器，再切换所有账号的出口模式。");
            JsonObject saved = Settings.Set(changes);
            foreach (Session session in sessions.Values.ToArray())
            {
                if (session.LineOnly && !session.NeedsAck) CloseSessionLocked(session, "出口模式已切换，重新连接线路");
                else
                {
                    session.Config["exitPolicy"] = mode;
                    session.CandidateExit = null;
                }
            }
            ChangeFeed.Bump();
            return saved;
        }
    }

    /// <summary>账号只能选合格的固定节点（建账号、换节点时 Guard 复核，界面过滤之外再挡一道）。</summary>
    /// <param name="nodeId">要选的节点 id；空 = 没选，不检查。</param>
    public void RequireQualifiedNode(string? nodeId)
    {
        if (string.IsNullOrEmpty(nodeId))
        {
            return;
        }

        JsonObject node = Lines.List()["nodes"]!.AsArray().OfType<JsonObject>()
            .FirstOrDefault(n => n["id"]?.GetValue<string>() == nodeId) ?? throw new InvalidDataException("没有这个节点：可能刚刷新过订阅，重新选一次"); // 节点
        if (!IsQualifiedNode(node))
        {
            throw new InvalidDataException("这个节点还没通过完整检测（基础检测 + Claude 检测页全部项目），不能给账号用：先在「订阅与节点」里检测");
        }
    }

    /// <summary>节点合不合格（纯函数）：固定节点，并且最近一次完整检测是 passed。</summary>
    /// <param name="node">lines.list 里的节点。</param>
    /// <returns>是否合格。</returns>
    internal static bool IsQualifiedNode(JsonObject node) =>
        !NodeKinds.IsPolicy(node["type"]?.GetValue<string>(), node["name"]?.GetValue<string>())
        && node["check"]?["state"]?.GetValue<string>() == "passed";

    /// <summary>环境停用和服务退出都要撤销排队与重试；已进入回调的定时器拿到锁后也只能看到空队列。</summary>
    /// <param name="why">中断原因。</param>
    private void StopNodeQueueLocked(string why)
    {
        if (nodeQueue.Count > 0 || nodeActive.Count > 0) nodeAborted = why;
        nodeQueue.Clear();
        nodeRetry?.Dispose();
        nodeRetry = null;
    }

    /// <summary>重试只唤醒一次，不占用检测槽位；取消本轮时由 StopEnvironmentLocked 一并释放。</summary>
    /// <param name="delayMs">距离下次调度的毫秒数。</param>
    private void WakeNodeQueueLocked(int delayMs)
    {
        nodeRetry ??= new Timer(_ =>
        {
            lock (sync)
            {
                PumpNodeChecksLocked();
            }
        });
        nodeRetry.Change(delayMs, Timeout.Infinite);
    }

    /// <summary>按队列开检测会话，直到并发上限或槽位用完（调用方持有 sync）。</summary>
    private void PumpNodeChecksLocked()
    {
        if (nodeQueue.Count == 0)
        {
            return;
        }

        try
        {
            RequireOpenable(nodeDiagnostic: true);
        }
        catch (InvalidOperationException error)
        {
            nodeAborted = error.Message; // 本机环境不行了：剩下的不测，保持“未检测”
            Log.Write($"节点完整检测中断（剩 {nodeQueue.Count} 个没测）：{error.Message}");
            nodeQueue.Clear();
            return;
        }

        while (nodeActive.Count < nodeCheckParallel && nodeQueue.Count > 0)
        {
            long now = Environment.TickCount64;
            int next = nodeQueue.FindIndex(q => q.ReadyAt <= now && !FrontPendingLocked(q.NodeId));
            if (next < 0)
            {
                // 等前置的由前置完成时唤醒；重试冷却中的只在最早到期时唤醒。
                long due = nodeQueue.Where(q => q.ReadyAt > now).Select(q => q.ReadyAt).DefaultIfEmpty().Min();
                if (due > now) WakeNodeQueueLocked((int)(due - now));
                return;
            }

            (string nodeId, string name, string version, int attempt, _) = nodeQueue[next];
            string id = $"nodecheck-{RandomToken(10)}"; // 检测会话 id（不是账号）
            JsonObject config = new()
            {
                ["id"] = id,
                ["name"] = $"节点检测：{name}",
                ["nodeId"] = nodeId,
                ["nodeVersion"] = version,
                ["exitPolicy"] = Settings.ExitPolicy,
                ["attempt"] = attempt,
            }; // 临时配置（只在内存里）
            try
            {
                StartSessionLocked(id, config, null, 0, lineOnly: true, probe: true, nodeCheck: true);
            }
            catch (InvalidOperationException error)
            {
                nodeWaiting = error.Message;
                Log.Write($"节点检测暂时开不了（{error.Message}），{NodeCheckRetryMs / 1000} 秒后再试");
                WakeNodeQueueLocked(NodeCheckRetryMs);
                return;
            }

            nodeWaiting = null;
            nodeQueue.RemoveAt(next);
            nodeActive[id] = name;
            nodeActiveNodes[id] = nodeId;
            SetNodeCheckSafe(nodeId, new JsonObject { ["state"] = "running", ["at"] = DateTime.Now.ToString("O"), ["attempt"] = attempt }, version);
        }
    }

    /// <summary>这个节点的前置节点还排着队或正在测（调用方持有 sync）：是就先不开它的检测。</summary>
    /// <param name="nodeId">节点 id。</param>
    /// <returns>前置节点还没测完返回 true；不是链式返回 false。</returns>
    private bool FrontPendingLocked(string nodeId) =>
        Lines.ChainFront(nodeId) is { } front && (nodeQueue.Any(q => q.NodeId == front.Id) || nodeActiveNodes.ContainsValue(front.Id));

    /// <summary>记下检测会话的结论（调用方持有 sync；每个会话只记一次）。</summary>
    /// <param name="session">检测会话。</param>
    /// <param name="kind">停下的原因代号。</param>
    /// <param name="why">结论说明。</param>
    private void RecordNodeCheckLocked(Session session, string? kind, string why)
    {
        if (!session.NodeCheck || session.UpdateLine || session.NodeRecorded)
        {
            return; // 更新线路只借隔离方式，不产生节点检测结论
        }

        session.NodeRecorded = true;
        bool? claudePassed = session.ClaudePassed; // Claude 检测页结论
        JsonArray? items = session.ClaudeItems; // 检测页各项
        string? recordKind = kind; // 原因代号
        string recordWhy = why; // 结论说明
        if (Lines.ChainFront(session.Config["nodeId"]!.GetValue<string>()) is { } front)
        {
            // 链式住宅：和普通节点同一条流水线测完之后，再并入前置链路这两项（前置节点可用、出口不是前置节点的 IP）
            (items, claudePassed, recordKind, recordWhy) = ApplyChain(items, claudePassed, kind, why, front.Name, front.Check, session.Exit);
        }

        ExitInfo? verified = session.Exit is { } endpoint ? endpoint with { Timezone = session.BrowserZoneIp == endpoint.Ip ? session.BrowserZone : null } : null;
        JsonObject record = NodeCheckRecord(claudePassed, items, recordKind, recordWhy, verified, session.ClaudeScore); // 结论
        if (session.Config["exitPolicy"]?.GetValue<string>() == "fixed-ip")
        {
            if (record["state"]!.GetValue<string>() == "passed")
            {
                record["stableIp"] = true;
                record["reason"] = "三个独立请求的出口 IP 一致，Claude 检测通过；运行中持续核对";
            }
            else if (recordKind is "exit-ip" or "exit-changed") record["unstable"] = true;
        }
        record["steps"] = StepsJson(session);
        int attempt = session.Config["attempt"]?.GetValue<int>() ?? 1; // 第几次测
        string nodeId = session.Config["nodeId"]!.GetValue<string>(); // 节点
        if (nodeAborted is null && record["state"]!.GetValue<string>() != "passed" && attempt < NodeCheckAttempts && Transient(recordKind, claudePassed))
        {
            // 短暂故障时不要在同一波错误里耗尽三次机会。其他节点可继续测，前置依赖仍然有效。
            int delay = attempt == 1 ? 1500 : 4500;
            nodeQueue.Insert(0, (nodeId, session.Config["name"]!.GetValue<string>()["节点检测：".Length..],
                session.Config["nodeVersion"]?.GetValue<string>() ?? "", attempt + 1, Environment.TickCount64 + delay));
            Log.Write($"节点检测 {session.Config["name"]}：第 {attempt} 次没测成（{recordWhy}），{delay} ms 后重测");
            return;
        }

        if (attempt > 1)
        {
            record["attempts"] = attempt;
        }

        SetNodeCheckSafe(nodeId, record, session.Config["nodeVersion"]?.GetValue<string>());
        nodeDone++;
        if (record["state"]!.GetValue<string>() == "passed")
        {
            nodePassed++;
        }

        Log.Write($"节点检测 {session.Config["name"]}：{record["state"]}（{record["reason"]}）");
    }

    /// <summary>正在测的节点各自的进度（调用方持有 sync）：节点 id → { attempt, steps[] }，界面逐个节点显示“第几步、在做什么”。</summary>
    /// <returns>进度表。</returns>
    private JsonObject LiveNodeSteps()
    {
        JsonObject live = []; // 进度表
        foreach ((string sessionId, string nodeId) in nodeActiveNodes)
        {
            if (sessions.GetValueOrDefault(sessionId) is { } session)
            {
                live[nodeId] = new JsonObject
                {
                    ["attempt"] = session.Config["attempt"]?.GetValue<int>() ?? 1,
                    ["steps"] = StepsJson(session),
                };
            }
        }

        return live;
    }

    /// <summary>一次节点检测最多测几次（一时的网络问题会重测）。</summary>
    internal const int NodeCheckAttempts = 3;

    /// <summary>这次没过是不是一时的网络问题（值得重测）：线路握手 / 超时 / 节点一时查不到出口 / 检测页没读全。出口不稳定是固定模式的明确失败，不能靠重试碰巧通过。
    /// 检测页明确判了不通过（分数低、地区受限、泄露等）不重测。</summary>
    /// <param name="kind">原因代号。</param>
    /// <param name="claudePassed">检测页结论。</param>
    /// <returns>是否重测。</returns>
    internal static bool Transient(string? kind, bool? claudePassed) =>
        kind is "verify" or "node-down" or "process" || kind == "claude-check" && claudePassed is null;

    /// <summary>基础检测各步骤（规则、网卡、线路、出口、Claude）的状态和说明，节点结论里一起记下，界面逐项显示。</summary>
    /// <param name="session">会话。</param>
    /// <returns>步骤数组。</returns>
    private static JsonArray StepsJson(Session session) =>
        new(StepIds.Select(id => session.Steps.GetValueOrDefault(id)?.DeepClone()
            ?? new JsonObject { ["id"] = id, ["state"] = "pending", ["detail"] = null }).ToArray());

    /// <summary>检测会话关掉之后（调用方持有 sync）：等浏览器收尾、删掉临时目录、腾出位置测下一个。</summary>
    /// <param name="session">检测会话。</param>
    private void AfterNodeCheckClosedLocked(Session session)
    {
        nodeActive.Remove(session.Id);
        nodeActiveNodes.Remove(session.Id);
        nodeCleaning.Add(session.Id);
        _ = Task.Run(async () =>
        {
            Task closing; // 浏览器收尾任务
            lock (sync)
            {
                closing = closingTasks.GetValueOrDefault(session.Id) ?? Task.CompletedTask;
            }

            try
            {
                await closing.ConfigureAwait(false); // 不占着线程池工作线程等另一个任务
            }
            catch (Exception error)
            {
                Log.Write($"临时浏览器收尾异常：{Log.Redact(error.Message)}");
            }
            lock (sync)
            {
                closingTasks.Remove(session.Id);
                PumpNodeChecksLocked(); // 先放下一个开测：删目录可能要等句柄释放，不能拖住队列
            }

            await DeleteDirRetryAsync(SessionDir(session)).ConfigureAwait(false); // 每个检测会话的目录各不相同，和新开的会话互不干扰
            lock (sync)
            {
                nodeCleaning.Remove(session.Id);
            }
        });
    }

    /// <summary>写检测结果；节点被刷新订阅删掉或写盘出错只记日志，不影响检测流程。</summary>
    /// <param name="nodeId">节点 id。</param>
    /// <param name="check">检测记录。</param>
    /// <param name="version">检测开始时的节点版本号；节点刷新过（版本不符）结果作废。</param>
    private void SetNodeCheckSafe(string nodeId, JsonObject check, string? version)
    {
        try
        {
            Lines.SetCheck(nodeId, check, version);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Log.Write($"写节点检测结果失败：{Log.Redact(error.Message)}");
        }
    }

    /// <summary>会话的数据目录：账号用账号目录；节点检测用 nodecheck 下的临时目录（测完删）。</summary>
    /// <param name="session">会话。</param>
    /// <returns>目录。</returns>
    private string SessionDir(Session session) =>
        session.UpdateLine ? Path.Combine(UpdateLineRoot, session.Id)
        : session.NodeCheck ? Path.Combine(NodeCheckRoot, session.Id) : Workspaces.DirectoryOf(session.Id);

    /// <summary>会话事件：节点检测会话不属于账号，不写。</summary>
    /// <param name="session">会话。</param>
    /// <param name="level">级别。</param>
    /// <param name="text">内容。</param>
    private void WsEvent(Session session, string level, string text)
    {
        if (!session.NodeCheck)
        {
            Workspaces.AppendEvent(session.Id, level, text);
            ChangeFeed.Bump();
        }
    }

    /// <summary>出口历史：节点检测会话不属于账号，不写。</summary>
    /// <param name="session">会话。</param>
    /// <param name="exit">出口。</param>
    /// <param name="note">说明。</param>
    private void WsHistory(Session session, ExitInfo exit, string note)
    {
        if (!session.NodeCheck)
        {
            Workspaces.AppendHistory(session.Id, exit, note);
            ChangeFeed.Bump();
        }
    }

    /// <summary>删掉上次没删干净的检测目录（调用方持有 sync，且没有检测在跑）。
    /// 上一轮最后一个会话可能还在收尾（浏览器内核正在退出、文件还占着）：它的目录由它自己的收尾删，这里跳过，不去抢。</summary>
    private void DeleteStaleNodeDirs()
    {
        if (!Directory.Exists(NodeCheckRoot))
        {
            return;
        }

        foreach (string dir in Directory.GetDirectories(NodeCheckRoot).Where(d => !nodeCleaning.Contains(Path.GetFileName(d))))
        {
            DeleteDirOnce(dir);
        }
    }

    /// <summary>持锁清理上轮残留时只尝试一次，不在锁内等文件句柄。</summary>
    /// <param name="dir">临时目录。</param>
    private static void DeleteDirOnce(string dir) => DeleteDirRetryAsync(dir, 0).GetAwaiter().GetResult();

    /// <summary>删目录，被占用时按时间重试：浏览器内核、Mihomo 刚退出时，文件句柄可能还被杀毒软件等占着，机器忙时要好几秒。</summary>
    /// <param name="dir">目录。</param>
    /// <param name="patienceMs">最多等多久（毫秒）；0 = 只试一次。</param>
    private static async Task DeleteDirRetryAsync(string dir, int patienceMs = 30_000)
    {
        long deadline = Environment.TickCount64 + patienceMs; // 截止时刻
        while (Directory.Exists(dir))
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (Environment.TickCount64 >= deadline)
                {
                    Log.Write($"检测临时目录没删掉（下次检测开始时再删）：{Log.Redact(error.Message)}");
                    return;
                }

                await Task.Delay(500).ConfigureAwait(false);
            }
        }
    }
}

/// <summary>
/// 节点完整检测的检测计划：住宅 IP 和普通节点走同一条流水线（临时 Mihomo + 隐藏浏览器），所以计划 = 普通节点全部项目；
/// 链式住宅在此之上多两项前置链路。计划只描述有哪些项，不做检测。
/// </summary>
internal static class NodeCheckPlan
{
    /// <summary>前置节点可用项 id。</summary>
    public const string ChainFrontId = "chain-front";

    /// <summary>出口不是前置节点项 id。</summary>
    public const string ChainExitId = "chain-exit";

    /// <summary>普通节点的流水线步骤：规则、网卡、线路、出口、Claude 检测页（各项见 ClaudeCheck）。</summary>
    public static readonly IReadOnlyList<string> Common = ["rules", "nic", "line", "exit", "claude"];

    /// <summary>某个节点的检测计划。</summary>
    /// <param name="chained">是不是链式住宅。</param>
    /// <returns>项 id 列表。</returns>
    public static IReadOnlyList<string> For(bool chained) => chained ? [.. Common, ChainFrontId, ChainExitId] : Common;

    /// <summary>从线路库里的节点记录得到检测计划（住宅直连、普通节点 = 普通计划；链式住宅 = 加前置项）。</summary>
    /// <param name="node">节点记录（含 mode、chain）。</param>
    /// <returns>项 id 列表。</returns>
    public static IReadOnlyList<string> For(JsonObject node) => For(node["tag"] is not null && node["chain"]?.GetValue<string>() is { Length: > 0 });
}
