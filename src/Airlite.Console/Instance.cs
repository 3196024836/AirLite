namespace AirLite.Gui;

/// <summary>
/// 同一个 Guard 管道只开一个控制台：再点桌面快捷方式不再开第二个，而是叫已在托盘里的那个把窗口亮出来；
/// 带 <c>--exit</c> 启动则叫它走托盘“退出”（先锁定全部再退出），后台测试和脚本用。
/// 名字按管道名区分，测试用的独立管道互不干扰。
/// </summary>
internal sealed class Instance : IDisposable
{
    /// <summary>占位互斥量：拿到的就是第一个控制台。</summary>
    private readonly Mutex mutex; // 占位锁

    /// <summary>“亮出窗口”信号。</summary>
    private readonly EventWaitHandle showSignal; // 亮窗信号

    /// <summary>“退出”信号。</summary>
    private readonly EventWaitHandle exitSignal; // 退出信号

    /// <summary>线程池里等信号的登记（释放时注销）。</summary>
    private readonly List<RegisteredWaitHandle> waits = []; // 等待登记

    /// <summary>建一个实例占位。</summary>
    /// <param name="mutex">已拿到的互斥量。</param>
    /// <param name="prefix">名字前缀。</param>
    private Instance(Mutex mutex, string prefix)
    {
        this.mutex = mutex;
        showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, prefix + ".show");
        exitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, prefix + ".exit");
    }

    /// <summary>试着成为这个管道的唯一控制台。</summary>
    /// <param name="pipe">Guard 管道名。</param>
    /// <returns>成功返回占位；已有别的控制台在跑返回 null。</returns>
    public static Instance? Claim(string pipe)
    {
        string prefix = Prefix(pipe); // 名字前缀
        Mutex mutex = new(true, prefix + ".mutex", out bool first); // 占位锁
        if (first)
        {
            return new Instance(mutex, prefix);
        }

        mutex.Dispose();
        return null;
    }

    /// <summary>通知已在跑的控制台。</summary>
    /// <param name="pipe">Guard 管道名。</param>
    /// <param name="exit">true 叫它退出，false 叫它亮出窗口。</param>
    /// <returns>是否找到了在跑的控制台。</returns>
    public static bool Signal(string pipe, bool exit)
    {
        string name = Prefix(pipe) + (exit ? ".exit" : ".show"); // 信号名
        if (!EventWaitHandle.TryOpenExisting(name, out EventWaitHandle? handle))
        {
            return false;
        }

        using (handle)
        {
            handle.Set();
        }

        return true;
    }

    /// <summary>开始听信号（回调在线程池上，调用方自己切回界面线程）。</summary>
    /// <param name="onShow">要亮出窗口。</param>
    /// <param name="onExit">要退出。</param>
    public void Listen(Action onShow, Action onExit)
    {
        waits.Add(ThreadPool.RegisterWaitForSingleObject(showSignal, (_, _) => onShow(), null, Timeout.Infinite, false));
        waits.Add(ThreadPool.RegisterWaitForSingleObject(exitSignal, (_, _) => onExit(), null, Timeout.Infinite, false));
    }

    /// <summary>名字前缀：本会话内（Local\），管道名里的怪字符换成下划线。</summary>
    /// <param name="pipe">Guard 管道名。</param>
    /// <returns>前缀。</returns>
    private static string Prefix(string pipe) =>
        @"Local\AirLite.Console." + new string(pipe.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());

    /// <summary>注销等待、放掉信号和占位锁。</summary>
    public void Dispose()
    {
        foreach (RegisteredWaitHandle wait in waits)
        {
            wait.Unregister(null);
        }

        showSignal.Dispose();
        exitSignal.Dispose();
        mutex.ReleaseMutex();
        mutex.Dispose();
    }
}
