namespace Airlite.Guard;

/// <summary>
/// 状态变化序号：守护服务里任何界面可见的状态变了就加一（落盘写、会话增减、检测步骤、反代进程/授权变化）。
/// 控制台用 events.wait 带上次看到的序号长等，序号一动就返回，界面不再每秒轮询。
/// </summary>
internal static class ChangeFeed
{
    private static readonly object gate = new(); // 序号锁
    private static long seq = 1; // 当前序号（从 1 起，控制台首次传 0 立刻拿到）

    /// <summary>当前序号。</summary>
    public static long Seq
    {
        get
        {
            lock (gate)
            {
                return seq;
            }
        }
    }

    /// <summary>有变化：序号加一，叫醒所有等待者。可在任何锁内调用（只拿自己的锁，不回调）。</summary>
    public static void Bump()
    {
        lock (gate)
        {
            seq++;
            Monitor.PulseAll(gate);
        }
    }

    /// <summary>等序号离开 <paramref name="since"/>，或超时。</summary>
    /// <param name="since">调用方上次看到的序号。</param>
    /// <param name="wait">最长等多久。</param>
    /// <returns>返回时的序号（等于 since 表示超时、没变化）。</returns>
    public static long Wait(long since, TimeSpan wait)
    {
        long deadline = Environment.TickCount64 + (long)wait.TotalMilliseconds; // 截止时刻
        lock (gate)
        {
            while (seq == since)
            {
                long left = deadline - Environment.TickCount64; // 剩余毫秒
                if (left <= 0)
                {
                    break;
                }

                Monitor.Wait(gate, (int)left);
            }

            return seq;
        }
    }
}
