using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AirLite.Gui;

/// <summary>
/// 界面偏好：主题（跟随系统 / 深色 / 浅色）、“减少动效”和关窗口时缩到托盘还是退出。只影响本机界面，存在
/// %LOCALAPPDATA%\AirLite\Console\ui-prefs.json；读不了就用默认值（跟随系统、不减少）。
/// </summary>
internal static class UiPrefs
{
    /// <summary>偏好文件路径：正式管道用 ui-prefs.json（不变），开发/测试实例按管道名分开，免得改了正式版的主题和关窗行为。</summary>
    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AirLite", "Console",
        GuardClient.PipeName == GuardClient.DefaultPipe ? "ui-prefs.json" : $"ui-prefs-{GuardClient.PipeTag}.json");

    /// <summary>主题：system / dark / light。</summary>
    public static string Theme { get; private set; } = "system";

    /// <summary>手动开了减少动效。</summary>
    public static bool ReduceMotion { get; private set; }

    /// <summary>关窗口时缩到托盘（默认是）；否则直接退出（先锁定全部）。</summary>
    public static bool CloseToTray { get; private set; } = true;

    /// <summary>是否已经按默认打开过一次开机自启（之后用户关了就不再自动打开）。</summary>
    public static bool AutostartSeeded { get; private set; }

    /// <summary>用户打开了首页的「环境防护」（打开后自动检测修复；关掉会停掉浏览器和反代）。新装默认关，第一次由用户自己打开。</summary>
    public static bool Protection { get; private set; }

    /// <summary>偏好变了（主题或减少动效）。</summary>
    public static event Action? Changed;

    /// <summary>从文件读偏好。</summary>
    public static void Load()
    {
        try
        {
            JsonObject? data = JsonNode.Parse(File.ReadAllText(FilePath)) as JsonObject; // 文件内容
            string theme = data?["theme"]?.GetValue<string>() ?? "system"; // 主题
            Theme = theme is "dark" or "light" ? theme : "system";
            ReduceMotion = data?["reduceMotion"]?.GetValue<bool>() ?? false;
            CloseToTray = data?["closeToTray"]?.GetValue<bool>() ?? true;
            AutostartSeeded = data?["autostartSeeded"]?.GetValue<bool>() ?? false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            _ = error; // 没有文件或坏了：用默认值
        }
    }

    /// <summary>改主题并保存。</summary>
    /// <param name="theme">system / dark / light。</param>
    public static void SetTheme(string theme)
    {
        Theme = theme is "dark" or "light" ? theme : "system";
        Save();
    }

    /// <summary>改减少动效并保存。</summary>
    /// <param name="reduce">是否减少。</param>
    public static void SetReduceMotion(bool reduce)
    {
        ReduceMotion = reduce;
        Save();
    }

    /// <summary>改关窗口行为并保存。</summary>
    /// <param name="toTray">true 缩到托盘，false 退出。</param>
    public static void SetCloseToTray(bool toTray)
    {
        CloseToTray = toTray;
        Save();
    }

    /// <summary>记下“已按默认打开过开机自启”并保存。</summary>
    public static void MarkAutostartSeeded()
    {
        AutostartSeeded = true;
        Save();
    }

    /// <summary>只显示服务端已确认的开关，不能从旧的 UI 偏好恢复放行。</summary>
    public static void SyncProtection(bool on) => Protection = on;

    private static void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, new JsonObject { ["theme"] = Theme, ["reduceMotion"] = ReduceMotion, ["closeToTray"] = CloseToTray, ["autostartSeeded"] = AutostartSeeded }.ToJsonString());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            UiLog.Write("界面偏好写不进去：" + error.Message);
        }

        Changed?.Invoke();
    }
}
