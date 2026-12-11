using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Airlite.Guard;

/// <summary>选中的物理网卡。</summary>
/// <param name="Name">网卡名（Mihomo interface-name 用的就是它）。</param>
/// <param name="Index">IPv4 接口序号。</param>
/// <param name="Address">网卡的 IPv4 地址。</param>
/// <param name="Description">网卡描述（给人看）。</param>
internal sealed record PhysicalNic(string Name, int Index, IPAddress Address, string Description);

/// <summary>
/// 内外网独立（D13）：给工作区的 Mihomo 选一块物理网卡绑定出站，并核对它到节点的连接确实从这块网卡出去。
/// 外层 Clash 开 TUN 时默认路由会指向 TUN 虚拟网卡；绑定物理网卡后 Mihomo 的套接字带 IP_UNICAST_IF，直接从物理网卡出，
/// 不会被外层再包一层。核对连接的本机地址是兜底：本机地址不是物理网卡的地址，就说明线路被别的东西接管了。
/// </summary>
internal static class NetPath
{
    private static readonly string[] VirtualMarks =
    [
        "wintun", "tap-", "tap ", "tun", "meta", "clash", "mihomo", "tailscale", "zerotier", "wireguard", "vpn", "virtual",
        "hyper-v", "vmware", "virtualbox", "vethernet", "loopback", "npcap", "bluetooth", "wsl", "docker", "openvpn", "sing-box",
    ]; // 名字或描述里带这些词的网卡不算物理网卡

    /// <summary>选物理网卡：已连接、有 IPv4 地址和默认网关、不是虚拟网卡；有多块时取默认路由跃点最小的。</summary>
    /// <returns>网卡；一块都没有时抛异常（不许回落到虚拟网卡）。</returns>
    public static PhysicalNic PickPhysical() => PickPhysical(AllInterfaces(), DefaultRouteMetrics());

    /// <summary>
    /// 从给定网卡列表里选物理网卡（测试可传假网卡）。每块网卡单独读、单独兜住：某块网卡没绑 IPv4
    /// （系统读它的 IPv4 属性会抛 10043）或读属性出任何错，只跳过那一块，不让整个检测失败。
    /// </summary>
    /// <param name="nics">网卡列表。</param>
    /// <param name="metrics">各接口默认路由的最小跃点。</param>
    /// <returns>网卡；一块都没有时抛白话原因的 InvalidOperationException。</returns>
    internal static PhysicalNic PickPhysical(IEnumerable<NetworkInterface> nics, Dictionary<int, uint> metrics)
    {
        int unreadable = 0; // 读不出属性、被跳过的网卡数
        List<(PhysicalNic Nic, uint Metric)> candidates = EachNic(nics, ReadPhysical, () => unreadable++)
            .Select(nic => (nic, metrics.GetValueOrDefault(nic.Index, uint.MaxValue)))
            .ToList(); // 候选
        string skipped = unreadable > 0 ? $"；另有 {unreadable} 块网卡读不出信息，已跳过" : ""; // 跳过说明
        return candidates.OrderBy(c => c.Metric).Select(c => c.Nic).FirstOrDefault()
            ?? throw new InvalidOperationException($"没找到可用的物理网卡（要已连接、有 IPv4 和默认网关，虚拟网卡和 TUN 不算{skipped}）");
    }

    /// <summary>
    /// 逐块读网卡：每块单独 try，读这一块出任何异常都只跳过这一块（网卡信息来自系统和驱动，哪块都可能读不出来）。
    /// 所有遍历网卡的地方都走这里，不要再直接对 GetAllNetworkInterfaces() 的结果连着调属性。
    /// </summary>
    /// <typeparam name="T">每块网卡读出的结果。</typeparam>
    /// <param name="nics">网卡列表。</param>
    /// <param name="read">读一块网卡；不合要求返回 null。</param>
    /// <param name="onError">某块网卡读出错时调用（可空）。</param>
    /// <returns>读出来的结果（跳过 null 和出错的）。</returns>
    internal static IEnumerable<T> EachNic<T>(IEnumerable<NetworkInterface> nics, Func<NetworkInterface, T?> read, Action? onError = null)
        where T : class
    {
        foreach (NetworkInterface nic in nics)
        {
            T? value; // 这块网卡的结果
            try
            {
                value = read(nic);
            }
            catch (Exception)
            {
                onError?.Invoke(); // 只跳过这一块（系统/驱动给的网卡信息不可信，任何异常都不该拖垮整个检测）
                continue;
            }

            if (value is not null)
            {
                yield return value;
            }
        }
    }

    /// <summary>系统网卡列表；连列表都读不出来时给白话原因。</summary>
    /// <returns>网卡列表。</returns>
    internal static NetworkInterface[] AllInterfaces()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces();
        }
        catch (NetworkInformationException error)
        {
            throw new InvalidOperationException($"读不到本机网卡列表（系统网络组件出错，错误码 {error.ErrorCode}），稍后点「重新检测」", error);
        }
    }

    /// <summary>读一块网卡，看它是不是合格的物理网卡。先确认绑了 IPv4 再读 IPv4 属性。</summary>
    /// <param name="nic">网卡。</param>
    /// <returns>合格时返回网卡信息，否则 null。</returns>
    private static PhysicalNic? ReadPhysical(NetworkInterface nic)
    {
        if (nic.OperationalStatus != OperationalStatus.Up || !IsPhysicalType(nic.NetworkInterfaceType) || IsVirtual(nic.Name, nic.Description)
            || !nic.Supports(NetworkInterfaceComponent.IPv4))
        {
            return null;
        }

        IPInterfaceProperties properties = nic.GetIPProperties(); // 属性
        IPAddress? address = properties.UnicastAddresses
            .Select(a => a.Address)
            .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.ToString().StartsWith("169.254.", StringComparison.Ordinal)); // IPv4
        bool hasGateway = properties.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)); // 有网关
        if (address is null || !hasGateway)
        {
            return null;
        }

        int index = properties.GetIPv4Properties()?.Index ?? -1; // 接口序号
        return index < 0 ? null : new PhysicalNic(nic.Name, index, address, nic.Description);
    }

    /// <summary>名字或描述像虚拟网卡（TUN、VPN、虚拟机等）。</summary>
    /// <param name="name">网卡名。</param>
    /// <param name="description">描述。</param>
    /// <returns>是否虚拟。</returns>
    public static bool IsVirtual(string name, string description)
    {
        string text = $"{name} {description}".ToLowerInvariant(); // 合并文本
        return VirtualMarks.Any(text.Contains);
    }

    /// <summary>默认路由签名：所有 0.0.0.0/0、0.0.0.0/1、128.0.0.0/1 路由的接口、下一跳、跃点。外层开关 TUN、切网卡都会改它。</summary>
    /// <returns>签名文本。</returns>
    public static string DefaultRouteSignature()
    {
        List<string> parts = []; // 路由
        foreach (Route route in Routes())
        {
            if (route.Destination == 0 && route.Mask == 0 || route.Mask == 0x80 && (route.Destination == 0 || route.Destination == 0x80))
            {
                parts.Add($"{new IPAddress(route.Destination)}/{new IPAddress(route.Mask)}>{new IPAddress(route.NextHop)}@{route.Index}#{route.Metric}");
            }
        }

        parts.Sort(StringComparer.Ordinal);
        return string.Join(",", parts);
    }

    /// <summary>外层 TUN：系统默认路由（有 0/1+128/1 就看它们，否则看跃点最小的 0/0）落在虚拟网卡上时返回它的名字。只读，不改。</summary>
    /// <returns>虚拟网卡名；默认路由在物理网卡上时为 null。</returns>
    public static string? OuterTunName()
    {
        List<Route> routes = Routes(); // 路由表
        List<Route> halves = routes.Where(r => r.Mask == 0x80 && (r.Destination == 0 || r.Destination == 0x80)).ToList(); // 0/1 和 128/1
        Route? best = halves.Count > 0
            ? halves.MinBy(r => r.Metric)
            : routes.Where(r => r.Destination == 0 && r.Mask == 0).MinBy(r => r.Metric); // 实际生效的默认路由
        if (best is null)
        {
            return null;
        }

        NetworkInterface? owner = EachNic<NetworkInterface>(AllInterfaces(),
            n => n.Supports(NetworkInterfaceComponent.IPv4) && n.GetIPProperties().GetIPv4Properties()?.Index == best.Index ? n : null)
            .FirstOrDefault(); // 所在网卡
        return owner is not null && (IsVirtual(owner.Name, owner.Description) || !IsPhysicalType(owner.NetworkInterfaceType)) ? owner.Name : null;
    }

    /// <summary>某进程到某节点的 TCP 连接，本机地址都必须是物理网卡地址（IPv4 表）。</summary>
    /// <param name="pid">Mihomo PID。</param>
    /// <param name="node">节点地址。</param>
    /// <param name="expected">物理网卡地址。</param>
    /// <returns>(连接数, 不是从物理网卡出去的本机地址列表)。</returns>
    public static (int Count, List<string> Wrong) CheckConnections(int pid, IPAddress node, IPAddress expected)
    {
        int count = 0; // 连接数
        List<string> wrong = []; // 不对的本机地址
        uint nodeRaw = BitConverter.ToUInt32(node.GetAddressBytes()); // 节点地址（网络序原样）
        uint expectedRaw = BitConverter.ToUInt32(expected.GetAddressBytes()); // 期望本机地址
        foreach ((uint local, uint remote, int owner, uint state) in TcpRows())
        {
            if (owner != pid || remote != nodeRaw || state != 5)
            {
                continue; // 只看本进程到节点、已建立（ESTABLISHED=5）的连接
            }

            count++;
            if (local != expectedRaw)
            {
                wrong.Add(new IPAddress(local).ToString());
            }
        }

        return (count, wrong);
    }

    /// <summary>网卡类型是不是物理类（以太网、Wi‑Fi）。</summary>
    /// <param name="type">类型。</param>
    /// <returns>是否。</returns>
    private static bool IsPhysicalType(NetworkInterfaceType type) => type is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211
        or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.FastEthernetFx;

    /// <summary>各接口默认路由（0.0.0.0/0）的最小跃点（路由跃点 + 接口跃点由系统合并在 Metric1 里）。</summary>
    /// <returns>接口序号 → 跃点。</returns>
    private static Dictionary<int, uint> DefaultRouteMetrics()
    {
        Dictionary<int, uint> metrics = []; // 结果
        foreach (Route route in Routes().Where(r => r.Destination == 0 && r.Mask == 0))
        {
            metrics[route.Index] = Math.Min(metrics.GetValueOrDefault(route.Index, uint.MaxValue), route.Metric);
        }

        return metrics;
    }

    /// <summary>读 IPv4 路由表。</summary>
    /// <returns>路由列表（地址为网络序原样）。</returns>
    private static List<Route> Routes()
    {
        int size = 0; // 缓冲大小
        GetIpForwardTable(IntPtr.Zero, ref size, false);
        IntPtr buffer = Marshal.AllocHGlobal(size); // 缓冲
        try
        {
            if (GetIpForwardTable(buffer, ref size, false) != 0)
            {
                return [];
            }

            int count = Marshal.ReadInt32(buffer); // 行数
            List<Route> routes = new(count); // 结果
            const int rowSize = 14 * 4; // MIB_IPFORWARDROW 是 14 个 DWORD
            for (int i = 0; i < count; i++)
            {
                IntPtr row = buffer + 4 + i * rowSize; // 这一行
                routes.Add(new Route((uint)Marshal.ReadInt32(row), (uint)Marshal.ReadInt32(row, 4), (uint)Marshal.ReadInt32(row, 12),
                    Marshal.ReadInt32(row, 16), (uint)Marshal.ReadInt32(row, 36)));
            }

            return routes;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>读 IPv4 TCP 连接表（带所属 PID）。</summary>
    /// <returns>(本机地址, 远端地址, PID, 状态)。</returns>
    private static List<(uint Local, uint Remote, int Pid, uint State)> TcpRows()
    {
        int size = 0; // 缓冲大小
        GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2, 5, 0); // AF_INET, TCP_TABLE_OWNER_PID_ALL
        IntPtr buffer = Marshal.AllocHGlobal(size + 4096); // 缓冲（留余量，表在两次调用间可能变大）
        size += 4096;
        try
        {
            if (GetExtendedTcpTable(buffer, ref size, false, 2, 5, 0) != 0)
            {
                throw new InvalidOperationException("读不到 TCP 连接表");
            }

            int count = Marshal.ReadInt32(buffer); // 行数
            List<(uint, uint, int, uint)> rows = new(count); // 结果
            const int rowSize = 6 * 4; // MIB_TCPROW_OWNER_PID
            for (int i = 0; i < count; i++)
            {
                IntPtr row = buffer + 4 + i * rowSize; // 这一行
                rows.Add(((uint)Marshal.ReadInt32(row, 4), (uint)Marshal.ReadInt32(row, 12), Marshal.ReadInt32(row, 20), (uint)Marshal.ReadInt32(row)));
            }

            return rows;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>一条 IPv4 路由。</summary>
    /// <param name="Destination">目的地址。</param>
    /// <param name="Mask">掩码。</param>
    /// <param name="NextHop">下一跳。</param>
    /// <param name="Index">接口序号。</param>
    /// <param name="Metric">跃点。</param>
    private sealed record Route(uint Destination, uint Mask, uint NextHop, int Index, uint Metric);

    [DllImport("iphlpapi.dll")]
    private static extern int GetIpForwardTable(IntPtr table, ref int size, bool order);

    [DllImport("iphlpapi.dll")]
    private static extern int GetExtendedTcpTable(IntPtr table, ref int size, bool order, int family, int tableClass, int reserved);
}
