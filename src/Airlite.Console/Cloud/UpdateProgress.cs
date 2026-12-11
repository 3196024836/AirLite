using System.Diagnostics;

namespace AirLite.Gui.Cloud;

/// <summary>更新所处的阶段。</summary>
public enum UpdatePhase
{
    /// <summary>还没开始。</summary>
    Idle,

    /// <summary>正在下载。</summary>
    Downloading,

    /// <summary>下载完了，正在核对 SHA-256。</summary>
    Verifying,

    /// <summary>已下载并核对通过，可以安装。</summary>
    Ready,
}

/// <summary>一次进度快照（给界面画进度条用）。</summary>
/// <param name="Phase">阶段。</param>
/// <param name="BytesDone">已下载字节。</param>
/// <param name="BytesTotal">总字节；未知为 0。</param>
/// <param name="BytesPerSecond">当前速度（字节/秒），平滑过的；还没测出来为 0。</param>
/// <param name="Remaining">预计剩余时间；总量或速度未知时为 null。</param>
/// <param name="Route">当前走的线路名。</param>
public sealed record UpdateProgress(UpdatePhase Phase, long BytesDone, long BytesTotal, double BytesPerSecond, TimeSpan? Remaining, string Route)
{
    /// <summary>完成比例 0~1；总量未知为 0。</summary>
    public double Percent => BytesTotal > 0 ? Math.Min(1.0, (double)BytesDone / BytesTotal) : 0;
}

/// <summary>同步回调的进度对象（系统自带的 Progress 会切到线程池，顺序不确定；这个在调用线程里直接执行）。</summary>
/// <typeparam name="T">进度类型。</typeparam>
internal sealed class InlineProgress<T> : IProgress<T>
{
    /// <summary>回调。</summary>
    private readonly Action<T> _action; // 回调

    /// <summary>创建同步进度。</summary>
    /// <param name="action">回调。</param>
    public InlineProgress(Action<T> action)
    {
        _action = action;
    }

    /// <summary>报告进度。</summary>
    /// <param name="value">进度值。</param>
    public void Report(T value)
    {
        _action(value);
    }
}

/// <summary>把线路报来的“已下载/总量”变成带速度和剩余时间的 <see cref="UpdateProgress"/>：速度做指数平滑，报告限频。</summary>
internal sealed class UpdateProgressTracker
{
    /// <summary>两次报告的最小间隔（毫秒）。</summary>
    private const long ReportEveryMs = 100; // 报告间隔

    /// <summary>测速窗口（毫秒）：窗口内字节数除以时长得到瞬时速度。</summary>
    private const long SampleEveryMs = 300; // 测速窗口

    /// <summary>接收进度的一方，可为 null。</summary>
    private readonly IProgress<UpdateProgress>? _sink; // 接收方

    /// <summary>计时器。</summary>
    private readonly Stopwatch _clock = Stopwatch.StartNew(); // 计时器

    /// <summary>当前线路名。</summary>
    private string _route = ""; // 线路名

    /// <summary>平滑后的速度。</summary>
    private double _speed; // 速度

    /// <summary>上次测速时间（毫秒）。</summary>
    private long _sampleAt; // 上次测速时间

    /// <summary>上次测速时的已下载字节。</summary>
    private long _sampleBytes; // 上次测速字节

    /// <summary>上次报告时间（毫秒）；-1 表示还没报告过。</summary>
    private long _reportedAt = -1; // 上次报告时间

    /// <summary>创建跟踪器。</summary>
    /// <param name="sink">接收进度的一方，可为 null。</param>
    public UpdateProgressTracker(IProgress<UpdateProgress>? sink)
    {
        _sink = sink;
    }

    /// <summary>开始（或换线路后重新开始）一轮下载：速度和计数清零，立刻报一次 0%。</summary>
    /// <param name="route">线路名。</param>
    public void Start(string route)
    {
        _route = route;
        _speed = 0;
        _sampleAt = _clock.ElapsedMilliseconds;
        _sampleBytes = 0;
        _reportedAt = -1;
        Report(0, 0);
    }

    /// <summary>线路报告下载量；限频，但到达总量那一次一定报。</summary>
    /// <param name="done">已下载字节。</param>
    /// <param name="total">总字节，未知为 0。</param>
    public void Report(long done, long total)
    {
        long now = _clock.ElapsedMilliseconds; // 当前时间
        long span = now - _sampleAt; // 距上次测速
        if (span >= SampleEveryMs)
        {
            double instant = (done - _sampleBytes) * 1000.0 / span; // 瞬时速度
            _speed = _speed <= 0 ? instant : (_speed * 0.7) + (instant * 0.3);
            _sampleAt = now;
            _sampleBytes = done;
        }

        bool last = total > 0 && done >= total; // 是否到头
        if (!last && _reportedAt >= 0 && now - _reportedAt < ReportEveryMs)
        {
            return;
        }

        _reportedAt = now;
        TimeSpan? remaining = total > 0 && _speed > 1 ? TimeSpan.FromSeconds((total - done) / _speed) : null; // 剩余时间
        _sink?.Report(new UpdateProgress(UpdatePhase.Downloading, done, total, _speed, remaining, _route));
    }

    /// <summary>进入“校验中”阶段。</summary>
    /// <param name="bytes">安装包字节数。</param>
    public void Verifying(long bytes)
    {
        _sink?.Report(new UpdateProgress(UpdatePhase.Verifying, bytes, bytes, 0, null, _route));
    }

    /// <summary>进入“可以安装”阶段。</summary>
    /// <param name="bytes">安装包字节数。</param>
    public void Ready(long bytes)
    {
        _sink?.Report(new UpdateProgress(UpdatePhase.Ready, bytes, bytes, 0, null, _route));
    }
}
