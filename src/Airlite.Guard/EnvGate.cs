namespace Airlite.Guard;

/// <summary>
/// 全局环境闸门（纯状态机，不碰网络，单测直接测）。
/// 规则：
/// 1. 只有“一轮检测从开始到结束期间环境没再变”且结果全过，才算通过；检测途中网络又变了，这轮结果作废。
/// 2. 环境一变（网络、睡眠唤醒、检测没过）立刻变成不通过，并约定多久后自动重检（防抖 + 退避，不轮询）。
/// 3. 从通过变成不通过时要求调用方立刻锁死全部会话。
/// 调用方负责加锁（GuardCore 的 sync）。
/// </summary>
internal sealed class EnvGate
{
    /// <summary>环境变化后的防抖时间：网卡、DNS 往往连着变好几次，等它稳下来再测。</summary>
    public const int SettleMs = 3000;

    /// <summary>退避上限。</summary>
    public const int MaxBackoffMs = 60_000;

    /// <summary>退避起点。</summary>
    public const int MinBackoffMs = 5000;

    private long generation; // 环境版本：每次变化加一
    private long runningGeneration = -1; // 正在跑的那轮检测开始时的版本；-1 = 没在跑

    /// <summary>状态：checking（还没有结论）、pass、fail。</summary>
    public string State { get; private set; } = "checking";

    /// <summary>没通过的原因（通过时为空）。</summary>
    public string Reason { get; private set; } = "正在做第一次环境检测";

    /// <summary>连续没通过的次数（决定退避）。</summary>
    public int Failures { get; private set; }

    /// <summary>上次给出结论的时刻。</summary>
    public DateTime At { get; private set; } = DateTime.Now;

    /// <summary>是否通过。</summary>
    public bool Passed => State == "pass";

    /// <summary>第 n 次连续失败后等多久重检：5s、10s、20s、40s、60s 封顶。</summary>
    /// <param name="failures">连续失败次数（≥1）。</param>
    /// <returns>毫秒。</returns>
    public static int Backoff(int failures)
    {
        int shift = Math.Clamp(failures - 1, 0, 10); // 翻倍次数
        return (int)Math.Min(MaxBackoffMs, (long)MinBackoffMs << shift);
    }

    /// <summary>开始一轮检测，返回本轮的版本号（结束时交回）。</summary>
    /// <returns>版本号。</returns>
    public long Begin()
    {
        runningGeneration = generation;
        return generation;
    }

    /// <summary>环境变了（网络、睡眠唤醒等）：立即不通过，进行中的检测作废。</summary>
    /// <param name="why">原因。</param>
    /// <param name="now">当前时刻。</param>
    /// <returns>(是否要立刻锁死全部会话, 多久后重检)。</returns>
    public (bool LockNow, int RecheckMs) Invalidate(string why, DateTime now)
    {
        bool wasPass = Passed; // 之前是通过的
        generation++;
        State = "fail";
        Reason = why;
        At = now;
        return (wasPass, SettleMs);
    }

    /// <summary>交回一轮检测结果。</summary>
    /// <param name="startedGeneration">Begin 返回的版本号。</param>
    /// <param name="ok">阻断项是否全过。</param>
    /// <param name="why">没过的原因。</param>
    /// <param name="now">当前时刻。</param>
    /// <returns>(是否要立刻锁死全部会话, 多久后重检；通过时为 null)。</returns>
    public (bool LockNow, int? RecheckMs) Report(long startedGeneration, bool ok, string why, DateTime now)
    {
        runningGeneration = -1;
        if (startedGeneration != generation)
        {
            // 检测途中环境又变了：这轮作废，状态维持 Invalidate 时的不通过，防抖后再测
            return (false, SettleMs);
        }

        bool wasPass = Passed; // 之前是通过的
        At = now;
        if (ok)
        {
            State = "pass";
            Reason = "";
            Failures = 0;
            return (false, null);
        }

        State = "fail";
        Reason = why;
        Failures++;
        return (wasPass, Backoff(Failures));
    }

    /// <summary>是否有一轮检测正在跑。</summary>
    public bool Running => runningGeneration >= 0;
}
