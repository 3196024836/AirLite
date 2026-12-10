using System.IO;
using Microsoft.Win32;

namespace AirLite.Gui;

/// <summary>
/// 开机自启：写当前用户的 Run 项（HKCU\...\Run，值名 AirLite），开机后以 --background 启动，
/// 只进托盘、自动检测环境，通过了反代自动恢复。只给正式安装的控制台用：
/// 开发实例（--pipe 指定了别的管道）或从源码 bin 目录跑的程序不写，免得开机启动一个开发版。
/// </summary>
internal static class Autostart
{
    /// <summary>Run 项所在的键。</summary>
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run"; // Run 键

    /// <summary>值名。</summary>
    private const string ValueName = "AirLite"; // 值名

    /// <summary>后台启动参数。</summary>
    public const string BackgroundArg = "--background"; // 后台参数

    /// <summary>这个进程能不能管开机自启；不能时 <see cref="WhyNot"/> 说原因。</summary>
    public static bool Available => WhyNot.Length == 0;

    /// <summary>不能管开机自启的原因；能管为空串。</summary>
    public static string WhyNot =>
        GuardClient.PipeName != GuardClient.DefaultPipe ? "开发实例不写开机自启"
        : IsSourceBuild(Environment.ProcessPath ?? "") ? "从源码目录运行的程序不写开机自启（装好的版本才写）"
        : "";

    /// <summary>Run 项要写的命令行。</summary>
    public static string Command => $"\"{Environment.ProcessPath}\" {BackgroundArg}";

    /// <summary>现在开着没有（Run 项存在且指向本程序）。</summary>
    public static bool IsOn
    {
        get
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKey); // Run 键
            return key?.GetValue(ValueName) is string value && string.Equals(value, Command, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>程序路径是不是在源码的 bin 目录里（开发构建）。</summary>
    /// <param name="path">程序路径。</param>
    /// <returns>是开发构建返回 true。</returns>
    internal static bool IsSourceBuild(string path) =>
        path.Contains(@"\bin\Debug\", StringComparison.OrdinalIgnoreCase) || path.Contains(@"\bin\Release\", StringComparison.OrdinalIgnoreCase);

    /// <summary>开或关。</summary>
    /// <param name="on">开还是关。</param>
    public static void Set(bool on)
    {
        if (!Available)
        {
            throw new InvalidOperationException(WhyNot);
        }

        using RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey); // Run 键
        if (on)
        {
            key.SetValue(ValueName, Command, RegistryValueKind.String);
        }
        else
        {
            key.DeleteValue(ValueName, false);
        }
    }

    /// <summary>第一次运行正式版时默认打开（只做一次；之后尊重用户的选择）。</summary>
    public static void EnsureDefault()
    {
        if (!Available || UiPrefs.AutostartSeeded)
        {
            return;
        }

        try
        {
            Set(true);
            UiPrefs.MarkAutostartSeeded();
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            UiLog.Write("开机自启写不进去：" + error.Message);
        }
    }
}
