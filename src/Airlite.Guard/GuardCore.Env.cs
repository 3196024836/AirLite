// GuardCore.Env.cs — 全局环境闸门：启动自动检测；环境一变（网络、睡眠唤醒）立刻锁死全部会话并防抖后自动重检；
// 重检用退避（5s 起翻倍，60s 封顶），由网络事件和一个单次定时器驱动，不轮询。没通过时 Guard 拒绝打开任何工作区、拒绝开反代。

using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json.Nodes;

namespace Airlite.Guard;

internal sealed partial class GuardCore
{
    private readonly EnvGate env = new(); // 环境闸门（受 sync 保护）
    private readonly object envRun = new(); // 同一时刻只跑一轮检测
    private JsonArray envItems = []; // 最近一轮检测项（受 sync 保护）
    private Timer? envTimer; // 自动重检定时器（单次）
    private long envDueTicks; // 下次自动重检的时刻；0 = 没排

    /// <summary>反代实际可用性。仅持有反代锁的一方可以再取 sync，反过来不行。</summary>
    public bool RelayAllowed
    {
        get
        {
            lock (sync)
            {
                return env.Passed && alertReason is null && (watch is null || watch.LastReport?.Intact == true);
            }
        }
    }

    /// <summary>切换环境防护。手动关闭先撤销放行，重新打开只在新检测通过后才允许反代运行。</summary>
    /// <param name="enabled">是否开启。</param>
    /// <returns>环境快照。</returns>
    public JsonObject SetProtection(bool enabled)
    {
        try
        {
            lock (sync)
            {
                if (!enabled || !env.Enabled)
                {
                    if (enabled && !Lines.List()["nodes"]!.AsArray().OfType<JsonObject>().Any(IsQualifiedNode))
                    {
                        throw new InvalidOperationException("请先导入订阅，等至少一个节点检测通过再开启环境防护");
                    }

                    if (!enabled)
                    {
                        env.SetEnabled(false);
                        env.Invalidate(env.Reason, DateTime.Now);
                        ScheduleRecheck(null);
                        StopEnvironmentLocked("user", env.Reason);
                    }

                    // 只记用户意图，实际放行仍看本轮检测。重复开启不能覆盖用户单独关掉的反代。
                    Settings.Set(new JsonObject { ["protectionEnabled"] = enabled, ["relayEnabled"] = enabled && Relay.Configured });
                    env.SetEnabled(enabled);
                    version++;
                    ChangeFeed.Bump();
                }
            }
        }
        finally
        {
            if (!enabled)
            {
                Relay.SyncNow(); // 不持 sync，关停完成才给控制台回执
            }
        }

        return enabled ? RunChecks() : new JsonObject { ["env"] = EnvironmentJson() };
    }

    /// <summary>撤销排队任务，关闭所有在途会话；浏览器收尾回调不能再拉起下一批。</summary>
    /// <param name="kind">关闭代号。</param>
    /// <param name="why">停机原因。</param>
    private void StopEnvironmentLocked(string kind, string why)
    {
        if (nodeQueue.Count > 0 || nodeActive.Count > 0)
        {
            nodeAborted = why;
            nodeQueue.Clear();
            nodeRetry?.Dispose();
            nodeRetry = null;
        }

        LockAll(LockClass.Environment, kind, why);
    }

    /// <summary>拒绝在环境未通过时打开工作区或反代。调用方持有 sync。</summary>
    private void RequireEnvironmentLocked()
    {
        if (!env.Passed)
        {
            throw new InvalidOperationException(env.State == "checking" ? "环境检测还没完成，稍等再试" : $"环境检测没通过：{env.Reason}");
        }
    }

    /// <summary>一键全面检测，同时更新环境闸门：阻断项全过才放开；从通过变成不通过时立刻锁死全部会话。</summary>
    /// <returns>{ items, env }。</returns>
    public JsonObject RunChecks()
    {
        lock (envRun)
        {
            long started; // 本轮开始时的环境版本
            lock (sync)
            {
                started = env.Begin();
            }

            JsonArray items; // 检测项
            try
            {
                items = CollectChecks();
            }
            catch (Exception error)
            {
                items = [new JsonObject
                {
                    ["name"] = "本机环境检测", ["blocking"] = true, ["ok"] = false, ["detail"] = Log.Redact(error.Message),
                }];
            }
            JsonObject? bad = items.OfType<JsonObject>()
                .FirstOrDefault(i => i["blocking"]?.GetValue<bool>() == true && i["ok"]?.GetValue<bool>() != true); // 第一个没过的阻断项
            string why = bad is null ? "" : $"{bad["name"]}：{bad["detail"]}"; // 原因
            int? recheck; // 多久后重检
            bool passed; // 本轮裁决
            lock (sync)
            {
                bool wasPassed = env.Passed; // 之前通过
                (bool lockNow, recheck) = env.Report(started, bad is null, why, DateTime.Now);
                envItems = (JsonArray)items.DeepClone();
                version++;
                ChangeFeed.Bump();
                passed = env.Passed;
                ScheduleRecheck(recheck);
                if (lockNow)
                {
                    StopEnvironmentLocked("env", $"环境检测没通过：{why}");
                }

                if (wasPassed != env.Passed)
                {
                    Log.Write(env.Passed ? "环境检测通过：已解锁" : $"环境检测没通过，已锁死：{env.Reason}");
                }
            }

            if (!passed)
            {
                Relay.SyncNow();
            }
            else
            {
                SyncRelayLines("环境检测通过"); // 反代自动恢复：该开的专属线路开起来（幂等）
            }

            return new JsonObject { ["items"] = items, ["env"] = EnvironmentJson() };
        }
    }

    /// <summary>测试用（test.envFault，只在开发/测试模式开放）：打开后环境检测多一个不通过的阻断项，模拟“重检一直不通过”。</summary>
    /// <param name="on">打开还是关闭。</param>
    public void SetEnvFault(bool on)
    {
        lock (sync)
        {
            envFault = on;
        }

        Log.Write($"测试：环境故障{(on ? "打开" : "关闭")}");
    }

    /// <summary>环境变了：闸门立刻不通过，锁死全部会话，防抖后自动重检。</summary>
    /// <param name="kind">原因代号。</param>
    /// <param name="why">原因。</param>
    private void InvalidateEnvironment(string kind, string why)
    {
        int recheck; // 多久后重检
        lock (sync)
        {
            (bool active, recheck) = env.Invalidate(why, DateTime.Now);
            if (!env.Enabled && !active)
            {
                return;
            }

            version++;
            ChangeFeed.Bump();
            ScheduleRecheck(recheck);
            StopEnvironmentLocked(kind, why);
        }

        Relay.SyncNow();
        Log.Write($"环境变化，已阻断：{why}");
    }

    /// <summary>排下一次自动重检（已有更早的就保留更早的）。</summary>
    /// <param name="ms">多久后；null = 不用重检。</param>
    private void ScheduleRecheck(int? ms)
    {
        lock (sync)
        {
            if (!env.Enabled || ms is null || envTimer is null)
            {
                envDueTicks = 0;
                envTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                return;
            }

            long due = Environment.TickCount64 + ms.Value; // 目标时刻
            if (envDueTicks != 0 && envDueTicks <= due && envDueTicks > Environment.TickCount64)
            {
                return;
            }

            envDueTicks = due;
            envTimer.Change(ms.Value, Timeout.Infinite);
        }
    }

    /// <summary>定时器到点：自动重检（出错只记日志，下一轮照样排）。</summary>
    private void OnRecheckTimer()
    {
        lock (sync)
        {
            envDueTicks = 0;
        }

        try
        {
            RunChecks();
        }
        catch (Exception error)
        {
            Log.Write($"自动重检出错：{Log.Redact(error.Message)}");
            ScheduleRecheck(EnvGate.MaxBackoffMs);
        }
    }

    /// <summary>环境闸门的状态 JSON。</summary>
    /// <returns>{ state, reason, at, failures, nextCheckInMs, items }。</returns>
    private JsonObject EnvironmentJson()
    {
        lock (sync)
        {
            return new JsonObject
            {
                ["enabled"] = env.Enabled,
                ["state"] = env.State,
                ["reason"] = env.Reason,
                ["at"] = env.At.ToString("O"),
                ["failures"] = env.Failures,
                ["nextCheckInMs"] = envDueTicks == 0 ? null : Math.Max(0, envDueTicks - Environment.TickCount64),
                ["items"] = envItems.DeepClone(),
            };
        }
    }

    /// <summary>本机有没有能上网的物理链路：至少一块已连接的非回环网卡带 IPv4 网关。</summary>
    /// <returns>(是否有, 说明)。</returns>
    private static (bool Ok, string Detail) Uplink()
    {
        try
        {
            List<string> names = NetPath.EachNic<string>(NetPath.AllInterfaces(), n =>
                    n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                    && n.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork) ? n.Name : null)
                .ToList(); // 有网关的网卡（逐块读，哪块读不出只跳过那块）
            return names.Count > 0 ? (true, $"已连接：{string.Join("、", names)}") : (false, "没有已连接且带网关的网卡");
        }
        catch (InvalidOperationException error)
        {
            return (false, error.Message);
        }
    }
}
