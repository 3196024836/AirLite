using Airlite.Guard;

namespace Airlite.GuardUnit;

/// <summary>
/// 放行租约属性测试。根因（0.7.0 并发实测）：节点检测收尾时某个系统调用持着 sync 卡了 23 秒，续租的探测线程和看门线程都在等这把锁；
/// 看门线程一拿到锁就按“过期 = 自检失败”熔断了两个正常的账号工作区，还停了反代。
/// 规律：自检本身健康时，Guard 自己持锁多久都不该熔断；自检真的停了（探测线程卡死），仍要在有界时间内熔断。
/// </summary>
internal static class LeaseTests
{
    private const int LeaseMs = 15_000; // 同 GuardCore.LeaseMs
    private const int RenewMs = 2_000; // 同 GuardCore.RenewIntervalMs
    private const int WatchMs = 250; // 同 GuardCore.WatchdogIntervalMs
    private const int Tick = 50; // 模拟步长
    private const int Span = 180_000; // 模拟时长

    /// <summary>跑全部租约测试。</summary>
    /// <param name="check">断言。</param>
    public static void Run(Action<string, bool> check)
    {
        check("租约：没过期 = 活着", LeaseLogic.Judge(1000, 0, 1000) == LeaseVerdict.Alive);
        check("租约：没在等锁时过期 = 熔断", LeaseLogic.Judge(1000, 1100, 1120) == LeaseVerdict.Lapsed);
        check("租约：等锁很短时过期 = 熔断", LeaseLogic.Judge(1000, 900, 1200) == LeaseVerdict.Lapsed);
        check("租约：等锁 23 秒里过期 = 宽限", LeaseLogic.Judge(10_000, 7_000, 30_000) == LeaseVerdict.Starved);
        check("租约：开始等锁前就过期 = 熔断（系统挂起醒来走这里）", LeaseLogic.Judge(10_000, 40_000, 45_000) == LeaseVerdict.Lapsed);

        (int healthyFused, string? example) = Healthy(fixedLogic: true, rounds: 3_000, seed: 20261212);
        check($"租约属性（3000 组随机持锁卡顿，自检健康）：从不误熔断{(example is null ? "" : "；反例 " + example)}", healthyFused == 0);
        (int oldFused, _) = Healthy(fixedLogic: false, rounds: 3_000, seed: 20261212);
        check($"租约属性对旧逻辑确实会失败（{oldFused}/3000 组误熔断）", oldFused > 0);
        (int late, string? lateExample) = Hung(rounds: 3_000, seed: 77);
        check($"租约属性（3000 组探测线程卡死 + 随机持锁）：都在有界时间内熔断{(lateExample is null ? "" : "；反例 " + lateExample)}", late == 0);
        Console.WriteLine($"租约属性：新逻辑误熔断 {healthyFused}/3000，旧逻辑误熔断 {oldFused}/3000，卡死超时 {late}/3000");
    }

    /// <summary>一组随机持锁卡顿（起点、时长），互不重叠。</summary>
    private static List<(long Start, long End)> Stalls(Random random)
    {
        List<(long, long)> list = []; // 卡顿
        long at = random.Next(1_000, 20_000); // 下一个起点
        while (at < Span - 40_000)
        {
            long length = random.Next(0, 6) == 0 ? random.Next(10_000, 40_000) : random.Next(0, 3_000); // 偶尔很长
            list.Add((at, at + length));
            at += length + random.Next(0, 8_000);
        }

        return list;
    }

    /// <summary>模拟一条时间线：返回熔断时刻（没熔断为 null）。</summary>
    /// <param name="stalls">持锁卡顿。</param>
    /// <param name="hungAt">探测线程从这一刻起卡死（null = 一直健康）。</param>
    /// <param name="fixedLogic">用修好的判断（否则用旧的“过期即熔断”）。</param>
    private static long? Simulate(List<(long Start, long End)> stalls, long? hungAt, bool fixedLogic)
    {
        long deadline = LeaseMs; // 租约截止
        long nextProbe = 0; // 探测线程下次想拿锁
        long nextWatch = WatchMs; // 看门线程下次想拿锁
        long? asked = null; // 看门线程开始等锁的时刻
        for (long t = 0; t < Span; t += Tick)
        {
            bool busy = stalls.Any(s => t >= s.Start && t < s.End); // 锁被别人占着
            if (t >= nextWatch)
            {
                asked ??= nextWatch;
                if (!busy)
                {
                    // 对抗顺序：卡顿结束后看门线程先拿到锁
                    LeaseVerdict verdict = fixedLogic ? LeaseLogic.Judge(deadline, asked.Value, t) : t > deadline ? LeaseVerdict.Lapsed : LeaseVerdict.Alive;
                    if (verdict == LeaseVerdict.Lapsed)
                    {
                        return t;
                    }

                    if (verdict == LeaseVerdict.Starved)
                    {
                        deadline = t + LeaseLogic.GraceMs(RenewMs);
                    }

                    asked = null;
                    nextWatch = t + WatchMs;
                }
            }

            if (t >= nextProbe && !busy)
            {
                if (hungAt is null || t < hungAt)
                {
                    deadline = t + LeaseMs;
                }

                nextProbe = t + RenewMs;
            }
        }

        return null;
    }

    /// <summary>自检健康 + 随机持锁卡顿：数误熔断的组数。</summary>
    private static (int Fused, string? Example) Healthy(bool fixedLogic, int rounds, int seed)
    {
        Random random = new(seed); // 固定种子，可复现
        int fused = 0; // 误熔断组数
        string? example = null; // 第一个反例
        for (int i = 0; i < rounds; i++)
        {
            List<(long Start, long End)> stalls = Stalls(random); // 卡顿
            if (Simulate(stalls, null, fixedLogic) is { } at)
            {
                fused++;
                example ??= $"第 {i} 组在 {at} ms 熔断";
            }
        }

        return (fused, example);
    }

    /// <summary>探测线程卡死 + 随机持锁：熔断必须发生，且不晚于“卡死后最后一次续租 + 租约 + 卡死后的持锁总时长 + 宽限 + 一轮看门”。</summary>
    private static (int Late, string? Example) Hung(int rounds, int seed)
    {
        Random random = new(seed); // 固定种子，可复现
        int late = 0; // 超时组数
        string? example = null; // 第一个反例
        for (int i = 0; i < rounds; i++)
        {
            List<(long Start, long End)> stalls = Stalls(random); // 卡顿
            long hungAt = random.Next(5_000, 60_000); // 卡死时刻
            long stalled = stalls.Where(s => s.End > hungAt).Sum(s => s.End - Math.Max(s.Start, hungAt)); // 卡死后的持锁总时长
            long bound = hungAt + LeaseMs + stalled + LeaseLogic.GraceMs(RenewMs) * (stalls.Count + 1) + WatchMs + Tick; // 上界
            long? at = Simulate(stalls, hungAt, fixedLogic: true); // 熔断时刻
            if (at is null || at > bound)
            {
                late++;
                example ??= $"第 {i} 组 卡死于 {hungAt}，熔断于 {at?.ToString() ?? "从不"}，上界 {bound}";
            }
        }

        return (late, example);
    }
}
