using System.Net;
using System.Net.Sockets;

using static Airlite.Guard.Wfp.WfpNative;

namespace Airlite.Guard.Wfp;

/// <summary>一个批准的上游节点（P2）：Guard 预先解析好的 IP + 端口 + 协议。</summary>
/// <param name="Address">节点 IP。</param>
/// <param name="Port">节点端口。</param>
/// <param name="Protocol">6 = TCP，17 = UDP。</param>
internal sealed record ApprovedNode(IPAddress Address, ushort Port, byte Protocol);

/// <summary>一个工作区要开的放行（P1–P5）；不需要的项留空。</summary>
/// <param name="MihomoPort">本工作区 Mihomo 入口端口（P1、P3、P4 用）；0 表示不开。</param>
/// <param name="Nodes">P2：Mihomo 可连的节点。</param>
/// <param name="CpaToMihomo">P4：是否放行反代连本工作区入口。</param>
/// <param name="CpaListenPort">P5：反代本地监听端口；0 表示不开。</param>
/// <param name="BrowserToMihomo">是否开 P1（阶段 2 出口核对通过后才单独开）。</param>
/// <param name="MihomoAccept">是否开 P3。</param>
/// <param name="Slot">路径视图槽位：P1–P3 只放行该槽位的浏览器内核和 Mihomo（0 = 公共路径）。</param>
/// <param name="RelayPort">反代入口端口（阶段 4）：P3 也在此端口接受，P4 只连此端口；0 = 不开。</param>
/// <param name="LoginPort">P6：授权登录实例的回环端口（只有 Guard 去连它的管理接口）；0 = 不开。</param>
internal sealed record PermitRequest(ushort MihomoPort, IReadOnlyList<ApprovedNode> Nodes, bool CpaToMihomo,
    ushort CpaListenPort, bool BrowserToMihomo = true, bool MihomoAccept = true, int Slot = 0, ushort RelayPort = 0,
    ushort LoginPort = 0);

/// <summary>
/// 一个工作区的动态放行：全部挂在独立的动态 WFP 会话里。Guard 进程一死（含被强杀），BFE 自动删掉；
/// 主动撤销就是关闭会话。键在添加前登记到 <see cref="ActiveKeySet"/>，撤销时先标记、删完再注销，看守据此区分“自己加的”和“外来的”。
/// </summary>
internal sealed class WfpPermits : IDisposable
{
    private readonly WfpEngine engine; // 动态会话
    private readonly ActiveKeySet activeKeys; // 全局合法动态键
    private readonly List<(Guid Key, string Name)> added = []; // 本会话加的放行

    public IReadOnlyList<(Guid Key, string Name)> Added => added; // 已加的放行（键 + 名）

    /// <summary>打开动态会话并加入请求的放行。</summary>
    /// <param name="policy">Guard 策略（取各角色路径）。</param>
    /// <param name="request">放行请求。</param>
    /// <param name="activeKeys">全局合法动态键集合。</param>
    public WfpPermits(GuardPolicy policy, PermitRequest request, ActiveKeySet activeKeys)
    {
        this.activeKeys = activeKeys;
        engine = new WfpEngine(dynamic: true, "AirLite workspace permits");
        try
        {
            engine.InTransaction(() =>
            {
                foreach (WfpFilterSpec spec in Build(policy, request))
                {
                    activeKeys.Add(spec.Key);
                    added.Add((spec.Key, spec.Name));
                    engine.AddFilter(spec, WfpRules.ProviderKey, WfpRules.SubLayerKey);
                }
            });
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>撤销全部放行：先标记“正在撤销”（删除不算篡改），关闭会话（BFE 删除动态对象），再注销键。</summary>
    public void Dispose()
    {
        foreach ((Guid key, _) in added)
        {
            activeKeys.Retire(key);
        }

        try
        {
            engine.Dispose();
        }
        finally
        {
            foreach ((Guid key, _) in added)
            {
                activeKeys.Remove(key);
            }
        }
    }

    /// <summary>按请求生成放行规则。</summary>
    /// <param name="policy">Guard 策略。</param>
    /// <param name="request">放行请求。</param>
    /// <returns>规则列表（随机键，动态）。</returns>
    internal static List<WfpFilterSpec> Build(GuardPolicy policy, PermitRequest request)
    {
        List<WfpFilterSpec> list = []; // 结果
        WfpCondition loopback32 = new WfpCondition.RemoteV4(IPAddress.Loopback, 32); // 127.0.0.1
        WfpCondition loopback8 = new WfpCondition.RemoteV4(IPAddress.Parse("127.0.0.0"), 8); // 回环段
        WfpCondition tcp = new WfpCondition.Protocol(6); // TCP

        // P1：浏览器 → 127.0.0.1:本工作区入口，仅 TCP。
        if (request.MihomoPort != 0)
        {
            foreach (ManagedProgram browser in request.BrowserToMihomo ? SlotPrograms(policy, ProgramRole.Browser, request.Slot) : [])
            {
                list.Add(Permit("P1", ConnectV4, browser.Path,
                    [loopback32, new WfpCondition.RemotePort(request.MihomoPort), tcp]));
            }

            // P3：Mihomo 在入口端口接受回环连接。
            foreach (ManagedProgram mihomo in request.MihomoAccept ? SlotPrograms(policy, ProgramRole.Mihomo, request.Slot) : [])
            {
                list.Add(Permit("P3", AcceptV4, mihomo.Path,
                    [new WfpCondition.LocalPorts(request.MihomoPort, request.MihomoPort), loopback8]));
                if (request.RelayPort != 0)
                {
                    list.Add(Permit("P3", AcceptV4, mihomo.Path,
                        [new WfpCondition.LocalPorts(request.RelayPort, request.RelayPort), loopback8]));
                }
            }
        }

        // P2：Mihomo → 批准节点 IP:端口:协议。
        foreach (ApprovedNode node in request.Nodes)
        {
            bool v4 = node.Address.AddressFamily == AddressFamily.InterNetwork; // 节点是否 IPv4
            WfpCondition address = v4
                ? new WfpCondition.RemoteV4(node.Address, 32)
                : new WfpCondition.RemoteV6(node.Address, 128); // 节点地址
            foreach (ManagedProgram mihomo in SlotPrograms(policy, ProgramRole.Mihomo, request.Slot))
            {
                list.Add(Permit("P2", v4 ? ConnectV4 : ConnectV6, mihomo.Path,
                    [address, new WfpCondition.RemotePort(node.Port), new WfpCondition.Protocol(node.Protocol)]));
            }
        }

        // P4：反代 → 127.0.0.1:本工作区反代入口（没有单独入口时退回主入口）。
        ushort relayTarget = request.RelayPort != 0 ? request.RelayPort : request.MihomoPort; // P4 目标端口
        if (request.CpaToMihomo && relayTarget != 0)
        {
            foreach (ManagedProgram cpa in policy.Of(ProgramRole.Cpa))
            {
                list.Add(Permit("P4", ConnectV4, cpa.Path, [loopback32, new WfpCondition.RemotePort(relayTarget), tcp]));
            }
        }

        // P6：授权登录期间，反代登录实例在它的端口接受回环连接（只有 Guard 会去连）。
        if (request.LoginPort != 0)
        {
            foreach (ManagedProgram cpa in policy.Of(ProgramRole.Cpa))
            {
                list.Add(Permit("P6", AcceptV4, cpa.Path,
                    [new WfpCondition.LocalPorts(request.LoginPort, request.LoginPort), loopback8]));
            }
        }

        // P5：反代在本地端口接受回环连接。
        if (request.CpaListenPort != 0)
        {
            foreach (ManagedProgram cpa in policy.Of(ProgramRole.Cpa))
            {
                list.Add(Permit("P5", AcceptV4, cpa.Path,
                    [new WfpCondition.LocalPorts(request.CpaListenPort, request.CpaListenPort), loopback8]));
            }
        }

        return list;
    }

    /// <summary>某槽位某角色要放行的程序：槽位 0 是公共路径（不含视图），k 是视图 k（没配就退回公共路径）。</summary>
    /// <param name="policy">Guard 策略。</param>
    /// <param name="role">角色。</param>
    /// <param name="slot">槽位。</param>
    /// <returns>程序列表。</returns>
    private static List<ManagedProgram> SlotPrograms(GuardPolicy policy, ProgramRole role, int slot)
    {
        List<ManagedProgram> exact = policy.Programs.Where(p => p.Role == role && p.Slot == slot).ToList(); // 该槽位的
        return exact.Count > 0 || slot == 0 ? exact : policy.Programs.Where(p => p.Role == role && p.Slot == 0).ToList();
    }

    /// <summary>生成一条动态放行。</summary>
    /// <param name="rule">规则编号。</param>
    /// <param name="layer">层。</param>
    /// <param name="path">程序路径。</param>
    /// <param name="extra">除程序外的条件。</param>
    /// <returns>规则描述。</returns>
    private static WfpFilterSpec Permit(string rule, Guid layer, string path, WfpCondition[] extra) =>
        new(Guid.NewGuid(), $"AirLite {rule} permit {Path.GetFileName(path)}", layer, true, WfpRules.PermitWeight, 0,
            [new WfpCondition.App(path), .. extra]);
}

/// <summary>
/// 线程安全的 Guard 动态放行键表。约定（<see cref="WfpPermits"/> 遵守）：先 <see cref="Add"/> 再加过滤器；
/// 撤销时先 <see cref="Retire"/>，删掉过滤器后再 <see cref="Remove"/>。于是“过滤器存在”期间键一直在“允许存在”里，
/// 而“删它算篡改”只在 Retire 之前成立。
/// </summary>
internal sealed class ActiveKeySet
{
    private readonly object sync = new(); // 互斥
    private readonly HashSet<Guid> allowed = []; // 允许存在（含正在撤销的）
    private readonly HashSet<Guid> retiring = []; // 正在撤销：删掉是预期的
    private readonly List<HashSet<Guid>> windows = []; // 打开的核对窗口（各自累积窗口期内出现过的键）

    /// <summary>登记一个键（在加过滤器之前调用）。</summary>
    /// <param name="key">过滤器键。</param>
    public void Add(Guid key)
    {
        lock (sync)
        {
            allowed.Add(key);
            retiring.Remove(key);
            foreach (HashSet<Guid> window in windows)
            {
                window.Add(key);
            }
        }
    }

    /// <summary>标记为正在撤销（在删过滤器之前调用）：之后删掉它不算篡改，但它仍允许存在。</summary>
    /// <param name="key">过滤器键。</param>
    public void Retire(Guid key)
    {
        lock (sync)
        {
            if (allowed.Contains(key))
            {
                retiring.Add(key);
            }
        }
    }

    /// <summary>注销一个键（过滤器已删之后调用）。</summary>
    /// <param name="key">过滤器键。</param>
    public void Remove(Guid key)
    {
        lock (sync)
        {
            allowed.Remove(key);
            retiring.Remove(key);
        }
    }

    /// <summary>这条过滤器被删是否算篡改：登记过、且还没开始撤销。</summary>
    /// <param name="key">过滤器键。</param>
    /// <returns>删了算篡改返回 true。</returns>
    public bool IsLive(Guid key)
    {
        lock (sync)
        {
            return allowed.Contains(key) && !retiring.Contains(key);
        }
    }

    /// <summary>这条过滤器现在是否允许存在（Guard 自己加的，含正在撤销的）。</summary>
    /// <param name="key">过滤器键。</param>
    /// <returns>允许存在返回 true。</returns>
    public bool IsAllowed(Guid key)
    {
        lock (sync)
        {
            return allowed.Contains(key);
        }
    }

    /// <summary>
    /// 打开一个核对窗口：先打开，再枚举过滤器，枚举完再取 <see cref="KeyWindow.Keys"/>。
    /// 结果 = 打开时允许存在的 ∪ 窗口期内新登记的，覆盖“枚举期间任一时刻存在过的 Guard 过滤器”。
    /// 只在枚举前取一次快照会漏掉枚举期间新加的放行，把它误判成外来规则。
    /// </summary>
    /// <returns>窗口；用完 Dispose。</returns>
    public KeyWindow OpenWindow()
    {
        lock (sync)
        {
            HashSet<Guid> seen = [.. allowed]; // 打开时允许存在的
            windows.Add(seen);
            return new KeyWindow(this, seen);
        }
    }

    /// <summary>核对窗口：枚举期间出现过的合法键。</summary>
    internal sealed class KeyWindow : IDisposable
    {
        private readonly ActiveKeySet owner; // 所属集合
        private readonly HashSet<Guid> seen; // 累积的键

        /// <summary>创建窗口（只由 <see cref="OpenWindow"/> 调用）。</summary>
        /// <param name="owner">所属集合。</param>
        /// <param name="seen">累积集合。</param>
        internal KeyWindow(ActiveKeySet owner, HashSet<Guid> seen)
        {
            this.owner = owner;
            this.seen = seen;
        }

        /// <summary>到目前为止窗口内出现过的合法键（副本）。</summary>
        /// <returns>键集合。</returns>
        public HashSet<Guid> Keys()
        {
            lock (owner.sync)
            {
                return [.. seen];
            }
        }

        /// <summary>关闭窗口。</summary>
        public void Dispose()
        {
            lock (owner.sync)
            {
                owner.windows.Remove(seen);
            }
        }
    }
}
