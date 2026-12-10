using System.Runtime.InteropServices;

using Microsoft.Win32.SafeHandles;

namespace Airlite.Guard.Wfp;

/// <summary>WFP 用户态 API（fwpuclnt.dll）的结构、常量和调用声明；只做 ABI 映射，不含策略。</summary>
/// <remarks>结构按 Windows SDK 的 FWPM_*0 / FWP_*0 定义，仅支持 64 位进程。</remarks>
internal static class WfpNative
{
    // 层（fwpmu.h）。
    public static readonly Guid ConnectV4 = new("c38d57d1-05a7-4c33-904f-7fbceee60e82"); // ALE_AUTH_CONNECT_V4
    public static readonly Guid ConnectV6 = new("4a72393b-319f-44bc-84c3-ba54dcb3b6b4"); // ALE_AUTH_CONNECT_V6
    public static readonly Guid AcceptV4 = new("e1cd9fe7-f4b5-4273-96c0-592e487b8650"); // ALE_AUTH_RECV_ACCEPT_V4
    public static readonly Guid AcceptV6 = new("a3b42c97-9f04-4672-b87e-cee9c483257f"); // ALE_AUTH_RECV_ACCEPT_V6
    public static readonly Guid BindV4 = new("1247d66d-0b60-4a15-8d44-7155d0f53a0c"); // ALE_RESOURCE_ASSIGNMENT_V4
    public static readonly Guid BindV6 = new("55a650e1-5f0a-4eca-a653-88f53b26aa8c"); // ALE_RESOURCE_ASSIGNMENT_V6

    // 条件字段。
    public static readonly Guid AppId = new("d78e1e87-8644-4ea5-9437-d809ecefc971"); // ALE_APP_ID
    public static readonly Guid RemoteAddress = new("b235ae9a-1d64-49b8-a44c-5ff3d9095045"); // IP_REMOTE_ADDRESS
    public static readonly Guid RemotePort = new("c35a604d-d22b-4e1a-91b4-68f674ee674b"); // IP_REMOTE_PORT
    public static readonly Guid LocalPort = new("0c1ba1af-5765-453f-af22-a8f791ac775b"); // IP_LOCAL_PORT
    public static readonly Guid Protocol = new("3971ef2b-623e-4f9a-8cb1-6e79b806b9a7"); // IP_PROTOCOL

    // FWP_DATA_TYPE。
    public const uint TypeEmpty = 0; // FWP_EMPTY
    public const uint TypeUInt8 = 1; // FWP_UINT8
    public const uint TypeUInt16 = 2; // FWP_UINT16
    public const uint TypeUInt32 = 3; // FWP_UINT32
    public const uint TypeArray16 = 11; // FWP_BYTE_ARRAY16_TYPE（IPv6 地址）
    public const uint TypeBlob = 12; // FWP_BYTE_BLOB_TYPE
    public const uint TypeV4Mask = 0x100; // FWP_V4_ADDR_MASK
    public const uint TypeV6Mask = 0x101; // FWP_V6_ADDR_MASK
    public const uint TypeRange = 0x102; // FWP_RANGE_TYPE

    // FWP_MATCH_TYPE。
    public const uint MatchEqual = 0; // FWP_MATCH_EQUAL
    public const uint MatchRange = 5; // FWP_MATCH_RANGE

    // 过滤器标志与动作。
    public const uint FilterPersistent = 0x1; // FWPM_FILTER_FLAG_PERSISTENT
    public const uint FilterBootTime = 0x2; // FWPM_FILTER_FLAG_BOOTTIME
    public const uint FilterClearActionRight = 0x8; // 硬拒绝：低权重子层不能改判
    public const uint ActionBlock = 0x1001; // FWP_ACTION_BLOCK
    public const uint ActionPermit = 0x1002; // FWP_ACTION_PERMIT

    // 会话、子层与提供者标志。
    public const uint SessionDynamic = 0x1; // FWPM_SESSION_FLAG_DYNAMIC
    public const uint ProviderPersistent = 0x1; // FWPM_PROVIDER_FLAG_PERSISTENT
    public const uint SubLayerPersistent = 0x1; // FWPM_SUBLAYER_FLAG_PERSISTENT

    // 枚举模板。
    public const uint EnumOverlapping = 1; // FWP_FILTER_ENUM_OVERLAPPING
    public const uint EnumIncludeBootTime = 0x8; // FWP_FILTER_ENUM_FLAG_INCLUDE_BOOTTIME

    // 变更订阅。
    public const uint NotifyOnAdd = 0x1; // FWPM_SUBSCRIPTION_FLAG_NOTIFY_ON_ADD
    public const uint NotifyOnDelete = 0x2; // FWPM_SUBSCRIPTION_FLAG_NOTIFY_ON_DELETE
    public const uint ChangeAdd = 1; // FWPM_CHANGE_ADD
    public const uint ChangeDelete = 2; // FWPM_CHANGE_DELETE

    // 常见状态码。
    public const uint ErrFilterNotFound = 0x80320003; // FWP_E_FILTER_NOT_FOUND
    public const uint ErrProviderNotFound = 0x80320005; // FWP_E_PROVIDER_NOT_FOUND
    public const uint ErrSubLayerNotFound = 0x80320007; // FWP_E_SUBLAYER_NOT_FOUND
    public const uint ErrAlreadyExists = 0x80320009; // FWP_E_ALREADY_EXISTS
    public const uint ErrAccessDenied = 0x80070005; // E_ACCESSDENIED
    public const uint ErrAccessDeniedWin32 = 5; // ERROR_ACCESS_DENIED

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DisplayData
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string? Name; // 显示名
        [MarshalAs(UnmanagedType.LPWStr)] public string? Description; // 说明
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Blob
    {
        public uint Size; // 字节数
        public IntPtr Data; // 数据指针
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Session
    {
        public Guid Key; // 会话键，空则系统分配
        public DisplayData Display; // 显示信息
        public uint Flags; // FWPM_SESSION_FLAG_*
        public uint TransactionWait; // 事务等待毫秒
        public uint ProcessId; // 输出
        public IntPtr Sid; // 输出
        public IntPtr Username; // 输出
        public int KernelMode; // 输出
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Provider
    {
        public Guid Key; // 提供者键
        public DisplayData Display; // 显示信息
        public uint Flags; // FWPM_PROVIDER_FLAG_*
        public Blob Data; // 提供者数据
        public IntPtr ServiceName; // 不填：填了会让 BFE 随服务禁用而停用规则
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SubLayer
    {
        public Guid Key; // 子层键
        public DisplayData Display; // 显示信息
        public uint Flags; // FWPM_SUBLAYER_FLAG_*
        public IntPtr Provider; // GUID* 提供者
        public Blob Data; // 提供者数据
        public ushort Weight; // 子层权重
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Value
    {
        public uint Type; // FWP_DATA_TYPE
        public IntPtr Data; // union：小整数直接放，其他是指针
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Condition
    {
        public Guid Field; // 条件字段
        public uint MatchType; // FWP_MATCH_TYPE
        public Value Value; // 条件值
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Range
    {
        public Value Low; // 下界（含）
        public Value High; // 上界（含）
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct V4Mask
    {
        public uint Address; // 主机字节序地址
        public uint Mask; // 主机字节序掩码
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ActionValue
    {
        public uint Type; // FWP_ACTION_TYPE
        public Guid Key; // union：callout/filterType，本项目不用
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    public struct ContextValue
    {
        [FieldOffset(0)] public ulong Raw; // rawContext
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Filter
    {
        public Guid Key; // 过滤器键
        public DisplayData Display; // 显示信息
        public uint Flags; // FWPM_FILTER_FLAG_*
        public IntPtr Provider; // GUID* 提供者
        public Blob Data; // 提供者数据
        public Guid Layer; // 所在层
        public Guid SubLayer; // 所在子层
        public Value Weight; // 子层内权重
        public uint ConditionCount; // 条件数
        public IntPtr Conditions; // 条件数组
        public ActionValue Action; // 动作
        public ContextValue Context; // 上下文
        public IntPtr Reserved; // 保留
        public ulong FilterId; // 输出：运行时 ID
        public Value EffectiveWeight; // 输出：有效权重
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FilterEnumTemplate
    {
        public IntPtr Provider; // GUID*，只枚举该提供者
        public Guid Layer; // 必填：层
        public uint EnumType; // FWP_FILTER_ENUM_TYPE
        public uint Flags; // FWP_FILTER_ENUM_FLAG_*
        public IntPtr ProviderContextTemplate; // 不用
        public uint ConditionCount; // 0 = 不按条件筛
        public IntPtr Conditions; // 不用
        public uint ActionMask; // 0xFFFFFFFF = 所有动作
        public IntPtr Callout; // 不用
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FilterSubscription
    {
        public IntPtr EnumTemplate; // 空 = 所有过滤器
        public uint Flags; // NOTIFY_ON_ADD | NOTIFY_ON_DELETE
        public Guid SessionKey; // 空
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FilterChange
    {
        public uint ChangeType; // FWPM_CHANGE_TYPE
        public Guid FilterKey; // 变化的过滤器键
        public ulong FilterId; // 变化的过滤器 ID
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct LayerInfo
    {
        public Guid Key; // 层键
        public IntPtr Name; // 显示名
        public IntPtr Description; // 说明
        public uint Flags; // 层标志
        public uint FieldCount; // 字段数
        public IntPtr Fields; // FWPM_FIELD0 数组
        public Guid DefaultSubLayer; // 默认子层
        public ushort Id; // 层 ID
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct LayerField
    {
        public IntPtr Key; // GUID* 字段键
        public uint FieldType; // FWPM_FIELD_TYPE
        public uint DataType; // FWP_DATA_TYPE
    }

    /// <summary>过滤器变更回调；运行在 BFE 的 RPC 线程上。</summary>
    /// <param name="context">订阅时传入的上下文。</param>
    /// <param name="change">变更内容。</param>
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    public delegate void FilterChangeCallback(IntPtr context, in FilterChange change);

    /// <summary>拥有 WFP 引擎句柄；动态会话的对象随句柄关闭而删除。</summary>
    public sealed class EngineHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        /// <summary>供 P/Invoke 创建。</summary>
        public EngineHandle() : base(true) { }

        /// <summary>关闭引擎会话。</summary>
        /// <returns>关闭是否成功。</returns>
        protected override bool ReleaseHandle() => FwpmEngineClose0(handle) == 0;
    }

    [DllImport("fwpuclnt.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern uint FwpmEngineOpen0(string? server, uint authnService, IntPtr authIdentity,
        in Session session, out EngineHandle engine);

    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    public static extern uint FwpmEngineClose0(IntPtr engine);

    [DllImport("fwpuclnt.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern uint FwpmGetAppIdFromFileName0(string fileName, out IntPtr appId);

    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    public static extern void FwpmFreeMemory0(ref IntPtr value);

    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    public static extern uint FwpmLayerGetByKey0(EngineHandle engine, in Guid key, out IntPtr layer);

    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    public static extern uint FwpmTransactionBegin0(EngineHandle engine, uint flags);

    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    public static extern uint FwpmTransactionCommit0(EngineHandle engine);

    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    public static extern uint FwpmTransactionAbort0(EngineHandle engine);

    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    public static extern uint FwpmProviderAdd0(EngineHandle engine, in Provider provider, IntPtr sd);

    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    public static extern uint FwpmProviderGetByKey0(EngineHandle engine, in Guid key, out IntPtr provider);

    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    public static extern uint FwpmProviderDeleteByKey0(EngineHandle engine, in Guid key);

    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    public static extern uint FwpmSubLayerAdd0(EngineHandle engine, in SubLayer subLayer, IntPtr sd);

    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    public static extern uint FwpmSubLayerGetByKey0(EngineHandle engine, in Guid key, out IntPtr subLayer);

    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    public static extern uint FwpmSubLayerDeleteByKey0(EngineHandle engine, in Guid key);

    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    public static extern uint FwpmFilterAdd0(EngineHandle engine, in Filter filter, IntPtr sd, out ulong id);

    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    public static extern uint FwpmFilterGetByKey0(EngineHandle engine, in Guid key, out IntPtr filter);

    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    public static extern uint FwpmFilterGetById0(EngineHandle engine, ulong id, out IntPtr filter);

    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    public static extern uint FwpmFilterDeleteByKey0(EngineHandle engine, in Guid key);

    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    public static extern uint FwpmFilterDeleteById0(EngineHandle engine, ulong id);

    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    public static extern uint FwpmFilterCreateEnumHandle0(EngineHandle engine, in FilterEnumTemplate template,
        out IntPtr enumHandle);

    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    public static extern uint FwpmFilterEnum0(EngineHandle engine, IntPtr enumHandle, uint requested,
        out IntPtr entries, out uint returned);

    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    public static extern uint FwpmFilterDestroyEnumHandle0(EngineHandle engine, IntPtr enumHandle);

    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    public static extern uint FwpmFilterSubscribeChanges0(EngineHandle engine, in FilterSubscription subscription,
        FilterChangeCallback callback, IntPtr context, out IntPtr changeHandle);

    [DllImport("fwpuclnt.dll", ExactSpelling = true)]
    public static extern uint FwpmFilterUnsubscribeChanges0(EngineHandle engine, IntPtr changeHandle);
}
