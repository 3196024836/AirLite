using System.ComponentModel;
using System.IO;
using System.Text.Json.Nodes;
using AirLite.Gui.Cloud;

namespace AirLite.Gui;

/// <summary>
/// 更新的路线二通道：用 <see cref="GuardClient"/> 把请求发给 Guard 服务（update.* 命令），
/// 因为控制台受 WFP 限制只能走本机代理，而 Guard 不受限制。
/// </summary>
internal sealed class GuardUpdateChannel : IGuardUpdateChannel
{
    /// <summary>查下载进度的间隔（毫秒）：进度在 Guard 进程里，只能隔一会儿问一次。</summary>
    private const int PollMs = 500; // 进度查询间隔

    /// <summary>小请求的超时（毫秒）：经节点时 Guard 要先等临时线路建好（最长 60 秒），再逐个节点重试，所以给得宽。</summary>
    private const int FetchTimeoutMs = 45_000; // 小请求超时

    /// <summary>经节点的小请求超时（毫秒）：临时线路建立可能要几十秒，节点之间还要逐个重试。</summary>
    private const int NodeFetchTimeoutMs = 180_000; // 经节点的小请求超时

    /// <summary>取 Guard 命令里 via 字段的值。</summary>
    /// <param name="viaNode">是否经节点。</param>
    /// <returns>"node" 或 "direct"。</returns>
    private static string ViaName(bool viaNode) => viaNode ? "node" : "direct";

    /// <inheritdoc />
    public async Task<GuardFetchResult> FetchAsync(string url, bool follow, bool viaNode, CancellationToken token)
    {
        JsonObject request = new() { ["cmd"] = "update.fetch", ["url"] = url, ["follow"] = follow, ["via"] = ViaName(viaNode) }; // 请求
        JsonNode? data = await CallAsync(request, viaNode ? NodeFetchTimeoutMs : FetchTimeoutMs, token).ConfigureAwait(false); // 响应数据
        int status = data?["status"]?.GetValue<int>() ?? 0; // 状态码
        string? location = data?["location"]?.GetValue<string>(); // 跳转地址
        string text = data?["text"]?.GetValue<string>() ?? string.Empty; // 正文
        return new GuardFetchResult(status, location, text);
    }

    /// <inheritdoc />
    public async Task<string> DownloadAsync(
        string url, string name, string sha256, long maxBytes, bool viaNode, IProgress<GuardDownloadTick>? progress, CancellationToken token)
    {
        JsonObject start = new()
        {
            ["cmd"] = "update.start", ["url"] = url, ["name"] = name, ["sha256"] = sha256, ["maxBytes"] = maxBytes, ["via"] = ViaName(viaNode),
        }; // 开始下载请求
        await CallAsync(start, 10_000, token).ConfigureAwait(false);
        try
        {
            while (true)
            {
                await Task.Delay(PollMs, token).ConfigureAwait(false);
                JsonNode? data = await CallAsync(new JsonObject { ["cmd"] = "update.status" }, 10_000, token).ConfigureAwait(false); // 当前状态
                string state = data?["state"]?.GetValue<string>() ?? "idle"; // 状态名
                progress?.Report(new GuardDownloadTick(data?["bytes"]?.GetValue<long>() ?? 0, data?["total"]?.GetValue<long>() ?? 0));
                switch (state)
                {
                    case "done":
                        return data?["path"]?.GetValue<string>() ?? throw new CloudException("Guard 没有返回安装包路径");
                    case "failed":
                        throw new CloudException(data?["error"]?.GetValue<string>() ?? "Guard 下载失败");
                    case "cancelled":
                    case "idle":
                        throw new CloudException("Guard 下载被中止");
                }
            }
        }
        catch (OperationCanceledException)
        {
            await TryCancelAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>通知 Guard 取消下载并清理临时文件；通知不到也不报错（Guard 下次开始下载时会清理）。</summary>
    /// <returns>任务。</returns>
    private static async Task TryCancelAsync()
    {
        try
        {
            await GuardClient.CallAsync(new JsonObject { ["cmd"] = "update.cancel" }, 8_000, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsGuardFailure(ex))
        {
            // 通知失败就算了
        }
    }

    /// <summary>发一条命令，把各种连接/协议错误统一转成 <see cref="CloudException"/>（带“Guard”字样，便于诊断）。</summary>
    /// <param name="request">请求。</param>
    /// <param name="timeoutMs">超时毫秒。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>响应里的 data。</returns>
    private static async Task<JsonNode?> CallAsync(JsonObject request, int timeoutMs, CancellationToken token)
    {
        try
        {
            return await GuardClient.CallAsync(request, timeoutMs, token).ConfigureAwait(false);
        }
        catch (GuardException ex)
        {
            throw new CloudException(ex.Message, ex);
        }
        catch (Exception ex) when (IsGuardFailure(ex))
        {
            throw new CloudException("与 Guard 服务通信失败，请稍后重试。", ex);
        }
    }

    /// <summary>是不是“Guard 没连上/通信出错”这类异常。</summary>
    /// <param name="ex">异常。</param>
    /// <returns>是返回 true。</returns>
    private static bool IsGuardFailure(Exception ex)
    {
        return ex is GuardException or IOException or TimeoutException or InvalidOperationException or Win32Exception or System.Text.Json.JsonException;
    }
}
