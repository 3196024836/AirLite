using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;

namespace AirLite.Gui.Pages;

/// <summary>
/// 反代页“Cloudflare 隧道”方式下的一键面板：点一下由 Guard 下载 cloudflared（校验 SHA-256）并启动免费随机域名隧道，
/// 这里显示进度和地址（一键复制）。地址每次启动都会变。
/// 状态不靠定时轮询：面板可见时对 Guard 发一个“等变化”的状态查询（长连接式，状态一变就返回），页面离开就取消。
/// </summary>
internal sealed class CloudflaredPanel : StackPanel
{
    private readonly TextBlock txtState = Ui.Text("未启动", 13, Tone.Muted); // 状态文字
    private readonly TextBlock txtUrl = Ui.Text("", 14, null, true); // 隧道地址
    private readonly TextBlock txtVolatile = Ui.Text("免费随机域名，每次启动都会变；换了地址要重新告诉别的设备。", 12, Tone.Muted); // 提示
    private readonly TextBlock txtProgress = Ui.Text("", 12, Tone.Muted); // 下载进度文字
    private readonly ProgressBar bar = new() { Minimum = 0, Maximum = 1, Height = 6, Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed }; // 下载进度条
    private readonly Button start; // 启动 / 重启
    private readonly Button stop; // 停止
    private readonly Button copy; // 复制地址
    private CancellationTokenSource? watch; // 正在监听状态的取消源
    private bool wanted; // 当前方式是 Cloudflare（需要监听）
    private int lastGeneration = -1; // 上次看到的地址代数
    private string currentUrl = ""; // 当前地址

    /// <summary>建面板。</summary>
    public CloudflaredPanel()
    {
        Margin = new Thickness(0, 0, 0, 16);
        Visibility = Visibility.Collapsed;
        Ui.Ids(txtState, "txtCloudflaredState", "隧道状态");
        Ui.Ids(txtUrl, "txtCloudflaredUrl", "隧道地址");
        Ui.Ids(txtVolatile, "txtCloudflaredVolatile", "地址每次启动会变");
        Ui.Ids(txtProgress, "txtCloudflaredProgress", "下载进度文字");
        Ui.Ids(bar, "barCloudflared", "下载进度");
        txtUrl.Margin = new Thickness(0, 8, 0, 0);
        txtUrl.Visibility = Visibility.Collapsed;
        txtProgress.Visibility = Visibility.Collapsed;
        start = Kit.Button("", "启动隧道", "btnCloudflaredStart", async (_, _) => await StartAsync(), "PrimaryButton");
        stop = Kit.Button("", "停止隧道", "btnCloudflaredStop", async (_, _) => await StopAsync());
        copy = Kit.Button("", "复制地址", "btnCloudflaredCopy", (_, _) => CopyUrl());
        StackPanel buttons = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) }; // 按钮行
        foreach (Button button in new[] { start, stop, copy })
        {
            button.Margin = new Thickness(0, 0, 8, 0);
            buttons.Children.Add(button);
        }

        Children.Add(txtState);
        Children.Add(bar);
        Children.Add(txtProgress);
        Children.Add(txtUrl);
        Children.Add(txtVolatile);
        Children.Add(buttons);
        Render(null);
        Loaded += (_, _) => Watch();
        Unloaded += (_, _) => StopWatching();
    }

    /// <summary>当前方式是不是 Cloudflare：是就显示并开始监听状态，否则隐藏并停止监听。</summary>
    /// <param name="isCloudflare">是否 Cloudflare 方式。</param>
    public void Show(bool isCloudflare)
    {
        wanted = isCloudflare;
        Visibility = isCloudflare ? Visibility.Visible : Visibility.Collapsed;
        if (isCloudflare)
        {
            Watch();
        }
        else
        {
            StopWatching();
        }
    }

    /// <summary>开始监听 Guard 的状态变化（已在监听就什么也不做）。</summary>
    private void Watch()
    {
        if (!wanted || watch is not null)
        {
            return;
        }

        watch = new CancellationTokenSource();
        _ = WatchAsync(watch.Token);
    }

    /// <summary>停止监听。</summary>
    private void StopWatching()
    {
        watch?.Cancel();
        watch = null;
    }

    /// <summary>监听循环：每次向 Guard 要“比我上次看到的更新的状态”，Guard 在状态变化或 20 秒到了才返回。</summary>
    /// <param name="token">取消令牌。</param>
    /// <returns>异步任务。</returns>
    private async Task WatchAsync(CancellationToken token)
    {
        long since = -1; // 上次看到的变化序号；-1 表示立刻要一次当前状态
        while (!token.IsCancellationRequested)
        {
            try
            {
                JsonNode? data = await GuardClient.CallAsync(
                    new JsonObject { ["cmd"] = "cloudflared.status", ["since"] = since, ["waitMs"] = 20_000 }, 30_000, token); // 状态
                since = data?["seq"]?.GetValue<long>() ?? -1;
                Render(data);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                since = -1;
                txtState.Text = $"连不上 Guard：{e.Message}";
                try
                {
                    await Task.Delay(3000, token); // 出错后的退避重连，不是轮询
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    /// <summary>按状态更新界面。</summary>
    /// <param name="data">cloudflared.status 的结果；null 画“未启动”。</param>
    private void Render(JsonNode? data)
    {
        string state = data.S("state"); // 状态
        if (state.Length == 0)
        {
            state = "idle";
        }

        string url = data.S("url"); // 地址
        int generation = data.I("generation", 0); // 地址代数
        bool busy = state is "downloading" or "verifying" or "starting"; // 正在忙
        txtState.Text = state switch
        {
            "downloading" => "正在下载 cloudflared…",
            "verifying" => "正在校验 SHA-256…",
            "starting" => "正在启动隧道，等待 Cloudflare 分配地址…",
            "running" => "运行中",
            "failed" => $"失败：{data.S("error")}",
            _ => "未启动",
        };
        txtState.Paint(TextBlock.ForegroundProperty, (state == "running" ? Tone.Ok : state == "failed" ? Tone.Bad : Tone.Muted).Ink);

        long total = data is null ? 0 : data["total"]?.GetValue<long>() ?? 0; // 总字节
        long bytes = data is null ? 0 : data["bytes"]?.GetValue<long>() ?? 0; // 已下载
        bar.Visibility = state is "downloading" or "verifying" ? Visibility.Visible : Visibility.Collapsed;
        bar.IsIndeterminate = state == "verifying" || (state == "downloading" && total <= 0);
        bar.Value = total > 0 ? Math.Min(1.0, (double)bytes / total) : 0;
        txtProgress.Visibility = bar.Visibility;
        txtProgress.Text = state == "downloading"
            ? total > 0 ? string.Create(CultureInfo.InvariantCulture, $"{bytes / 1048576.0:0.0} / {total / 1048576.0:0.0} MB（{100.0 * bytes / total:0}%）") : string.Create(CultureInfo.InvariantCulture, $"{bytes / 1048576.0:0.0} MB")
            : "";

        currentUrl = state == "running" ? url : "";
        txtUrl.Text = currentUrl;
        txtUrl.Visibility = currentUrl.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        copy.IsEnabled = currentUrl.Length > 0;
        start.IsEnabled = !busy;
        stop.IsEnabled = state != "idle";
        start.Content = Kit.Label("", state == "running" ? "重启（换新地址）" : "启动隧道");
        if (state == "running" && lastGeneration >= 0 && generation != lastGeneration)
        {
            MainWindow.Current.Info("隧道地址已更新，请重新复制。");
        }

        lastGeneration = generation;
    }

    /// <summary>点启动 / 重启。</summary>
    /// <returns>异步任务。</returns>
    private async Task StartAsync()
    {
        if (await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "cloudflared.start" }) is { } data)
        {
            Render(data);
        }
    }

    /// <summary>点停止。</summary>
    /// <returns>异步任务。</returns>
    private async Task StopAsync()
    {
        if (await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "cloudflared.stop" }) is { } data)
        {
            Render(data);
        }
    }

    /// <summary>复制地址（地址不是密钥，直接放剪贴板）。</summary>
    private void CopyUrl()
    {
        if (currentUrl.Length == 0)
        {
            return;
        }

        try
        {
            Clipboard.SetText(currentUrl);
            MainWindow.Current.Info("隧道地址已复制。");
        }
        catch (COMException)
        {
            MainWindow.Current.ReportError("剪贴板正被别的程序占用，请再点一次。");
        }
    }
}
