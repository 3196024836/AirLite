using System.Runtime.InteropServices;

using Microsoft.Win32.SafeHandles;

namespace Airlite.Core;

/// <summary>在临时 WFP 会话中封锁专用 EXE 的 IPv4/IPv6 出站连接；会话释放后规则消失。</summary>
/// <remarks>只按可执行文件路径匹配。生产接入必须先装规则再启进程，并独立处理会话失效、进程退出和系统代理调用。</remarks>
public sealed partial class WfpConnectBlock : IDisposable
{
    private static readonly Guid ConnectV4 = new("c38d57d1-05a7-4c33-904f-7fbceee60e82"); // IPv4 ALE 连接层。
    private static readonly Guid ConnectV6 = new("4a72393b-319f-44bc-84c3-ba54dcb3b6b4"); // IPv6 ALE 连接层。
    private static readonly Guid AppId = new("d78e1e87-8644-4ea5-9437-d809ecefc971"); // 路径应用标识条件。
    private static readonly Guid RemoteAddress = new("b235ae9a-1d64-49b8-a44c-5ff3d9095045"); // IPv4 目标地址。
    private static readonly Guid RemotePort = new("c35a604d-d22b-4e1a-91b4-68f674ee674b"); // 目标端口。
    private static readonly Guid IpProtocol = new("3971ef2b-623e-4f9a-8cb1-6e79b806b9a7"); // 传输协议。
    private const uint AppIdDataType = 12; // FWP_BYTE_BLOB_TYPE。
    private readonly EngineHandle engine; // 唯一拥有动态对象的 WFP 会话。
    private readonly object sync = new(); // 串行化代理撤销和句柄释放。
    private ulong? permitId; // 仅记录可撤销的代理例外；默认阻断从不在此删除。

    /// <summary>保留已提交规则的引擎句柄。</summary>
    /// <param name="engine">动态 WFP 会话。</param>
    /// <param name="permitId">已提交的代理例外 ID。</param>
    private WfpConnectBlock(EngineHandle engine, ulong? permitId)
    {
        this.engine = engine;
        this.permitId = permitId;
    }

    /// <summary>原子安装出站默认拒绝规则，可仅对指定回环 TCP 端口设例外。</summary>
    /// <param name="executable">专用程序在本机固定盘上的绝对路径，不能指向共享运行时。</param>
    /// <param name="loopbackTcpPort">仅允许 127.0.0.1 的这个 TCP 端口；为空则全部拒绝。</param>
    /// <returns>需要在受控进程退出后释放的规则所有者。</returns>
    public static WfpConnectBlock Install(string executable, ushort? loopbackTcpPort = null)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            throw new PlatformNotSupportedException("当前原型只支持 64 位 Windows 进程。");
        }

        if (loopbackTcpPort == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(loopbackTcpPort));
        }

        // 在接触 WFP 前拒绝不明确或会作用到共享运行时的路径。
        if (!Path.IsPathFullyQualified(executable) || executable.StartsWith(@"\\", StringComparison.Ordinal))
        {
            throw new ArgumentException("规则只接受本机专用 EXE 的绝对路径。");
        }

        var path = Path.GetFullPath(executable);
        var root = Path.GetPathRoot(path)!; // 限定普通盘符路径，拒绝备用数据流。
        if (path.AsSpan(root.Length).Contains(':') || new DriveInfo(root).DriveType != DriveType.Fixed ||
            !(Path.GetFileName(path).StartsWith("Airlite.", StringComparison.OrdinalIgnoreCase) || IsTrialRuntime(path)) ||
            !Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("此阶段只允许封锁本机 Airlite 专用 EXE。");
        }

        ProfileStore.EnsureNoReparseAncestors(path);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("受控 EXE 不存在。");
        }

        var session = new Session
        {
            Display = new("airlite 临时出站封锁", null),
            Flags = 1,               // FWPM_SESSION_FLAG_DYNAMIC
            TransactionWait = 3000
        };
        var openStatus = FwpmEngineOpen0(null, 10, IntPtr.Zero, in session, out var engine); // RPC_C_AUTHN_WINNT
        if (openStatus != 0)
        {
            engine?.Dispose();
            Check(openStatus, "打开动态 WFP 会话");
        }

        try
        {
            // 从本机 BFE 确认条件和类型；即使没有写权限也能在写事务前发现接线错误。
            RequireAppIdField(engine!, ConnectV4, "IPv4");
            RequireAppIdField(engine!, ConnectV6, "IPv6");
            Check(FwpmGetAppIdFromFileName0(path, out var appBlob), "计算应用标识");
            ulong? permitId; // 只在整批规则提交成功后使用。
            try
            {
                permitId = InstallFilters(engine!, appBlob, loopbackTcpPort);
            }
            finally
            {
                FwpmFreeMemory0(ref appBlob);
            }

            return new WfpConnectBlock(engine!, permitId);
        }
        catch
        {
            engine!.Dispose(); // WFP 回滚未提交事务并移除本会话对象。
            throw;
        }
    }

    /// <summary>只接受试验专用的 WebView2 固定副本；不会命中系统共享运行时。</summary>
    /// <param name="path">规范化的本机路径。</param>
    /// <returns>是否位于当前用户 Downloads 的专用随机试验目录。</returns>
    private static bool IsTrialRuntime(string path)
    {
        if (!Path.GetFileName(path).Equals("msedgewebview2.exe", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var runtime = new DirectoryInfo(Path.GetDirectoryName(path)!);
        var trial = runtime.Parent;
        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        const string prefix = "airlite-webview-";
        return runtime.Name == "runtime" && trial is not null &&
            string.Equals(trial.Parent?.FullName, downloads, StringComparison.OrdinalIgnoreCase) &&
            trial.Name.StartsWith(prefix, StringComparison.Ordinal) &&
            Guid.TryParseExact(trial.Name.AsSpan(prefix.Length), "N", out _);
    }

    /// <summary>从当前动态会话永久撤销唯一代理例外，保留 IPv4/IPv6 默认阻断。</summary>
    public void Lock()
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(engine.IsClosed, this);
            if (permitId is ulong id)
            {
                Check(FwpmFilterDeleteById0(engine, id), "撤销 WFP 代理例外");
                permitId = null;
            }
        }
    }

    /// <summary>关闭动态会话并请求系统删除临时规则，仅可在业务进程关闭后调用。</summary>
    public void Dispose()
    {
        lock (sync)
        {
            engine.Dispose();
        }
    }

    /// <summary>查询实际连接层，要求系统声明应用标识条件和 blob 类型。</summary>
    /// <param name="engine">打开的动态 WFP 会话。</param>
    /// <param name="layerKey">要检查的 ALE 层。</param>
    /// <param name="family">日志中展示的地址族。</param>
    private static void RequireAppIdField(EngineHandle engine, Guid layerKey, string family)
    {
        Check(FwpmLayerGetByKey0(engine, in layerKey, out var layerPtr), $"读取 {family} ALE 连接层");
        try
        {
            var layer = Marshal.PtrToStructure<LayerInfo>(layerPtr); // 只读系统返回的字段元数据。
            var fieldSize = Marshal.SizeOf<LayerField>();
            if (layer.Fields != IntPtr.Zero && layer.FieldCount is > 0 and <= 1024)
            {
                for (var index = 0; index < layer.FieldCount; index++)
                {
                    var field = Marshal.PtrToStructure<LayerField>(IntPtr.Add(layer.Fields, index * fieldSize));
                    if (field.Key != IntPtr.Zero && field.DataType == AppIdDataType &&
                        Marshal.PtrToStructure<Guid>(field.Key) == AppId)
                    {
                        return;
                    }
                }
            }

            throw new InvalidOperationException($"{family} ALE 连接层没有预期的应用标识条件。");
        }
        finally
        {
            FwpmFreeMemory0(ref layerPtr);
        }
    }

    /// <summary>以单一事务安装默认拒绝和可选的精确代理例外。</summary>
    /// <param name="engine">打开的动态引擎句柄。</param>
    /// <param name="appBlob">WFP 返回的应用标识。</param>
    /// <param name="port">可选的唯一回环 TCP 端口。</param>
    /// <returns>提交的代理例外 ID，或无例外。</returns>
    private static ulong? InstallFilters(EngineHandle engine, IntPtr appBlob, ushort? port)
    {
        var subLayer = new SubLayer
        {
            Key = Guid.NewGuid(), // 每次试验独立。
            Display = new("airlite 临时出站封锁", null),
            Weight = ushort.MaxValue
        };
        var app = Equal(AppId, AppIdDataType, appBlob);
        Check(FwpmTransactionBegin0(engine, 0), "开启 WFP 写事务");
        Check(FwpmSubLayerAdd0(engine, in subLayer, IntPtr.Zero), "安装专用子层");

        ulong? permitId = null; // 无代理时只有全拒绝策略。
        if (port is ushort allowed)
        {
            // 同一个子层内先匹配精确例外；软放行，不覆盖 Windows 其他阻断策略。
            permitId = AddFilter(engine, subLayer.Key, ConnectV4, true,
                [app, Equal(RemoteAddress, 3, new IntPtr(0x7F000001)),
                 Equal(RemotePort, 2, new IntPtr(allowed)), Equal(IpProtocol, 1, new IntPtr(6))]);
        }

        AddFilter(engine, subLayer.Key, ConnectV4, false, [app]);
        AddFilter(engine, subLayer.Key, ConnectV6, false, [app]);
        Check(FwpmTransactionCommit0(engine), "提交 IPv4 和 IPv6 出站策略");
        return permitId;
    }

    /// <summary>构造一个 WFP 相等条件；整数按 WFP 使用的主机字节序填入。</summary>
    /// <param name="field">WFP 字段。</param>
    /// <param name="type">FWP 数据类型。</param>
    /// <param name="value">原生 union 的数值或指针。</param>
    /// <returns>可传给 WFP 的条件。</returns>
    private static Condition Equal(Guid field, uint type, IntPtr value) =>
        new() { Field = field, MatchType = 0, Value = new Value { Type = type, Data = value } };

    /// <summary>添加一个按可执行路径匹配的动态过滤器。</summary>
    /// <param name="engine">进行写事务的 WFP 会话。</param>
    /// <param name="subLayer">该试验的独立子层。</param>
    /// <param name="layer">目标地址族连接层。</param>
    /// <param name="permit">是否为高优先级的精确软放行。</param>
    /// <param name="conditions">需要全部满足的条件。</param>
    /// <param name="key">固定验收键；为空时使用随机键。</param>
    /// <param name="persistent">是否由独立的普通会话持久保存。</param>
    /// <returns>系统分配的过滤器 ID。</returns>
    private static ulong AddFilter(EngineHandle engine, Guid subLayer, Guid layer, bool permit, Condition[] conditions,
        Guid? key = null, bool persistent = false)
    {
        var stride = Marshal.SizeOf<Condition>();
        var native = Marshal.AllocHGlobal(stride * conditions.Length);
        try
        {
            for (var index = 0; index < conditions.Length; index++)
            {
                Marshal.StructureToPtr(conditions[index], IntPtr.Add(native, stride * index), false);
            }

            var filter = new Filter
            {
                Key = key ?? Guid.NewGuid(),
                Display = new((key.HasValue ? "airlite 监管验收：" : "airlite ") +
                    (permit ? "指定回环 TCP" : "专用 EXE 出站拒绝"), null),
                Flags = (permit ? 0u : 8u) | (persistent ? 1u : 0u), // 硬拒绝；持久标志只用于默认规则。
                Layer = layer,
                SubLayer = subLayer,
                Weight = new Value { Type = 1, Data = new IntPtr(permit ? 15 : 1) }, // FWP_UINT8 权重范围。
                ConditionCount = (uint)conditions.Length,
                Conditions = native,
                Action = new ActionValue { Type = permit ? 0x1002u : 0x1001u }
            };
            var family = layer == ConnectV4 ? "IPv4" : "IPv6";
            Check(FwpmFilterAdd0(engine, in filter, IntPtr.Zero, out var id),
                $"添加 {family} {(permit ? "代理例外" : "默认阻断")}");
            return id;
        }
        finally
        {
            Marshal.FreeHGlobal(native);
        }
    }

    /// <summary>使所有 WFP 错误显式失败，不降级到应用层代理。</summary>
    /// <param name="status">WFP 原始 uint 状态码。</param>
    /// <param name="stage">不含用户数据的阶段名。</param>
    private static void Check(uint status, string stage)
    {
        if (status != 0)
        {
            throw new InvalidOperationException($"{stage}失败：WFP 0x{status:X8}。");
        }
    }

    // 下方结构按 Windows SDK 的 FWPM_*0/FWP_*0 ABI 定义；x64/ARM64 共用布局。
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private readonly record struct DisplayData(
        [field: MarshalAs(UnmanagedType.LPWStr)] string Name,
        [field: MarshalAs(UnmanagedType.LPWStr)] string? Description);

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob
    {
        public uint Size;
        public IntPtr Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Session
    {
        public Guid Key;
        public DisplayData Display;
        public uint Flags;
        public uint TransactionWait;
        public uint ProcessId;
        public IntPtr Sid;
        public IntPtr Username;
        public int KernelMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LayerInfo
    {
        public Guid Key;
        public IntPtr Name; // FWPM_DISPLAY_DATA0 的两个 wchar_t 指针，仅用于布局。
        public IntPtr Description;
        public uint Flags;
        public uint FieldCount;
        public IntPtr Fields;
        public Guid DefaultSubLayer;
        public ushort Id;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LayerField
    {
        public IntPtr Key;
        public uint FieldType;
        public uint DataType;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SubLayer
    {
        public Guid Key;
        public DisplayData Display;
        public uint Flags;
        public IntPtr Provider;
        public Blob Data;
        public ushort Weight;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Value
    {
        public uint Type; // FWP_DATA_TYPE
        public IntPtr Data; // union：本实现只使用空权重或 blob 指针。
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Condition
    {
        public Guid Field;
        public uint MatchType;
        public Value Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ActionValue
    {
        public uint Type;
        public Guid Key; // union：普通阻断不需要设置值。
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private struct ContextValue
    {
        [FieldOffset(0)] public ulong Raw;
        [FieldOffset(0)] public Guid ProviderContext;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Filter
    {
        public Guid Key;
        public DisplayData Display;
        public uint Flags;
        public IntPtr Provider;
        public Blob Data;
        public Guid Layer;
        public Guid SubLayer;
        public Value Weight;
        public uint ConditionCount;
        public IntPtr Conditions;
        public ActionValue Action;
        public ContextValue Context;
        public IntPtr Reserved;
        public ulong FilterId;
        public Value EffectiveWeight;
    }

    /// <summary>拥有本进程使用的 WFP 引擎句柄。</summary>
    private sealed class EngineHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public EngineHandle() : base(true) { }

        /// <summary>通知 BFE 清理动态会话。</summary>
        /// <returns>关闭调用是否成功。</returns>
        protected override bool ReleaseHandle() => FwpmEngineClose0(handle) == 0;
    }

    [DllImport("fwpuclnt.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint FwpmEngineOpen0(string? server, uint authnService, IntPtr authIdentity,
        in Session session, out EngineHandle engine);

    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    private static extern uint FwpmEngineClose0(IntPtr engine);

    [DllImport("fwpuclnt.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint FwpmGetAppIdFromFileName0(string fileName, out IntPtr appId);

    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    private static extern void FwpmFreeMemory0(ref IntPtr value);

    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    private static extern uint FwpmLayerGetByKey0(EngineHandle engine, in Guid layerKey, out IntPtr layer);

    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    private static extern uint FwpmTransactionBegin0(EngineHandle engine, uint flags);

    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    private static extern uint FwpmSubLayerAdd0(EngineHandle engine, in SubLayer subLayer, IntPtr securityDescriptor);

    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    private static extern uint FwpmFilterAdd0(EngineHandle engine, in Filter filter, IntPtr securityDescriptor,
        out ulong filterId);

    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    private static extern uint FwpmTransactionCommit0(EngineHandle engine);

    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    private static extern uint FwpmFilterDeleteById0(EngineHandle engine, ulong id);
}
