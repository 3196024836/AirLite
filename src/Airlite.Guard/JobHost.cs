using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

using Microsoft.Win32.SafeHandles;

namespace Airlite.Guard;

/// <summary>
/// 一个工作区的 Job：KILL_ON_JOB_CLOSE、禁止脱离；只有 Guard 持有句柄，Guard 一死系统就结束全部成员。
/// 通过完成端口接收“成员退出”消息，交给 onExit 处理（受管关键进程意外退出 → 锁定）。
/// 业务进程以“挂起创建 → 加入 Job → 恢复”启动，保证第一条指令执行前已在 Job 里。
/// </summary>
internal sealed class JobHost : IDisposable
{
    private const uint KillOnJobClose = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
    private const uint MsgExitProcess = 7; // JOB_OBJECT_MSG_EXIT_PROCESS
    private const uint MsgAbnormalExitProcess = 8; // JOB_OBJECT_MSG_ABNORMAL_EXIT_PROCESS
    private const uint CreateSuspended = 0x4; // CREATE_SUSPENDED
    private const uint CreateUnicodeEnvironment = 0x400; // CREATE_UNICODE_ENVIRONMENT
    private const uint CreateNoWindow = 0x08000000; // CREATE_NO_WINDOW
    private const uint QuitKey = 0xDEAD; // 通知完成端口线程退出
    private const uint HandleFlagInherit = 0x1; // HANDLE_FLAG_INHERIT
    private const int ProcThreadAttributeHandleList = 0x20002; // PROC_THREAD_ATTRIBUTE_HANDLE_LIST
    private const int StartfUseStdHandles = 0x100; // STARTF_USESTDHANDLES
    private const uint ExtendedStartupInfoPresent = 0x80000; // EXTENDED_STARTUPINFO_PRESENT

    private readonly SafeFileHandle job; // Job 句柄（只有本进程持有）
    private readonly SafeFileHandle port; // 完成端口
    private readonly Thread portThread; // 完成端口线程
    private readonly Action<int, bool> onExit; // 成员退出回调：PID、是否异常

    /// <summary>创建 Job 并关联完成端口。</summary>
    /// <param name="onExit">成员退出回调。</param>
    public JobHost(Action<int, bool> onExit)
    {
        this.onExit = onExit;
        job = CreateJobObjectW(IntPtr.Zero, null);
        ThrowIf(job.IsInvalid, "CreateJobObjectW");

        // 只设 KILL_ON_JOB_CLOSE，不设任何 breakaway 标志。
        ExtendedLimits limits = new() { LimitFlags = KillOnJobClose }; // 限制
        ThrowIf(!SetInformationJobObject(job, 9, in limits, Marshal.SizeOf<ExtendedLimits>()), "SetInformationJobObject");

        // 关联完成端口，接收成员退出消息。
        port = CreateIoCompletionPort(new IntPtr(-1), IntPtr.Zero, UIntPtr.Zero, 1);
        ThrowIf(port.IsInvalid, "CreateIoCompletionPort");
        AssociatePort association = new() { Key = IntPtr.Zero, Port = port.DangerousGetHandle() }; // 关联信息
        ThrowIf(!SetInformationJobObject(job, 7, in association, Marshal.SizeOf<AssociatePort>()), "关联完成端口");
        portThread = new Thread(PortLoop) { IsBackground = true, Name = "job-port" };
        portThread.Start();
    }

    /// <summary>结束全部成员，等待它们退出。</summary>
    /// <param name="timeoutMs">最多等待毫秒。</param>
    /// <returns>全部退出返回 true。</returns>
    public bool TerminateAll(int timeoutMs)
    {
        TerminateJobObject(job, 1);
        long deadline = Environment.TickCount64 + timeoutMs; // 截止时刻
        while (ActiveProcesses() > 0)
        {
            if (Environment.TickCount64 > deadline)
            {
                return false;
            }

            Thread.Sleep(5);
        }

        return true;
    }

    /// <summary>当前 Job 内存活的进程数。</summary>
    /// <returns>进程数。</returns>
    public int ActiveProcesses()
    {
        byte[] info = new byte[48]; // JOBOBJECT_BASIC_ACCOUNTING_INFORMATION
        ThrowIf(!QueryInformationJobObject(job, 1, info, info.Length, IntPtr.Zero), "QueryInformationJobObject");
        return BitConverter.ToInt32(info, 40);
    }

    /// <summary>启动一个进程到本 Job：挂起创建、加入 Job、再恢复。</summary>
    /// <param name="path">程序路径。</param>
    /// <param name="arguments">命令行参数（不含程序名）。</param>
    /// <param name="userToken">非空时以该令牌（控制台用户）创建；空则以当前身份创建。</param>
    /// <param name="extraEnvironment">追加的环境变量（例如 Mihomo 配置），不进命令行；可空。</param>
    /// <param name="outputPath">非空时把标准输出和标准错误写进这个文件，空则接到 NUL（都只把这一个句柄交给子进程）。</param>
    /// <returns>新进程 PID。</returns>
    public int Launch(string path, string arguments, SafeAccessTokenHandle? userToken,
        IReadOnlyDictionary<string, string>? extraEnvironment = null, string? outputPath = null)
    {
        StringBuilder commandLine = new($"\"{path}\" {arguments}"); // 可写命令行
        StartupInfoEx startup = new()
        {
            Info = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Desktop = @"winsta0\default" },
        }; // 启动信息
        IntPtr environment = IntPtr.Zero; // 用户环境块
        ProcessInformation process; // 新进程信息
        bool created; // 创建是否成功
        uint flags = CreateSuspended | CreateUnicodeEnvironment | CreateNoWindow; // 创建标志
        SafeFileHandle? output = null; // 输出文件句柄（可继承，本方法打开、本方法关闭）
        IntPtr attributes = IntPtr.Zero; // 属性列表：限定只继承输出句柄
        IntPtr handleSlot = IntPtr.Zero; // 属性列表引用的句柄数组
        bool inherit = false; // 是否继承句柄
        // 子进程的标准输出一律显式给定，没要日志就接到 NUL。不给的话，子进程继承的是本进程的句柄编号，
        // 在子进程里这个编号可能正好是它自己的套接字，日志就写进了网络连接
        // （实测：Mihomo 不给输出时出口核对反复报 HTTP 502，给了就不再出现，见 docs/09）。
        output = outputPath is not null
            ? File.OpenHandle(outputPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)
            : File.OpenHandle(@"\\.\NUL", FileMode.Open, FileAccess.Write, FileShare.ReadWrite);

        SafeFileHandle? stdout = output; // 交给子进程的输出句柄
        if (stdout is not null)
        {
            ThrowIf(!SetHandleInformation(stdout, HandleFlagInherit, HandleFlagInherit), "SetHandleInformation");
            IntPtr size = IntPtr.Zero; // 属性列表大小
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            attributes = Marshal.AllocHGlobal(size);
            ThrowIf(!InitializeProcThreadAttributeList(attributes, 1, 0, ref size), "InitializeProcThreadAttributeList");
            handleSlot = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(handleSlot, stdout.DangerousGetHandle());
            ThrowIf(!UpdateProcThreadAttribute(attributes, 0, new IntPtr(ProcThreadAttributeHandleList), handleSlot,
                new IntPtr(IntPtr.Size), IntPtr.Zero, IntPtr.Zero), "UpdateProcThreadAttribute");
            startup.Info.Size = Marshal.SizeOf<StartupInfoEx>();
            startup.Info.Flags = StartfUseStdHandles;
            startup.Info.StdOutput = stdout.DangerousGetHandle();
            startup.Info.StdError = stdout.DangerousGetHandle();
            startup.AttributeList = attributes;
            flags |= ExtendedStartupInfoPresent;
            inherit = true;
        }

        // 服务模式以控制台用户身份创建（session 0 的 SYSTEM 不能直接给用户跑浏览器）。
        Dictionary<string, string> variables = new(StringComparer.OrdinalIgnoreCase); // 新进程的环境变量
        if (userToken is not null)
        {
            ThrowIf(!CreateEnvironmentBlock(out environment, userToken, false), "CreateEnvironmentBlock");
            try
            {
                ReadBlock(environment, variables);
            }
            finally
            {
                DestroyEnvironmentBlock(environment);
            }
        }
        else
        {
            foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
            {
                variables[(string)entry.Key] = (string?)entry.Value ?? "";
            }
        }

        foreach (KeyValuePair<string, string> pair in extraEnvironment ?? new Dictionary<string, string>())
        {
            variables[pair.Key] = pair.Value;
        }

        IntPtr block = BuildBlock(variables); // 环境块（含密文配置，用完清零）
        try
        {
            created = userToken is not null
                ? CreateProcessAsUserW(userToken, path, commandLine, IntPtr.Zero, IntPtr.Zero, inherit, flags,
                    block, Path.GetDirectoryName(path), in startup, out process)
                : CreateProcessW(path, commandLine, IntPtr.Zero, IntPtr.Zero, inherit, flags, block,
                    Path.GetDirectoryName(path), in startup, out process);
        }
        finally
        {
            FreeBlock(block);
            if (attributes != IntPtr.Zero)
            {
                DeleteProcThreadAttributeList(attributes);
                Marshal.FreeHGlobal(attributes);
            }

            if (handleSlot != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(handleSlot);
            }

            output?.Dispose(); // 子进程已有自己的副本
        }

        ThrowIf(!created, $"创建进程 {path}");

        // 先入 Job 再恢复；入 Job 失败就结束它，绝不让它在 Job 外运行。
        try
        {
            if (!AssignProcessToJobObject(job, process.Process))
            {
                int error = Marshal.GetLastWin32Error(); // 失败原因
                TerminateProcess(process.Process, 1);
                throw new Win32Exception(error, "AssignProcessToJobObject");
            }

            ResumeThread(process.Thread);
            return process.ProcessId;
        }
        finally
        {
            CloseHandle(process.Process);
            CloseHandle(process.Thread);
        }
    }

    /// <summary>关闭 Job（KILL_ON_JOB_CLOSE 结束全部成员）并停止完成端口线程。</summary>
    public void Dispose()
    {
        job.Dispose();
        PostQueuedCompletionStatus(port, 0, new UIntPtr(QuitKey), IntPtr.Zero);
        portThread.Join(1000);
        port.Dispose();
    }

    /// <summary>完成端口线程：把成员退出消息转给回调。</summary>
    private void PortLoop()
    {
        while (GetQueuedCompletionStatus(port, out uint message, out UIntPtr key, out IntPtr overlapped, uint.MaxValue))
        {
            if (key.ToUInt32() == QuitKey)
            {
                return;
            }

            if (message == MsgExitProcess || message == MsgAbnormalExitProcess)
            {
                onExit((int)overlapped, message == MsgAbnormalExitProcess);
            }
        }
    }

    /// <summary>把系统环境块（UTF-16，双零结尾）读进字典。</summary>
    /// <param name="block">环境块指针。</param>
    /// <param name="into">目标字典。</param>
    private static void ReadBlock(IntPtr block, Dictionary<string, string> into)
    {
        IntPtr cursor = block; // 当前位置
        while (true)
        {
            string entry = Marshal.PtrToStringUni(cursor) ?? ""; // 一条 名=值
            if (entry.Length == 0)
            {
                return;
            }

            int split = entry.IndexOf('=', 1); // 跳过以 = 开头的盘符变量
            if (split > 0)
            {
                into[entry[..split]] = entry[(split + 1)..];
            }

            cursor += (entry.Length + 1) * 2;
        }
    }

    /// <summary>按 Windows 要求（按名字排序、UTF-16、双零结尾）生成环境块。</summary>
    /// <param name="variables">变量。</param>
    /// <returns>非托管内存，必须用 <see cref="FreeBlock"/> 释放。</returns>
    private static IntPtr BuildBlock(Dictionary<string, string> variables)
    {
        StringBuilder text = new(); // 块内容
        foreach (KeyValuePair<string, string> pair in variables.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            text.Append(pair.Key).Append('=').Append(pair.Value).Append('\0');
        }

        text.Append('\0');
        char[] chars = new char[text.Length]; // 字符副本
        text.CopyTo(0, chars, 0, chars.Length);
        text.Clear();
        IntPtr block = Marshal.AllocHGlobal(chars.Length * 2 + 4); // 非托管块
        Marshal.Copy(chars, 0, block, chars.Length);
        Marshal.WriteInt32(block, chars.Length * 2, 0);
        Array.Clear(chars);
        return block;
    }

    /// <summary>清零并释放环境块。</summary>
    /// <param name="block">环境块。</param>
    private static void FreeBlock(IntPtr block)
    {
        int length = 0; // 字节长度（到双零为止）
        while (Marshal.ReadInt32(block, length) != 0)
        {
            length += 2;
        }

        for (int i = 0; i < length; i++)
        {
            Marshal.WriteByte(block, i, 0);
        }

        Marshal.FreeHGlobal(block);
    }

    /// <summary>条件成立时抛出带系统错误码的异常。</summary>
    /// <param name="failed">是否失败。</param>
    /// <param name="what">调用名。</param>
    private static void ThrowIf(bool failed, string what)
    {
        if (failed)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), what);
        }
    }

    // x64 的 JOBOBJECT_EXTENDED_LIMIT_INFORMATION（只用 BasicLimitInformation.LimitFlags）。
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct ExtendedLimits
    {
        [FieldOffset(16)] public uint LimitFlags; // 限制标志
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AssociatePort
    {
        public IntPtr Key; // 完成键
        public IntPtr Port; // 完成端口句柄
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size; // 结构大小
        public string? Reserved; // 保留
        public string? Desktop; // 桌面
        public string? Title; // 标题
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags; // 窗口参数
        public short ShowWindow, Reserved2; // 显示方式
        public IntPtr Reserved3, StdInput, StdOutput, StdError; // 句柄
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfoEx
    {
        public StartupInfo Info; // 基本启动信息
        public IntPtr AttributeList; // 属性列表
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process; // 进程句柄
        public IntPtr Thread; // 主线程句柄
        public int ProcessId; // PID
        public int ThreadId; // TID
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObjectW(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, in ExtendedLimits info, int size);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, in AssociatePort info, int size);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int infoClass, byte[] info, int size,
        IntPtr returned);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateIoCompletionPort(IntPtr file, IntPtr existing, UIntPtr key, uint threads);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetQueuedCompletionStatus(SafeFileHandle port, out uint bytes, out UIntPtr key,
        out IntPtr overlapped, uint timeout);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool PostQueuedCompletionStatus(SafeFileHandle port, uint bytes, UIntPtr key, IntPtr overlapped);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string application, StringBuilder commandLine, IntPtr processAttributes,
        IntPtr threadAttributes, bool inherit, uint flags, IntPtr environment, string? directory,
        in StartupInfoEx startup, out ProcessInformation info);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessAsUserW(SafeAccessTokenHandle token, string application,
        StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes, bool inherit, uint flags,
        IntPtr environment, string? directory, in StartupInfoEx startup, out ProcessInformation info);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool SetHandleInformation(SafeHandle handle, uint mask, uint flags);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value,
        IntPtr size, IntPtr previous, IntPtr returnSize);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);

    [DllImport("userenv.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateEnvironmentBlock(out IntPtr environment, SafeAccessTokenHandle token, bool inherit);

    [DllImport("userenv.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool DestroyEnvironmentBlock(IntPtr environment);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern uint ResumeThread(IntPtr thread);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
