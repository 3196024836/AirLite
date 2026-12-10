using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;

using Microsoft.Win32.SafeHandles;

namespace Airlite.Guard;

/// <summary>服务模式下取当前控制台登录用户的令牌，用来以该用户身份启动业务进程（需要 SYSTEM）。</summary>
internal static class UserSession
{
    /// <summary>判断当前进程是否以 LocalSystem 运行。</summary>
    /// <returns>是 SYSTEM 返回 true。</returns>
    public static bool IsSystem()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent(); // 当前身份
        return identity.User?.IsWellKnown(WellKnownSidType.LocalSystemSid) == true;
    }

    /// <summary>取活动控制台会话的用户令牌。</summary>
    /// <returns>主令牌；调用方负责释放。</returns>
    public static SafeAccessTokenHandle ConsoleUserToken()
    {
        uint session = WTSGetActiveConsoleSessionId(); // 控制台会话
        if (session == 0xFFFFFFFF)
        {
            throw new InvalidOperationException("没有活动的控制台会话");
        }

        if (!WTSQueryUserToken(session, out SafeAccessTokenHandle token))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "WTSQueryUserToken");
        }

        return token;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool WTSQueryUserToken(uint session, out SafeAccessTokenHandle token);
}
