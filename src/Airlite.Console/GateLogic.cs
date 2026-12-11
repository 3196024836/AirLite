using System.Text.Json.Nodes;

namespace AirLite.Gui;

/// <summary>闸门卡的状态（工作台视口里显示什么）。</summary>
internal enum Gate
{
    /// <summary>还没有工作区。</summary>
    Empty,

    /// <summary>已锁定：门关，内外网隔开，可以进入。</summary>
    Locked,

    /// <summary>检测中：五步依次点亮。</summary>
    Checking,

    /// <summary>Claude 检测中：第 5 步展开成格子。</summary>
    Claude,

    /// <summary>首次出口确认。</summary>
    Bind,

    /// <summary>已放行：门开，露出浏览器。</summary>
    Open,

    /// <summary>只开着专属线路给反代用（没开浏览器）。</summary>
    Line,

    /// <summary>没过：失败卡 + 重新检测。</summary>
    Fail,

    /// <summary>已熔断：砸门红闪，切断清单，要确认。</summary>
    Fused,
}

/// <summary>托盘图标的四种颜色（所有工作区合起来看）。</summary>
internal enum TrayState
{
    /// <summary>都锁着或没有工作区：灰。</summary>
    Idle,

    /// <summary>有工作区已放行、没有要留意的：绿。</summary>
    Ok,

    /// <summary>有工作区在检测或等确认出口：黄。</summary>
    Warn,

    /// <summary>有工作区没过或被熔断：红。</summary>
    Bad,
}

/// <summary>由快照决定闸门状态（纯函数，不碰界面，单元测试直接测）。</summary>
internal static class GateLogic
{
    /// <summary>算选中工作区的闸门状态。</summary>
    /// <param name="status">Guard status 的 data。</param>
    /// <param name="id">工作区 id。</param>
    /// <param name="hasConfig">有没有这个工作区的配置。</param>
    /// <returns>闸门状态。</returns>
    public static Gate Decide(JsonObject? status, string id, bool hasConfig)
    {
        if (!hasConfig || id.Length == 0)
        {
            return Gate.Empty;
        }

        JsonObject? session = status.Arr("workspaces").FirstOrDefault(s => s.S("id") == id); // 会话
        if (session is null)
        {
            return status.O("lastStops").O(id)?.B("needsAck") == true ? Gate.Fused : Gate.Locked;
        }

        if (session.O("pendingBind") is not null)
        {
            return Gate.Bind;
        }

        return session.S("state") switch
        {
            "Verifying" => Gate.Checking,
            "Checking" => Gate.Claude,
            "Open" when session.I("browserPid") > 0 => Gate.Open,
            "Open" => session.B("lineOnly") ? Gate.Line : Gate.Checking, // 只开线路 = 反代在用；否则是浏览器还没起来，仍算检测中
            "Locked" => Gate.Fail,
            _ => Gate.Locked,
        };
    }

    /// <summary>上次断开的时间戳（lastStops[id].at）；没有为空串。熔断判定靠它变没变。</summary>
    /// <param name="status">Guard status 的 data。</param>
    /// <param name="id">工作区 id。</param>
    /// <returns>ISO 时间文本。</returns>
    public static string StopAt(JsonObject? status, string id) => status.O("lastStops").O(id).S("at");

    /// <summary>状态文字（账号卡的状态胶囊用）。</summary>
    /// <param name="gate">闸门状态。</param>
    /// <returns>文字。</returns>
    public static string TextOf(Gate gate) => gate switch
    {
        Gate.Empty => "没有账号",
        Gate.Locked => "浏览器没开",
        Gate.Checking => "检测中",
        Gate.Claude => "Claude 检测中",
        Gate.Bind => "确认出口",
        Gate.Open => "浏览器已放行",
        Gate.Line => "反代线路在用",
        Gate.Fail => "要你处理",
        _ => "已熔断",
    };

    /// <summary>托盘颜色：取所有工作区里最要紧的那个（红 &gt; 黄 &gt; 绿 &gt; 灰）。</summary>
    /// <param name="gates">每个工作区的闸门状态。</param>
    /// <returns>托盘状态。</returns>
    public static TrayState TrayOf(IEnumerable<Gate> gates)
    {
        TrayState worst = TrayState.Idle; // 目前最要紧的
        foreach (Gate gate in gates)
        {
            TrayState one = gate switch // 这个工作区的颜色
            {
                Gate.Fail or Gate.Fused => TrayState.Bad,
                Gate.Checking or Gate.Claude or Gate.Bind => TrayState.Warn,
                Gate.Open or Gate.Line => TrayState.Ok,
                _ => TrayState.Idle,
            };
            worst = one > worst ? one : worst;
        }

        return worst;
    }
}

/// <summary>首页结论（整台机器能不能开反代）：六种，Guard 的就绪裁决说了算，界面只翻译。</summary>
internal enum Health
{
    /// <summary>还没连上 Guard。</summary>
    Connecting,

    /// <summary>本机环境检测中。</summary>
    Checking,

    /// <summary>本机环境没过，已锁死。</summary>
    Locked,

    /// <summary>环境过了，但就绪五步还有没过的。</summary>
    NotReady,

    /// <summary>全部就绪，反代没开。</summary>
    Ready,

    /// <summary>全部就绪，反代已开。</summary>
    Running,
}

/// <summary>首页结论的纯逻辑（单元测试直接测）。</summary>
internal static class HealthLogic
{
    /// <summary>算首页结论。</summary>
    /// <param name="status">Guard status 的 data。</param>
    /// <param name="relay">relay.status 的 data（含 ready）。</param>
    /// <param name="connected">连着 Guard。</param>
    /// <returns>结论。</returns>
    public static Health Of(JsonObject? status, JsonObject? relay, bool connected)
    {
        if (!connected || status is null)
        {
            return Health.Connecting;
        }

        string env = status.O("env").S("state"); // 环境闸门
        if (env == "fail")
        {
            return Health.Locked;
        }

        if (env != "pass")
        {
            return Health.Checking;
        }

        if (relay.O("ready")?.B("ready") != true)
        {
            return Health.NotReady;
        }

        return relay.B("enabled") ? Health.Running : Health.Ready;
    }

    /// <summary>没过的步数。</summary>
    /// <param name="relay">relay.status 的 data。</param>
    /// <returns>步数。</returns>
    public static int Missing(JsonObject? relay) => relay.O("ready").Arr("steps").Count(s => !s.B("ok"));

    /// <summary>一句结论（首页大标题、顶栏胶囊、托盘提示共用）。措辞对齐 ReadyLogic（本机防护 / 反代 / 还在准备）；只有本机防护通过时才出现“已通过”，没就绪绝不说“正常”“能用”。</summary>
    /// <param name="health">结论。</param>
    /// <param name="missing">没过的步数。</param>
    /// <returns>文字。</returns>
    public static string Headline(Health health, int missing) => health switch
    {
        Health.Connecting => "正在连接 Guard",
        Health.Checking => "正在检测环境",
        Health.Locked => "本机防护没通过 · 反代已锁住",
        Health.NotReady => missing > 0 ? $"还在准备 · 差 {missing} 步" : "还在准备",
        Health.Ready => "本机防护已通过 · 反代能开",
        _ => "本机防护已通过 · 反代已开",
    };

    /// <summary>就绪（可以开反代或已开）。</summary>
    /// <param name="health">结论。</param>
    /// <returns>就绪返回 true。</returns>
    public static bool IsReady(Health health) => health is Health.Ready or Health.Running;

    /// <summary>总开关能不能点：开着时永远能关；关着时只有就绪才能开。忙或没连上 Guard 都不能点。</summary>
    /// <param name="health">结论。</param>
    /// <param name="on">反代开着。</param>
    /// <param name="busy">正在执行别的操作。</param>
    /// <param name="hasRelay">拿到了 relay.status。</param>
    /// <returns>能点返回 true。</returns>
    public static bool CanToggle(Health health, bool on, bool busy, bool hasRelay) => !busy && hasRelay && (on || IsReady(health));

    /// <summary>托盘颜色：锁死红；检测中、没准备好黄；就绪后看各账号闸门（至少绿）。</summary>
    /// <param name="health">结论。</param>
    /// <param name="gates">各账号闸门。</param>
    /// <returns>托盘状态。</returns>
    public static TrayState Tray(Health health, IEnumerable<Gate> gates) => health switch
    {
        Health.Connecting => TrayState.Idle,
        Health.Locked => TrayState.Bad,
        Health.Checking or Health.NotReady => GateLogic.TrayOf(gates) == TrayState.Bad ? TrayState.Bad : TrayState.Warn,
        _ => GateLogic.TrayOf(gates) is TrayState.Bad or TrayState.Warn ? GateLogic.TrayOf(gates) : TrayState.Ok,
    };
}

/// <summary>
/// 进入页的放行开关：浏览器画面只在“已放行 + 进入页在眼前 + 这次放行以来用户点过「进入浏览器」”时显示。
/// 状态一离开已放行、或换了账号，立刻作废那次点击（要重新检测、重新点）。纯逻辑，单元测试直接测。
/// </summary>
internal sealed class EnterGate
{
    private string id = ""; // 当前账号（工作区 id）
    private bool revealed; // 这次放行里点过进入

    /// <summary>这次放行里是否点过进入。</summary>
    public bool Revealed => revealed;

    /// <summary>应用一次新状态，返回浏览器画面该不该显示。</summary>
    /// <param name="newId">当前账号。</param>
    /// <param name="gate">闸门状态。</param>
    /// <param name="shown">进入页在眼前。</param>
    /// <returns>该显示浏览器画面。</returns>
    public bool Update(string newId, Gate gate, bool shown)
    {
        if (newId != id || gate != Gate.Open)
        {
            revealed = false;
        }

        id = newId;
        return revealed && gate == Gate.Open && shown;
    }

    /// <summary>用户点「进入浏览器」：只有当前账号已放行时才算数。</summary>
    /// <param name="currentId">当前账号。</param>
    /// <param name="gate">闸门状态。</param>
    /// <returns>点击是否生效。</returns>
    public bool Reveal(string currentId, Gate gate)
    {
        if (currentId == id && gate == Gate.Open)
        {
            revealed = true;
        }

        return revealed;
    }
}
