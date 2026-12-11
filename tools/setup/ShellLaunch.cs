using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

/// <summary>以"登录用户（非管理员）"身份启动程序：安装器自己是管理员，升级完要把 AirLite 还给普通用户身份。</summary>
static class ShellLaunch
{
    private const uint ProcessQueryLimitedInformation = 0x1000; // 查询进程信息
    private const uint TokenDuplicate = 0x0002; // 复制令牌
    private const uint TokenAllAccess = 0xF01FF; // 复制出的令牌权限
    private const int SecurityImpersonation = 2; // 模拟级别
    private const int TokenPrimary = 1; // 主令牌

    /// <summary>用桌面外壳（explorer）进程的令牌启动程序，得到的是不提权的用户身份。</summary>
    /// <param name="exe">程序路径。</param>
    /// <param name="arguments">命令行参数（不含程序名）。</param>
    /// <param name="directory">工作目录。</param>
    /// <param name="error">失败原因；成功时为空。</param>
    /// <returns>启动成功时为 true。</returns>
    public static bool StartAsShellUser(string exe, string arguments, string directory, out string error)
    {
        error = "";
        IntPtr process = IntPtr.Zero; // 外壳进程句柄
        IntPtr token = IntPtr.Zero; // 外壳进程令牌
        IntPtr primary = IntPtr.Zero; // 复制出的主令牌
        try
        {
            IntPtr shell = GetShellWindow(); // 桌面窗口
            if (shell == IntPtr.Zero)
            {
                error = "找不到桌面外壳";
                return false;
            }
            GetWindowThreadProcessId(shell, out uint pid); // 外壳进程号
            process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
            if (process == IntPtr.Zero || !OpenProcessToken(process, TokenDuplicate, out token)
                || !DuplicateTokenEx(token, TokenAllAccess, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out primary))
            {
                error = new Win32Exception(Marshal.GetLastWin32Error()).Message;
                return false;
            }
            var startup = new StartupInfo { cb = Marshal.SizeOf<StartupInfo>() }; // 启动信息
            var command = new StringBuilder($"\"{exe}\" {arguments}"); // 命令行（API 要求可写缓冲）
            if (!CreateProcessWithTokenW(primary, 0, null, command, 0, IntPtr.Zero, directory, ref startup, out ProcessInformation info))
            {
                error = new Win32Exception(Marshal.GetLastWin32Error()).Message;
                return false;
            }
            CloseHandle(info.hProcess);
            CloseHandle(info.hThread);
            return true;
        }
        finally
        {
            foreach (IntPtr handle in new[] { primary, token, process }) // 要关闭的句柄
            {
                if (handle != IntPtr.Zero)
                {
                    CloseHandle(handle);
                }
            }
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int cb;
        public string? lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(IntPtr token, uint access, IntPtr attributes, int level, int type, out IntPtr result);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessWithTokenW(IntPtr token, int logonFlags, string? application, StringBuilder command,
        int flags, IntPtr environment, string directory, ref StartupInfo startup, out ProcessInformation info);
}
