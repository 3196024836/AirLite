using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Airlite.Guard;

/// <summary>
/// 最小的 Windows 服务宿主（直接调 SCM API，不依赖额外 NuGet 包）。
/// 处理停止/关机和电源事件（睡眠锁定、唤醒复验）；进程被强杀时不报告 STOPPED，SCM 按故障恢复设置重启服务。
/// </summary>
internal static class ServiceHost
{
    public const string ServiceName = "AirLiteGuard"; // 服务名

    /// <summary>本机是否装了正式版服务（只读注册表，不需要管理员）。</summary>
    /// <returns>装了返回 true。</returns>
    public static bool Installed()
    {
        using Microsoft.Win32.RegistryKey? key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{ServiceName}"); // 服务键
        return key is not null;
    }

    private const int ServiceWin32OwnProcess = 0x10; // SERVICE_WIN32_OWN_PROCESS
    private const int StateStopped = 1; // SERVICE_STOPPED
    private const int StateStartPending = 2; // SERVICE_START_PENDING
    private const int StateStopPending = 3; // SERVICE_STOP_PENDING
    private const int StateRunning = 4; // SERVICE_RUNNING
    private const int ControlStop = 1; // SERVICE_CONTROL_STOP
    private const int ControlInterrogate = 4; // SERVICE_CONTROL_INTERROGATE
    private const int ControlShutdown = 5; // SERVICE_CONTROL_SHUTDOWN
    private const int ControlPowerEvent = 0x0D; // SERVICE_CONTROL_POWEREVENT
    private const int PowerSuspend = 0x4; // PBT_APMSUSPEND
    private const int PowerResumeAutomatic = 0x12; // PBT_APMRESUMEAUTOMATIC
    private const int AcceptStopShutdown = 0x1 | 0x4 | 0x40; // SERVICE_ACCEPT_STOP | SHUTDOWN | POWEREVENT

    private static readonly ManualResetEventSlim stopRequested = new(); // 停止请求
    private static ServiceMainCallback? mainCallback; // 防回收
    private static HandlerExCallback? handlerCallback; // 防回收
    private static IntPtr statusHandle; // 服务状态句柄
    private static Func<IDisposable>? startup; // 启动工作，返回停止时要释放的对象
    private static int exitCode; // 启动失败时的退出码

    public static Action<bool>? Power { get; set; } // 电源事件回调：true 睡眠，false 唤醒

    /// <summary>以服务方式运行，直到 SCM 要求停止。</summary>
    /// <param name="start">启动工作（在 ServiceMain 里执行），返回停止时释放的对象。</param>
    /// <returns>进程退出码。</returns>
    public static int Run(Func<IDisposable> start)
    {
        startup = start;
        mainCallback = ServiceMain;
        handlerCallback = Handler;
        ServiceTableEntry[] table =
        [
            new() { Name = Marshal.StringToHGlobalUni(ServiceName), Main = Marshal.GetFunctionPointerForDelegate(mainCallback) },
            new(),
        ]; // 服务表（以空项结尾）
        if (!StartServiceCtrlDispatcherW(table))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "StartServiceCtrlDispatcherW（只能由 SCM 启动）");
        }

        return exitCode;
    }

    /// <summary>服务主函数：报告启动中 → 执行启动工作 → 报告运行 → 等停止 → 释放 → 报告已停止。</summary>
    /// <param name="argc">参数个数。</param>
    /// <param name="argv">参数。</param>
    private static void ServiceMain(int argc, IntPtr argv)
    {
        statusHandle = RegisterServiceCtrlHandlerExW(ServiceName, handlerCallback!, IntPtr.Zero);
        Report(StateStartPending, 0);
        IDisposable running; // 运行中的对象
        try
        {
            running = startup!();
        }
        catch (Exception error)
        {
            Log.Write($"服务启动失败：{error}");
            exitCode = 1;

            // 非零退出码 + failureflag=1，SCM 会按故障恢复设置重启。
            Report(StateStopped, 1);
            return;
        }

        Report(StateRunning, 0);
        stopRequested.Wait();
        Report(StateStopPending, 0);
        running.Dispose();
        Log.Write("服务正常停止");
        Report(StateStopped, 0);
    }

    /// <summary>控制处理：停止/关机设置停止信号。</summary>
    /// <param name="control">控制码。</param>
    /// <param name="eventType">事件类型。</param>
    /// <param name="eventData">事件数据。</param>
    /// <param name="context">上下文。</param>
    /// <returns>NO_ERROR 或 ERROR_CALL_NOT_IMPLEMENTED。</returns>
    private static int Handler(int control, int eventType, IntPtr eventData, IntPtr context)
    {
        switch (control)
        {
            case ControlStop:
            case ControlShutdown:
                stopRequested.Set();
                return 0;
            case ControlInterrogate:
                return 0;
            case ControlPowerEvent:
                if (eventType is PowerSuspend or PowerResumeAutomatic)
                {
                    Action<bool>? power = Power; // 回调
                    bool suspending = eventType == PowerSuspend; // 是否睡眠
                    ThreadPool.QueueUserWorkItem(_ => power?.Invoke(suspending));
                }

                return 0;
            default:
                return 120;
        }
    }

    /// <summary>向 SCM 报告状态。</summary>
    /// <param name="state">状态。</param>
    /// <param name="win32ExitCode">退出码。</param>
    private static void Report(int state, int win32ExitCode)
    {
        ServiceStatus status = new()
        {
            Type = ServiceWin32OwnProcess,
            CurrentState = state,
            ControlsAccepted = state == StateRunning ? AcceptStopShutdown : 0,
            Win32ExitCode = win32ExitCode,
            WaitHint = state == StateRunning || state == StateStopped ? 0 : 30_000,
        }; // 状态
        SetServiceStatus(statusHandle, ref status);
    }

    private delegate void ServiceMainCallback(int argc, IntPtr argv);

    private delegate int HandlerExCallback(int control, int eventType, IntPtr eventData, IntPtr context);

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceTableEntry
    {
        public IntPtr Name; // 服务名
        public IntPtr Main; // ServiceMain
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public int Type; // 服务类型
        public int CurrentState; // 当前状态
        public int ControlsAccepted; // 接受的控制
        public int Win32ExitCode; // 退出码
        public int ServiceSpecificExitCode; // 服务自定义退出码
        public int CheckPoint; // 进度
        public int WaitHint; // 预计耗时
    }

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool StartServiceCtrlDispatcherW(ServiceTableEntry[] table);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr RegisterServiceCtrlHandlerExW(string name, HandlerExCallback handler, IntPtr context);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool SetServiceStatus(IntPtr handle, ref ServiceStatus status);
}
