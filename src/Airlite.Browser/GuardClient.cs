using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

namespace Airlite.Browser;

/// <summary>Guard 管道客户端：协议与 AirLite.exe 的 Call 一致，每次请求一个新连接。</summary>
internal sealed class GuardClient
{
    private const string ServiceName = "AirLiteGuard"; // Guard 服务名
    public const string DefaultPipe = "AirLite.Guard"; // 正式管道名

    private readonly string pipeName; // 管道名
    private bool devNoticed; // 开发管道提示是否已输出

    /// <summary>创建客户端。</summary>
    /// <param name="pipeName">管道名；正式名会核对服务端身份。</param>
    public GuardClient(string pipeName)
    {
        this.pipeName = pipeName;
    }

    /// <summary>连管道、核对服务端身份、发一行请求、读一行响应。</summary>
    /// <param name="request">请求。</param>
    /// <returns>响应对象。</returns>
    public JsonObject Call(JsonObject request)
    {
        using NamedPipeClientStream pipe = new(".", pipeName, PipeDirection.InOut); // 管道
        pipe.Connect(1500);

        // 正式管道：服务端进程必须就是 AirLiteGuard 服务的进程，否则可能是抢注的假服务端。
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint serverPid))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "GetNamedPipeServerProcessId");
        }

        if (!AirLite.Gui.PipePolicy.IsDevPipe(pipeName)) // 管道名不分大小写：除开发管道外一律核对，别名写法也逃不掉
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
                throw new InvalidOperationException($"管道服务端 pid={serverPid} 不是 {ServiceName} 服务（pid={servicePid}），拒绝通信");
            }
        }
        else if (!devNoticed)
        {
            devNoticed = true;
            Console.Error.WriteLine($"开发管道 {pipeName}：不核对服务端身份（服务端 pid={serverPid}）");
        }

        byte[] bytes = Encoding.UTF8.GetBytes(request.ToJsonString() + "\n"); // 请求
        pipe.Write(bytes);
        pipe.Flush();
        using StreamReader reader = new(pipe, Encoding.UTF8); // 读响应
        string line = reader.ReadLine() ?? throw new IOException("Guard 没有响应"); // 响应行
        return JsonNode.Parse(line)?.AsObject() ?? throw new InvalidDataException("响应不是 JSON 对象");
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
