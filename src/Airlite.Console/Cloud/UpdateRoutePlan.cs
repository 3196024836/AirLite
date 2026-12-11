namespace AirLite.Gui.Cloud;

/// <summary>更新线路的种类（数值小的先试）。</summary>
internal enum UpdateRouteKind
{
    /// <summary>控制台自己的 HttpClient，走用户的系统代理。</summary>
    SystemProxy = 0,

    /// <summary>Guard 直连 GitHub（不走代理）。</summary>
    Direct = 1,

    /// <summary>经一个通过完整检测、没被账号占用的订阅节点（Guard 临时开的隔离线路，不是账号的专属出口）；具体用哪个节点由 Guard 现挑，逐个重试。</summary>
    Node = 2,
}

/// <summary>一条候选更新线路。</summary>
/// <param name="Kind">种类。</param>
/// <param name="Id">线路标识（节点 id 等）。</param>
/// <param name="Country">出口国家两位代码；只用来显示，选线路时一概不看。</param>
/// <param name="Qualified">节点是否通过完整检测（Node 种类必须为 true）。</param>
/// <param name="AccountBound">是否是某个账号会话的专属出口（true 一律不许用）。</param>
/// <param name="Available">现在能不能用。</param>
internal sealed record UpdateLine(UpdateRouteKind Kind, string Id, string? Country, bool Qualified, bool AccountBound, bool Available);

/// <summary>
/// 更新线路选择（纯函数）：不要求任何国家的出口（尤其不要求美国），任何可用线路都行；
/// 只守两条安全线：账号会话的专属出口不许用，节点必须是合格的。
/// </summary>
internal static class UpdateRoutePlan
{
    /// <summary>从候选线路里排出要试的顺序：先系统代理、再 Guard 直连、最后各合格节点（同种类按 Id 排，保证结果稳定）。</summary>
    /// <param name="lines">候选线路。</param>
    /// <returns>可用且合规的线路，按尝试顺序；一条都没有时抛 <see cref="CloudException"/>。</returns>
    public static IReadOnlyList<UpdateLine> Plan(IEnumerable<UpdateLine> lines)
    {
        List<UpdateLine> plan = lines
            .Where(l => l.Available && !l.AccountBound && (l.Kind != UpdateRouteKind.Node || l.Qualified)) // 可用、不是账号专属、节点要合格
            .OrderBy(l => l.Kind).ThenBy(l => l.Id, StringComparer.Ordinal)
            .ToList(); // 排好的线路
        if (plan.Count == 0)
        {
            throw new CloudException("没有可用的更新线路：系统代理没开、Guard 没连上，也没有通过检测的节点。");
        }

        return plan;
    }
}
