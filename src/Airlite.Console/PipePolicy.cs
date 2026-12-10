namespace AirLite.Gui;

/// <summary>
/// 管道名规则和命令行权限（纯逻辑，控制台、浏览器外壳、单元测试共用同一份源码）。
/// 不是开发管道的名字一律当正式管道：客户端要核对服务端是 AirLiteGuard 服务。
/// 正式 Guard 把"镜像路径 == 已安装 AirLite.exe"认作控制台角色，而同用户的任何程序都能启动 AirLite.exe 命令行，
/// 所以对正式管道只放行只读和收紧类命令（status、lock-all）；读密钥、确认告警等其余命令
/// 只给开发管道（AirLite.Guard.后缀）或已提权进程（管理员测试脚本，本来就是管理员角色）。
/// </summary>
internal static class PipePolicy
{
    /// <summary>正式管道名。</summary>
    public const string ProductionPipe = "AirLite.Guard"; // 正式管道名

    /// <summary>命令行能不能发这条命令。</summary>
    /// <param name="cmd">命令名。</param>
    /// <param name="pipeName">管道名。</param>
    /// <param name="elevated">当前进程是否已提权。</param>
    /// <returns>允许返回 true。</returns>
    public static bool IsAllowed(string cmd, string pipeName, bool elevated) =>
        cmd is "status" or "lock-all" || elevated || IsDevPipe(pipeName);

    /// <summary>
    /// 开发管道：正式名加点再加非空后缀（ASCII 字母、数字、下划线、连字符）。
    /// 管道名不分大小写，但带后缀的名字一定不是正式管道，所以只认这一种写法，别名、路径写法一律当正式管道。
    /// </summary>
    /// <param name="pipeName">管道名。</param>
    /// <returns>是开发管道返回 true。</returns>
    public static bool IsDevPipe(string pipeName)
    {
        const string prefix = ProductionPipe + "."; // 前缀
        return pipeName.StartsWith(prefix, StringComparison.Ordinal) && pipeName.Length > prefix.Length
            && pipeName[prefix.Length..].All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
    }
}
