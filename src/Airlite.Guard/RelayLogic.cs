namespace Airlite.Guard;

/// <summary>
/// 反代启动失败后的自动重试（纯函数，便于测试）。根因（0.7.0 回归）：机器忙时 CPA 8 秒内没监听，算一次启动失败；
/// 之后同步线程只等外部信号或排程（没有排程时无限等），反代就一直停着，直到别的事碰巧唤醒它。
/// 规律：启动失败后，即使没有任何外部事件，也要在有界时间内再试一次。
/// </summary>
internal static class RelayLogic
{
    /// <summary>第一次重试等多久。</summary>
    public const int FirstRetryMs = 2_000;

    /// <summary>重试最长间隔。</summary>
    public const int MaxRetryMs = 30_000;

    /// <summary>第 n 次连续失败后等多久再试：2、4、8、16 秒，之后每 30 秒。</summary>
    /// <param name="failures">连续失败次数（≥ 1）。</param>
    /// <returns>毫秒。</returns>
    public static int RetryDelayMs(int failures) =>
        failures >= 5 ? MaxRetryMs : Math.Min(MaxRetryMs, FirstRetryMs << Math.Max(0, failures - 1));

    /// <summary>同步线程这一轮最多等多久：原来的等待（排程 / 授权轮询，可能无限）和重试时刻取早的。</summary>
    /// <param name="baseMs">原来的等待（<see cref="Timeout.Infinite"/> = 无限）。</param>
    /// <param name="retryAt">下次重试时刻（0 = 不用重试）。</param>
    /// <param name="now">现在（与 retryAt 同一时钟）。</param>
    /// <returns>毫秒。</returns>
    public static int WaitMs(int baseMs, long retryAt, long now)
    {
        if (retryAt == 0)
        {
            return baseMs;
        }

        int untilRetry = (int)Math.Clamp(retryAt - now, 0, MaxRetryMs); // 离重试还有多久
        return baseMs == Timeout.Infinite ? untilRetry : Math.Min(baseMs, untilRetry);
    }
}
