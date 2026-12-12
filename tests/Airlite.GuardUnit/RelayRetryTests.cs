using Airlite.Guard;

namespace Airlite.GuardUnit;

/// <summary>
/// 反代启动失败自动重试的属性测试。根因（0.7.0 回归 v2 套件）：机器忙时 CPA 8 秒内没监听，启动失败后同步线程无限等外部信号，
/// 反代停了一分半，直到别的事碰巧唤醒。规律：连续失败 k 次后第 k+1 次能起来时，没有任何外部事件也要在有界时间内起来。
/// </summary>
internal static class RelayRetryTests
{
    private const int StartMs = 8_000; // 一次失败的启动耗时（等监听超时）
    private const int Infinite = Timeout.Infinite; // 无限等

    /// <summary>跑全部重试测试。</summary>
    /// <param name="check">断言。</param>
    public static void Run(Action<string, bool> check)
    {
        check("重试：第 1 次失败等 2 秒", RelayLogic.RetryDelayMs(1) == 2_000);
        check("重试：间隔不降、封顶 30 秒", Enumerable.Range(1, 40).All(n => RelayLogic.RetryDelayMs(n) <= RelayLogic.RetryDelayMs(n + 1) && RelayLogic.RetryDelayMs(n) is >= 2_000 and <= 30_000));
        check("重试：不用重试时等待原样", RelayLogic.WaitMs(Infinite, 0, 5) == Infinite && RelayLogic.WaitMs(1234, 0, 5) == 1234);
        check("重试：无限等也会在重试时刻醒", RelayLogic.WaitMs(Infinite, 10_000, 4_000) == 6_000);
        check("重试：已过重试时刻立即醒", RelayLogic.WaitMs(Infinite, 10_000, 12_000) == 0);
        check("重试：排程更早时照排程醒", RelayLogic.WaitMs(500, 10_000, 4_000) == 500);

        (int stuck, string? example) = Simulate(fixedLogic: true, rounds: 3_000, seed: 20261212);
        check($"重试属性（3000 组随机失败次数和排程，无外部事件）：总能在有界时间内起来{(example is null ? "" : "；反例 " + example)}", stuck == 0);
        (int oldStuck, _) = Simulate(fixedLogic: false, rounds: 3_000, seed: 20261212);
        Console.WriteLine($"  [对照] 旧逻辑（失败后只等外部信号/排程）停住 {oldStuck}/3000");
        check("重试属性：旧逻辑在同样输入下会停住（证明测试能抓到这个 bug）", oldStuck > 0);
    }

    /// <summary>模拟同步线程：CPA 前 k 次启动失败、之后成功；没有外部唤醒，只有随机排程。</summary>
    /// <param name="fixedLogic">用新逻辑（带重试时刻）还是旧逻辑（只看排程）。</param>
    /// <param name="rounds">组数。</param>
    /// <param name="seed">种子。</param>
    /// <returns>停住（超过上限还没起来）的组数和一个反例。</returns>
    private static (int Stuck, string? Example) Simulate(bool fixedLogic, int rounds, int seed)
    {
        Random random = new(seed); // 随机源
        int stuck = 0; // 停住的组数
        string? example = null; // 反例
        for (int round = 0; round < rounds; round++)
        {
            int failuresToCome = random.Next(1, 8); // 前几次失败
            bool scheduled = random.Next(3) == 0; // 有没有排程（多数用户没有）
            int scheduleMs = random.Next(50, 60_001); // 排程间隔
            long bound = 0; // 允许的最长恢复时间
            for (int n = 1; n <= failuresToCome; n++)
            {
                bound += StartMs + RelayLogic.RetryDelayMs(n);
            }

            long now = 0; // 模拟时钟
            int failures = 0; // 连续失败
            long retryAt = 0; // 重试时刻
            bool running = false; // 起来了
            while (now <= bound + StartMs)
            {
                // 一次同步：job 为空就启动
                now += StartMs;
                if (failures < failuresToCome)
                {
                    failures++;
                    retryAt = now + RelayLogic.RetryDelayMs(failures);
                }
                else
                {
                    running = true;
                    break;
                }

                int baseWait = scheduled ? scheduleMs : Infinite; // 原来的等待
                int wait = fixedLogic ? RelayLogic.WaitMs(baseWait, retryAt, now) : baseWait; // 这一轮等多久
                if (wait == Infinite)
                {
                    break; // 没人唤醒：永远停住
                }

                now += wait;
            }

            if (!running)
            {
                stuck++;
                example ??= $"前 {failuresToCome} 次失败，排程={(scheduled ? scheduleMs + "ms" : "无")}";
            }
        }

        return (stuck, example);
    }
}
