using System.IO;
using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

namespace AirLite.Gui;

/// <summary>
/// Guard 管道客户端（命令行和界面共用）：一次连接一行请求、一行响应（UTF-8 JSON）。
/// 正式管道名时会核对服务端进程就是 AirLiteGuard 服务，防止被抢注的假服务端冒充。
/// </summary>
internal static class GuardClient
{
    /// <summary>Guard 服务名。</summary>
    public const string ServiceName = "AirLiteGuard"; // Guard 服务名

    /// <summary>正式管道名。</summary>
    public const string DefaultPipe = PipePolicy.ProductionPipe; // 正式管道名

    /// <summary>当前使用的管道名；界面启动时由 --pipe 决定。</summary>
    public static string PipeName { get; set; } = DefaultPipe;

    /// <summary>管道名转成能放进文件名、内核对象名的标记（怪字符换成下划线）：本机各实例的界面文件、锁按它分开。</summary>
    public static string PipeTag => new(PipeName.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());

    /// <summary>连管道、核对服务端身份、发一行请求、读一行响应。</summary>
    /// <param name="request">请求。</param>
    /// <param name="pipeName">管道名；null 用 <see cref="PipeName"/>。</param>
    /// <param name="timeoutMs">整个调用的超时毫秒；0 表示不限（工作区关闭最多约 13 秒，所以不设默认值）。</param>
    /// <param name="notice">开发管道不核对身份时的提示回调（命令行用来写到错误输出）。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>响应文本（一行 JSON）。</returns>
    public static async Task<string> CallRawAsync(
        JsonObject request, string? pipeName = null, int timeoutMs = 0, Action<string>? notice = null,
        CancellationToken token = default)
    {
        string name = pipeName ?? PipeName; // 管道名
        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(token); // 超时取消源
        if (timeoutMs > 0)
        {
            cts.CancelAfter(timeoutMs);
        }

        try
        {
            using NamedPipeClientStream pipe = new(".", name, PipeDirection.InOut, PipeOptions.Asynchronous); // 管道
            await pipe.ConnectAsync(3000, cts.Token).ConfigureAwait(false);

            // 正式管道：服务端进程必须就是 AirLiteGuard 服务的进程，否则可能是抢注的假服务端。
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint serverPid))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "GetNamedPipeServerProcessId");
            }

            if (!PipePolicy.IsDevPipe(name)) // 管道名不分大小写：除开发管道外一律核对，别名写法也逃不掉
            {
                uint servicePid; // 服务进程；服务没装或打不开时为 0，任何服务端都算冒充
                try
                {
                    servicePid = ServicePid();
                }
                catch (Win32Exception)
                {
                    servicePid = 0;
                }

                if (serverPid != servicePid)
                {
                    throw new InvalidOperationException(
                        $"管道服务端 pid={serverPid} 不是 {ServiceName} 服务（pid={servicePid}），拒绝通信");
                }
            }
            else
            {
                notice?.Invoke($"开发管道 {name}：不核对服务端身份（服务端 pid={serverPid}）");
            }

            byte[] bytes = Encoding.UTF8.GetBytes(request.ToJsonString() + "\n"); // 请求
            await pipe.WriteAsync(bytes, cts.Token).ConfigureAwait(false);
            await pipe.FlushAsync(cts.Token).ConfigureAwait(false);
            using StreamReader reader = new(pipe, Encoding.UTF8); // 读响应
            string? line = await reader.ReadLineAsync(cts.Token).ConfigureAwait(false); // 响应行
            return line ?? throw new IOException("Guard 没有响应");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException($"连接 Guard 超时（管道 {name}）");
        }
    }

    /// <summary>发一条命令并解析响应：成功返回 data，失败抛 <see cref="GuardException"/>。</summary>
    /// <param name="request">请求。</param>
    /// <param name="timeoutMs">超时毫秒，0 不限。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>响应里的 data（可能为 null）。</returns>
    public static async Task<JsonNode?> CallAsync(JsonObject request, int timeoutMs = 0, CancellationToken token = default)
    {
        string text; // 统一处理界面命令、状态长连接、更新和隧道面板的管道错误
        try
        {
            text = await CallRawAsync(request, null, timeoutMs, null, token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is TimeoutException or IOException or Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        {
            throw new GuardException(error switch
            {
                TimeoutException => "连接后台服务超时，请稍后重试。",
                IOException => "与后台服务的连接已断开，请稍后重试。",
                InvalidOperationException when error.Message.Contains("拒绝通信") => "无法确认后台服务身份，已停止通信。",
                UnauthorizedAccessException => "没有连接后台服务的权限。",
                _ => "无法连接后台服务，请确认服务正在运行。",
            });
        }
        JsonNode? node; // 响应 JSON
        try
        {
            node = JsonNode.Parse(text);
        }
        catch (System.Text.Json.JsonException)
        {
            throw new GuardException("Guard 返回的不是 JSON");
        }

        if (node is not JsonObject obj)
        {
            throw new GuardException("Guard 返回格式不对");
        }

        if (obj["ok"]?.GetValue<bool>() != true)
        {
            string? reason = obj["error"]?.ToString(); // 兼容尚未升级、直接回传系统异常的服务
            throw new GuardException(reason?.Any(ch => ch is >= '一' and <= '鿿') == true
                ? reason : "后台服务未能完成操作，请稍后重试。");
        }

        return obj["data"];
    }

    /// <summary>查询 AirLiteGuard 服务当前进程 PID；服务没运行返回 0。</summary>
    /// <returns>PID。</returns>
    private static uint ServicePid()
    {
        IntPtr manager = OpenSCManagerW(null, null, 0x1); // SC_MANAGER_CONNECT
        if (manager == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "OpenSCManagerW");
        }

        try
        {
            IntPtr service = OpenServiceW(manager, ServiceName, 0x4); // SERVICE_QUERY_STATUS
            if (service == IntPtr.Zero)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"打开服务 {ServiceName}");
            }

            try
            {
                byte[] buffer = new byte[36]; // SERVICE_STATUS_PROCESS
                if (!QueryServiceStatusEx(service, 0, buffer, buffer.Length, out _))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "QueryServiceStatusEx");
                }

                return BitConverter.ToUInt32(buffer, 28);
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(manager);
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafeHandle pipe, out uint pid);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr manager, string name, uint access);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool QueryServiceStatusEx(IntPtr service, int level, byte[] buffer, int size, out int needed);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}

/// <summary>Guard 返回 ok=false（或响应格式不对）时抛出，Message 是给人看的中文说明。</summary>
internal sealed class GuardException : Exception
{
    /// <summary>创建异常。</summary>
    /// <param name="message">中文说明。</param>
    public GuardException(string message) : base(message)
    {
    }
}
