using System.Text.Json.Nodes;

namespace Airlite.Browser;

/// <summary>AirLite.Browser.exe 入口：向 Guard 取会话参数，启动工作区浏览器外壳。</summary>
internal static class Program
{
    /// <summary>程序入口。</summary>
    /// <param name="args">命令行：--workspace &lt;id&gt; --pipe &lt;管道名&gt; [--parent &lt;控制台容器窗口句柄&gt; | --hidden] [--theme dark|light]；或 --import &lt;id&gt; --pipe &lt;管道名&gt;。</param>
    /// <returns>0 正常；2 参数或会话错误。</returns>
    [STAThread]
    private static int Main(string[] args)
    {
        string? workspace = Option(args, "--workspace"); // 工作区 id
        string pipe = Option(args, "--pipe") ?? GuardClient.DefaultPipe; // 管道名
        if (Option(args, "--import") is { Length: > 0 })
        {
            // 导入模式（05 §6.3）：Guard 按 PID 认出本进程，参数从管道取。
            ApplicationConfiguration.Initialize();
            using ImportRunner runner = new(new GuardClient(pipe)); // 导入窗口
            Application.Run(runner);
            return runner.ExitCode;
        }

        long parent = long.TryParse(Option(args, "--parent"), out long handle) ? handle : 0; // 嵌入的容器窗口
        bool hidden = args.Contains("--hidden"); // 只做 Claude 检测：后台无窗口、不弹框
        if (string.IsNullOrEmpty(workspace))
        {
            MessageBox.Show("缺少 --workspace 参数。", "AirLite", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 2;
        }

        ApplicationConfiguration.Initialize();
        GuardClient guard = new(pipe); // Guard 客户端
        SessionInfo session; // 会话参数
        try
        {
            JsonObject response = guard.Call(new JsonObject { ["cmd"] = "browser.session", ["workspace"] = workspace }); // 响应
            if (response["ok"]?.GetValue<bool>() != true)
            {
                if (hidden)
                {
                    return 2;
                }

                MessageBox.Show(response["error"]?.GetValue<string>() ?? "Guard 拒绝了会话请求。", "AirLite", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 2;
            }

            session = SessionInfo.Parse(response["data"]!.AsObject());
        }
        catch (Exception) when (hidden)
        {
            return 2; // 后台检测：不弹框，Guard 到点按无法判定记下
        }
        catch (Exception error)
        {
            MessageBox.Show("无法从 Guard 取得会话参数：" + error.Message, "AirLite", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 2;
        }

        // 实验开关（开发用）：AIRLITE_BROWSER_TZ_MODE=env 时只设环境变量 TZ、不用 DevTools 覆盖。
        // 实测 TZ 对页面、Worker、Service Worker 都不生效（仍是系统时区），所以正式路径是 DevTools 覆盖，不设 TZ。
        if (Environment.GetEnvironmentVariable("AIRLITE_BROWSER_TZ_MODE") is "env")
        {
            Environment.SetEnvironmentVariable("TZ", session.Timezone);
        }

        Chrome.Use(Option(args, "--theme") == "dark"); // 开窗前定主题，第一帧就是对的颜色；运行中切换走 browser.state 的 theme
        Application.Run(new BrowserForm(session, guard, workspace, parent, hidden));
        return 0;
    }

    /// <summary>取命令行选项值。</summary>
    /// <param name="args">命令行。</param>
    /// <param name="name">选项名。</param>
    /// <returns>值；没有返回 null。</returns>
    private static string? Option(string[] args, string name)
    {
        int index = Array.IndexOf(args, name); // 位置
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }
}
