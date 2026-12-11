namespace AirLite.Gui;

/// <summary>总开关的三种状态。</summary>
internal enum SwitchState
{
    /// <summary>关着，可以开。</summary>
    Off,

    /// <summary>开着（永远可以关）。</summary>
    On,

    /// <summary>关着但条件不满足，点了不会开（显示锁、轻微抖动并说明原因）。</summary>
    Locked,
}

/// <summary>总开关的状态机（纯逻辑，单元测试直接测）：开着时永远能关；锁住只发生在关着时，点击不改变状态。</summary>
internal static class SwitchLogic
{
    /// <summary>给定“开没开”和“锁没锁”，算出显示状态。</summary>
    /// <param name="enabled">总开关开着。</param>
    /// <param name="locked">条件不满足、不能开。</param>
    /// <returns>三态之一；开着时无论 locked 是什么都是 On。</returns>
    public static SwitchState Of(bool enabled, bool locked) => enabled ? SwitchState.On : locked ? SwitchState.Locked : SwitchState.Off;

    /// <summary>点一下之后“想要的开关值”：锁住时保持原值，否则翻转。</summary>
    /// <param name="enabled">现在开着。</param>
    /// <param name="locked">锁住。</param>
    /// <returns>点击后的开关值。</returns>
    public static bool Click(bool enabled, bool locked) => Of(enabled, locked) == SwitchState.Locked ? enabled : !enabled;

    /// <summary>这次点击是不是被锁挡下了（要抖一下、给原因）。</summary>
    /// <param name="enabled">现在开着。</param>
    /// <param name="locked">锁住。</param>
    /// <returns>被挡返回 true。</returns>
    public static bool Blocked(bool enabled, bool locked) => Of(enabled, locked) == SwitchState.Locked;
}

/// <summary>提示条（toast）归属：谁发出的就挂在哪一页，换页时立刻收起。</summary>
internal static class ToastLogic
{
    /// <summary>换页时要不要收起提示条。</summary>
    /// <param name="visible">提示条正显示着。</param>
    /// <param name="ownerPage">发出提示的页面键。</param>
    /// <param name="targetPage">要去的页面键。</param>
    /// <returns>该收起返回 true。</returns>
    public static bool ShouldClear(bool visible, string ownerPage, string targetPage) => visible && ownerPage != targetPage;
}

/// <summary>账号锁死效果怎么播。</summary>
internal enum LockPlay
{
    /// <summary>没锁，什么都不做。</summary>
    None,

    /// <summary>已经是锁着的（页面重建、首次看到、减少动效）：直接画终态。</summary>
    Still,

    /// <summary>刚从没锁变成锁：灰化 + 锁落下。</summary>
    Drop,
}

/// <summary>账号锁死过渡的决策（纯逻辑）。</summary>
internal static class LockLogic
{
    /// <summary>算该怎么播。</summary>
    /// <param name="previous">上一次看到的锁状态；null = 第一次看到这个账号。</param>
    /// <param name="locked">现在锁着。</param>
    /// <param name="reduced">减少动效。</param>
    /// <returns>播放方式；只有“亲眼看到由没锁变锁”才播，减少动效时一律直接终态。</returns>
    public static LockPlay Plan(bool? previous, bool locked, bool reduced) =>
        !locked ? LockPlay.None : previous == false && !reduced ? LockPlay.Drop : LockPlay.Still;
}
