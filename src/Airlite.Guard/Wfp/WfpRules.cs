using System.Net;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text;

using static Airlite.Guard.Wfp.WfpNative;

namespace Airlite.Guard.Wfp;

/// <summary>规则核对结果：缺失、被改、外来三类，任何一类非空即视为“规则不完整”。</summary>
/// <param name="Missing">应有但不存在的规则名。</param>
/// <param name="Changed">键对上但内容（层、动作、标志、条件数、子层）不符的规则名。</param>
/// <param name="Foreign">挂在 AirLite 子层/提供者下、但不是 AirLite 预期的过滤器。</param>
/// <param name="Present">实际存在的预期规则数（含开机过滤器）。</param>
/// <param name="BootTimePresent">实际存在的开机过滤器数。</param>
/// <param name="Expected">预期规则数。</param>
internal sealed record RuleReport(List<string> Missing, List<string> Changed, List<WfpFilterInfo> Foreign,
    int Present, int BootTimePresent, int Expected)
{
    /// <summary>输出契约里的键（tests\stage1\stage1-common.ps1 的 Test-RulesJson 按同一组核对）。</summary>
    public static readonly string[] JsonKeys = ["expected", "present", "bootTime", "intact", "missing", "changed", "foreign"];

    public bool Intact => Missing.Count == 0 && Changed.Count == 0 && Foreign.Count == 0; // 规则完整

    /// <summary>
    /// 转 JSON（`rules` 命令、status、修复共用这一份）。不输出“残留”：装着时 AirLite 名下的规则全是预期的，
    /// 残留只在卸载之后才有意义（见 uninstall-rules）。以前 `rules` 把全部规则列成残留，和 intact=true 自相矛盾。
    /// </summary>
    /// <returns>JSON。</returns>
    public JsonObject ToJson() => new()
    {
        ["expected"] = Expected,
        ["present"] = Present,
        ["bootTime"] = BootTimePresent,
        ["intact"] = Intact,
        ["missing"] = new JsonArray(Missing.Select(m => (JsonNode)m).ToArray()),
        ["changed"] = new JsonArray(Changed.Select(m => (JsonNode)m).ToArray()),
        ["foreign"] = new JsonArray(Foreign.Select(f => (JsonNode)$"{f.Key} {f.Name}").ToArray()),
    };
}

/// <summary>
/// AirLite 的持久规则（R0–R5 + 开机过滤器）：由策略推导出确定性的过滤器集合，负责安装、核对、修复和精确卸载。
/// 放行（P1–P5）不在这里，见 <see cref="WfpPermits"/>。
/// </summary>
internal sealed class WfpRules
{
    public static readonly Guid ProviderKey = KeyOf("provider"); // AirLite 提供者
    public static readonly Guid SubLayerKey = KeyOf("sublayer"); // R0：AirLite 专用子层
    public const ushort SubLayerWeight = 0xFFFF; // 子层权重：最高
    public const byte DenyWeight = 1; // 拒绝权重
    public const byte PermitWeight = 10; // 放行权重（高于拒绝，子层内高权重胜出）

    public static readonly Guid[] Layers = [ConnectV4, ConnectV6, AcceptV4, AcceptV6, BindV4, BindV6]; // 涉及的层

    private static readonly (Guid Layer, string Name)[] TrafficLayers =
    [
        (ConnectV4, "connect-v4"), (ConnectV6, "connect-v6"), (AcceptV4, "accept-v4"), (AcceptV6, "accept-v6"),
    ]; // 默认拒绝覆盖的四个层

    private readonly List<WfpFilterSpec> specs; // 预期的全部持久/开机过滤器

    public IReadOnlyList<WfpFilterSpec> Specs => specs; // 预期规则（只读）

    /// <summary>由策略推导规则集合。</summary>
    /// <param name="policy">Guard 策略。</param>
    public WfpRules(GuardPolicy policy)
    {
        specs = Build(policy);
    }

    /// <summary>由名字算出确定性 GUID：同一策略每次安装得到相同的键，卸载可按键精确删除。</summary>
    /// <param name="name">规则标识。</param>
    /// <returns>GUID。</returns>
    public static Guid KeyOf(string name)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes("airlite-guard/1/" + name.ToLowerInvariant())); // 摘要
        return new Guid(hash.AsSpan(0, 16));
    }

    /// <summary>安装提供者、子层和全部缺失的规则；已存在的不动。</summary>
    /// <param name="engine">非动态引擎会话（需管理员/SYSTEM）。</param>
    /// <returns>新增的规则数。</returns>
    public int Install(WfpEngine engine)
    {
        RuleReport before = Inspect(engine, new ActiveKeySet()); // 安装前状态
        HashSet<string> missing = [.. before.Missing]; // 需要补的规则名
        int added = 0; // 新增数

        // 持久对象放一个事务：要么全进，要么全不进。
        engine.InTransaction(() =>
        {
            engine.EnsureProvider(ProviderKey, "AirLite Guard");
            engine.EnsureSubLayer(SubLayerKey, ProviderKey, "AirLite R0", SubLayerWeight);
            foreach (WfpFilterSpec spec in specs.Where(s => s.Flags == FilterPersistent && missing.Contains(s.Name)))
            {
                engine.AddFilter(spec, ProviderKey, SubLayerKey);
                added++;
            }
        });

        // 开机过滤器单独加：和持久标志互斥，且部分系统不允许它引用提供者，失败时去掉提供者重试。
        foreach (WfpFilterSpec spec in specs.Where(s => s.Flags == FilterBootTime && missing.Contains(s.Name)))
        {
            try
            {
                engine.AddFilter(spec, ProviderKey, SubLayerKey);
            }
            catch (WfpException error)
            {
                Log.Write($"开机过滤器带提供者添加失败（{error.Message}），改为不带提供者：{spec.Name}");
                engine.AddFilter(spec, null, SubLayerKey);
            }

            added++;
        }

        return added;
    }

    /// <summary>核对规则：逐层枚举（含开机过滤器），和预期集合比对。</summary>
    /// <param name="engine">引擎会话。</param>
    /// <param name="dynamicKeys">Guard 自己的动态放行键表。</param>
    /// <returns>核对结果。</returns>
    public RuleReport Inspect(WfpEngine engine, ActiveKeySet dynamicKeys)
    {
        // 先开窗口再枚举、枚举完再取键：枚举期间新加的放行也算 Guard 自己的（见 ActiveKeySet.OpenWindow）。
        using ActiveKeySet.KeyWindow window = dynamicKeys.OpenWindow(); // 核对窗口
        Dictionary<Guid, WfpFilterInfo> seen = []; // 实际存在、和 AirLite 有关的过滤器
        foreach (Guid layer in Layers)
        {
            foreach (WfpFilterInfo filter in engine.EnumFilters(layer, null, includeBootTime: true))
            {
                if (filter.SubLayer == SubLayerKey || filter.Provider == ProviderKey)
                {
                    seen[filter.Key] = filter;
                }
            }
        }

        List<string> missing = []; // 缺失
        List<string> changed = []; // 被改
        int present = 0; // 存在的预期规则数
        int bootPresent = 0; // 存在的开机过滤器数

        // 预期规则逐条比对关键属性。
        foreach (WfpFilterSpec spec in specs)
        {
            if (!seen.Remove(spec.Key, out WfpFilterInfo? actual))
            {
                missing.Add(spec.Name);
                continue;
            }

            present++;
            if (spec.Flags == FilterBootTime)
            {
                bootPresent++;
            }

            uint expectedFlags = spec.Flags | (spec.Permit ? 0 : FilterClearActionRight); // 预期标志
            const uint FlagMask = FilterPersistent | FilterBootTime | FilterClearActionRight; // 参与比对的标志位
            bool same = actual.Layer == spec.Layer && actual.SubLayer == SubLayerKey
                && actual.Action == (spec.Permit ? ActionPermit : ActionBlock)
                && (actual.Flags & FlagMask) == expectedFlags
                && actual.ConditionCount == spec.Conditions.Count; // 关键属性一致
            if (!same)
            {
                changed.Add(spec.Name);
            }
        }

        // 剩下的：枚举期间 Guard 动态放行之外的都是外来规则。
        HashSet<Guid> allowedDynamic = window.Keys(); // 枚举期间出现过的合法动态键
        List<WfpFilterInfo> foreign = seen.Values.Where(f => !allowedDynamic.Contains(f.Key)).ToList(); // 外来
        return new RuleReport(missing, changed, foreign, present, bootPresent, Specs.Count);
    }

    /// <summary>修复：删掉外来和被改的，补上缺失的。</summary>
    /// <param name="engine">非动态引擎会话。</param>
    /// <param name="dynamicKeys">Guard 自己的动态放行键表。</param>
    /// <returns>修复后的核对结果。</returns>
    public RuleReport Repair(WfpEngine engine, ActiveKeySet dynamicKeys)
    {
        RuleReport report = Inspect(engine, dynamicKeys); // 修复前
        foreach (WfpFilterInfo filter in report.Foreign)
        {
            Log.Write($"删除外来过滤器：{filter.Name} key={filter.Key} id={filter.Id}");
            DeleteAny(engine, filter);
        }

        foreach (WfpFilterSpec spec in specs.Where(s => report.Changed.Contains(s.Name)))
        {
            Log.Write($"删除被改的规则以便重建：{spec.Name}");
            engine.DeleteFilter(spec.Key);
        }

        Install(engine);
        return Inspect(engine, dynamicKeys);
    }

    /// <summary>精确卸载：按键删预期规则，再清扫挂在 AirLite 提供者/子层下的任何残留，最后删子层和提供者。</summary>
    /// <param name="engine">非动态引擎会话。</param>
    /// <returns>卸载后的残留描述；空列表表示干净。</returns>
    public List<string> Uninstall(WfpEngine engine)
    {
        // 预期规则按键删除。
        foreach (WfpFilterSpec spec in specs)
        {
            engine.DeleteFilter(spec.Key);
        }

        // 清扫：旧策略版本留下的、外来挂进子层的。
        foreach (Guid layer in Layers)
        {
            foreach (WfpFilterInfo filter in engine.EnumFilters(layer, null, includeBootTime: true))
            {
                if (filter.SubLayer == SubLayerKey || filter.Provider == ProviderKey)
                {
                    DeleteAny(engine, filter);
                }
            }
        }

        engine.DeleteSubLayer(SubLayerKey);
        engine.DeleteProvider(ProviderKey);
        return Residue(engine);
    }

    /// <summary>查询残留：任何层里挂 AirLite 提供者/子层的过滤器，以及子层、提供者本身。</summary>
    /// <param name="engine">引擎会话。</param>
    /// <returns>残留描述列表。</returns>
    public static List<string> Residue(WfpEngine engine)
    {
        List<string> residue = []; // 残留
        foreach (Guid layer in Layers)
        {
            foreach (WfpFilterInfo filter in engine.EnumFilters(layer, null, includeBootTime: true))
            {
                if (filter.SubLayer == SubLayerKey || filter.Provider == ProviderKey)
                {
                    residue.Add($"filter {filter.Key} {filter.Name}");
                }
            }
        }

        if (engine.SubLayerExists(SubLayerKey))
        {
            residue.Add($"sublayer {SubLayerKey}");
        }

        if (engine.ProviderExists(ProviderKey))
        {
            residue.Add($"provider {ProviderKey}");
        }

        return residue;
    }

    /// <summary>删除一条过滤器：先按键，键删不掉（开机过滤器等）再按 ID。</summary>
    /// <param name="engine">引擎会话。</param>
    /// <param name="filter">过滤器摘要。</param>
    private static void DeleteAny(WfpEngine engine, WfpFilterInfo filter)
    {
        if (!engine.DeleteFilter(filter.Key))
        {
            engine.DeleteFilter(filter.Id);
        }
    }

    /// <summary>由策略生成全部预期规则。</summary>
    /// <param name="policy">Guard 策略。</param>
    /// <returns>规则列表。</returns>
    private static List<WfpFilterSpec> Build(GuardPolicy policy)
    {
        List<WfpFilterSpec> list = []; // 结果

        // 增补或修复按标识匹配，不能让多个同名程序共享一个显示名。
        static string Label(ManagedProgram p) => $"{Path.GetFileName(p.Path)} [slot {p.Slot}]";

        // R1/R2/R4：业务程序四层硬拒绝，持久一份 + 开机一份。
        foreach (ManagedProgram program in policy.Programs.Where(p => p.Role is not (ProgramRole.Console or ProgramRole.BrowserHost)))
        {
            string rule = program.Role switch
            {
                ProgramRole.Browser => "R1",
                ProgramRole.Mihomo => "R2",
                _ => "R4",
            }; // 规则编号
            foreach ((Guid layer, string layerName) in TrafficLayers)
            {
                WfpCondition[] app = [new WfpCondition.App(program.Path)]; // 条件：只认该路径
                string id = $"{rule}/{layerName}/{program.Path}"; // 键的来源
                list.Add(new WfpFilterSpec(KeyOf("deny/" + id), $"AirLite {rule} deny {layerName} {Label(program)}",
                    layer, false, DenyWeight, FilterPersistent, app));
                list.Add(new WfpFilterSpec(KeyOf("boot/" + id), $"AirLite {rule} boot {layerName} {Label(program)}",
                    layer, false, DenyWeight, FilterBootTime, app));
            }
        }

        // R5：控制台四层硬拒绝，只放行回环。
        foreach (ManagedProgram program in policy.Programs.Where(p => p.Role is ProgramRole.Console or ProgramRole.BrowserHost))
        {
            foreach ((Guid layer, string layerName) in TrafficLayers)
            {
                bool v4 = layer == ConnectV4 || layer == AcceptV4; // 本层是否 IPv4
                WfpCondition loopback = v4
                    ? new WfpCondition.RemoteV4(IPAddress.Parse("127.0.0.0"), 8)
                    : new WfpCondition.RemoteV6(IPAddress.IPv6Loopback, 128); // 回环地址段
                string id = $"R5/{layerName}/{program.Path}"; // 键的来源
                list.Add(new WfpFilterSpec(KeyOf("deny/" + id), $"AirLite R5 deny {layerName} {Label(program)}",
                    layer, false, DenyWeight, FilterPersistent, [new WfpCondition.App(program.Path)]));
                list.Add(new WfpFilterSpec(KeyOf("loop/" + id), $"AirLite R5 loopback {layerName} {Label(program)}",
                    layer, true, PermitWeight, FilterPersistent, [new WfpCondition.App(program.Path), loopback]));
            }
        }

        // R3：保留端口段谁都不能绑，只有指定角色的程序例外（子层内高权重放行胜出）。
        foreach (PortReservation reservation in policy.Reservations)
        {
            foreach ((Guid layer, string layerName) in new[] { (BindV4, "bind-v4"), (BindV6, "bind-v6") })
            {
                WfpCondition ports = new WfpCondition.LocalPorts(reservation.Low, reservation.High); // 保留段
                string id = $"R3/{layerName}/{reservation.Low}-{reservation.High}"; // 键的来源
                list.Add(new WfpFilterSpec(KeyOf("deny/" + id), $"AirLite R3 reserve {layerName} {reservation.Low}-{reservation.High}",
                    layer, false, DenyWeight, FilterPersistent, [ports]));
                foreach (ManagedProgram program in policy.Of(reservation.Role))
                {
                    list.Add(new WfpFilterSpec(KeyOf($"own/{id}/{program.Path}"),
                        $"AirLite R3 owner {layerName} {reservation.Low}-{reservation.High} {Label(program)}",
                        layer, true, PermitWeight, FilterPersistent, [new WfpCondition.App(program.Path), ports]));
                }
            }
        }

        return list;
    }
}
