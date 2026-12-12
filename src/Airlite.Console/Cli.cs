using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

namespace AirLite.Gui;

/// <summary>
/// 命令行模式（保持阶段 1 行为）：status|lock|ack|repair|raw|net-selftest。
/// 输出到标准输出和可选的 --out 文件；退出码 0 成功、2 Guard 返回失败、3 异常。
/// </summary>
internal static class Cli
{
    /// <summary>命令行模式能识别的命令。</summary>
    private static readonly string[] Commands = ["status", "lock", "ack", "repair", "raw", "net-selftest"]; // 命令列表

    /// <summary>第一个参数是不是命令行命令。</summary>
    /// <param name="args">命令行参数。</param>
    /// <returns>是命令行命令返回 true。</returns>
    public static bool IsCliCommand(string[] args) => args.Length > 0 && Array.IndexOf(Commands, args[0]) >= 0;

    /// <summary>运行命令行命令。</summary>
    /// <param name="args">命令行参数。</param>
    /// <returns>进程退出码。</returns>
    public static int Run(string[] args)
    {
        AttachParentConsole();
        try
        {
            Console.OutputEncoding = Encoding.UTF8;
        }
        catch (IOException)
        {
            // 没有控制台（输出被重定向）时设置编码会失败，忽略即可
        }

        string command = args[0]; // 命令
        string? outPath = Option(args, "--out"); // 结果文件
        try
        {
            string result = command switch
            {
                "status" => Call(args, new JsonObject { ["cmd"] = "status" }),
                "lock" => Call(args, new JsonObject { ["cmd"] = "lock-all" }),
                "ack" => Call(args, new JsonObject { ["cmd"] = "ack" }),
                "repair" => Call(args, new JsonObject { ["cmd"] = "repair" }),
                "raw" => Call(args, JsonNode.Parse(args[1] == "-" ? new StreamReader(Console.OpenStandardInput(), System.Text.Encoding.UTF8).ReadToEnd() : args[1])!.AsObject()), // "-"：从标准输入读（带机密的请求不进命令行）
                "net-selftest" => NetSelfTest(args),
                _ => throw new ArgumentException($"未知命令：{command}"),
            }; // 结果
            Emit(result, outPath);
            return result.Contains("\"ok\":false", StringComparison.Ordinal) ? 2 : 0;
        }
        catch (Exception error)
        {
            Emit(new JsonObject { ["ok"] = false, ["error"] = error.Message, ["client"] = "AirLite.exe" }.ToJsonString(), outPath);
            return 3;
        }
    }

    /// <summary>输出结果到标准输出和（可选）文件。</summary>
    /// <param name="text">文本。</param>
    /// <param name="outPath">结果文件，可空。</param>
    private static void Emit(string text, string? outPath)
    {
        Console.WriteLine(text);
        if (outPath is not null)
        {
            File.WriteAllText(outPath, text + "\n", new UTF8Encoding(false));
        }
    }

    /// <summary>同步调用管道（命令行模式不需要异步）。</summary>
    /// <param name="args">命令行参数（取 --pipe）。</param>
    /// <param name="request">请求。</param>
    /// <returns>响应文本。</returns>
    private static string Call(string[] args, JsonObject request)
    {
        string pipeName = Option(args, "--pipe") ?? GuardClient.DefaultPipe; // 管道名
        string cmd = request["cmd"]?.GetValue<string>() ?? ""; // 命令
        if (!PipePolicy.IsAllowed(cmd, pipeName, IsElevated()))
        {
            throw new UnauthorizedAccessException(
                $"命令行不允许对正式 Guard 发 {cmd}：这类操作只能在界面里做，或用管理员身份运行（防止别的程序借 AirLite.exe 的身份）");
        }

        return Task.Run(() => GuardClient.CallRawAsync(request, pipeName, 0, text => Console.Error.WriteLine(text)))
            .GetAwaiter().GetResult();
    }

    /// <summary>当前进程是否以管理员身份运行。</summary>
    /// <returns>已提权返回 true。</returns>
    private static bool IsElevated()
    {
        using System.Security.Principal.WindowsIdentity identity = System.Security.Principal.WindowsIdentity.GetCurrent(); // 当前身份
        return new System.Security.Principal.WindowsPrincipal(identity)
            .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }

    /// <summary>R5 自测：AirLite.exe 自己连指定地址，期望外网被拦、回环可通。</summary>
    /// <param name="args">命令行参数。</param>
    /// <returns>JSON 结果。</returns>
    private static string NetSelfTest(string[] args)
    {
        JsonArray results = []; // 结果
        for (int i = 1; i < args.Length - 1; i++)
        {
            if (args[i] != "--tcp")
            {
                continue;
            }

            IPEndPoint endPoint = IPEndPoint.Parse(args[i + 1]); // 目标
            using Socket socket = new(endPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp); // 套接字
            int error = 0; // 错误码
            try
            {
                IAsyncResult pending = socket.BeginConnect(endPoint, null, null); // 连接
                if (pending.AsyncWaitHandle.WaitOne(3000))
                {
                    socket.EndConnect(pending);
                }
                else
                {
                    error = 10060;
                }
            }
            catch (SocketException e)
            {
                error = e.ErrorCode;
            }

            results.Add(new JsonObject
            {
                ["target"] = args[i + 1], ["ok"] = error == 0, ["error"] = error,
            });
        }

        return new JsonObject
        {
            ["ok"] = true, ["exe"] = Environment.ProcessPath, ["pid"] = Environment.ProcessId, ["results"] = results,
        }.ToJsonString();
    }

    /// <summary>取命令行选项值。</summary>
    /// <param name="args">命令行参数。</param>
    /// <param name="name">选项名。</param>
    /// <returns>值；没有返回 null。</returns>
    public static string? Option(string[] args, string name)
    {
        int index = Array.IndexOf(args, name); // 位置
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    /// <summary>
    /// 窗口程序默认没有控制台：附着到父进程控制台，让终端里能看到输出。
    /// 输出被重定向（比如 python subprocess）时标准句柄本来就有效，不动它。
    /// </summary>
    private static void AttachParentConsole()
    {
        AttachConsole(unchecked((uint)-1)); // ATTACH_PARENT_PROCESS
        foreach (int which in new[] { -11, -12 }) // 标准输出、标准错误
        {
            IntPtr handle = GetStdHandle(which); // 当前句柄
            if (handle != IntPtr.Zero && handle != new IntPtr(-1))
            {
                continue;
            }

            IntPtr conout = CreateFileW("CONOUT$", 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero); // 控制台输出
            if (conout != new IntPtr(-1))
            {
                SetStdHandle(which, conout);
            }
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool AttachConsole(uint processId);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GetStdHandle(int which);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool SetStdHandle(int which, IntPtr handle);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(
        string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
}
