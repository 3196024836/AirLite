using System.Text.Json;
using System.Text.Json.Nodes;

using Microsoft.Web.WebView2.Core;

namespace Airlite.Browser;

/// <summary>主窗口的时区覆盖和测试钩子（测试钩子只在 session 带 testUrls 时启用）。</summary>
internal sealed partial class BrowserForm
{
    private readonly HashSet<BrowserTab> awaitingRestore = []; // 刚点过“重新加载”、等页面加载完要记录的标签

    /// <summary>导航完成通知（测试钩子用）。</summary>
    private event Action<BrowserTab, CoreWebView2NavigationCompletedEventArgs>? NavigationDone;

    /// <summary>
    /// 用 DevTools 协议覆盖时区：页面用 Emulation.setTimezoneOverride，Worker 通过 Target.setAutoAttach
    /// （等待调试器）在脚本运行前对每个 Worker 会话同样覆盖。
    /// 实测依据：只设环境变量 TZ 的方案不覆盖页面、Worker、Service Worker；开发开关 AIRLITE_BROWSER_TZ_MODE=env 可关掉本覆盖做对照。
    /// </summary>
    /// <param name="core">浏览器核心。</param>
    /// <returns>异步任务。</returns>
    private async Task InstallTimezoneAsync(CoreWebView2 core)
    {
        if (Environment.GetEnvironmentVariable("AIRLITE_BROWSER_TZ_MODE") is "env")
        {
            return;
        }

        string zone = new JsonObject { ["timezoneId"] = timezone }.ToJsonString(); // 时区参数
        await core.CallDevToolsProtocolMethodAsync("Emulation.setTimezoneOverride", zone);
        core.GetDevToolsProtocolEventReceiver("Target.attachedToTarget").DevToolsProtocolEventReceived +=
            async (_, e) => await OnTargetAttachedAsync(core, e);
        await core.CallDevToolsProtocolMethodAsync("Target.setAutoAttach", AutoAttachParameters);
    }

    /// <summary>换时区（只改这个隔离浏览器，不动电脑时区）：所有标签页立即覆盖，之后新开的 Worker 也用新时区。
    /// 已经在跑的 Worker 保留旧值，所以调用方随后要重新加载检测页。</summary>
    /// <param name="zone">IANA 时区名。</param>
    /// <returns>异步任务。</returns>
    private async Task ChangeTimezoneAsync(string zone)
    {
        timezone = zone;
        LogRaw(new JsonObject { ["event"] = "tzChanged", ["zone"] = zone });
        if (Environment.GetEnvironmentVariable("AIRLITE_BROWSER_TZ_MODE") is "env")
        {
            return;
        }

        string parameters = new JsonObject { ["timezoneId"] = zone }.ToJsonString(); // 时区参数
        foreach (BrowserTab tab in tabs.Pages.ToList())
        {
            if (tab.View.CoreWebView2 is { } core)
            {
                try
                {
                    await core.CallDevToolsProtocolMethodAsync("Emulation.setTimezoneOverride", parameters);
                }
                catch (Exception error)
                {
                    LogRaw(new JsonObject { ["event"] = "tzChangeFailed", ["error"] = error.Message });
                }
            }
        }
    }

    private const string AutoAttachParameters = "{\"autoAttach\":true,\"waitForDebuggerOnStart\":true,\"flatten\":true}"; // 自动附加参数

    /// <summary>新 Worker（或跨进程子框架）附加后：先覆盖时区，再放行它运行。</summary>
    /// <param name="core">浏览器核心。</param>
    /// <param name="e">事件参数。</param>
    /// <returns>异步任务。</returns>
    private async Task OnTargetAttachedAsync(CoreWebView2 core, CoreWebView2DevToolsProtocolEventReceivedEventArgs e)
    {
        JsonObject parameters = JsonNode.Parse(e.ParameterObjectAsJson)!.AsObject(); // 事件参数
        string sessionId = parameters["sessionId"]!.GetValue<string>(); // 新会话
        bool waiting = parameters["waitingForDebugger"]?.GetValue<bool>() ?? false; // 是否在等调试器
        string type = parameters["targetInfo"]?["type"]?.GetValue<string>() ?? "?"; // 目标类型
        try
        {
            string zone = new JsonObject { ["timezoneId"] = timezone }.ToJsonString(); // 时区参数
            // 不对 service_worker 会话调用 Emulation：实测对它调用会让 Service Worker 注册失败（registration 为空）；
            // 不调用时 Service Worker 里的时区也等于覆盖值（推断：覆盖作用在同一渲染进程）。
            if (type != "service_worker")
            {
                await core.CallDevToolsProtocolMethodForSessionAsync(sessionId, "Emulation.setTimezoneOverride", zone);
            }

            LogRaw(new JsonObject { ["event"] = "tzAttached", ["type"] = type, ["waiting"] = waiting });
        }
        catch (Exception error)
        {
            LogRaw(new JsonObject { ["event"] = "tzAttachFailed", ["type"] = type, ["error"] = error.Message });
        }
        finally
        {
            if (waiting)
            {
                try
                {
                    await core.CallDevToolsProtocolMethodForSessionAsync(sessionId, "Runtime.runIfWaitingForDebugger", "{}");
                }
                catch (Exception error)
                {
                    LogRaw(new JsonObject { ["event"] = "tzRunFailed", ["type"] = type, ["error"] = error.Message });
                }
            }
        }
    }

    /// <summary>追加一行到测试报告（没有启用测试钩子时什么都不做）。</summary>
    /// <param name="line">一行 JSON 对象。</param>
    private void LogRaw(JsonObject line)
    {
        if (session.TestUrls is null || session.TestReport is null)
        {
            return;
        }

        lock (awaitingRestore)
        {
            File.AppendAllText(session.TestReport, line.ToJsonString() + "\n");
        }
    }

    /// <summary>记录锁定页、恢复这类事件到测试报告。</summary>
    /// <param name="kind">事件名。</param>
    /// <param name="tab">标签。</param>
    /// <param name="extra">附加说明。</param>
    private void LogEvent(string kind, BrowserTab tab, string? extra)
    {
        if (session.TestUrls is null)
        {
            return;
        }

        if (kind == "restore")
        {
            awaitingRestore.Add(tab);
        }

        LogRaw(new JsonObject
        {
            ["event"] = kind,
            ["state"] = state.State,
            ["realUrl"] = tab.RealUrl,
            ["extra"] = extra,
        });
    }

    /// <summary>读取页面 document.body.innerText 的前 8KB。</summary>
    /// <param name="core">浏览器核心。</param>
    /// <returns>文本。</returns>
    private static async Task<string> ReadBodyTextAsync(CoreWebView2 core)
    {
        string json = await core.ExecuteScriptAsync("document.body ? document.body.innerText.slice(0, 8192) : ''"); // 脚本结果（JSON 字符串）
        return JsonSerializer.Deserialize<string>(json) ?? string.Empty;
    }

    /// <summary>测试钩子：放行后依次打开每个 testUrls，加载完等 3 秒，把结果追加到报告。</summary>
    /// <returns>异步任务。</returns>
    private async Task RunTestHookAsync()
    {
        NavigationDone += OnTestNavigationDone;
        while (!state.IsOpen)
        {
            await Task.Delay(200);
        }

        foreach (string url in session.TestUrls!)
        {
            TaskCompletionSource<CoreWebView2NavigationCompletedEventArgs> done = new(); // 导航完成信号
            BrowserTab? target = null; // 本次的标签
            Action<BrowserTab, CoreWebView2NavigationCompletedEventArgs> waiter = (tab, args) =>
            {
                // 代理 407 挑战会让 WebView2 先报一次 HttpStatusCode=407 的完成事件，认证后自动重试，所以跳过 407
                if (tab == target && !tab.ShowingLock && args.HttpStatusCode != 407)
                {
                    done.TrySetResult(args);
                }
            }; // 等待导航完成
            NavigationDone += waiter;
            target = await AddTabAsync(url);
            Task finished = await Task.WhenAny(done.Task, Task.Delay(30000)); // 最多等 30 秒
            NavigationDone -= waiter;
            bool completed = finished == done.Task; // 是否在时限内完成
            await Task.Delay(3000);
            CoreWebView2 core = target.View.CoreWebView2; // 核心
            JsonObject line = new()
            {
                ["url"] = url,
                ["ok"] = completed && done.Task.Result.IsSuccess,
                ["httpStatus"] = completed ? done.Task.Result.HttpStatusCode : 0,
                ["title"] = core.DocumentTitle,
                ["text"] = await ReadBodyTextAsync(core),
            }; // 报告行
            LogRaw(line);
        }

        LogRaw(new JsonObject { ["done"] = true });
    }

    /// <summary>测试钩子：锁定页或恢复后的页面加载完，把页面文字记入报告。</summary>
    /// <param name="tab">标签。</param>
    /// <param name="e">事件参数。</param>
    private async void OnTestNavigationDone(BrowserTab tab, CoreWebView2NavigationCompletedEventArgs e)
    {
        try
        {
            if (tab.ShowingLock)
            {
                string text = await ReadBodyTextAsync(tab.View.CoreWebView2); // 锁定页文字
                bool hasButton = await tab.View.CoreWebView2.ExecuteScriptAsync("!!document.getElementById('reload')") == "true"; // 是否有重新加载按钮
                LogRaw(new JsonObject
                {
                    ["event"] = "lockText",
                    ["state"] = state.State,
                    ["text"] = text,
                    ["hasReloadButton"] = hasButton,
                });
                if (hasButton && session.TestAutoReload)
                {
                    // 测试钩子的自动化方式：session 带 testAutoReload=true 时，由页面里真的点一次按钮（走 WebMessage 通道）
                    await tab.View.CoreWebView2.ExecuteScriptAsync("document.getElementById('reload').click()");
                }
            }
            else if (awaitingRestore.Remove(tab))
            {
                LogRaw(new JsonObject
                {
                    ["event"] = "restoredPage",
                    ["url"] = tab.View.CoreWebView2.Source,
                    ["title"] = tab.View.CoreWebView2.DocumentTitle,
                    ["httpStatus"] = e.HttpStatusCode,
                    ["text"] = await ReadBodyTextAsync(tab.View.CoreWebView2),
                });
            }
        }
        catch (Exception error)
        {
            LogRaw(new JsonObject { ["event"] = "probeFailed", ["error"] = error.Message });
        }
    }
}
