// GuardCore.Accounts.cs — 账号启用开关（v0.5）：手动开关、出事自动停用、环境符合时自动开启。
using System.Text.Json.Nodes;

namespace Airlite.Guard;

/// <summary>
/// 账号启用开关（Guard 唯一裁决）。
/// 开着 = 这个账号的专属线路可以开、反代可以用它的额度；关着 = 线路收掉，它的全部联网（浏览器、反代通道）停止。
/// 打开前提：① 登录了 Claude（绑了授权）② 授权反代（账号自己开了反代）③ 选了节点、确认过出口、没有待确认的安全事件
/// ④ 网络和 Claude 检测全部项目通过。运行中账号自己的任何一项出问题（出口变了、节点断了、Claude 检测没过）立即自动停用；
/// 本机环境类问题（断网、规则、睡眠）不算账号的问题：由本机防护统一锁住，恢复后照原样重开。
/// 设置「环境符合要求时自动开启账号」（autoEnableAccounts，默认开）：没被手动关掉的账号定期重新检测，全过就自动开。
/// </summary>
internal sealed partial class GuardCore
{
    /// <summary>自动开启的检测间隔起点（毫秒）；没通过就翻倍。</summary>
    internal const int AutoEnableMinMs = 60_000;

    /// <summary>自动开启的检测间隔上限（毫秒）。</summary>
    internal const int AutoEnableMaxMs = 15 * 60_000;

    /// <summary>
    /// 开着的账号多久做一次完整 Claude 检测（分钟）。理由：出口 IP 变化由 2 秒一次的出口探测管，这里管的是
    /// IP 不变但纯净度、DNS、WebRTC、地区、claude.ai 可达性变差——这些在机场侧一般按小时级变化；
    /// 每次重检会让这条线路停十几秒，太勤会打断正在跑的反代请求。所以取 60 分钟。
    /// </summary>
    internal const int ClaudeRecheckMinutes = 60;

    /// <summary>
    /// Claude 检测通过记录的有效期（分钟）：留一次重检失败（槽位满、无法判定）后再试的余量；过期还没重新通过，
    /// 只开线路不再沿用它（线路锁住、账号自动停用），要重新检测通过才开。
    /// </summary>
    internal const int ClaudePassTtlMinutes = 120;

    /// <summary>算账号自己问题的锁定原因代号：这些出事要自动停用账号；其余（环境、用户、控制台、关闭）不算账号的问题。</summary>
    private static readonly HashSet<string> AccountKinds = ["claude-check", "exit-ip", "exit-changed", "path", "node-down", "process"];

    /// <summary>每个账号下次可以自动检测的时刻（TickCount64），受 sync 保护。</summary>
    private readonly Dictionary<string, long> autoNext = [];

    /// <summary>每个账号当前的自动检测间隔（毫秒），受 sync 保护。</summary>
    private readonly Dictionary<string, int> autoBackoff = [];

    /// <summary>自动开启定时器。</summary>
    private Timer? autoTimer;

    /// <summary>这个锁定原因是不是账号自己的问题（要自动停用账号）。</summary>
    /// <param name="kind">原因代号。</param>
    /// <returns>是否账号自己的问题。</returns>
    internal static bool IsAccountProblem(string? kind) => kind is not null && AccountKinds.Contains(kind);

    /// <summary>
    /// 出事后要不要自动停用账号。账号自己的问题才停；但只开线路（反代用）的会话因为出口 IP 漂移（运行中发现是 exit-ip，
    /// 漂移后自动重开时在出口核对一步撞上绑定是 exit-changed——同一件事）、
    /// 或沿用的 Claude 通过记录和当前出口 IP 对不上（claude-check 且 IP 不符）而停时，不停用账号：
    /// 线路重开必然走到 Claude 这一步、IP 不符就锁住，等人用浏览器重新检测（v12 第 3 条，docs/09 只开线路模式）。
    /// 停用会把它交给“自动开启”在新 IP 上后台重测放行，等于绕过了这把锁；出口复原后也开不回来。
    /// </summary>
    /// <param name="kind">原因代号。</param>
    /// <param name="relayLine">是不是只开线路、给反代用的会话（不含只检测会话）。</param>
    /// <param name="claudeIpMismatch">锁在 Claude 这一步是因为出口 IP 和通过记录不同（不是过期、不是没通过）。</param>
    /// <returns>是否自动停用。</returns>
    internal static bool AutoDisables(string? kind, bool relayLine, bool claudeIpMismatch) =>
        IsAccountProblem(kind) && !(relayLine && (kind is "exit-ip" or "exit-changed" || (kind == "claude-check" && claudeIpMismatch)));

    /// <summary>账号是不是开着。</summary>
    /// <param name="config">工作区配置。</param>
    /// <returns>是否启用。</returns>
    internal static bool IsEnabled(JsonObject config) => config["enabled"]?.GetValue<bool>() == true;

    /// <summary>是不是被手动关掉的（自动开启不碰它）。</summary>
    /// <param name="config">工作区配置。</param>
    /// <returns>是否手动关掉。</returns>
    internal static bool IsManualOff(JsonObject config) =>
        config["enabled"]?.GetValue<bool>() == false && config["enabledBy"]?.GetValue<string>() == "user";

    /// <summary>打开账号的静态前提（不含网络检测）：返回第一个没满足的原因，全满足返回 null。</summary>
    /// <param name="config">工作区配置。</param>
    /// <param name="bound">绑了 Claude 授权的工作区。</param>
    /// <param name="needsAck">有没有待确认的安全事件。</param>
    /// <returns>原因或 null。</returns>
    internal static string? EnableBlocker(JsonObject config, IReadOnlySet<string> bound, bool needsAck)
    {
        string id = config["id"]!.GetValue<string>(); // 工作区 id
        if (config["status"]?.GetValue<string>() == "discarded")
        {
            return "账号已放弃";
        }

        if (!bound.Contains(id))
        {
            return "第 ① 步还没做：先关联反代账号（与网页登录状态无关）";
        }

        if (config["relay"]?["enabled"]?.GetValue<bool>() != true)
        {
            return "第 ② 步还没做：先授权反代";
        }

        if (config["nodeId"]?.GetValue<string>() is not { Length: > 0 })
        {
            return "还没选节点";
        }

        if (config["expectedExit"] is not JsonObject)
        {
            return "还没确认出口：在账号详情做一次检测，通过后自动记住出口";
        }

        return needsAck ? "有待确认的安全事件：先在账号详情确认" : null;
    }

    /// <summary>手动开关账号（workspace.enable）。开：前提全满足；网络检测还没过就先测，过了自动打开。关：立即停掉它的全部联网。</summary>
    /// <param name="id">工作区 id。</param>
    /// <param name="on">开还是关。</param>
    /// <returns>{ enabled, pending, detail }。</returns>
    public JsonObject SetAccountEnabled(string id, bool on)
    {
        HashSet<string> bound = Relay.BoundWorkspaces(); // 锁顺序 gate → sync：先取
        JsonObject result; // 结果
        lock (sync)
        {
            JsonObject config = Workspaces.Get(id); // 工作区
            if (!on)
            {
                Workspaces.SetEnabled(id, false, "user", "你手动停用了这个账号");
                if (sessions.TryGetValue(id, out Session? running))
                {
                    KillLocked(running, LockClass.Environment, "user", "你手动停用了这个账号");
                }

                result = new JsonObject { ["enabled"] = false, ["pending"] = false, ["detail"] = "已停用：它的浏览器、线路和反代通道都停了" };
            }
            else
            {
                bool needsAck = lastStops.GetValueOrDefault(id)?["needsAck"]?.GetValue<bool>() == true; // 待确认
                string? why = EnableBlocker(config, bound, needsAck); // 静态前提
                if (why is not null)
                {
                    throw new InvalidOperationException($"还不能启用：{why}");
                }

                RequireOpenable();
                if (config["claudePassed"] is JsonObject)
                {
                    Workspaces.SetEnabled(id, true, "user", null);
                    ResetAutoLocked(id);
                    result = new JsonObject { ["enabled"] = true, ["pending"] = false, ["detail"] = "已启用" };
                }
                else
                {
                    result = StartEnableProbeLocked(id, config, byUser: true)
                        ? new JsonObject { ["enabled"] = false, ["pending"] = true, ["detail"] = "正在检测网络和 Claude 检测全部项目，通过后自动启用" }
                        : throw new InvalidOperationException("还不能启用：这个账号正在使用中，先关掉它的浏览器");
                }
            }
        }

        SyncRelayLines(on ? "启用账号" : "停用账号");
        return result;
    }

    /// <summary>出事自动停用（调用方持有 sync）：账号开着、并且是账号自己的问题才停；停用后线路不会自动重开。</summary>
    /// <param name="session">出事的会话。</param>
    /// <param name="kind">原因代号。</param>
    /// <param name="why">原因。</param>
    private void AutoDisableLocked(Session session, string kind, string why)
    {
        if (session.Raw || !AutoDisables(kind, session.LineOnly && !session.Probe, session.ClaudeIpMismatch)
            || TryGetWorkspace(session.Id) is not { } config || !IsEnabled(config))
        {
            return;
        }

        session.Config = Workspaces.SetEnabled(session.Id, false, "auto", why);
        Log.Write($"自动停用账号 {session.Id}：{why}");
    }

    /// <summary>开一个“检测通过就启用”的只检测会话（调用方持有 sync）。</summary>
    /// <param name="id">工作区 id。</param>
    /// <param name="config">配置。</param>
    /// <param name="byUser">是不是用户点的开关（不受自动开启设置影响）。</param>
    /// <returns>是否开起来了（账号正在用时不开）。</returns>
    private bool StartEnableProbeLocked(string id, JsonObject config, bool byUser)
    {
        if (sessions.ContainsKey(id) || import?.Workspace == id)
        {
            return false;
        }

        Session probe = StartSessionLocked(id, config, null, 0, lineOnly: true, probe: true); // 只检测会话
        probe.EnableOnPass = byUser ? "user" : "auto";
        return true;
    }

    /// <summary>检测会话判完（调用方持有 sync，记录已写）：通过且是为启用而测的就启用；没通过而账号开着就停用。</summary>
    /// <param name="session">只检测会话。</param>
    /// <param name="why">结论。</param>
    private void ApplyProbeVerdictLocked(Session session, string why)
    {
        if (TryGetWorkspace(session.Id) is not { } config)
        {
            return;
        }

        bool passed = config["claudePassed"] is JsonObject && config["claudeLast"]?["passed"]?.GetValue<bool>() == true; // 这次通过
        bool failed = config["claudeLast"]?["passed"]?.GetValue<bool>() == false || IsAccountProblem(session.Kind); // 明确是账号自己没过（本机环境类不算）
        if (passed && session.EnableOnPass is { } by && (by == "user" || !IsManualOff(config)))
        {
            bool allowed = by == "user" || Settings.Get()["autoEnableAccounts"]?.GetValue<bool>() != false; // 自动开启开着
            if (allowed && !IsEnabled(config))
            {
                Workspaces.SetEnabled(session.Id, true, by, null);
                ResetAutoLocked(session.Id);
                Log.Write($"{(by == "user" ? "检测通过，按你的操作" : "环境符合要求，自动")}启用账号 {session.Id}");
            }
        }
        else if (!passed)
        {
            if (IsEnabled(config) && failed)
            {
                Workspaces.SetEnabled(session.Id, false, "auto", why);
                Log.Write($"Claude 检测没通过，自动停用账号 {session.Id}：{why}");
            }

            int wait = autoBackoff.GetValueOrDefault(session.Id, AutoEnableMinMs); // 这次的间隔
            autoNext[session.Id] = Environment.TickCount64 + wait;
            autoBackoff[session.Id] = Math.Min(wait * 2, AutoEnableMaxMs);
        }
    }

    /// <summary>检测通过后间隔回到起点（调用方持有 sync）。</summary>
    /// <param name="id">工作区 id。</param>
    private void ResetAutoLocked(string id)
    {
        autoNext.Remove(id);
        autoBackoff.Remove(id);
    }

    /// <summary>通过记录已经多少分钟了；没有或读不出时间返回 null。</summary>
    /// <param name="config">工作区配置。</param>
    /// <returns>分钟数或 null。</returns>
    internal static double? PassAgeMinutes(JsonObject config) =>
        config["claudePassed"]?["at"]?.GetValue<string>() is { } at
        && DateTime.TryParse(at, null, System.Globalization.DateTimeStyles.RoundtripKind, out DateTime when)
            ? (DateTime.Now - when.ToLocalTime()).TotalMinutes : null;

    /// <summary>
    /// 开着的账号定期完整重检（调用方持有 sync；不受自动开启设置影响）：通过记录超过 ClaudeRecheckMinutes 的，
    /// 收掉它的只开线路、开只检测会话重测；没通过由 ApplyProbeVerdictLocked 停用账号。开着浏览器的账号等浏览器关了再测。
    /// 超过有效期还测不了（槽位用完等）：直接停用账号，宁可停也不沿用过期结果。
    /// </summary>
    /// <param name="rechecked">开始重检的账号（输出）。</param>
    private void RecheckDueLocked(JsonArray rechecked)
    {
        foreach (JsonObject config in Workspaces.List().Select(w => w!.AsObject()).Where(IsEnabled))
        {
            string id = config["id"]!.GetValue<string>(); // 工作区 id
            double age = PassAgeMinutes(config) ?? double.MaxValue; // 通过记录多久了
            if (age < ClaudeRecheckMinutes)
            {
                continue;
            }

            sessions.TryGetValue(id, out Session? existing);
            if (existing is { Probe: true } or { LineOnly: false } || existing is not null && existing.NeedsAck)
            {
                continue; // 正在测；浏览器开着（进入时做过现场检测，出口探测一直在跑）；或有待确认的安全事件（已经锁着）
            }

            try
            {
                if (existing is not null)
                {
                    CloseSessionLocked(existing, "定期完整重检（测完自动重开线路）");
                }

                StartSessionLocked(id, config, null, 0, lineOnly: true, probe: true);
                rechecked.Add(id);
            }
            catch (InvalidOperationException error)
            {
                if (age >= ClaudePassTtlMinutes)
                {
                    Workspaces.SetEnabled(id, false, "auto", $"Claude 检测结果过期且没能重新检测：{error.Message}");
                }
            }
        }
    }

    /// <summary>
    /// 自动开启一轮（定时器每分钟一次，环境检测通过后、test.autoEnableNow 也会调）：设置开着、本机环境通过时，
    /// 给每个关着、没被手动关掉、前提齐全、到了检测时间的账号开一个只检测会话；通过就自动启用。
    /// </summary>
    /// <param name="ignoreBackoff">忽略间隔（测试用）。</param>
    /// <returns>{ started[], skipped[{ id, why }], rechecked[] }。</returns>
    public JsonObject AutoEnableTick(bool ignoreBackoff = false)
    {
        JsonArray started = []; // 开始检测的
        JsonArray skipped = []; // 跳过的
        JsonArray rechecked = []; // 定期重检的（开着的账号）
        bool autoOn = Settings.Get()["autoEnableAccounts"]?.GetValue<bool>() != false; // 自动开启设置
        HashSet<string> bound = Relay.BoundWorkspaces(); // 锁顺序 gate → sync：先取
        lock (sync)
        {
            if (!env.Passed || alertReason is not null)
            {
                return new JsonObject { ["started"] = started, ["skipped"] = skipped, ["rechecked"] = rechecked, ["envBlocked"] = true };
            }

            RecheckDueLocked(rechecked);
            if (!autoOn)
            {
                return new JsonObject { ["started"] = started, ["skipped"] = skipped, ["rechecked"] = rechecked, ["off"] = true };
            }

            long now = Environment.TickCount64; // 现在
            foreach (JsonObject config in Workspaces.List().Select(w => w!.AsObject()))
            {
                string id = config["id"]!.GetValue<string>(); // 工作区 id
                if (IsEnabled(config) || IsManualOff(config))
                {
                    continue;
                }

                bool needsAck = lastStops.GetValueOrDefault(id)?["needsAck"]?.GetValue<bool>() == true; // 待确认
                string? why = EnableBlocker(config, bound, needsAck)
                    ?? (!ignoreBackoff && now < autoNext.GetValueOrDefault(id) ? "还没到下次检测时间" : null); // 不测的原因
                if (why is null)
                {
                    try
                    {
                        if (StartEnableProbeLocked(id, config, byUser: false))
                        {
                            autoNext[id] = now + autoBackoff.GetValueOrDefault(id, AutoEnableMinMs);
                            started.Add(id);
                            continue;
                        }

                        why = "账号正在使用中";
                    }
                    catch (InvalidOperationException error)
                    {
                        why = error.Message; // 槽位或端口用完
                    }
                }

                skipped.Add(new JsonObject { ["id"] = id, ["why"] = why });
            }
        }

        if (started.Count > 0)
        {
            Log.Write($"自动开启账号：开始检测 {string.Join("、", started.Select(s => s!.GetValue<string>()))}");
        }

        if (rechecked.Count > 0)
        {
            Log.Write($"定期完整重检：{string.Join("、", rechecked.Select(s => s!.GetValue<string>()))}");
        }

        return new JsonObject { ["started"] = started, ["skipped"] = skipped, ["rechecked"] = rechecked };
    }

    /// <summary>启动自动开启定时器（Start 里调）。</summary>
    private void StartAutoEnable()
    {
        autoTimer = new Timer(_ =>
        {
            try
            {
                AutoEnableTick();
            }
            catch (Exception error)
            {
                Log.Write($"自动开启账号出错：{Log.Redact(error.Message)}");
            }
        }, null, AutoEnableMinMs, AutoEnableMinMs);
    }
}
