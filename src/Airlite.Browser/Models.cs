using System.Text.Json.Nodes;

namespace Airlite.Browser;

/// <summary>工作区会话参数（来自 Guard 的 browser.session）。代理密码只在内存里。</summary>
/// <param name="Name">工作区名。</param>
/// <param name="Color">工作区颜色（#RRGGBB）。</param>
/// <param name="ProxyPort">代理端口。</param>
/// <param name="ProxyUser">代理账号。</param>
/// <param name="ProxyPass">代理密码（只放内存）。</param>
/// <param name="UserDataDir">用户数据目录。</param>
/// <param name="DownloadsDir">下载目录。</param>
/// <param name="RuntimeDir">固定版运行时目录；null 用常青版。</param>
/// <param name="Language">语言。</param>
/// <param name="Timezone">IANA 时区名。</param>
/// <param name="HomeUrl">主页。</param>
/// <param name="TestUrls">测试钩子的 URL 列表；null 不启用。</param>
/// <param name="TestReport">测试报告文件。</param>
/// <param name="TestAutoReload">测试钩子：锁定恢复后自动点“重新加载”（只在 TestUrls 非空时有效）。</param>
/// <param name="CheckUrl">Claude 检测页地址。</param>
/// <param name="CheckTimeoutMs">Guard 等读数的上限（毫秒）。</param>
internal sealed record SessionInfo(
    string Name,
    string Color,
    int ProxyPort,
    string ProxyUser,
    string ProxyPass,
    string UserDataDir,
    string DownloadsDir,
    string? RuntimeDir,
    string Language,
    string Timezone,
    string HomeUrl,
    string[]? TestUrls,
    string? TestReport,
    bool TestAutoReload,
    string CheckUrl,
    int CheckTimeoutMs)
{
    /// <summary>从 data 对象解析。</summary>
    /// <param name="data">响应里的 data。</param>
    /// <returns>会话参数。</returns>
    public static SessionInfo Parse(JsonObject data)
    {
        string[]? urls = data["testUrls"] is JsonArray array
            ? array.Select(item => item!.GetValue<string>()).ToArray()
            : null; // 测试地址
        if (urls is { Length: 0 })
        {
            urls = null;
        }

        return new SessionInfo(
            data["name"]!.GetValue<string>(),
            data["color"]?.GetValue<string>() ?? "#4F8EF7",
            data["proxyPort"]!.GetValue<int>(),
            data["proxyUser"]!.GetValue<string>(),
            data["proxyPass"]!.GetValue<string>(),
            data["userDataDir"]!.GetValue<string>(),
            data["downloadsDir"]!.GetValue<string>(),
            data["runtimeDir"]?.GetValue<string>(),
            data["language"]?.GetValue<string>() ?? "en-US",
            data["timezone"]!.GetValue<string>(),
            data["homeUrl"]?.GetValue<string>() ?? "about:blank",
            urls,
            data["testReport"]?.GetValue<string>(),
            urls is not null && (data["testAutoReload"]?.GetValue<bool>() ?? false),
            data["checkUrl"]?.GetValue<string>() ?? "https://ip.net.coffee/claude/",
            data["checkTimeoutMs"]?.GetValue<int>() ?? 45_000);
    }
}

/// <summary>Guard 报告的工作区状态（browser.state）。</summary>
/// <param name="State">Open、Verifying、Checking 或 Locked（Closed 表示要求外壳退出）。</param>
/// <param name="Reason">人话原因。</param>
/// <param name="LockClass">Environment、Security 或 null。</param>
/// <param name="NeedsAck">是否需要在控制台确认。</param>
/// <param name="ExitIp">出口 IP。</param>
/// <param name="ExitCountry">出口国家。</param>
/// <param name="Kind">原因代号（claude-check、exit-ip 等）；放行时为 null。</param>
/// <param name="Navigate">Guard 要求新开标签打开的地址（反代授权页；只给一次）。</param>
/// <param name="Relay">本工作区是否开了反代。</param>
/// <param name="Theme">控制台当前主题（dark / light）；旧 Guard 不给时为 null，外壳保持原样。</param>
internal sealed record BrowserState(string State, string? Reason, string? LockClass, bool NeedsAck, string? ExitIp, string? ExitCountry, string? Kind = null,
    string? Navigate = null, bool Relay = false, string? Theme = null)
{
    /// <summary>是否已放行。</summary>
    public bool IsOpen => State == "Open";

    /// <summary>从 data 对象解析。</summary>
    /// <param name="data">响应里的 data。</param>
    /// <returns>状态。</returns>
    public static BrowserState Parse(JsonObject data)
    {
        return new BrowserState(
            data["state"]?.GetValue<string>() ?? "Locked",
            data["reason"]?.GetValue<string>(),
            data["lockClass"]?.GetValue<string>(),
            data["needsAck"]?.GetValue<bool>() ?? false,
            data["exitIp"]?.GetValue<string>(),
            data["exitCountry"]?.GetValue<string>(),
            data["kind"]?.GetValue<string>(),
            data["navigate"]?.GetValue<string>(),
            data["relay"]?.GetValue<bool>() ?? false,
            data["theme"]?.GetValue<string>() is "dark" or "light" ? data["theme"]!.GetValue<string>() : null);
    }

    /// <summary>连不上 Guard 时的锁定状态。</summary>
    /// <param name="detail">错误说明。</param>
    /// <returns>锁定状态。</returns>
    public static BrowserState Unreachable(string detail)
    {
        return new BrowserState("Locked", $"连不上 Guard（{detail}）", "Environment", false, null, null);
    }
}
