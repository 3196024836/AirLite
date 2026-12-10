namespace Airlite.Guard;

/// <summary>
/// 端口划分：正式版（服务模式）和开发实例（console 模式）各用一段，互不重叠。
/// 开发机上一直装着正式版，它的 WFP R3 会拒绝别人绑 7900–7999，所以开发实例必须换段，且不许再写回正式段。
/// </summary>
/// <param name="Entrance">工作区入口（Mihomo 浏览器入口 + 反代入口）端口段。</param>
/// <param name="RelayPort">反代（CPA）默认监听端口。</param>
/// <param name="Forbidden">反代端口不许落进的段。</param>
internal sealed record PortPlan(PortReservation Entrance, int RelayPort, IReadOnlyList<PortReservation> Forbidden)
{
    public static readonly PortReservation ProductionEntrance = new(ProgramRole.Mihomo, 7900, 7999); // 正式版入口段（install.ps1 写进策略）
    public const int ProductionRelayPort = 8317; // 正式版反代默认端口
    public static readonly PortReservation DevEntrance = new(ProgramRole.Mihomo, 6900, 6999); // 开发实例入口段
    public const int DevRelayPort = 6317; // 开发实例反代默认端口

    /// <summary>按运行模式定端口划分。开发模式的策略只要碰到正式版的端口就拒绝启动。</summary>
    /// <param name="policy">策略。</param>
    /// <param name="service">服务模式（正式版）。</param>
    /// <returns>端口划分。</returns>
    public static PortPlan For(GuardPolicy policy, bool service)
    {
        PortReservation? own = policy.Reservations.FirstOrDefault(r => r.Role == ProgramRole.Mihomo); // 策略里写的入口段
        if (service)
        {
            PortReservation entrance = own ?? ProductionEntrance; // 正式版行为不变
            return new PortPlan(entrance, ProductionRelayPort, [entrance]);
        }

        foreach (PortReservation reservation in policy.Reservations)
        {
            if (Overlaps(reservation, ProductionEntrance) || Contains(reservation, ProductionRelayPort))
            {
                throw new InvalidDataException(
                    $"开发实例的保留段 {reservation.Low}–{reservation.High} 和正式版端口（{ProductionEntrance.Low}–{ProductionEntrance.High}、{ProductionRelayPort}）重叠；开发实例用 {DevEntrance.Low}–{DevEntrance.High}");
            }
        }

        PortReservation dev = own ?? DevEntrance; // 开发入口段
        return new PortPlan(dev, DevRelayPort, [dev, ProductionEntrance]);
    }

    /// <summary>端口是否落在禁止段里。</summary>
    /// <param name="port">端口。</param>
    /// <returns>落在里面返回该段，否则 null。</returns>
    public PortReservation? ForbiddenFor(int port) => Forbidden.FirstOrDefault(r => Contains(r, port));

    /// <summary>两段是否有交集。</summary>
    private static bool Overlaps(PortReservation a, PortReservation b) => a.Low <= b.High && b.Low <= a.High;

    /// <summary>段里是否含某端口。</summary>
    private static bool Contains(PortReservation range, int port) => port >= range.Low && port <= range.High;
}
