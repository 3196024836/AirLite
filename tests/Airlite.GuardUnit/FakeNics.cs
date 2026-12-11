using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Airlite.GuardUnit;

/// <summary>假网卡的种类（属性测试随机组合）。</summary>
internal enum NicKind
{
    /// <summary>合格的物理网卡：已连接、有 IPv4 地址和网关。</summary>
    Good,

    /// <summary>没绑 IPv4（只有 IPv6）：取 IPv4 属性时像系统一样抛 10043。</summary>
    Ipv6Only,

    /// <summary>一取属性就抛异常。</summary>
    PropsThrow,

    /// <summary>读状态就抛异常。</summary>
    StatusThrow,

    /// <summary>没连接。</summary>
    Down,

    /// <summary>虚拟网卡（TUN）。</summary>
    Virtual,

    /// <summary>有 IPv4 地址但没网关。</summary>
    NoGateway,

    /// <summary>只有 169.254 自动地址。</summary>
    Apipa,
}

/// <summary>假网卡：照系统实现的行为模拟各种网卡（包括没绑 IPv4 时 GetIPv4Properties 抛 10043）。</summary>
/// <param name="kind">种类。</param>
/// <param name="index">接口序号。</param>
internal sealed class FakeNic(NicKind kind, int index) : NetworkInterface
{
    /// <summary>种类。</summary>
    public NicKind Kind => kind;

    /// <summary>接口序号。</summary>
    public int IndexValue => index;

    /// <inheritdoc/>
    public override string Name => kind == NicKind.Virtual ? $"Meta {index}" : $"以太网 {index}";

    /// <inheritdoc/>
    public override string Description => kind == NicKind.Virtual ? "Meta Tunnel" : "Realtek PCIe GbE";

    /// <inheritdoc/>
    public override string Id => $"{{fake-{index}}}";

    /// <inheritdoc/>
    public override OperationalStatus OperationalStatus => kind switch
    {
        NicKind.StatusThrow => throw new NetworkInformationException(31),
        NicKind.Down => OperationalStatus.Down,
        _ => OperationalStatus.Up,
    };

    /// <inheritdoc/>
    public override NetworkInterfaceType NetworkInterfaceType => NetworkInterfaceType.Ethernet;

    /// <inheritdoc/>
    public override bool Supports(NetworkInterfaceComponent networkInterfaceComponent) =>
        networkInterfaceComponent != NetworkInterfaceComponent.IPv4 || kind != NicKind.Ipv6Only;

    /// <inheritdoc/>
    public override IPInterfaceProperties GetIPProperties() =>
        kind == NicKind.PropsThrow ? throw new NetworkInformationException(1168) : new FakeProps(this);
}

/// <summary>假网卡属性：只实现选网卡会用到的成员。</summary>
/// <param name="nic">所属网卡。</param>
internal sealed class FakeProps(FakeNic nic) : IPInterfaceProperties
{
    /// <inheritdoc/>
    public override UnicastIPAddressInformationCollection UnicastAddresses => new FakeUnicasts(nic.Kind switch
    {
        NicKind.Ipv6Only => [IPAddress.Parse($"fe80::{nic.IndexValue}")],
        NicKind.Apipa => [IPAddress.Parse($"169.254.0.{nic.IndexValue}")],
        _ => [IPAddress.Parse($"192.168.{nic.IndexValue}.2")],
    });

    /// <inheritdoc/>
    public override GatewayIPAddressInformationCollection GatewayAddresses => new FakeGateways(nic.Kind switch
    {
        NicKind.NoGateway => [],
        NicKind.Ipv6Only => [IPAddress.Parse("fe80::1")],
        _ => [IPAddress.Parse($"192.168.{nic.IndexValue}.1")],
    });

    /// <inheritdoc/>
    public override IPv4InterfaceProperties GetIPv4Properties() =>
        nic.Kind == NicKind.Ipv6Only ? throw new NetworkInformationException((int)SocketError.ProtocolNotSupported) : new FakeV4(nic.IndexValue);

    /// <inheritdoc/>
    public override IPv6InterfaceProperties GetIPv6Properties() => throw new NotSupportedException();

    /// <inheritdoc/>
    public override IPAddressInformationCollection AnycastAddresses => throw new NotSupportedException();

    /// <inheritdoc/>
    public override IPAddressCollection DhcpServerAddresses => throw new NotSupportedException();

    /// <inheritdoc/>
    public override IPAddressCollection DnsAddresses => throw new NotSupportedException();

    /// <inheritdoc/>
    public override string DnsSuffix => "";

    /// <inheritdoc/>
    public override bool IsDnsEnabled => false;

    /// <inheritdoc/>
    public override bool IsDynamicDnsEnabled => false;

    /// <inheritdoc/>
    public override MulticastIPAddressInformationCollection MulticastAddresses => throw new NotSupportedException();

    /// <inheritdoc/>
    public override IPAddressCollection WinsServersAddresses => throw new NotSupportedException();
}

/// <summary>假单播地址集合。</summary>
/// <param name="addresses">地址。</param>
internal sealed class FakeUnicasts(IPAddress[] addresses) : UnicastIPAddressInformationCollection
{
    /// <inheritdoc/>
    public override int Count => addresses.Length;

    /// <inheritdoc/>
    public override IEnumerator<UnicastIPAddressInformation> GetEnumerator() =>
        addresses.Select(a => (UnicastIPAddressInformation)new FakeUnicast(a)).GetEnumerator();
}

/// <summary>假网关集合。</summary>
/// <param name="addresses">地址。</param>
internal sealed class FakeGateways(IPAddress[] addresses) : GatewayIPAddressInformationCollection
{
    /// <inheritdoc/>
    public override int Count => addresses.Length;

    /// <inheritdoc/>
    public override IEnumerator<GatewayIPAddressInformation> GetEnumerator() =>
        addresses.Select(a => (GatewayIPAddressInformation)new FakeGateway(a)).GetEnumerator();
}

/// <summary>假网关。</summary>
/// <param name="address">地址。</param>
internal sealed class FakeGateway(IPAddress address) : GatewayIPAddressInformation
{
    /// <inheritdoc/>
    public override IPAddress Address => address;
}

/// <summary>假单播地址：只有 Address 有用。</summary>
/// <param name="address">地址。</param>
internal sealed class FakeUnicast(IPAddress address) : UnicastIPAddressInformation
{
    /// <inheritdoc/>
    public override IPAddress Address => address;

    /// <inheritdoc/>
    public override bool IsDnsEligible => true;

    /// <inheritdoc/>
    public override bool IsTransient => false;

    /// <inheritdoc/>
    public override long AddressPreferredLifetime => 0;

    /// <inheritdoc/>
    public override long AddressValidLifetime => 0;

    /// <inheritdoc/>
    public override long DhcpLeaseLifetime => 0;

    /// <inheritdoc/>
    public override DuplicateAddressDetectionState DuplicateAddressDetectionState => DuplicateAddressDetectionState.Preferred;

    /// <inheritdoc/>
    public override IPAddress IPv4Mask => IPAddress.Parse("255.255.255.0");

    /// <inheritdoc/>
    public override PrefixOrigin PrefixOrigin => PrefixOrigin.Dhcp;

    /// <inheritdoc/>
    public override SuffixOrigin SuffixOrigin => SuffixOrigin.OriginDhcp;
}

/// <summary>假 IPv4 属性：只有 Index 有用。</summary>
/// <param name="index">接口序号。</param>
internal sealed class FakeV4(int index) : IPv4InterfaceProperties
{
    /// <inheritdoc/>
    public override int Index => index;

    /// <inheritdoc/>
    public override bool IsAutomaticPrivateAddressingActive => false;

    /// <inheritdoc/>
    public override bool IsAutomaticPrivateAddressingEnabled => false;

    /// <inheritdoc/>
    public override bool IsDhcpEnabled => true;

    /// <inheritdoc/>
    public override bool IsForwardingEnabled => false;

    /// <inheritdoc/>
    public override int Mtu => 1500;

    /// <inheritdoc/>
    public override bool UsesWins => false;
}
