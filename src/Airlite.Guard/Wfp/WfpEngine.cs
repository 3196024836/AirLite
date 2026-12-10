using System.Net;
using System.Runtime.InteropServices;

using static Airlite.Guard.Wfp.WfpNative;

namespace Airlite.Guard.Wfp;

/// <summary>过滤条件：只覆盖 AirLite 规则用到的几种。</summary>
internal abstract record WfpCondition
{
    /// <summary>按路径匹配程序（ALE_APP_ID）。</summary>
    /// <param name="Path">程序绝对路径。</param>
    public sealed record App(string Path) : WfpCondition;

    /// <summary>远端 IPv4 地址段。</summary>
    /// <param name="Address">地址。</param>
    /// <param name="PrefixLength">前缀长度。</param>
    public sealed record RemoteV4(IPAddress Address, int PrefixLength) : WfpCondition;

    /// <summary>远端 IPv6 地址段。</summary>
    /// <param name="Address">地址。</param>
    /// <param name="PrefixLength">前缀长度。</param>
    public sealed record RemoteV6(IPAddress Address, int PrefixLength) : WfpCondition;

    /// <summary>远端端口相等。</summary>
    /// <param name="Port">端口。</param>
    public sealed record RemotePort(ushort Port) : WfpCondition;

    /// <summary>本地端口落在区间内（含两端）。</summary>
    /// <param name="Low">下界。</param>
    /// <param name="High">上界。</param>
    public sealed record LocalPorts(ushort Low, ushort High) : WfpCondition;

    /// <summary>IP 协议号相等（6 = TCP，17 = UDP）。</summary>
    /// <param name="Number">协议号。</param>
    public sealed record Protocol(byte Number) : WfpCondition;
}

/// <summary>一条过滤器的完整描述；键由调用方给定（持久规则用确定性键）。</summary>
/// <param name="Key">过滤器键。</param>
/// <param name="Name">显示名（规则编号 + 说明）。</param>
/// <param name="Layer">所在层。</param>
/// <param name="Permit">true 放行，false 硬拒绝。</param>
/// <param name="Weight">子层内权重：放行 10–15 高于拒绝 1。</param>
/// <param name="Flags">FWPM_FILTER_FLAG_PERSISTENT / BOOTTIME / 0（动态）。</param>
/// <param name="Conditions">条件（不同字段之间是“与”）。</param>
internal sealed record WfpFilterSpec(Guid Key, string Name, Guid Layer, bool Permit, byte Weight, uint Flags,
    IReadOnlyList<WfpCondition> Conditions);

/// <summary>从 BFE 读回的过滤器摘要，用于完整性核对和残留查询。</summary>
/// <param name="Key">过滤器键。</param>
/// <param name="Id">运行时 ID。</param>
/// <param name="Name">显示名。</param>
/// <param name="Layer">层。</param>
/// <param name="SubLayer">子层。</param>
/// <param name="Provider">提供者键，没有则为空。</param>
/// <param name="Action">动作类型。</param>
/// <param name="Flags">过滤器标志。</param>
/// <param name="ConditionCount">条件数。</param>
internal sealed record WfpFilterInfo(Guid Key, ulong Id, string Name, Guid Layer, Guid SubLayer, Guid? Provider,
    uint Action, uint Flags, uint ConditionCount);

/// <summary>
/// 一个 WFP 引擎会话。动态会话（dynamic=true）里添加的对象在句柄关闭或进程死亡时由 BFE 自动删除，
/// 这正是“放行是动态的”的实现基础。
/// </summary>
internal sealed class WfpEngine : IDisposable
{
    private const uint RpcAuthnWinNt = 10; // RPC_C_AUTHN_WINNT

    private readonly EngineHandle handle; // 引擎句柄

    public EngineHandle Handle => handle; // 供订阅等底层调用使用

    /// <summary>打开引擎。</summary>
    /// <param name="dynamic">是否动态会话。</param>
    /// <param name="name">会话显示名。</param>
    public WfpEngine(bool dynamic, string name)
    {
        Session session = new()
        {
            Display = new DisplayData { Name = name },
            Flags = dynamic ? SessionDynamic : 0,
            TransactionWait = 5000,
        }; // 会话参数
        Check(FwpmEngineOpen0(null, RpcAuthnWinNt, IntPtr.Zero, in session, out handle), "FwpmEngineOpen0");
    }

    /// <summary>关闭引擎；动态会话的对象随之删除。</summary>
    public void Dispose() => handle.Dispose();

    /// <summary>在一个事务里执行一组修改，任何异常都回滚。</summary>
    /// <param name="body">修改内容。</param>
    public void InTransaction(Action body)
    {
        Check(FwpmTransactionBegin0(handle, 0), "FwpmTransactionBegin0");
        try
        {
            body();
            Check(FwpmTransactionCommit0(handle), "FwpmTransactionCommit0");
        }
        catch
        {
            FwpmTransactionAbort0(handle);
            throw;
        }
    }

    /// <summary>添加持久提供者（已存在则跳过）。</summary>
    /// <param name="key">提供者键。</param>
    /// <param name="name">显示名。</param>
    public void EnsureProvider(Guid key, string name)
    {
        if (ProviderExists(key))
        {
            return;
        }

        Provider provider = new()
        {
            Key = key,
            Display = new DisplayData { Name = name, Description = "AirLite Guard" },
            Flags = ProviderPersistent,
        }; // 提供者描述
        Check(FwpmProviderAdd0(handle, in provider, IntPtr.Zero), "FwpmProviderAdd0");
    }

    /// <summary>添加持久子层（已存在则跳过）。</summary>
    /// <param name="key">子层键。</param>
    /// <param name="provider">所属提供者。</param>
    /// <param name="name">显示名。</param>
    /// <param name="weight">子层权重。</param>
    public void EnsureSubLayer(Guid key, Guid provider, string name, ushort weight)
    {
        if (SubLayerExists(key))
        {
            return;
        }

        using NativeArena arena = new(); // 本次调用的非托管内存
        SubLayer subLayer = new()
        {
            Key = key,
            Display = new DisplayData { Name = name, Description = "AirLite Guard" },
            Flags = SubLayerPersistent,
            Provider = arena.Struct(provider),
            Weight = weight,
        }; // 子层描述
        Check(FwpmSubLayerAdd0(handle, in subLayer, IntPtr.Zero), "FwpmSubLayerAdd0");
    }

    /// <summary>查询提供者是否存在。</summary>
    /// <param name="key">提供者键。</param>
    /// <returns>存在返回 true。</returns>
    public bool ProviderExists(Guid key)
    {
        uint status = FwpmProviderGetByKey0(handle, in key, out IntPtr provider); // 查询结果
        return Found(status, provider, ErrProviderNotFound, "FwpmProviderGetByKey0");
    }

    /// <summary>查询子层是否存在。</summary>
    /// <param name="key">子层键。</param>
    /// <returns>存在返回 true。</returns>
    public bool SubLayerExists(Guid key)
    {
        uint status = FwpmSubLayerGetByKey0(handle, in key, out IntPtr subLayer); // 查询结果
        return Found(status, subLayer, ErrSubLayerNotFound, "FwpmSubLayerGetByKey0");
    }

    /// <summary>删除子层；不存在不算错。</summary>
    /// <param name="key">子层键。</param>
    /// <returns>确实删掉了返回 true。</returns>
    public bool DeleteSubLayer(Guid key) =>
        Deleted(FwpmSubLayerDeleteByKey0(handle, in key), ErrSubLayerNotFound, "FwpmSubLayerDeleteByKey0");

    /// <summary>删除提供者；不存在不算错。</summary>
    /// <param name="key">提供者键。</param>
    /// <returns>确实删掉了返回 true。</returns>
    public bool DeleteProvider(Guid key) =>
        Deleted(FwpmProviderDeleteByKey0(handle, in key), ErrProviderNotFound, "FwpmProviderDeleteByKey0");

    /// <summary>添加一条过滤器。</summary>
    /// <param name="spec">过滤器描述。</param>
    /// <param name="provider">提供者键；null 表示不挂提供者。</param>
    /// <param name="subLayer">子层键。</param>
    /// <returns>运行时过滤器 ID。</returns>
    public ulong AddFilter(WfpFilterSpec spec, Guid? provider, Guid subLayer)
    {
        using NativeArena arena = new(); // 条件值等非托管内存，添加完即可释放
        Condition[] conditions = spec.Conditions.Select(c => BuildCondition(c, arena)).ToArray(); // 原生条件
        Filter filter = new()
        {
            Key = spec.Key,
            Display = new DisplayData { Name = spec.Name, Description = "AirLite Guard" },
            Flags = spec.Flags | (spec.Permit ? 0 : FilterClearActionRight),
            Provider = provider is { } p ? arena.Struct(p) : IntPtr.Zero,
            Layer = spec.Layer,
            SubLayer = subLayer,
            Weight = new Value { Type = TypeUInt8, Data = spec.Weight },
            ConditionCount = (uint)conditions.Length,
            Conditions = arena.Array(conditions),
            Action = new ActionValue { Type = spec.Permit ? ActionPermit : ActionBlock },
        }; // 过滤器
        Check(FwpmFilterAdd0(handle, in filter, IntPtr.Zero, out ulong id), $"FwpmFilterAdd0({spec.Name})");
        return id;
    }

    /// <summary>按键删除过滤器；不存在不算错。</summary>
    /// <param name="key">过滤器键。</param>
    /// <returns>确实删掉了返回 true。</returns>
    public bool DeleteFilter(Guid key) =>
        Deleted(FwpmFilterDeleteByKey0(handle, in key), ErrFilterNotFound, "FwpmFilterDeleteByKey0");

    /// <summary>按 ID 删除过滤器；不存在不算错。</summary>
    /// <param name="id">过滤器 ID。</param>
    /// <returns>确实删掉了返回 true。</returns>
    public bool DeleteFilter(ulong id) =>
        Deleted(FwpmFilterDeleteById0(handle, id), ErrFilterNotFound, "FwpmFilterDeleteById0");

    /// <summary>按键读取过滤器摘要。</summary>
    /// <param name="key">过滤器键。</param>
    /// <returns>摘要；不存在返回 null。</returns>
    public WfpFilterInfo? GetFilter(Guid key)
    {
        uint status = FwpmFilterGetByKey0(handle, in key, out IntPtr filter); // 查询结果
        return ReadAndFree(status, filter, "FwpmFilterGetByKey0");
    }

    /// <summary>按 ID 读取过滤器摘要。</summary>
    /// <param name="id">过滤器 ID。</param>
    /// <returns>摘要；不存在返回 null。</returns>
    public WfpFilterInfo? GetFilter(ulong id)
    {
        uint status = FwpmFilterGetById0(handle, id, out IntPtr filter); // 查询结果
        return ReadAndFree(status, filter, "FwpmFilterGetById0");
    }

    /// <summary>枚举某层的过滤器。</summary>
    /// <param name="layer">层键。</param>
    /// <param name="provider">只要该提供者的；null 表示全部。</param>
    /// <param name="includeBootTime">是否包含开机过滤器。</param>
    /// <returns>过滤器摘要列表。</returns>
    public List<WfpFilterInfo> EnumFilters(Guid layer, Guid? provider, bool includeBootTime)
    {
        List<WfpFilterInfo> result = []; // 枚举结果
        using NativeArena arena = new(); // 模板里的提供者指针
        FilterEnumTemplate template = new()
        {
            Provider = provider is { } p ? arena.Struct(p) : IntPtr.Zero,
            Layer = layer,
            EnumType = EnumOverlapping,
            Flags = includeBootTime ? EnumIncludeBootTime : 0,
            ActionMask = 0xFFFFFFFF,
        }; // 枚举模板
        Check(FwpmFilterCreateEnumHandle0(handle, in template, out IntPtr enumHandle), "FwpmFilterCreateEnumHandle0");
        try
        {
            // 分批取，直到取空。
            while (true)
            {
                Check(FwpmFilterEnum0(handle, enumHandle, 256, out IntPtr entries, out uint count), "FwpmFilterEnum0");
                try
                {
                    for (int i = 0; i < count; i++)
                    {
                        result.Add(ReadFilter(Marshal.ReadIntPtr(entries, i * IntPtr.Size)));
                    }
                }
                finally
                {
                    if (entries != IntPtr.Zero)
                    {
                        FwpmFreeMemory0(ref entries);
                    }
                }

                if (count < 256)
                {
                    break;
                }
            }
        }
        finally
        {
            FwpmFilterDestroyEnumHandle0(handle, enumHandle);
        }

        return result;
    }

    /// <summary>算出程序路径对应的 WFP App ID（设备路径形式），用于自检。</summary>
    /// <param name="path">程序路径。</param>
    /// <returns>App ID 文本（UTF-16 设备路径）。</returns>
    public static string AppIdText(string path)
    {
        Check(FwpmGetAppIdFromFileName0(path, out IntPtr blob), $"FwpmGetAppIdFromFileName0({path})");
        try
        {
            Blob value = Marshal.PtrToStructure<Blob>(blob); // FWP_BYTE_BLOB
            return Marshal.PtrToStringUni(value.Data, (int)value.Size / 2).TrimEnd('\0');
        }
        finally
        {
            FwpmFreeMemory0(ref blob);
        }
    }

    /// <summary>失败状态码转异常。</summary>
    /// <param name="status">WFP 返回值。</param>
    /// <param name="what">调用名，写进异常。</param>
    public static void Check(uint status, string what)
    {
        if (status != 0)
        {
            throw new WfpException(status, what);
        }
    }

    /// <summary>把一个条件转换成原生结构。</summary>
    /// <param name="condition">条件。</param>
    /// <param name="arena">非托管内存池。</param>
    /// <returns>FWPM_FILTER_CONDITION0。</returns>
    private static Condition BuildCondition(WfpCondition condition, NativeArena arena)
    {
        switch (condition)
        {
            case WfpCondition.App app:
                Check(FwpmGetAppIdFromFileName0(app.Path, out IntPtr blob), $"FwpmGetAppIdFromFileName0({app.Path})");
                arena.AddWfpMemory(blob);
                return new Condition { Field = AppId, MatchType = MatchEqual, Value = new Value { Type = TypeBlob, Data = blob } };
            case WfpCondition.RemoteV4 v4:
                uint mask = v4.PrefixLength == 0 ? 0 : uint.MaxValue << (32 - v4.PrefixLength); // 主机序掩码
                V4Mask v4Mask = new() { Address = HostOrder(v4.Address), Mask = mask }; // FWP_V4_ADDR_AND_MASK
                return new Condition
                {
                    Field = RemoteAddress, MatchType = MatchEqual,
                    Value = new Value { Type = TypeV4Mask, Data = arena.Struct(v4Mask) },
                };
            case WfpCondition.RemoteV6 v6:
                byte[] v6Mask = new byte[17]; // FWP_V6_ADDR_AND_MASK：16 字节地址 + 1 字节前缀
                v6.Address.GetAddressBytes().CopyTo(v6Mask, 0);
                v6Mask[16] = (byte)v6.PrefixLength;
                return new Condition
                {
                    Field = RemoteAddress, MatchType = MatchEqual,
                    Value = new Value { Type = TypeV6Mask, Data = arena.Bytes(v6Mask) },
                };
            case WfpCondition.RemotePort port:
                return new Condition
                {
                    Field = RemotePort, MatchType = MatchEqual, Value = new Value { Type = TypeUInt16, Data = port.Port },
                };
            case WfpCondition.LocalPorts ports when ports.Low == ports.High:
                return new Condition
                {
                    Field = LocalPort, MatchType = MatchEqual, Value = new Value { Type = TypeUInt16, Data = ports.Low },
                };
            case WfpCondition.LocalPorts ports:
                WfpNative.Range range = new()
                {
                    Low = new Value { Type = TypeUInt16, Data = ports.Low },
                    High = new Value { Type = TypeUInt16, Data = ports.High },
                }; // FWP_RANGE0
                return new Condition
                {
                    Field = LocalPort, MatchType = MatchRange, Value = new Value { Type = TypeRange, Data = arena.Struct(range) },
                };
            case WfpCondition.Protocol protocol:
                return new Condition
                {
                    Field = Protocol, MatchType = MatchEqual, Value = new Value { Type = TypeUInt8, Data = protocol.Number },
                };
            default:
                throw new ArgumentOutOfRangeException(nameof(condition), condition, "未知条件");
        }
    }

    /// <summary>IPv4 地址转主机字节序整数（WFP 要求）。</summary>
    /// <param name="address">IPv4 地址。</param>
    /// <returns>主机序整数。</returns>
    private static uint HostOrder(IPAddress address)
    {
        byte[] bytes = address.GetAddressBytes(); // 网络序字节
        return (uint)(bytes[0] << 24 | bytes[1] << 16 | bytes[2] << 8 | bytes[3]);
    }

    /// <summary>读取一个 FWPM_FILTER0 的摘要。</summary>
    /// <param name="pointer">过滤器指针。</param>
    /// <returns>摘要。</returns>
    private static WfpFilterInfo ReadFilter(IntPtr pointer)
    {
        Filter filter = Marshal.PtrToStructure<Filter>(pointer); // 原生过滤器
        Guid? provider = filter.Provider == IntPtr.Zero ? null : Marshal.PtrToStructure<Guid>(filter.Provider); // 提供者
        return new WfpFilterInfo(filter.Key, filter.FilterId, filter.Display.Name ?? "", filter.Layer, filter.SubLayer,
            provider, filter.Action.Type, filter.Flags, filter.ConditionCount);
    }

    /// <summary>读取单个过滤器查询结果并释放 WFP 内存。</summary>
    /// <param name="status">查询状态。</param>
    /// <param name="filter">过滤器指针。</param>
    /// <param name="what">调用名。</param>
    /// <returns>摘要；不存在返回 null。</returns>
    private static WfpFilterInfo? ReadAndFree(uint status, IntPtr filter, string what)
    {
        if (status == ErrFilterNotFound)
        {
            return null;
        }

        Check(status, what);
        try
        {
            return ReadFilter(filter);
        }
        finally
        {
            FwpmFreeMemory0(ref filter);
        }
    }

    /// <summary>把“查询”类调用的结果转成是否存在，并释放返回的内存。</summary>
    /// <param name="status">状态码。</param>
    /// <param name="value">返回的对象指针。</param>
    /// <param name="notFound">表示不存在的状态码。</param>
    /// <param name="what">调用名。</param>
    /// <returns>存在返回 true。</returns>
    private static bool Found(uint status, IntPtr value, uint notFound, string what)
    {
        if (status == notFound)
        {
            return false;
        }

        Check(status, what);
        FwpmFreeMemory0(ref value);
        return true;
    }

    /// <summary>把“删除”类调用的结果转成是否删除。</summary>
    /// <param name="status">状态码。</param>
    /// <param name="notFound">表示不存在的状态码。</param>
    /// <param name="what">调用名。</param>
    /// <returns>确实删掉了返回 true。</returns>
    private static bool Deleted(uint status, uint notFound, string what)
    {
        if (status == notFound)
        {
            return false;
        }

        Check(status, what);
        return true;
    }
}

/// <summary>WFP 调用失败：带原始状态码，方便对照 SDK。</summary>
/// <param name="status">状态码。</param>
/// <param name="what">调用名。</param>
internal sealed class WfpException(uint status, string what) : Exception($"{what} 失败：0x{status:X8}")
{
    public uint Status { get; } = status; // 原始状态码
}

/// <summary>一次 WFP 调用用到的非托管内存；Dispose 时统一释放。</summary>
internal sealed class NativeArena : IDisposable
{
    private readonly List<IntPtr> hGlobals = []; // AllocHGlobal 分配的
    private readonly List<IntPtr> wfpMemory = []; // WFP 分配、需 FwpmFreeMemory0 的

    /// <summary>把结构复制到非托管内存。</summary>
    /// <typeparam name="T">结构类型。</typeparam>
    /// <param name="value">结构值。</param>
    /// <returns>指针。</returns>
    public IntPtr Struct<T>(T value) where T : struct
    {
        IntPtr pointer = Marshal.AllocHGlobal(Marshal.SizeOf<T>()); // 目标内存
        hGlobals.Add(pointer);
        Marshal.StructureToPtr(value, pointer, false);
        return pointer;
    }

    /// <summary>把结构数组复制到非托管内存。</summary>
    /// <typeparam name="T">结构类型。</typeparam>
    /// <param name="values">数组。</param>
    /// <returns>指针；空数组返回零指针。</returns>
    public IntPtr Array<T>(T[] values) where T : struct
    {
        if (values.Length == 0)
        {
            return IntPtr.Zero;
        }

        int size = Marshal.SizeOf<T>(); // 单个元素大小
        IntPtr pointer = Marshal.AllocHGlobal(size * values.Length); // 目标内存
        hGlobals.Add(pointer);
        for (int i = 0; i < values.Length; i++)
        {
            Marshal.StructureToPtr(values[i], pointer + i * size, false);
        }

        return pointer;
    }

    /// <summary>把字节复制到非托管内存。</summary>
    /// <param name="bytes">字节。</param>
    /// <returns>指针。</returns>
    public IntPtr Bytes(byte[] bytes)
    {
        IntPtr pointer = Marshal.AllocHGlobal(bytes.Length); // 目标内存
        hGlobals.Add(pointer);
        Marshal.Copy(bytes, 0, pointer, bytes.Length);
        return pointer;
    }

    /// <summary>登记一块 WFP 分配的内存，Dispose 时用 FwpmFreeMemory0 释放。</summary>
    /// <param name="pointer">WFP 返回的指针。</param>
    public void AddWfpMemory(IntPtr pointer) => wfpMemory.Add(pointer);

    /// <summary>释放全部内存。</summary>
    public void Dispose()
    {
        foreach (IntPtr pointer in hGlobals)
        {
            Marshal.FreeHGlobal(pointer);
        }

        for (int i = 0; i < wfpMemory.Count; i++)
        {
            IntPtr pointer = wfpMemory[i]; // 需要 ref 传参的副本
            FwpmFreeMemory0(ref pointer);
        }

        hGlobals.Clear();
        wfpMemory.Clear();
    }
}
