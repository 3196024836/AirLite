using System.Text.Json;

namespace Airlite.Guard;

/// <summary>受管程序的角色：决定套哪组持久拒绝和动态放行。</summary>
internal enum ProgramRole
{
    Browser, // R1/P1：浏览器内核（可换内核，只认路径）
    Mihomo, // R2/P2/P3：代理核心
    Cpa, // R4/P4/P5：反代
    Console, // R5：控制台，只许回环
    BrowserHost, // R5：浏览器外壳 AirLite.Browser.exe（网络都在内核进程里），只许回环
}

/// <summary>一个受管程序：角色 + 安装目录里的固定路径 + 可选哈希钉。</summary>
/// <param name="Role">角色。</param>
/// <param name="Path">绝对路径（WFP 按路径认程序）。</param>
/// <param name="Sha256">可选：十六进制 SHA-256，启动前校验。</param>
/// <param name="Slot">路径视图槽位（§4.2）：0 = 公共路径；k ≥ 1 = 第 k 个视图（views\k\ 下的硬链接副本，WFP App ID 各不相同）。</param>
internal sealed record ManagedProgram(ProgramRole Role, string Path, string? Sha256, int Slot = 0);

/// <summary>保留端口段：段内只有指定角色的程序能绑定（R3）。</summary>
/// <param name="Role">可以绑定的角色。</param>
/// <param name="Low">起始端口（含）。</param>
/// <param name="High">结束端口（含）。</param>
internal sealed record PortReservation(ProgramRole Role, ushort Low, ushort High);

/// <summary>
/// Guard 策略：从安装目录 app\guard-policy.json 读取（该目录只有管理员/SYSTEM 可写）。
/// 业务进程按“角色 + 路径”配置，不写死浏览器内核。
/// </summary>
internal sealed class GuardPolicy
{
    public string Version { get; init; } = "airlite-safety/1"; // 策略版本号，写进证据
    public List<ManagedProgram> Programs { get; init; } = []; // 受管程序
    public List<PortReservation> Reservations { get; init; } = []; // 保留端口段
    public string? UserSid { get; init; } // 安装用户 SID：管道 DACL 只给它读写
    public string DataDir { get; init; } = ""; // 数据目录（日志、测试输出）
    public bool TestMode { get; init; } // 允许 test.* 管道命令（仅管理员客户端）

    public List<ExitEndpoint> ExitEndpoints { get; init; } =
    [
        new("cf-trace", "https://www.cloudflare.com/cdn-cgi/trace"),
        new("ipinfo", "https://ipinfo.io/json"),
    ]; // 出口查询端点（第一个兼做 2 s 快速探测）

    public List<string> DohServers { get; init; } = ["https://223.5.5.5/dns-query", "https://1.12.12.12/dns-query"]; // 节点预解析用的 DoH
    public string? BrowserRuntimeDir { get; init; } // WebView2 固定版运行时目录；空 = 系统常青版（仅开发）
    public int FullCheckIntervalMs { get; init; } = 60_000; // 完整出口核对间隔

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    }; // 读策略的 JSON 设置

    /// <summary>读取并校验策略文件。</summary>
    /// <param name="path">策略文件路径。</param>
    /// <returns>策略；格式不对直接抛异常（配置错误要暴露）。</returns>
    public static GuardPolicy Load(string path)
    {
        GuardPolicy policy = JsonSerializer.Deserialize<GuardPolicy>(File.ReadAllText(path), JsonOptions)
            ?? throw new InvalidDataException($"策略文件为空：{path}"); // 解析结果

        // 路径必须是绝对路径，否则规则会认错程序。
        foreach (ManagedProgram program in policy.Programs)
        {
            if (!System.IO.Path.IsPathFullyQualified(program.Path))
            {
                throw new InvalidDataException($"受管程序路径必须是绝对路径：{program.Path}");
            }
        }

        if (string.IsNullOrWhiteSpace(policy.DataDir))
        {
            throw new InvalidDataException("策略缺少 dataDir");
        }

        return policy;
    }

    /// <summary>取某角色的全部程序路径。</summary>
    /// <param name="role">角色。</param>
    /// <returns>路径列表。</returns>
    public IReadOnlyList<ManagedProgram> Of(ProgramRole role) => Programs.Where(p => p.Role == role).ToList();

    /// <summary>按角色取唯一程序；没有配置就抛异常。</summary>
    /// <param name="role">角色。</param>
    /// <returns>该角色的第一个程序。</returns>
    public ManagedProgram Single(ProgramRole role) =>
        Programs.FirstOrDefault(p => p.Role == role && p.Slot == 0) ?? Programs.FirstOrDefault(p => p.Role == role)
        ?? throw new InvalidOperationException($"策略未配置角色 {role}");

    /// <summary>视图槽位数：策略里出现的最大槽位号；0 表示没配视图（所有工作区共用公共路径）。</summary>
    public int SlotCount => Programs.Count == 0 ? 0 : Programs.Max(p => p.Slot);

    /// <summary>取某槽位某角色的程序：该槽位配了就用视图路径，没配就退回公共路径。</summary>
    /// <param name="role">角色。</param>
    /// <param name="slot">槽位（0 = 公共）。</param>
    /// <returns>程序。</returns>
    public ManagedProgram ForSlot(ProgramRole role, int slot) =>
        Programs.FirstOrDefault(p => p.Role == role && p.Slot == slot && slot > 0) ?? Single(role);
}
