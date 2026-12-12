namespace Airlite.Guard;

/// <summary>看门线程对一个会话租约的判断。</summary>
internal enum LeaseVerdict
{
    /// <summary>还在有效期内。</summary>
    Alive,

    /// <summary>到期了：自检没按时续租（或系统挂起过），要熔断。</summary>
    Lapsed,

    /// <summary>到期发生在看门线程等 sync 的那段时间里（探测线程也卡在同一把锁上）：不是自检失败，宽限一个续租周期。</summary>
    Starved,
}

/// <summary>
/// 放行租约的判断（纯函数，便于测试）。租约只防“自检停了 / 系统挂起”；Guard 自己某个操作持锁久了，
/// 续租的探测线程和看门线程都在等同一把锁，这段时间里过期的租约不该算自检失败，否则一次慢操作会把所有会话一起熔断。
/// </summary>
internal static class LeaseLogic
{
    /// <summary>等锁超过这么久才算“被锁卡住”；更短的等待里到期照常熔断。</summary>
    public const long StarveMs = 1_000;

    /// <summary>判断一个租约。</summary>
    /// <param name="deadline">租约截止（TickCount64）。</param>
    /// <param name="asked">看门线程开始等锁的时刻。</param>
    /// <param name="now">拿到锁的时刻。</param>
    /// <returns>判断。</returns>
    public static LeaseVerdict Judge(long deadline, long asked, long now)
    {
        if (now <= deadline)
        {
            return LeaseVerdict.Alive;
        }

        return deadline >= asked && now - asked > StarveMs ? LeaseVerdict.Starved : LeaseVerdict.Lapsed;
    }

    /// <summary>被锁卡住后的宽限：两个续租周期（探测线程醒来、拿锁、核对规则都来得及）。</summary>
    /// <param name="renewIntervalMs">续租间隔。</param>
    /// <returns>宽限毫秒。</returns>
    public static long GraceMs(int renewIntervalMs) => 2L * renewIntervalMs;
}
