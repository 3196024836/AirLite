using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

using Airlite.Guard;
using Airlite.Guard.Wfp;
using Airlite.GuardUnit;

// Guard 纯逻辑单元测试（不联网、不开进程）：Claude 检测判定、虚拟网卡识别、反代入口配置。失败时退出码为 1。
Console.OutputEncoding = Encoding.UTF8;
int passed = 0; // 通过项数
int failed = 0; // 失败项数

void Check(string name, bool ok)
{
    if (ok)
    {
        passed++;
    }
    else
    {
        failed++;
        Console.WriteLine($"[失败] {name}");
    }
}

if (args is ["--release-071"])
{
    Release071Tests.Run(Check, includeRemoval: true);
    Console.WriteLine($"0.7.1 专项：{passed} 通过，{failed} 失败");
    return failed == 0 ? 0 : 1;
}

JsonObject Good() => new()
{
    ["ip"] = "203.0.113.11", ["score"] = 95, ["region"] = "ok", ["dns"] = "safe", ["webrtc"] = "safe", ["claude"] = "ok", ["timezone"] = "ok",
}; // 一份全好的读数

string State(JsonArray items, string id) => items.First(i => i!["id"]!.GetValue<string>() == id)!["state"]!.GetValue<string>();

// 全好 → 通过
(bool? p, JsonArray items) = ClaudeCheck.Evaluate(Good(), "203.0.113.11", 80);
Check("全好：通过", p == true && items.Count == 7 && items.All(i => i!["state"]!.GetValue<string>() == "ok"));

// 分数正好等于门槛 → 通过；低一分 → 不通过
JsonObject r = Good();
r["score"] = 80;
Check("分数=门槛：通过", ClaudeCheck.Evaluate(r, "203.0.113.11", 80).Passed == true);
r["score"] = 79;
(p, items) = ClaudeCheck.Evaluate(r, "203.0.113.11", 80);
Check("分数<门槛：不通过，只标分数", p == false && State(items, "score") == "fail" && State(items, "dns") == "ok");

// IP 和通用出口不一致（机场对 Claude 走另一个落地出口）→ 这一项照样通过，说明里写清楚
(p, items) = ClaudeCheck.Evaluate(Good(), "198.51.100.1", 80);
Check("检测站 IP ≠ 通用出口：通过并注明另一个落地", p == true && State(items, "ip") == "ok"
    && items.First(i => i!["id"]!.GetValue<string>() == "ip")!["evidence"]!.GetValue<string>().Contains("198.51.100.1"));

ZoneTests.Run(Check);
LeaseTests.Run(Check);
RelayRetryTests.Run(Check);

// 每个坏值都单独判不通过
foreach ((string key, string bad) in new[] { ("region", "restricted"), ("dns", "leak"), ("webrtc", "leak"), ("claude", "blocked"), ("timezone", "bad") })
{
    r = Good();
    r[key] = bad;
    r[key + "Detail"] = "细节";
    (p, items) = ClaudeCheck.Evaluate(r, "203.0.113.11", 80);
    Check($"{key}={bad}：不通过", p == false && State(items, key) == "fail");
}

// 缺任何一项 → 无法判定（不是通过）
foreach (string key in new[] { "ip", "score", "region", "dns", "webrtc", "claude", "timezone" })
{
    r = Good();
    r.Remove(key);
    (p, items) = ClaudeCheck.Evaluate(r, "203.0.113.11", 80);
    Check($"缺 {key}：无法判定", p is null && State(items, key) == "unknown");
}

// 认不出的值 → 无法判定；空读数 → 无法判定
r = Good();
r["dns"] = "maybe";
Check("认不出的值：无法判定", ClaudeCheck.Evaluate(r, "203.0.113.11", 80).Passed is null);
Check("空读数：无法判定", ClaudeCheck.Evaluate([], "203.0.113.11", 80).Passed is null);

// 有不通过又有缺项 → 不通过优先
r = Good();
r["score"] = 10;
r.Remove("dns");
Check("不通过 + 缺项：算不通过", ClaudeCheck.Evaluate(r, "203.0.113.11", 80).Passed == false);

// 分数类型不对（字符串）→ 无法判定
r = Good();
r["score"] = "95";
Check("分数是字符串：无法判定", ClaudeCheck.Evaluate(r, "203.0.113.11", 80).Passed is null);

// 汇总文字
(p, items) = ClaudeCheck.Evaluate(new JsonObject { ["ip"] = "203.0.113.11", ["score"] = 50 }, "203.0.113.11", 80);
string summary = ClaudeCheck.Summary(p, items); // 汇总
Check("汇总：写明没过的项", summary.StartsWith("Claude 检测未通过") && summary.Contains("纯净度") && !summary.Contains("检测站看到的 IP"));

// 虚拟网卡识别
Check("Wintun 是虚拟", NetPath.IsVirtual("Meta", "Wintun Userspace Tunnel"));
Check("Clash TUN 是虚拟", NetPath.IsVirtual("Clash", "Clash Tunnel"));
Check("Hyper-V vEthernet 是虚拟", NetPath.IsVirtual("vEthernet (Default Switch)", "Hyper-V Virtual Ethernet Adapter"));
Check("Tailscale 是虚拟", NetPath.IsVirtual("Tailscale", "Tailscale Tunnel"));
Check("Intel 有线网卡不是虚拟", !NetPath.IsVirtual("以太网", "Intel(R) Ethernet Connection (17) I219-V"));
Check("Realtek Wi-Fi 不是虚拟", !NetPath.IsVirtual("WLAN", "Realtek RTL8852BE WiFi 6 802.11ax PCIe Adapter"));

// 阶段 4 反代：Mihomo 第二入口、反代端口不能占工作区保留段
JsonObject node = new() { ["name"] = "n", ["type"] = "ss", ["server"] = "203.0.113.5", ["port"] = 443 }; // 节点
JsonObject plain = MihomoConfig.Build(node, 7940, "u", "p"); // 不开反代
Check("没开反代：没有第二入口", plain["listeners"] is null);
JsonObject withRelay = MihomoConfig.Build(node, 7940, "u", "p", null, (7994, "ru", "rp")); // 开反代
JsonObject? listener = withRelay["listeners"]?[0]?.AsObject(); // 反代入口
Check("开反代：第二入口只听本机、带独立账号、只走唯一节点",
    listener?["listen"]?.GetValue<string>() == "127.0.0.1" && listener["port"]?.GetValue<ushort>() == 7994
    && listener["users"]?[0]?["username"]?.GetValue<string>() == "ru" && listener["proxy"]?.GetValue<string>() == MihomoConfig.NodeName
    && withRelay["authentication"]![0]!.GetValue<string>() == "u:p");
string settingsDir = Path.Combine(Path.GetTempPath(), "airlite-unit-" + Guid.NewGuid().ToString("N")); // 临时数据目录
Directory.CreateDirectory(settingsDir);
try
{
    // 正式版（安装策略写的就是 7900–7999）：行为和改动前一样。
    GuardPolicy installed = new() { DataDir = settingsDir, Reservations = [new PortReservation(ProgramRole.Mihomo, 7900, 7999)] }; // 正式版策略
    PortPlan production = PortPlan.For(installed, service: true); // 正式版端口
    Check("正式版端口不变：入口 7900–7999、反代默认 8317", production.Entrance is { Low: 7900, High: 7999 } && production.RelayPort == 8317);
    SettingsStore store = new(Path.Combine(settingsDir, "prod"), production); // 正式版设置
    Directory.CreateDirectory(Path.Combine(settingsDir, "prod"));
    Check("正式版：反代端口放进 7900–7999 → 拒绝且不生效", Rejects(store, 7950) && store.Get()["relayPort"]?.GetValue<int>() == 8317);
    Check("正式版：反代端口 18417 → 接受", store.Set(new JsonObject { ["relayPort"] = 18417 })["relayPort"]?.GetValue<int>() == 18417);

    // 开发实例：策略不写保留段 → 6900–6999；写了正式段 → 拒绝启动。
    PortPlan dev = PortPlan.For(new GuardPolicy { DataDir = settingsDir }, service: false); // 开发端口
    Check("开发实例默认：入口 6900–6999、反代默认 6317", dev.Entrance is { Low: 6900, High: 6999 } && dev.RelayPort == 6317);
    Check("开发实例的策略写了 7900–7999 → 拒绝启动", Throws(() => PortPlan.For(installed, service: false)));
    Check("开发实例的策略段含 8317 → 拒绝启动", Throws(() => PortPlan.For(
        new GuardPolicy { DataDir = settingsDir, Reservations = [new PortReservation(ProgramRole.Mihomo, 8300, 8399)] }, service: false)));
    SettingsStore devStore = new(Path.Combine(settingsDir, "dev"), dev); // 开发设置
    Directory.CreateDirectory(Path.Combine(settingsDir, "dev"));
    Check("开发实例：反代端口放进 6900–6999 或 7900–7999 → 都拒绝，默认仍是 6317",
        Rejects(devStore, 6950) && Rejects(devStore, 7950) && devStore.Get()["relayPort"]?.GetValue<int>() == 6317);

    // 属性：任意开发策略，只要 For 放行了，它的入口段就碰不到正式版的 7900–7999 和 8317；
    // 开发设置接受的任意反代端口也都不在两段入口里。
    Random portRandom = new(11); // 固定种子，失败可复现
    int portBad = 0; // 违规数
    for (int i = 0; i < 20000; i++)
    {
        int low = portRandom.Next(1024, 65536), high = Math.Min(65535, low + portRandom.Next(0, 300)); // 随机段
        GuardPolicy candidate = new() { DataDir = settingsDir, Reservations = [new PortReservation(ProgramRole.Mihomo, (ushort)low, (ushort)high)] }; // 随机策略
        PortPlan? plan = null; // 放行的划分
        try
        {
            plan = PortPlan.For(candidate, service: false);
        }
        catch (InvalidDataException)
        {
        }

        bool touchesProduction = low <= 7999 && high >= 7900 || low <= 8317 && high >= 8317; // 碰正式版
        if ((plan is null) != touchesProduction || plan is not null && (plan.Entrance.Low <= 7999 && plan.Entrance.High >= 7900))
        {
            portBad++;
        }

        int port = portRandom.Next(1024, 65536); // 随机反代端口
        bool inEntrance = port is >= 6900 and <= 6999 or >= 7900 and <= 7999; // 在入口段里
        if ((dev.ForbiddenFor(port) is not null) != inEntrance)
        {
            portBad++;
        }

        // 设置库每次接受都要落盘（带 fsync），只抽 1/40 走真实写入，核对和划分判断一致。
        if (i % 40 == 0 && Rejects(devStore, port) != inEntrance)
        {
            portBad++;
        }
    }

    Check("开发策略放行 ⇔ 不碰正式端口；开发反代端口拒绝 ⇔ 落在入口段（随机 2 万组，500 组走设置库）", portBad == 0);
}
finally
{
    Directory.Delete(settingsDir, true);
}

// 设反代端口被拒（且没写进去）返回 true。
static bool Rejects(SettingsStore target, int port)
{
    try
    {
        target.Set(new JsonObject { ["relayPort"] = port });
        return false;
    }
    catch (InvalidDataException)
    {
        return true;
    }
}

// 调用抛拒绝类异常（操作不允许、找不到、数据不合格）返回 true。
static bool ThrowsAny(Action action)
{
    try
    {
        action();
        return false;
    }
    catch (Exception error) when (error is InvalidOperationException or KeyNotFoundException or InvalidDataException)
    {
        return true;
    }
}

// 调用抛 InvalidDataException 返回 true。
static bool Throws(Action action)
{
    try
    {
        action();
        return false;
    }
    catch (InvalidDataException)
    {
        return true;
    }
}

// 动态放行键表（2026-12-09 服务模式误熔断：看守在枚举前取快照，枚举期间新加的 P6 被当成外来规则）。
ActiveKeySet keys = new(); // 键表
Guid early = Guid.NewGuid(); // 窗口打开前就有的
keys.Add(early);
using (ActiveKeySet.KeyWindow window = keys.OpenWindow())
{
    Guid mid = Guid.NewGuid(); // 枚举期间新加的
    keys.Add(mid);
    keys.Retire(early);
    keys.Remove(early);
    HashSet<Guid> seen = window.Keys(); // 窗口内出现过的
    Check("核对窗口：枚举期间新加的放行算合法", seen.Contains(mid));
    Check("核对窗口：枚举期间撤掉的放行仍算合法（枚举可能先看到它）", seen.Contains(early));
}

Guid retiring = Guid.NewGuid(); // 正在撤销
keys.Add(retiring);
keys.Retire(retiring);
Check("正在撤销：删除不算篡改、但仍允许存在", !keys.IsLive(retiring) && keys.IsAllowed(retiring));
keys.Remove(retiring);
Check("撤完：既不算 Guard 的、也不允许存在", !keys.IsLive(retiring) && !keys.IsAllowed(retiring));

// 属性：按约定加/撤放行的并发写者下，任一次核对枚举到的 Guard 过滤器都在窗口键里（零误判外来）。
ConcurrentDictionary<Guid, byte> table = new(); // 模拟 WFP 过滤器表
using CancellationTokenSource stopWriters = new(); // 停写者
int misjudged = 0; // 误判数
int observed = 0; // 枚举到的过滤器总数
Thread[] writers = Enumerable.Range(0, 4).Select(seed => new Thread(() =>
{
    Random random = new(seed); // 每个写者独立随机
    while (!stopWriters.IsCancellationRequested)
    {
        Guid key = Guid.NewGuid(); // 新放行
        keys.Add(key);
        table[key] = 0;
        Thread.SpinWait(random.Next(1, 2000));
        keys.Retire(key);
        table.TryRemove(key, out _);
        keys.Remove(key);
    }
}) { IsBackground = true }).ToArray(); // 写者
foreach (Thread writer in writers)
{
    writer.Start();
}

for (int round = 0; round < 3000; round++)
{
    using ActiveKeySet.KeyWindow window = keys.OpenWindow(); // 核对窗口
    List<Guid> enumerated = []; // 枚举到的
    foreach (Guid key in table.Keys)
    {
        enumerated.Add(key);
        Thread.SpinWait(50); // 拉长枚举，放大竞态
    }

    HashSet<Guid> allowedNow = window.Keys(); // 枚举完再取
    observed += enumerated.Count;
    misjudged += enumerated.Count(k => !allowedNow.Contains(k));
}

stopWriters.Cancel();
foreach (Thread writer in writers)
{
    writer.Join();
}

Check($"并发核对：零误判外来（枚举到 {observed} 条，误判 {misjudged}）", observed > 0 && misjudged == 0);
Console.WriteLine($"并发核对：枚举到 {observed} 条，误判 {misjudged}");

// 属性：主题会拼进浏览器外壳命令行（--theme x），只许 dark / light 原样通过，其它一律拒绝（防参数注入）
string? ThemeOrNull(string text)
{
    try
    {
        return GuardCore.CheckTheme(text);
    }
    catch (InvalidDataException)
    {
        return null;
    }
}

Random themeRandom = new(7); // 固定种子，失败可复现
string alphabet = "darklightDARK -\"'\t"; // 容易混进来的字符
int themeBad = 0; // 违规数
for (int i = 0; i < 20000; i++)
{
    string text = i switch
    {
        0 => "dark",
        1 => "light",
        2 => "dark --parent 1",
        3 => "Dark",
        4 => string.Empty,
        _ => new string(Enumerable.Range(0, themeRandom.Next(0, 12)).Select(_ => alphabet[themeRandom.Next(alphabet.Length)]).ToArray()),
    }; // 输入
    string? result = ThemeOrNull(text); // 结果
    bool expected = text is "dark" or "light"; // 应该通过
    if (expected ? result != text : result is not null)
    {
        themeBad++;
    }
}

Check("主题只认 dark / light，其它随机文本全部拒绝（2 万条）", themeBad == 0);

// ---- 节点地址必须是公网（安全不变量 N1）：节点落在本机/局域网/保留段，Mihomo 就被放行连进宿主 Clash 或局域网 ----
// 判定标准另写一份（用 .NET 的 IPNetwork 按 CIDR 文本判断），和实现的位运算互相独立。
System.Net.IPNetwork[] blocked = new[]
{
    "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16", "172.16.0.0/12", "192.0.0.0/24", "192.0.2.0/24",
    "192.88.99.0/24", "192.168.0.0/16", "198.18.0.0/15", "198.51.100.0/24", "203.0.113.0/24", "224.0.0.0/4", "240.0.0.0/4",
}.Select(System.Net.IPNetwork.Parse).ToArray(); // 非公网段
bool Oracle(System.Net.IPAddress a) => !blocked.Any(n => n.Contains(a));
System.Net.IPAddress V4(uint v) => new(new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v });
uint Num(System.Net.IPAddress a) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(a.GetAddressBytes());

Random addrRandom = new(20261209); // 固定种子，可复现
int addrBad = 0; // 和判定标准不一致的数
for (int i = 0; i < 200000; i++)
{
    System.Net.IPAddress a = V4((uint)addrRandom.NextInt64(0, 1L << 32)); // 随机地址
    addrBad += DohResolver.IsPublicV4(a) == Oracle(a) ? 0 : 1;
}

// 每段的首、末地址和紧邻的两侧（随机很难踩到边界）。
foreach (System.Net.IPNetwork n in blocked)
{
    uint first = Num(n.BaseAddress); // 段首
    uint last = first + (uint)((1L << (32 - n.PrefixLength)) - 1); // 段末
    foreach (long v in new[] { (long)first - 1, first, last, (long)last + 1 })
    {
        if (v is >= 0 and <= uint.MaxValue)
        {
            System.Net.IPAddress a = V4((uint)v); // 边界地址
            addrBad += DohResolver.IsPublicV4(a) == Oracle(a) ? 0 : 1;
        }
    }
}

Check("节点地址公网判定：20 万随机 + 全部段边界都和 CIDR 标准一致", addrBad == 0);

bool RejectsNode(string host)
{
    using DohResolver strict = new([], allowLocal: false); // 正式运行的解析器（没有 DoH 服务器：只走 IP 字面量）
    try
    {
        strict.Resolve(host);
        return false;
    }
    catch (InvalidDataException)
    {
        return true;
    }
}

Check("正式运行拒绝本机/局域网/fake-ip 节点：127.0.0.1、192.168.1.1、198.18.0.5、10.1.2.3、0.0.0.0、[::ffff:127.0.0.1]",
    new[] { "127.0.0.1", "192.168.1.1", "198.18.0.5", "10.1.2.3", "0.0.0.0", "[::ffff:127.0.0.1]" }.All(RejectsNode));
Check("正式运行接受公网节点：1.1.1.1、8.8.8.8、9.9.9.9", new[] { "1.1.1.1", "8.8.8.8", "9.9.9.9" }.All(h => !RejectsNode(h)));
using (DohResolver loose = new([], allowLocal: true))
{
    Check("测试策略仍可用本机假机场 127.0.0.1", loose.Resolve("127.0.0.1").Equals(System.Net.IPAddress.Loopback));
}

// ---------- 动态放行的形状（§4 P1–P6）：随机策略和请求下，放行永远不比设计宽 ----------
{
    Random permitRandom = new(20261209); // 固定种子
    int permitViolations = 0; // 反例数
    string firstViolation = ""; // 第一个反例
    long permitCount = 0; // 生成的放行总数
    for (int round = 0; round < 20_000; round++)
    {
        List<ManagedProgram> programs = []; // 随机策略
        foreach (ProgramRole programRole in Enum.GetValues<ProgramRole>())
        {
            for (int slot = 0; slot < 3; slot++)
            {
                if (permitRandom.Next(3) > 0)
                {
                    programs.Add(new ManagedProgram(programRole, $@"D:\AirLite\{programRole}\{slot}\x.exe", null, slot));
                }
            }
        }

        GuardPolicy permitPolicy = new() { Programs = programs }; // 策略
        ushort Port() => (ushort)(permitRandom.Next(3) == 0 ? 0 : permitRandom.Next(1, 65536)); // 随机端口（含 0 = 不开）
        List<ApprovedNode> nodes = Enumerable.Range(0, permitRandom.Next(3)).Select(_ => new ApprovedNode(
            new System.Net.IPAddress(permitRandom.NextInt64(0, 1L << 32)), (ushort)permitRandom.Next(1, 65536), permitRandom.Next(2) == 0 ? (byte)6 : (byte)17)).ToList(); // 节点
        PermitRequest request = new(Port(), nodes, permitRandom.Next(2) == 0, Port(), permitRandom.Next(2) == 0, permitRandom.Next(2) == 0,
            permitRandom.Next(4), Port(), Port()); // 请求
        HashSet<ushort> acceptPorts = new[] { request.MihomoPort, request.RelayPort, request.LoginPort, request.CpaListenPort }.Where(p => p != 0).ToHashSet(); // 可接受端口
        foreach (WfpFilterSpec spec in WfpPermits.Build(permitPolicy, request))
        {
            permitCount++;
            List<WfpCondition.App> apps = spec.Conditions.OfType<WfpCondition.App>().ToList(); // 程序条件
            ProgramRole? owner = apps.Count == 1 ? programs.FirstOrDefault(p => p.Path == apps[0].Path)?.Role : null; // 规则属于谁
            WfpCondition[] rest = spec.Conditions.Where(c => c is not WfpCondition.App).ToArray(); // 其余条件
            bool connect = spec.Layer == WfpNative.ConnectV4 || spec.Layer == WfpNative.ConnectV6; // 出站
            string? problem = null; // 本条问题
            if (!spec.Permit || spec.Flags != 0 || owner is null)
            {
                problem = "放行必须是动态的、只挂一个受管程序";
            }
            else if (owner is ProgramRole.Console or ProgramRole.BrowserHost)
            {
                problem = "控制台/浏览器外壳不该有任何放行";
            }
            else if (owner == ProgramRole.Browser && !(spec.Layer == WfpNative.ConnectV4 && request.BrowserToMihomo && rest.Length == 3
                && rest.Contains(new WfpCondition.RemoteV4(System.Net.IPAddress.Loopback, 32)) && rest.Contains(new WfpCondition.RemotePort(request.MihomoPort))
                && rest.Contains(new WfpCondition.Protocol(6))))
            {
                problem = "浏览器只能 TCP 连 127.0.0.1:本工作区入口";
            }
            else if (connect && owner == ProgramRole.Mihomo && !nodes.Any(n => rest.Length == 3 && rest.Contains(new WfpCondition.RemotePort(n.Port))
                && rest.Contains(new WfpCondition.Protocol(n.Protocol)) && (rest.Contains(new WfpCondition.RemoteV4(n.Address, 32)) || rest.Contains(new WfpCondition.RemoteV6(n.Address, 128)))))
            {
                problem = "Mihomo 只能连批准的节点 IP:端口:协议";
            }
            else if (connect && owner == ProgramRole.Cpa && !(request.CpaToMihomo && rest.Length == 3 && rest.Contains(new WfpCondition.RemoteV4(System.Net.IPAddress.Loopback, 32))
                && rest.Contains(new WfpCondition.Protocol(6)) && rest.Contains(new WfpCondition.RemotePort(request.RelayPort != 0 ? request.RelayPort : request.MihomoPort))))
            {
                problem = "反代只能 TCP 连 127.0.0.1:本工作区反代入口";
            }
            else if (!connect && !(spec.Layer == WfpNative.AcceptV4 && rest.Length == 2 && rest.Contains(new WfpCondition.RemoteV4(System.Net.IPAddress.Parse("127.0.0.0"), 8))
                && rest.OfType<WfpCondition.LocalPorts>().Any(l => l.Low == l.High && acceptPorts.Contains(l.Low))))
            {
                problem = "接受只能是回环来源、单个请求端口";
            }

            if (problem is not null && permitViolations++ == 0)
            {
                firstViolation = $"{problem}：{spec.Name} 层={spec.Layer} 条件={string.Join(", ", spec.Conditions)}";
            }
        }
    }

    Check($"属性：2 万组随机策略/请求生成 {permitCount} 条放行，全部不宽于设计（浏览器只连本工作区入口、Mihomo 只连批准节点、接受只限回环）"
        + (permitViolations > 0 ? $"；{permitViolations} 个反例，首个：{firstViolation}" : ""), permitViolations == 0 && permitCount > 10_000);
}

// rules 输出契约（疑点 1：以前 rules 把全部规则列成 residue，同时 intact=true）。
// 属性：随机缺/改/外来组合下，键恰好是契约那 7 个，intact ⇔ 三张表都空，没有 residue。
{
    Random rng = new(20261209); // 固定种子，可复现
    int contractBad = 0; // 违反契约的次数
    string? firstContract = null; // 第一个反例
    for (int i = 0; i < 5000; i++)
    {
        List<string> missing = [.. Enumerable.Range(0, rng.Next(3)).Select(n => $"m{n}")]; // 缺
        List<string> changed = [.. Enumerable.Range(0, rng.Next(3)).Select(n => $"c{n}")]; // 被改
        List<WfpFilterInfo> foreign = [.. Enumerable.Range(0, rng.Next(3)).Select(n =>
            new WfpFilterInfo(Guid.NewGuid(), (ulong)n, $"f{n}", Guid.Empty, Guid.Empty, null, 0, 0, 0))]; // 外来
        int expected = rng.Next(1, 80); // 预期
        RuleReport report = new(missing, changed, foreign, rng.Next(expected + 1), rng.Next(expected + 1), expected);
        JsonObject json = report.ToJson(); // 输出
        bool empty = missing.Count + changed.Count + foreign.Count == 0; // 三张表都空
        bool ok = json.Select(p => p.Key).Order().SequenceEqual(RuleReport.JsonKeys.Order())
            && json["intact"]!.GetValue<bool>() == empty
            && json["missing"]!.AsArray().Count == missing.Count
            && json["changed"]!.AsArray().Count == changed.Count
            && json["foreign"]!.AsArray().Count == foreign.Count
            && json["expected"]!.GetValue<int>() == expected; // 本组是否符合契约
        if (!ok && contractBad++ == 0)
        {
            firstContract = json.ToJsonString();
        }
    }

    Check("属性：rules 输出 5000 组随机缺/改/外来，键恰好是契约 7 个、intact ⇔ 三表皆空、无 residue"
        + (contractBad > 0 ? $"；{contractBad} 个反例，首个：{firstContract}" : ""), contractBad == 0);
}

// —— O1：workspace.json 在私有配置目录，旧位置迁移一次、之后不认 ——
{
    string data = Path.Combine(Path.GetTempPath(), "airlite-guardunit-ws-" + Guid.NewGuid().ToString("N")[..8]); // 临时数据根
    try
    {
        WorkspaceStore store = new(data); // 工作区库
        JsonObject made = store.Create(new JsonObject { ["name"] = "单测" }); // 新工作区
        string id = made["id"]!.GetValue<string>(); // 它的 id
        string config = store.ConfigDirectoryOf(id), legacyDir = store.DirectoryOf(id); // 新旧位置
        Check("新建：配置写在 Data\\config\\workspaces，资料目录里没有 workspace.json",
            File.Exists(Path.Combine(config, "workspace.json")) && !File.Exists(Path.Combine(legacyDir, "workspace.json"))
            && config.StartsWith(Path.Combine(data, "config"), StringComparison.OrdinalIgnoreCase));

        System.Security.AccessControl.DirectorySecurity acl = new DirectoryInfo(Path.Combine(data, "config")).GetAccessControl(); // 配置根 ACL
        List<System.Security.AccessControl.FileSystemAccessRule> rules = [.. acl
            .GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier))
            .Cast<System.Security.AccessControl.FileSystemAccessRule>()]; // 规则
        string self = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value; // 自身（服务时是 SYSTEM）
        Check("配置根是受保护 DACL：不继承上级，只给 SYSTEM 和 Guard 自身（服务时普通用户进程无权写）",
            acl.AreAccessRulesProtected && rules.Count > 0
            && rules.All(r => r.IdentityReference.Value == "S-1-5-18" || r.IdentityReference.Value == self));

        // 模拟旧版：配置和出口历史在资料目录里，还没迁移
        byte[] original = File.ReadAllBytes(Path.Combine(config, "workspace.json")); // 原内容
        File.WriteAllText(Path.Combine(config, "exit-history.jsonl"), "{\"ip\":\"203.0.113.9\"}\n");
        File.Move(Path.Combine(config, "workspace.json"), Path.Combine(legacyDir, "workspace.json"));
        File.Move(Path.Combine(config, "exit-history.jsonl"), Path.Combine(legacyDir, "exit-history.jsonl"));
        Directory.Delete(config);
        File.Delete(Path.Combine(data, "config", "workspaces.migrated"));
        string badDir = Path.Combine(data, "workspaces", "ws-0000000b"); // id 和内容不一致的旧配置
        Directory.CreateDirectory(badDir);
        File.WriteAllText(Path.Combine(badDir, "workspace.json"), made.ToJsonString());
        string junkDir = Path.Combine(data, "workspaces", "not-an-id"); // 目录名不合法
        Directory.CreateDirectory(junkDir);
        File.WriteAllText(Path.Combine(junkDir, "workspace.json"), "{");

        store = new WorkspaceStore(data);
        Check("迁移：旧配置原样搬进配置目录、出口历史一起搬、旧文件删掉",
            File.ReadAllBytes(Path.Combine(config, "workspace.json")).SequenceEqual(original)
            && File.ReadAllText(Path.Combine(config, "exit-history.jsonl")).Contains("203.0.113.9")
            && !File.Exists(Path.Combine(legacyDir, "workspace.json")) && !File.Exists(Path.Combine(legacyDir, "exit-history.jsonl"))
            && store.Get(id)["name"]!.GetValue<string>() == "单测");
        Check("迁移：不合格的旧配置（id 对不上、目录名不合法、坏 JSON）原地保留、不加载",
            File.Exists(Path.Combine(badDir, "workspace.json")) && File.Exists(Path.Combine(junkDir, "workspace.json"))
            && store.List().Count == 1);

        store = new WorkspaceStore(data);
        Check("迁移幂等：再启动一次内容不变、列表不变",
            File.ReadAllBytes(Path.Combine(config, "workspace.json")).SequenceEqual(original) && store.List().Count == 1);

        // 迁移完成后，同用户程序往资料目录放配置：改已有工作区、凭空造一个
        JsonObject tampered = made.DeepClone().AsObject(); // 篡改版
        tampered["exitPolicy"] = "any";
        File.WriteAllText(Path.Combine(legacyDir, "workspace.json"), tampered.ToJsonString());
        string plantId = "ws-0badc0de"; // 凭空造的
        Directory.CreateDirectory(Path.Combine(data, "workspaces", plantId));
        tampered["id"] = plantId;
        File.WriteAllText(Path.Combine(data, "workspaces", plantId, "workspace.json"), tampered.ToJsonString());
        store = new WorkspaceStore(data);
        WorkspaceStore final = store; // 闭包用
        Check("迁移后旧位置放的配置一律不认：已有工作区不被改，凭空造的不出现",
            store.Get(id)["exitPolicy"]!.GetValue<string>() == made["exitPolicy"]!.GetValue<string>()
            && store.List().Count == 1 && ThrowsAny(() => final.Get(plantId)));
    }
    finally
    {
        Directory.Delete(data, recursive: true);
    }
}

// —— O1：私有目录不能被同用户程序抢先占位（Data 用户可写，升级时 Data\config 是新建的）——
{
    System.Security.Principal.SecurityIdentifier me = System.Security.Principal.WindowsIdentity.GetCurrent().User!; // 自身
    System.Security.Principal.SecurityIdentifier Sid(string value) => new(value);
    Check("所有者可信：SYSTEM、Administrators、Guard 自身",
        SecureStore.IsTrustedOwner(Sid("S-1-5-18"), me) && SecureStore.IsTrustedOwner(Sid("S-1-5-32-544"), me)
        && SecureStore.IsTrustedOwner(me, me));
    Random sidRandom = new(5150); // 固定种子
    int trustedOther = 0; // 不该可信却可信的
    for (int i = 0; i < 20000; i++)
    {
        // 随机的本机/域用户、内置组、服务 SID（排除 SYSTEM、Administrators 和自身）
        string value = (sidRandom.Next(4)) switch
        {
            0 => $"S-1-5-21-{sidRandom.Next()}-{sidRandom.Next()}-{sidRandom.Next()}-{sidRandom.Next(500, 100000)}",
            1 => $"S-1-5-32-{sidRandom.Next(545, 600)}",
            2 => $"S-1-5-{sidRandom.Next(1, 18)}",
            _ => $"S-1-5-80-{sidRandom.Next()}-{sidRandom.Next()}",
        };
        if (value != me.Value && SecureStore.IsTrustedOwner(Sid(value), me))
        {
            trustedOther++;
        }
    }

    Check("属性：2 万个其他 SID（普通用户、Users 等内置组、服务）当所有者一律不可信", trustedOther == 0);
    Check("读不到所有者算不可信", !SecureStore.IsTrustedOwner(null, me));

    string sandbox = Path.Combine(Path.GetTempPath(), "airlite-guardunit-squat-" + Guid.NewGuid().ToString("N")[..8]); // 沙盒
    try
    {
        string data = Path.Combine(sandbox, "Data"), lure = Path.Combine(sandbox, "lure"); // 数据根、攻击者的目录
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(lure);
        File.WriteAllText(Path.Combine(lure, "keep.txt"), "攻击者的目录");
        string config = Path.Combine(data, "config"); // 私有配置根
        using (System.Diagnostics.Process mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            "cmd.exe", $"/c mklink /J \"{config}\" \"{lure}\"") { CreateNoWindow = true, UseShellExecute = false })!)
        {
            mklink.WaitForExit();
        }

        bool planted = new DirectoryInfo(config).LinkTarget is not null; // 联接点放好了
        WorkspaceStore store = new(data); // Guard 启动
        JsonObject made = store.Create(new JsonObject { ["name"] = "占位测试" }); // 新工作区
        DirectoryInfo real = new(config); // 现在的配置根
        Check("抢先放联接点 Data\\config → 攻击者目录：Guard 挪开它、新建真目录，配置不落进攻击者目录",
            planted && real.LinkTarget is null && !real.Attributes.HasFlag(FileAttributes.ReparsePoint)
            && File.Exists(Path.Combine(store.ConfigDirectoryOf(made["id"]!.GetValue<string>()), "workspace.json"))
            && Directory.GetFileSystemEntries(lure).Length == 1 && File.Exists(Path.Combine(lure, "keep.txt"))
            && !new DirectoryInfo(lure).GetAccessControl().AreAccessRulesProtected
            && Directory.GetDirectories(data, "config.untrusted-*").Length == 1);
    }
    finally
    {
        foreach (string link in Directory.Exists(Path.Combine(sandbox, "Data"))
            ? Directory.GetDirectories(Path.Combine(sandbox, "Data"), "config.untrusted-*") : [])
        {
            Directory.Delete(link); // 只删链接本身
        }

        Directory.Delete(sandbox, recursive: true);
    }
}

// —— 环境闸门：随机操作序列对照参考模型 ——
{
    Random random = new(20261210); // 固定种子，可复现
    int broken = 0; // 违反不变量的次数
    for (int round = 0; round < 2000; round++)
    {
        EnvGate gate = new(); // 被测
        long generation = 0; // 模型：环境版本
        bool modelPass = false; // 模型：是否通过
        long passedAt = -1; // 模型：通过时所在的版本
        List<long> pending = []; // 已 Begin 还没交回的轮次
        for (int step = 0; step < 40; step++)
        {
            bool before = gate.Passed; // 操作前是否通过
            int op = random.Next(3); // 0 Begin，1 Invalidate，2 Report
            if (op == 0)
            {
                pending.Add(gate.Begin());
            }
            else if (op == 1)
            {
                (bool lockNow, int recheck) = gate.Invalidate("变了", DateTime.Now);
                generation++;
                modelPass = false;
                broken += lockNow != before || recheck != EnvGate.SettleMs || gate.Passed ? 1 : 0;
            }
            else if (pending.Count > 0)
            {
                int index = random.Next(pending.Count); // 交回哪一轮
                long started = pending[index]; // 该轮版本
                pending.RemoveAt(index);
                bool ok = random.Next(2) == 0; // 本轮结果
                (bool lockNow, int? recheck) = gate.Report(started, ok, "没过", DateTime.Now);
                if (started == generation)
                {
                    modelPass = ok;
                    passedAt = ok ? generation : passedAt;
                    broken += ok ? (recheck is null ? 0 : 1) : (recheck is >= EnvGate.MinBackoffMs and <= EnvGate.MaxBackoffMs ? 0 : 1);
                }
                else
                {
                    broken += recheck == EnvGate.SettleMs && gate.Passed == before ? 0 : 1; // 过期结果不改状态
                }

                broken += lockNow != (before && !gate.Passed) ? 1 : 0;
            }

            broken += gate.Passed != modelPass ? 1 : 0;
            broken += gate.Passed && passedAt != generation ? 1 : 0; // 通过 ⇒ 最后一次变化之后有一轮完整检测全过
        }
    }

    Check("环境闸门：只有“开始到结束环境没变且全过”才通过；只在通过→不通过时要求锁死（2000 组随机序列）", broken == 0);
    bool monotonic = Enumerable.Range(1, 200).All(n => EnvGate.Backoff(n) <= EnvGate.Backoff(n + 1)
        && EnvGate.Backoff(n) >= EnvGate.MinBackoffMs && EnvGate.Backoff(n) <= EnvGate.MaxBackoffMs); // 退避单调且有界
    Check("环境闸门：退避 5s 起、单调不减、60s 封顶", monotonic && EnvGate.Backoff(1) == 5000 && EnvGate.Backoff(3) == 20000 && EnvGate.Backoff(int.MaxValue) == 60000);
    // 任意时点关闭，旧结果、普通重检、网络变化都不能再放行；重新打开要求新一轮通过。
    EnvGate switched = new(); // 防护状态机
    long stale = switched.Begin(); // 旧一轮检测
    switched.SetEnabled(false);
    switched.Invalidate("换网", DateTime.Now);
    bool gateBlocked = switched.Report(stale, true, "", DateTime.Now).RecheckMs is null && !switched.Passed;
    long diagnostic = switched.Begin(); // 关着时普通检测
    switched.Report(diagnostic, true, "", DateTime.Now);
    gateBlocked &= switched.State == "off";
    switched.SetEnabled(true);
    switched.Report(diagnostic, true, "", DateTime.Now);
    gateBlocked &= !switched.Passed;
    switched.Report(switched.Begin(), true, "", DateTime.Now);
    Check("防护开关：关闭、换网、过期回包和重新开启，只有新检测可解锁", gateBlocked && switched.Passed);
    EnvGate fresh = new(); // 刚启动
    Check("环境闸门：刚启动是 checking，不算通过", fresh.State == "checking" && !fresh.Passed);
}

// —— 用量解析 ——
{
    JsonObject usage = UsageParser.Parse("{\"five_hour\":{\"utilization\":42.5,\"resets_at\":\"2026-12-10T08:00:00Z\"},\"seven_day\":{\"utilization\":180}}");
    Check("用量：5 小时读出百分比和恢复时间", usage["fiveHour"]?["percent"]?.GetValue<double>() == 42.5 && usage["fiveHour"]?["resetsAt"]?.ToString().StartsWith("2026-12-10T08:00:00") == true);
    Check("用量：超过 100 截到 100，缺恢复时间为 null", usage["sevenDay"]?["percent"]?.GetValue<double>() == 100 && usage["sevenDay"]?["resetsAt"] is null);
    Random fuzz = new(7); // 乱码输入
    const string Alphabet = "{}[]\":,0123456789.-abcdefhinorstu_ "; // 乱码字符表
    bool neverThrows = true; // 从不抛
    for (int i = 0; i < 3000; i++)
    {
        char[] junk = Enumerable.Range(0, fuzz.Next(0, 40)).Select(_ => Alphabet[fuzz.Next(Alphabet.Length)]).ToArray(); // 随机正文
        try
        {
            JsonObject parsed = UsageParser.Parse(new string(junk)); // 结果
            neverThrows &= parsed["fiveHour"] is null or JsonObject;
        }
        catch (Exception)
        {
            neverThrows = false;
        }
    }

    Check("用量：3000 组乱码输入都不抛、缺的项为 null", neverThrows && UsageParser.Parse("null")["fiveHour"] is null);
    List<int> raw = Enumerable.Range(0, 1000).Where(s => UsageParser.Explain(s) is not { Length: > 0 and <= 20 } words || words.Any(char.IsDigit)).ToList(); // 反例
    Check("用量：0–999 每个状态码的说明都是不带数字的短句（不给卡片看原始状态码）" + string.Join(",", raw.Take(5)), raw.Count == 0);
    Check("用量：401/403 说重新登录，429 说过会儿再查", UsageParser.Explain(401).Contains("重新登录") && UsageParser.Explain(403).Contains("重新登录") && UsageParser.Explain(429).Contains("过一会儿"));
}

// —— --usage-url 只给开发实例的本机地址（请求头带账号令牌，不能被引到别处）——
{
    string[] urls = ["http://127.0.0.1:18084/api/oauth/usage", "http://localhost/x", "http://[::1]:9/u", "https://api.anthropic.com/api/oauth/usage",
        "http://10.0.0.5/u", "http://127.0.0.1.evil.example/u", "file:///C:/x", "ftp://127.0.0.1/u", "127.0.0.1:18084", ""]; // 候选
    bool[] want = [true, true, true, false, false, false, false, false, false, false]; // 开发实例下该不该收
    List<string> wrong = []; // 反例
    for (int i = 0; i < urls.Length; i++)
    {
        if (RelayHost.UsageUrlAllowed(urls[i], wfpEnabled: true) || RelayHost.UsageUrlAllowed(urls[i], wfpEnabled: false) != want[i])
        {
            wrong.Add(urls[i]);
        }
    }

    Check("--usage-url：正式服务（管 WFP）一律不收；开发实例只收本机 http(s) 地址" + string.Join(" | ", wrong), wrong.Count == 0);
}

// 订阅导入：显示名随便起（空格、中文、符号、emoji、长名、全新安装默认的「订阅 N」），用链接导入和刷新都不能失败；
// 保管库键只由来源 id 决定，不含显示名。旧版按 sub:显示名 存的链接要能刷新，并迁到新键、删掉旧键。
// 根因：旧代码拿显示名拼保管库键（sub:{name}），Vault.ValidateName 不许空格，全新安装粘贴链接默认名「订阅 1」必失败。
{
    string linesDir = Path.Combine(Path.GetTempPath(), "airlite-lines-" + Guid.NewGuid().ToString("N")); // 临时数据目录
    System.Net.Sockets.TcpListener feed = new(System.Net.IPAddress.Loopback, 0); // 本机假订阅
    feed.Start();
    int feedPort = ((System.Net.IPEndPoint)feed.LocalEndpoint).Port; // 假订阅端口
    using CancellationTokenSource feedStop = new(); // 停假订阅
    _ = Task.Run(async () =>
    {
        byte[] body = Encoding.UTF8.GetBytes("trojan://pw-unit-test@203.0.113.7:443?sni=example.com#Node%20A\n"); // 一个节点
        while (!feedStop.IsCancellationRequested)
        {
            using System.Net.Sockets.TcpClient c = await feed.AcceptTcpClientAsync(feedStop.Token);
            using System.Net.Sockets.NetworkStream ns = c.GetStream();
            byte[] buf = new byte[4096]; // 请求头（读到空行为止）
            string head = string.Empty; // 已读
            while (!head.Contains("\r\n\r\n"))
            {
                int n = await ns.ReadAsync(buf, feedStop.Token);
                if (n == 0)
                {
                    break;
                }

                head += Encoding.ASCII.GetString(buf, 0, n);
            }

            byte[] resp = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"); // 响应头
            await ns.WriteAsync(resp, feedStop.Token);
            await ns.WriteAsync(body, feedStop.Token);
        }
    });
    try
    {
        Vault vault = new(linesDir); // 保管库
        LineStore lines = new(linesDir, vault); // 线路库
        string url = $"http://127.0.0.1:{feedPort}/sub?token=abc"; // 订阅链接
        Random nameRandom = new(20261211); // 固定种子
        string[] parts = ["订阅", " ", "1", "机场", "A", "-", "_", ".", "·", "（", "）", "/", "\\", ":", "&", "#", "%", "'", "\"", "😀", "🇺🇸", "\t", "名", "x", "Z", "é"]; // 名字零件
        int bad = 0; // 失败数
        string firstFailure = string.Empty; // 第一个失败
        List<string> names = ["订阅 1", "订阅 2", "My Airport", "😀", new string('长', 48)]; // 必测的名字
        for (int i = 0; i < 150; i++)
        {
            StringBuilder b = new(); // 随机名字
            int len = nameRandom.Next(1, 20); // 零件数
            for (int k = 0; k < len; k++)
            {
                b.Append(parts[nameRandom.Next(parts.Length)]);
            }

            string n = b.ToString().Trim(); // 来源名
            if (n.Length is > 0 and <= 48)
            {
                names.Add(n);
            }
        }

        foreach (string n in names)
        {
            try
            {
                lines.Import(n, url, null, 0);
                lines.Refresh(n, 0);
                JsonObject src = lines.List()["sources"]!.AsArray().OfType<JsonObject>().First(x => x["name"]!.GetValue<string>() == n); // 来源
                string key = src["vault"]!.GetValue<string>(); // 保管库键
                if (key != LineStore.VaultKey(src["id"]!.GetValue<string>()) || vault.Get(key) != url)
                {
                    throw new InvalidDataException("保管库键不是 sub:来源id，或读回不一致：" + key);
                }
            }
            catch (Exception e)
            {
                bad++;
                firstFailure = firstFailure.Length > 0 ? firstFailure : $"「{n}」：{e.Message}";
            }
        }

        Check($"订阅导入：{names.Count} 个随机显示名（含空格、符号、emoji、48 字长名）用链接导入并刷新全部成功，键只用来源 id {firstFailure}", bad == 0);
        int subKeys = vault.List().OfType<JsonObject>().Count(v => v["name"]!.GetValue<string>().StartsWith("sub:", StringComparison.Ordinal)); // 订阅键数
        Check("订阅导入：保管库里订阅键数 = 来源数（同名重导、刷新不留孤儿）", subKeys == lines.List()["sources"]!.AsArray().Count);

        // 旧版数据：来源清单里记的是 sub:显示名
        string legacyDir = Path.Combine(linesDir, "legacy"); // 另一份数据
        Vault legacyVault = new(legacyDir); // 保管库
        LineStore legacy = new(legacyDir, legacyVault); // 线路库
        legacy.Import("old", url, null, 0);
        string srcPath = Path.Combine(legacyDir, "lines", "sources.json"); // 来源清单
        JsonArray arr = JsonNode.Parse(File.ReadAllText(srcPath))!.AsArray(); // 改成旧格式
        legacyVault.Put("sub:old", "subscription", url, null, 0);
        legacyVault.Delete(arr[0]!["vault"]!.GetValue<string>(), 0);
        arr[0]!["vault"] = "sub:old";
        File.WriteAllText(srcPath, arr.ToJsonString());
        bool migrated; // 刷新成功并迁到新键
        try
        {
            legacy.Refresh("old", 0);
            JsonObject src = legacy.List()["sources"]!.AsArray().OfType<JsonObject>().Single(); // 来源
            migrated = src["vault"]!.GetValue<string>() == LineStore.VaultKey(src["id"]!.GetValue<string>())
                && legacyVault.Get("sub:old") is null && legacyVault.Get(src["vault"]!.GetValue<string>()) == url;
        }
        catch (Exception)
        {
            migrated = false;
        }

        Check("订阅导入：旧版 sub:显示名 的来源能刷新，并迁到 sub:来源id、删掉旧键", migrated);
    }
    finally
    {
        feedStop.Cancel();
        feed.Stop();
        Directory.Delete(linesDir, true);
    }
}

// —— v0.5 账号启用开关：①②前提、状态灯、换节点二次确认、0.4 升级、自动停用只认账号自己的问题 ——
{
    string data = Path.Combine(Path.GetTempPath(), "airlite-guardunit-en-" + Guid.NewGuid().ToString("N")[..8]); // 临时数据根
    try
    {
        WorkspaceStore store = new(data); // 工作区库
        JsonObject made = store.Create(new JsonObject { ["name"] = "开关", ["nodeId"] = "node-a" }); // 新工作区
        string id = made["id"]!.GetValue<string>(); // 它的 id
        HashSet<string> none = [], bound = [id]; // 没绑 / 绑了 Claude 授权
        Check("新建账号默认关着", made["enabled"]?.GetValue<bool>() == false);
        Check("①没做：打不开，说第 ① 步", GuardCore.EnableBlocker(made, none, false)?.StartsWith("第 ① 步") == true);
        Check("①做了②没做：打不开，说第 ② 步", GuardCore.EnableBlocker(made, bound, false)?.StartsWith("第 ② 步") == true);
        made = store.Update(id, new JsonObject { ["relay"] = new JsonObject { ["enabled"] = true } });
        Check("①②都做了、没确认出口：仍打不开", GuardCore.EnableBlocker(made, bound, false)?.Contains("确认出口") == true);
        made["expectedExit"] = new JsonObject { ["ip"] = "203.0.113.11" };
        Check("前提齐全：可以开；有待确认事件：打不开", GuardCore.EnableBlocker(made, bound, false) is null && GuardCore.EnableBlocker(made, bound, true) is not null);

        (string light, string key, string text) = GuardCore.AccountLight(store.Get(id), false, "第 ② 步还没做：先授权反代", false, false, true);
        Check("只差授权：卡片黄、写未授权反代、下一步是授权", light == "yellow" && key == "authorize" && text.StartsWith("未授权反代"));
        (light, key, _) = GuardCore.AccountLight(store.Get(id), false, "第 ① 步还没做：先登录 Claude", false, false, true);
        Check("刚添加没登录：卡片黄、下一步登录", light == "yellow" && key == "login");
        JsonObject on = store.SetEnabled(id, true, "user", null); // 打开
        Check("开着且本机防护通过：绿", GuardCore.AccountLight(on, true, null, false, false, true).Light == "green");
        JsonObject off = store.SetEnabled(id, false, "auto", "出口变了"); // 自动停用
        (light, key, text) = GuardCore.AccountLight(off, false, null, false, false, true);
        Check("被自动停用：红、写原因、下一步打开开关", light == "red" && key == "enable" && text.Contains("出口变了"));
        Check("自动停用不算手动关（自动开启会接手）；手动关算", !GuardCore.IsManualOff(off) && GuardCore.IsManualOff(store.SetEnabled(id, false, "user", "手动")));
        Check("开关状态写进配置，重新加载还在", new WorkspaceStore(data).Get(id)["enabledBy"]?.GetValue<string>() == "user");

        // 换节点：原来选过节点的，不带二次确认一律拒绝，配置不变
        store.SetEnabled(id, true, "user", null);
        WorkspaceStore keep = store; // 闭包用
        Check("换节点不带二次确认：拒绝", ThrowsAny(() => keep.Update(id, new JsonObject { ["nodeId"] = "node-b" })));
        Check("拒绝后节点和开关都没变", store.Get(id)["nodeId"]!.GetValue<string>() == "node-a" && store.Get(id)["enabled"]!.GetValue<bool>());
        JsonObject moved = store.Update(id, new JsonObject { ["nodeId"] = "node-b", ["confirmNodeChange"] = true }); // 确认后换
        Check("确认后换节点：出口绑定清掉、账号自动停用待重新检测",
            moved["nodeId"]!.GetValue<string>() == "node-b" && moved["expectedExit"] is null && moved["enabled"]!.GetValue<bool>() == false
            && moved["enabledBy"]!.GetValue<string>() == "auto");
        JsonObject fresh = store.Create(new JsonObject { ["name"] = "首次选节点" }); // 没选过节点的
        Check("第一次选节点不用二次确认", store.Update(fresh["id"]!.GetValue<string>(), new JsonObject { ["nodeId"] = "node-a" })["nodeId"]!.GetValue<string>() == "node-a");

        // 0.4 升级：没有 enabled 字段时，原来开着反代且检测通过的保持在用，其余关着
        string legacy = store.ConfigDirectoryOf(id); // 配置目录
        JsonObject old = store.Get(id); // 旧版配置
        old.Remove("enabled");
        old.Remove("enabledBy");
        old["relay"]!["enabled"] = true;
        old["claudePassed"] = new JsonObject { ["ip"] = "203.0.113.11" };
        File.WriteAllText(Path.Combine(legacy, "workspace.json"), old.ToJsonString());
        Check("0.4 升级：开着反代且检测通过的账号保持启用", new WorkspaceStore(data).Get(id)["enabled"]?.GetValue<bool>() == true);
        old.Remove("claudePassed");
        File.WriteAllText(Path.Combine(legacy, "workspace.json"), old.ToJsonString());
        Check("0.4 升级：没通过检测的账号先关着", new WorkspaceStore(data).Get(id)["enabled"]?.GetValue<bool>() == false);

        // 自动停用只认账号自己的问题；本机环境、用户操作、关闭都不算
        Check("账号问题：出口变了、节点断了、检测没过 → 停用",
            new[] { "claude-check", "exit-ip", "exit-changed", "path", "node-down", "process" }.All(GuardCore.IsAccountProblem));
        Check("非账号问题：环境、规则、租约、用户、关闭 → 不停用",
            !new[] { "env", "rules", "lease", "user", "console", "closed", "browser", "first-bind", null }.Any(GuardCore.IsAccountProblem));

        // 属性：只开线路的会话因出口 IP 漂移（运行中 exit-ip，重开时 exit-changed）、或 Claude 通过记录 IP 对不上而停，账号不停用（线路重开时锁在 Claude 这一步等人，v12 第 3 条）；
        // 其余情况和“账号自己的问题就停用”完全一致。旧代码对 exit-ip / claude-check 一律停用，交给自动开启在新 IP 上后台放行。
        string?[] lockKinds = [null, "claude-check", "exit-ip", "exit-changed", "path", "node-down", "process", "env", "rules", "user", "closed", "first-bind"]; // 原因
        Random rng = new(20261211); // 固定种子
        int wrong = 0; // 不满足的组合数
        for (int i = 0; i < 5000; i++)
        {
            string? kind = lockKinds[rng.Next(lockKinds.Length)]; // 随机原因
            bool relayLine = rng.Next(2) == 0; // 只开线路会话
            bool mismatch = rng.Next(2) == 0; // IP 对不上
            bool keepsLock = relayLine && (kind is "exit-ip" or "exit-changed" || (kind == "claude-check" && mismatch)); // 该留给锁处理（等人确认或重新检测）
            if (GuardCore.AutoDisables(kind, relayLine, mismatch) != (GuardCore.IsAccountProblem(kind) && !keepsLock))
            {
                wrong++;
            }
        }

        Check("属性：只开线路 IP 漂移 / Claude 结果 IP 对不上 → 不停用账号（锁线路等人）；其余按账号问题停用", wrong == 0);
        Check("只开线路：Claude 通过记录过期（不是 IP 不符）照样停用账号", GuardCore.AutoDisables("claude-check", true, false));
        Check("浏览器会话：出口 IP 变了照样停用账号", GuardCore.AutoDisables("exit-ip", false, false));
        Check("只开线路：漂移后重开撞上出口绑定（exit-changed）不停用账号：确认后线路能按只开线路重开", !GuardCore.AutoDisables("exit-changed", true, false));
        Check("浏览器会话：出口和绑定不符照样停用账号", GuardCore.AutoDisables("exit-changed", false, false));
    }
    finally
    {
        Directory.Delete(data, recursive: true);
    }
}

// 属性测试（物理网卡 bug：有一块没绑 IPv4 的网卡就整个检测失败）：随机组合网卡列表，
// 只要有一块合格的物理网卡就一定选中它（多块取跃点最小），哪块网卡读属性出错都只跳过那一块；一块都没有时报白话原因
{
    Random random = new(20261211); // 固定种子
    NicKind[] kinds = Enum.GetValues<NicKind>(); // 所有种类
    int nicFailures = 0; // 失败次数
    string? firstNicFailure = null; // 第一个反例
    for (int round = 0; round < 500; round++)
    {
        List<FakeNic> nics = []; // 本轮网卡
        Dictionary<int, uint> metrics = []; // 跃点
        int count = random.Next(1, 9); // 网卡数
        for (int i = 0; i < count; i++)
        {
            nics.Add(new FakeNic(kinds[random.Next(kinds.Length)], i + 1));
            metrics[i + 1] = (uint)random.Next(1, 100);
        }

        FakeNic? expected = nics.Where(n => n.Kind == NicKind.Good).MinBy(n => metrics[n.IndexValue]); // 应选中的
        string outcome; // 结果
        try
        {
            PhysicalNic picked = NetPath.PickPhysical(nics, metrics); // 选中的
            outcome = expected is not null && metrics[picked.Index] == metrics[expected.IndexValue]
                && nics.First(n => n.IndexValue == picked.Index).Kind == NicKind.Good ? "ok" : $"选错了：{picked.Name}";
        }
        catch (InvalidOperationException error) when (expected is null)
        {
            outcome = error.Message.Contains("物理网卡") && !error.Message.Contains("协议") ? "ok" : $"原因不是白话：{error.Message}";
        }
        catch (Exception error)
        {
            outcome = $"{error.GetType().Name}：{error.Message}";
        }

        if (outcome != "ok")
        {
            nicFailures++;
            firstNicFailure ??= $"[{string.Join(",", nics.Select(n => n.Kind))}] → {outcome}";
        }
    }

    Check($"选物理网卡：500 组随机网卡全对（失败 {nicFailures}，首个反例 {firstNicFailure}）", nicFailures == 0);
    bool pickedGood; // 没绑 IPv4 的排前面时能否选中后面的好网卡
    try
    {
        pickedGood = NetPath.PickPhysical([new FakeNic(NicKind.Ipv6Only, 1), new FakeNic(NicKind.Good, 2)], new() { [1] = 1, [2] = 5 }).Index == 2;
    }
    catch (Exception)
    {
        pickedGood = false;
    }

    Check("没绑 IPv4 的网卡排在合格网卡前面也能选中", pickedGood);
}

// 节点完整检测（v0.5）：合格 ⇔ Claude 检测页结论通过 且 每一项都是 ok；读到过检测页或节点自身出事 → 不合格；其余只算没测完
{
    string[] itemStates = ["ok", "fail", "unknown"]; // 单项状态
    string?[] kinds = [null, "claude-check", "verify", "path", "exit-ip", "exit-changed", "node-down", "process", "browser", "rules", "nic", "closed"]; // 原因代号
    bool?[] verdicts = [true, false, null]; // 检测页结论
    Random random = new(20261211); // 固定种子
    int recordBad = 0; // 违反不变量的组数
    string? firstRecordBad = null; // 首个反例
    for (int round = 0; round < 20000; round++)
    {
        int count = random.Next(0, 9); // 项数
        JsonArray? pageItems = random.Next(5) == 0 ? null : new JsonArray(); // 检测项（有时根本没读到）
        for (int i = 0; pageItems is not null && i < count; i++)
        {
            pageItems.Add(new JsonObject { ["id"] = $"i{i}", ["state"] = itemStates[random.Next(itemStates.Length)] });
        }

        bool? verdict = verdicts[random.Next(verdicts.Length)]; // 结论
        string? kind = kinds[random.Next(kinds.Length)]; // 原因
        string state = GuardCore.NodeCheckRecord(verdict, pageItems, kind, "测试", null, null)["state"]!.GetValue<string>(); // 实际结论
        bool allOk = pageItems is { Count: > 0 } && pageItems.All(i => i!["state"]!.GetValue<string>() == "ok"); // 全部 ok
        bool readPage = verdict is not null || pageItems is { Count: > 0 }; // 读到过检测页
        bool nodeFault = kind is "claude-check" or "verify" or "path" or "exit-ip" or "exit-changed" or "node-down" or "process"; // 节点自身问题
        string expected = verdict == true && allOk ? "passed" : readPage || nodeFault ? "failed" : "pending"; // 期望
        if (state != expected)
        {
            recordBad++;
            firstRecordBad ??= $"verdict={verdict} pageItems=[{string.Join(",", pageItems?.Select(i => i!["state"]) ?? [])}] kind={kind} → {state}，应为 {expected}";
        }
    }

    Check($"属性：节点结论 2 万组随机（合格 ⇔ 检测页通过且每项 ok）全对（违反 {recordBad}，首个反例 {firstRecordBad}）", recordBad == 0);
    JsonArray oneFail = new(); // 基础全过、检测页只有一项没过
    for (int i = 0; i < 7; i++)
    {
        oneFail.Add(new JsonObject { ["id"] = $"i{i}", ["state"] = i == 3 ? "fail" : "ok" });
    }

    Check("基础检测全过但检测页一项没过 → 不合格（即使结论字段误报通过）",
        GuardCore.NodeCheckRecord(true, oneFail, null, "x", null, 90)["state"]!.GetValue<string>() == "failed");
    Check("本机浏览器起不来（没读到检测页）→ 没测完，不判节点不合格",
        GuardCore.NodeCheckRecord(null, null, "browser", "x", null, null)["state"]!.GetValue<string>() == "pending");

    JsonObject Node(string type, string name, string? state) => new()
    {
        ["type"] = type, ["name"] = name, ["check"] = state is null ? null : new JsonObject { ["state"] = state },
    };
    Check("合格节点：固定节点 + passed", GuardCore.IsQualifiedNode(Node("vmess", "香港 01", "passed")));
    Check("不合格：failed / pending / running / 没测过",
        new[] { "failed", "pending", "running", null }.All(st => !GuardCore.IsQualifiedNode(Node("vmess", "香港 01", st))));
    Check("不合格：策略组即使标了 passed 也不能给账号用",
        !GuardCore.IsQualifiedNode(Node("Selector", "自动选择", "passed")) && !GuardCore.IsQualifiedNode(Node("URLTest", "自动选择", "passed")));
}

Release071Tests.Run(Check);
LineTests.Run(Check); // 线路块：住宅 IP、策略组、检测重置、链式配置
RelayBackupTests.Run(Check); // 反代多 key、外网识别、加密备份
RelayLimitsTests.Run(Check); // 反代前门：监听地址、连接上限、空闲超时、停用 key 掐流
CloudflaredTests.Run(Check); // Cloudflare 隧道：下载校验、启动取地址、重启、停止、哈希不对拒绝运行
UpdateLineTests.Run(Check); // 更新专用节点线路：候选挑选、开发模式本机源、经节点换节点和关线路
MigrateApplyTests.Run(Check); // 从旧版导入：跳过订阅、跳过线路节点两个开关的请求和解析
// 住宅链式钉 IP（v0.5）：Mihomo 唯一直连的是前一跳（机场节点），放行和路径核对必须用它；生成的配置里不能剩任何域名
{
    Random random = new(711); // 固定种子
    string[] hopTypes = ["vless", "trojan", "ss", "hysteria2", "tuic", "vmess"]; // 前一跳类型
    int chainBad = 0; // 违反的组数
    string? firstChainBad = null; // 首个反例
    for (int round = 0; round < 2000; round++)
    {
        bool chained = random.Next(3) != 0; // 是否链式
        bool hopIsIp = random.Next(4) == 0; // 前一跳原本就写 IP
        string resiServer = $"r{round}.resi.example"; // 住宅域名
        string hopServer = hopIsIp ? $"198.51.100.{random.Next(1, 255)}" : $"h{round}.air.example"; // 前一跳地址
        string hopType = hopTypes[random.Next(hopTypes.Length)]; // 前一跳类型
        ushort hopPort = (ushort)random.Next(1, 65536); // 前一跳端口
        Dictionary<string, System.Net.IPAddress> hosts = new()
        {
            [resiServer] = System.Net.IPAddress.Parse($"203.0.113.{random.Next(1, 255)}"),
        }; // 假解析表
        if (!hopIsIp)
        {
            hosts[hopServer] = System.Net.IPAddress.Parse($"192.0.2.{random.Next(1, 255)}");
        }

        System.Net.IPAddress Resolve(string host) => hosts.TryGetValue(host, out System.Net.IPAddress? ip) ? ip : System.Net.IPAddress.Parse(host);
        JsonObject mihomo = new() { ["name"] = "住宅", ["type"] = "socks5", ["server"] = resiServer, ["port"] = 1080 }; // 住宅定义
        if (chained)
        {
            mihomo[Airlite.Core.Lines.NodePin.ChainKey] = new JsonObject
            {
                ["name"] = "机场 1", ["type"] = hopType, ["server"] = hopServer, ["port"] = hopPort, ["tls"] = true,
            };
        }

        Airlite.Core.Lines.NodeDef resiNode = new("住宅", "socks5", resiServer, 1080, 6, mihomo); // 节点
        Airlite.Core.Lines.DialPlan plan = Airlite.Core.Lines.NodePin.PinForDial(resiNode, Resolve); // 方案
        string config = MihomoConfig.Encode(MihomoConfig.Build(plan.Pinned, 6901, "u", "p", "以太网", null)); // 生成的配置（base64）
        string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(config)); // 配置原文
        bool serversAreIps = !decoded.Contains($"\"server\":\"{resiServer}\"") && !decoded.Contains($"\"server\":\"{hopServer}\"")
            || hopIsIp && !decoded.Contains($"\"server\":\"{resiServer}\""); // 配置里 server 全是 IP
        bool ok = chained
            ? plan.Address.Equals(Resolve(hopServer)) && plan.Port == hopPort
                && plan.Transport == Airlite.Core.Lines.NodeDef.TransportOf(hopType)
                && plan.Pinned[Airlite.Core.Lines.NodePin.ChainKey]!["server"]!.GetValue<string>() == Resolve(hopServer).ToString()
                && plan.Pinned["server"]!.GetValue<string>() == hosts[resiServer].ToString()
            : plan.Address.Equals(hosts[resiServer]) && plan.Port == 1080 && plan.Transport == 6; // 期望
        if (!ok || !serversAreIps)
        {
            chainBad++;
            firstChainBad ??= $"chained={chained} hopIsIp={hopIsIp} type={hopType} → {plan.Address}:{plan.Port}/{plan.Transport} ipsOnly={serversAreIps}";
        }
    }

    Check($"属性：2000 组随机住宅节点，链式时放行目标 = 前一跳 IP/端口/传输层、配置里 server 全钉成 IP（违反 {chainBad}，首个反例 {firstChainBad}）", chainBad == 0);
}

// 原子写遇到别的进程短暂占着文件（杀毒、索引扫描）：要等它放手后写成功，不能直接报 Access denied
{
    string atomicDir = Path.Combine(Path.GetTempPath(), "airlite-atomic-" + Guid.NewGuid().ToString("N")); // 临时目录
    Directory.CreateDirectory(atomicDir);
    try
    {
        Random atomicRandom = new(1211); // 固定种子
        int atomicBad = 0; // 失败组数
        string atomicFirst = string.Empty; // 首个反例
        for (int round = 0; round < 40; round++)
        {
            string target = Path.Combine(atomicDir, $"f{round}.bin"); // 目标文件
            File.WriteAllBytes(target, [1]);
            bool holdTemp = atomicRandom.Next(2) == 0; // 占住临时文件还是目标文件
            int holdMs = atomicRandom.Next(20, 400); // 占多久
            string held = holdTemp ? target + ".tmp" : target; // 被占的文件
            if (holdTemp)
            {
                File.WriteAllBytes(held, [0]);
            }

            FileStream scanner = new(held, FileMode.Open, FileAccess.Read, FileShare.Read); // 模拟扫描器：只读打开、不给删除共享
            Task release = Task.Run(async () => { await Task.Delay(holdMs); scanner.Dispose(); }); // 过一会儿放手
            byte[] payload = [(byte)round, 2, 3]; // 要写的内容
            try
            {
                SecureStore.WriteAtomic(target, payload);
                if (!File.ReadAllBytes(target).SequenceEqual(payload))
                {
                    throw new InvalidDataException("读回不一致");
                }
            }
            catch (Exception e)
            {
                atomicBad++;
                atomicFirst = atomicFirst.Length > 0 ? atomicFirst : $"占{(holdTemp ? "临时" : "目标")}文件 {holdMs}ms：{e.Message}";
            }

            release.Wait();
        }

        Check($"属性：40 组随机占用（目标或临时文件，20–400ms），原子写都等到放手后写成功、读回一致（失败 {atomicBad}，首个 {atomicFirst}）", atomicBad == 0);
    }
    finally
    {
        Directory.Delete(atomicDir, recursive: true);
    }
}

// 属性：探测超时按实测延迟定。根因：每次探测都新建隧道，慢节点（实测 2–3 秒）在固定 3 秒超时下连续超时被误判“节点不通”。
{
    Random latencyRandom = new(23); // 固定种子
    int bad = 0; // 违反次数
    string? first = null; // 首个反例
    for (int i = 0; i < 5000; i++)
    {
        long slowest = latencyRandom.Next(0, 20_000); // 最慢一次成功查询
        long slower = slowest + latencyRandom.Next(0, 5_000); // 更慢的线路
        int timeout = ExitChecker.ProbeTimeoutFor(slowest), timeoutSlower = ExitChecker.ProbeTimeoutFor(slower); // 超时
        bool ok = timeout >= ExitChecker.ProbeTimeoutMinMs && timeout <= ExitChecker.ProbeTimeoutMaxMs // 有上下限
            && timeoutSlower >= timeout // 越慢给得越多
            && (slowest * 2 > ExitChecker.ProbeTimeoutMaxMs || timeout >= slowest * 2); // 能回来的线路至少留 2 倍余量
        if (!ok)
        {
            bad++;
            first ??= $"最慢 {slowest} ms → 超时 {timeout} ms";
        }
    }

    Check($"属性：5000 组随机延迟，探测超时在 3–12 秒内、随延迟不减、对 6 秒内能回来的线路至少留 2 倍余量（违反 {bad}，首个 {first}）", bad == 0);
}

// 出口端点回非 2xx：原因要说“出口查询返回 N”。根因：抛异常时没带状态码，白话归类认不出，说成了“请求没发出去（节点线路中断）”。
{
    System.Net.Sockets.TcpListener proxy = new(System.Net.IPAddress.Loopback, 0); // 假入口：对任何请求回指定状态码
    proxy.Start();
    int status = 0; // 本次要回的状态码
    Task serving = Task.Run(() =>
    {
        while (true)
        {
            System.Net.Sockets.TcpClient client; // 一个连接
            try
            {
                client = proxy.AcceptTcpClient();
            }
            catch (System.Net.Sockets.SocketException)
            {
                return; // 停了
            }

            using (client)
            {
                System.Net.Sockets.NetworkStream stream = client.GetStream(); // 流
                byte[] buffer = new byte[4096]; // 读请求头
                int read = 0; // 已读
                while (read < buffer.Length && !Encoding.ASCII.GetString(buffer, 0, read).Contains("\r\n\r\n"))
                {
                    int n = stream.Read(buffer, read, buffer.Length - read); // 本次
                    if (n == 0)
                    {
                        break;
                    }

                    read += n;
                }

                byte[] reply = Encoding.ASCII.GetBytes($"HTTP/1.1 {Volatile.Read(ref status)} X\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"); // 应答
                stream.Write(reply);
            }
        }
    });
    ushort port = (ushort)((System.Net.IPEndPoint)proxy.LocalEndpoint).Port; // 假入口端口
    using ExitChecker checker = new(port, "u", "p", [new ExitEndpoint("cf-trace", "http://exit.invalid/cdn-cgi/trace"), new ExitEndpoint("ipinfo", "http://exit.invalid/json")]);
    List<string> wrong = []; // 说错的
    foreach (int code in new[] { 400, 403, 404, 429, 500, 502, 503, 504 })
    {
        Volatile.Write(ref status, code);
        try
        {
            checker.Probe(TimeSpan.FromSeconds(5));
            wrong.Add($"{code}：没报错");
        }
        catch (Exception error)
        {
            string text = GuardCore.ProbeErrorText(error); // 白话原因
            string hint = code is 502 or 503 or 504 ? "，暂时无法核对出口，请用原线路重试" : ""; // 临时网关错误要给出重试建议
            if (text != $"出口查询返回 {code}{hint}")
            {
                wrong.Add($"{code}：{text}");
            }
        }
    }

    proxy.Stop();
    serving.Wait(2000);
    Check($"出口端点回 4xx/5xx：明确状态码，502/503/504 提示原线路重试，不说成线路中断（{string.Join("；", wrong)}）", wrong.Count == 0);
}

// 等 Mihomo 开始监听：电脑忙时它要好几秒才监听，不能 5 秒就判失败；它已经退出了就马上报错，不白等到上限
{
    static ushort FreePort()
    {
        System.Net.Sockets.TcpListener probe = new(System.Net.IPAddress.Loopback, 0); // 借一个空闲端口
        probe.Start();
        ushort free = (ushort)((System.Net.IPEndPoint)probe.LocalEndpoint).Port; // 端口
        probe.Stop();
        return free;
    }

    ushort latePort = FreePort(); // 8 秒后才开始监听
    System.Net.Sockets.TcpListener late = new(System.Net.IPAddress.Loopback, latePort); // 慢启动的“Mihomo”
    Task opening = Task.Delay(8000).ContinueWith(_ => late.Start());
    Stopwatch waited = Stopwatch.StartNew(); // 用时
    string slow; // 结果
    try
    {
        GuardCore.WaitForListener(latePort, GuardCore.MihomoListenTimeoutMs, Environment.ProcessId);
        slow = $"等到了，{waited.ElapsedMilliseconds} ms";
    }
    catch (Exception error)
    {
        slow = $"{error.GetType().Name}：{error.Message}";
    }

    opening.Wait();
    late.Stop();
    Check($"等 Mihomo 监听：8 秒后才开始监听也等得到（{slow}）", slow.StartsWith("等到了", StringComparison.Ordinal));

    using Process gone = Process.Start(new ProcessStartInfo("cmd.exe", "/c exit 3") { CreateNoWindow = true, UseShellExecute = false })!; // 已退出的“Mihomo”
    gone.WaitForExit();
    waited.Restart();
    string dead; // 结果
    try
    {
        GuardCore.WaitForListener(FreePort(), GuardCore.MihomoListenTimeoutMs, gone.Id);
        dead = "没报错";
    }
    catch (InvalidOperationException)
    {
        dead = waited.ElapsedMilliseconds < 3000 ? "ok" : $"报错但等了 {waited.ElapsedMilliseconds} ms";
    }
    catch (Exception error)
    {
        dead = $"{error.GetType().Name}，等了 {waited.ElapsedMilliseconds} ms";
    }

    Check($"等 Mihomo 监听：进程已退出就马上报错，不等到上限（{dead}）", dead == "ok");
}

// 两种出口模式；地区和运营商不影响可变出口。
{
    Random rng = new(70); // 固定种子，可复现
    string[] countries = ["US", "JP", "SG", "DE", "us", ""]; // 含大小写、空
    string[] policies = ["fixed-ip", "variable"];
    int bad = 0; // 反例数
    string? example = null; // 第一个反例
    for (int i = 0; i < 5000; i++)
    {
        string boundCountry = countries[rng.Next(countries.Length)]; // 绑定的国家
        string? nowCountry = rng.Next(8) == 0 ? null : countries[rng.Next(countries.Length)]; // 这次的国家（偶尔查不到）
        string boundIp = $"203.0.113.{rng.Next(1, 4)}", nowIp = $"203.0.113.{rng.Next(1, 4)}"; // IP（经常相同）
        string boundAsn = $"AS{rng.Next(1, 3)}", nowAsn = $"AS{rng.Next(1, 3)}"; // ASN
        string policy = policies[rng.Next(policies.Length)]; // 策略
        JsonObject ws = new()
        {
            ["exitPolicy"] = policy,
            ["expectedExit"] = new JsonObject { ["ip"] = boundIp, ["country"] = boundCountry.Length == 0 ? null : boundCountry, ["asn"] = boundAsn },
        };
        ExitInfo exit = new(nowIp, nowCountry, nowAsn, "test"); // 这次出口
        (WorkspaceStore.ExitVerdict verdict, string? note) = WorkspaceStore.DecideExit(ws, exit);
        bool policyOk = policy == "variable" || boundIp == nowIp;
        WorkspaceStore.ExitVerdict want = policyOk ? WorkspaceStore.ExitVerdict.Pass : WorkspaceStore.ExitVerdict.Lock; // 预期
        bool ok = verdict == want && (policyOk ? note is null : note is not null && note.Contains(nowIp))
            && ws["expectedExit"]!["ip"]!.GetValue<string>() == boundIp;
        if (!ok)
        {
            bad++;
            example ??= $"{policy} 绑定 {boundIp}/{boundCountry}/{boundAsn} → 实际 {nowIp}/{nowCountry}/{nowAsn}：得到 {verdict}，应为 {want}";
        }
    }

    Check($"出口策略：5000 组随机出口，不符合策略必锁、原绑定不变（反例 {bad}：{example}）", bad == 0);
    JsonObject fresh = new() { ["exitPolicy"] = "fixed-ip" }; // 没绑定
    Check("出口轮换：没绑定 = 第一次进入", WorkspaceStore.DecideExit(fresh, new("203.0.113.1", "US", "AS1", "t")).Verdict == WorkspaceStore.ExitVerdict.FirstBind);
    JsonObject fixedIp = new()
    {
        ["exitPolicy"] = "fixed-ip",
        ["expectedExit"] = new JsonObject { ["ip"] = "203.0.113.1", ["country"] = "US", ["asn"] = "AS1" },
    }; // 同一国家、同一节点，实际出口变动
    var changed = WorkspaceStore.DecideExit(fixedIp, new("203.0.113.2", "US", "AS2", "t")); // 实际判定
    Check("固定出口：节点通不等于账号出口一致，报告两端 IP，拒绝自动改绑",
        changed.Verdict == WorkspaceStore.ExitVerdict.Lock && changed.Note is { } detail
        && detail.Contains("203.0.113.1") && detail.Contains("203.0.113.2") && detail.Contains("未改绑"));
}

// 每两核、扣掉 1 GiB 余量后每 400 MiB 一个槽位，低配保底 2。
{
    long free = GuardCore.AvailablePhysicalBytes();
    int actual = GuardCore.NodeCheckParallelFor(Environment.ProcessorCount, free);
    Check($"节点并发：本机可用内存 {free >> 20} MiB，选取 {actual} 个槽位",
        free > 0 && (Environment.ProcessorCount < 6 || free < (2224L << 20) || actual > 2));
    Random random = new(20261212); // 固定种子，覆盖内存和核数边界
    bool valid = true;
    for (int i = 0; i < 20_000; i++)
    {
        int cores = random.Next(1, 65);
        long available = random.NextInt64(-1L << 30, 12L << 30);
        int expected = 2;
        while (expected < 6 && cores >= 2 * (expected + 1) && available >= (1024L + 400 * (expected + 1)) << 20)
        {
            expected++;
        }
        valid &= GuardCore.NodeCheckParallelFor(cores, available) == expected;
    }

    Check("节点并发：20000 组取不挤占余量的最大槽位数", valid);
    Check("节点并发：读不到可用内存时保底", GuardCore.NodeCheckParallelFor(16, 0) == 2);
    Check("节点并发：内存充足也不能超过核数预算", GuardCore.NodeCheckParallelFor(4, long.MaxValue) == 2);
    for (int slots = 3; slots <= 6; slots++)
    {
        long boundary = (1024L + 400 * slots) << 20;
        Check($"节点并发：第 {slots} 个槽位边界前后相差一个字节",
            GuardCore.NodeCheckParallelFor(16, boundary - 1) == slots - 1 && GuardCore.NodeCheckParallelFor(16, boundary) == slots);
    }
}

// 管道错误必须可读，第三方返回的原文、地址、查询参数不进界面。
{
    const string Raw = "unexpected raw text";
    (Exception Error, string Hint)[] cases =
    [
        (new TaskCanceledException(Raw), "超时"),
        (new TimeoutException(Raw), "超时"),
        (new HttpRequestException(HttpRequestError.NameResolutionError, Raw), "域名"),
        (new HttpRequestException(HttpRequestError.SecureConnectionError, Raw), "安全连接"),
        (new HttpRequestException(HttpRequestError.ConnectionError, Raw), "连不上"),
        (new HttpRequestException(HttpRequestError.ConfigurationLimitExceeded, Raw), "大小"),
        (new HttpRequestException(Raw), "中断"),
        (new System.Security.Authentication.AuthenticationException(Raw), "安全连接"),
        (new UnauthorizedAccessException(Raw), "权限"),
        (new IOException(Raw), "读写"),
        (new InvalidOperationException("正在检测节点"), "正在检测节点"),
        (new Exception(Raw), "重试"),
    ];
    foreach (var (error, hint) in cases)
    {
        string result = PipeServer.CommandError(error);
        Check($"命令异常：{error.GetType().Name} 转为 {hint}", result.Contains(hint) && !result.Contains(Raw));
    }
    Check("HTTP 400–599 保留状态码、不回显响应原文", Enumerable.Range(400, 200).All(code =>
    {
        string result = PipeServer.CommandError(new HttpRequestException(Raw, null, (System.Net.HttpStatusCode)code));
        return result.Contains($"HTTP {code}") && !result.Contains(Raw);
    }));
}

// 0.7：状态变化序号（events.wait）——界面不再每秒轮询，靠它叫醒。
{
    long start = ChangeFeed.Seq; // 当前序号
    Check("变化序号：since 不等于当前序号时立刻返回", ChangeFeed.Wait(start - 1, TimeSpan.FromSeconds(5)) == start);
    System.Diagnostics.Stopwatch idle = System.Diagnostics.Stopwatch.StartNew(); // 没变化时的等待
    long same = ChangeFeed.Wait(start, TimeSpan.FromMilliseconds(300)); // 没人改：等满超时
    Check($"变化序号：没变化时等满超时（{idle.ElapsedMilliseconds} ms）", same == start && idle.ElapsedMilliseconds >= 250);
    System.Diagnostics.Stopwatch woke = System.Diagnostics.Stopwatch.StartNew(); // 被叫醒的耗时
    using Timer bump = new(_ => ChangeFeed.Bump(), null, 100, Timeout.Infinite); // 100 ms 后有变化
    long moved = ChangeFeed.Wait(start, TimeSpan.FromSeconds(10)); // 等变化
    Check($"变化序号：有变化立刻叫醒（{woke.ElapsedMilliseconds} ms，不等满 10 s）", moved > start && woke.ElapsedMilliseconds < 2000);
    string[] mutating = ["protection.set", "lock-all", "relay.set", "workspace.enable", "workspace.update", "workspace.create", "workspace.open", "workspace.close",
        "workspace.lock", "workspace.ack", "check.run", "repair", "claude.recheck", "lines.check", "lines.import", "lines.refresh", "settings.set", "ack",
        "vault.put", "vault.delete", "residential.import", "cloudflared.start", "update.start"]; // 改状态的命令
    Check("变化序号：改状态的命令都不算只读（做完会叫醒界面）", mutating.All(c => !PipeServer.IsReadOnly(c)));
    Check("变化序号：界面读状态的命令是只读（不会自己叫醒自己）", new[] { "events.wait", "status", "workspace.list", "relay.status" }.All(PipeServer.IsReadOnly));
}

Console.WriteLine($"通过 {passed}，失败 {failed}");
return failed == 0 ? 0 : 1;
