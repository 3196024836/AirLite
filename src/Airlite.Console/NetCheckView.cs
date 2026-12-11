using System.Text.Json.Nodes;

namespace AirLite.Gui;

/// <summary>
/// 账号「网络检测」该显示什么（纯逻辑，单元测试直接测）：检测中读会话的实时步骤和七项；测完读工作区记下的 claudeLast。
/// 不变量：步骤 5 行、七项 7 行，顺序固定；已出结果数 = 状态是 ok / fail / undetermined 的行数，落在 0..12；通过时一定是 12。
/// </summary>
internal sealed class NetCheckView
{
    /// <summary>行状态：检测已结束、这一行没测到（前面一步没过）。</summary>
    public const string Skip = "skip";

    /// <summary>从没检测过。</summary>
    public const string None = "none";

    /// <summary>正在检测。</summary>
    public const string Running = "running";

    /// <summary>通过。</summary>
    public const string Passed = "passed";

    /// <summary>没过。</summary>
    public const string Failed = "failed";

    /// <summary>页面没读出结果，无法判定。</summary>
    public const string Undetermined = "undetermined";

    /// <summary>基础检测五步：id、名字（顺序即检测顺序）。</summary>
    public static readonly (string Id, string Title)[] BaseSteps =
    [
        ("rules", "隔离规则"), ("nic", "物理网卡"), ("line", "专属线路"), ("exit", "出口核对"), ("claude", "Claude 环境检测"),
    ];

    /// <summary>Claude 环境检测七项：id、名字（和 Guard 的 ClaudeCheck 模板同序；要求由 Guard 随结果给）。</summary>
    public static readonly (string Id, string Title)[] ClaudeItems =
    [
        ("ip", "检测站看到的 IP"), ("score", "纯净度"), ("region", "地区"), ("dns", "DNS 泄露"),
        ("webrtc", "WebRTC 泄露"), ("claude", "claude.ai 可达"), ("timezone", "时区一致"),
    ];

    /// <summary>Claude 检测各项没过时的一句修法。</summary>
    public static readonly Dictionary<string, string> Fixes = new()
    {
        ["ip"] = "检测站看到的 IP 不是这个账号的出口，说明有流量没走专属线路",
        ["score"] = "IP 纯净度不够，换更干净的节点（原生/住宅 IP）",
        ["region"] = "出口地区 Claude 不支持，换支持地区的节点",
        ["dns"] = "DNS 没走专属线路，换节点或到「检测与修复」修复规则",
        ["webrtc"] = "WebRTC 暴露了别的地址",
        ["claude"] = "Claude 拒绝这个 IP，换节点",
        ["timezone"] = "隔离浏览器的时区会自动对齐出口所在地；还不一致说明出口位置读不准，重新检测或换节点",
    };

    /// <summary>总状态（None / Running / Passed / Failed / Undetermined）。</summary>
    public string Status { get; private init; } = None;

    /// <summary>五步：状态（ok / running / fail / undetermined / wait）和说明。</summary>
    public (string State, string Note)[] Steps { get; private init; } = [];

    /// <summary>七项：状态和说明（实测 · 要求，没过加修法）。</summary>
    public (string State, string Note)[] Items { get; private init; } = [];

    /// <summary>结论（一句人话；没有为空）。</summary>
    public string Summary { get; private init; } = "";

    /// <summary>已出结果的行数（0..12）。</summary>
    public int Settled => Steps.Concat(Items).Count(r => r.State is "ok" or "fail" or "undetermined"); // 没测到的不算

    /// <summary>算出要显示的内容。</summary>
    /// <param name="ready">Guard 的就绪裁决（claudeChecking、claudeLast）；没有为 null。</param>
    /// <param name="session">会话（检测会话或浏览器）；没有为 null。</param>
    /// <returns>显示内容。</returns>
    public static NetCheckView Of(JsonObject? ready, JsonObject? session)
    {
        JsonObject? last = ready.O("claudeLast"); // 上次结果
        string live = session.S("state"); // 会话状态
        bool running = ready.B("claudeChecking") || live is "Verifying" or "Checking"; // 正在测
        bool fromSession = session is not null && (running || live is "Open" or "Locked"); // 读会话现场
        string status = running ? Running
            : fromSession && live == "Open" ? Passed
            : fromSession && live == "Locked" ? Failed
            : last is null ? None
            : last["passed"] is JsonValue v && v.TryGetValue(out bool ok) ? ok ? Passed : Failed
            : Undetermined; // 总状态
        List<JsonObject> stepSource = fromSession ? session.Arr("steps") : running ? [] : last.Arr("steps"); // 步骤来源（刚开测还没会话时全部等待）
        List<JsonObject> itemSource = fromSession ? session.Arr("claudeItems") : running ? [] : last.Arr("items"); // 七项来源
        (string, string)[] steps = BaseSteps.Select(s =>
        {
            JsonObject? step = stepSource.FirstOrDefault(x => x.S("id") == s.Id); // 这一步
            string state = Norm(step.S("state")); // 状态
            string note = step.S("detail"); // 说明
            if (!fromSession && s.Id == "claude" && status is Passed or Failed or Undetermined && state is "running" or "wait")
            {
                state = status switch { Passed => "ok", Failed => "fail", _ => "undetermined" }; // 0.6 以前的记录：Guard 记结果时这一步还没收尾，以结论为准
                note = ""; // 记下的是「正在打开检测页」，已经过时
            }

            return (state, note);
        }).ToArray();
        if (status == Passed)
        {
            steps = steps.Select(s => ("ok", s.Item2)).ToArray(); // 通过 = 五步都过（旧记录没存步骤时也画全绿）
        }

        (string, string)[] items = ClaudeItems.Select(c =>
        {
            JsonObject? item = itemSource.FirstOrDefault(x => x.S("id") == c.Id); // 这一项
            string state = Norm(item.S("state") switch { "unknown" => "undetermined", "pending" => "wait", string s => s }); // 状态
            string note = Measure(item.S("evidence"), item.S("need")); // 实测 · 要求
            string fix = state == "fail" ? Fixes.GetValueOrDefault(c.Id, "") : state == "undetermined" ? "页面没读出这一项，按无法判定处理" : ""; // 修法
            return (state, fix.Length > 0 ? (note.Length > 0 ? note + "\n" : "") + fix : note);
        }).ToArray();
        if (status == Failed)
        {
            steps = Skipped(steps);
            items = Skipped(items);
        }

        string summary = running ? "" : fromSession ? session.S("reason") : last.S("summary"); // 结论
        if (status == Running)
        {
            int at = Array.FindIndex(steps, s => s.Item1 == "running"); // 正在做的步骤
            summary = at >= 0 ? $"正在做第 {at + 1} 步：{BaseSteps[at].Title}" : "正在起线路…";
        }

        return new NetCheckView { Status = status, Steps = steps, Items = items, Summary = summary };
    }

    /// <summary>检测项的说明：实测和要求放在一起（没过一眼看出差在哪）。</summary>
    /// <param name="evidence">实测。</param>
    /// <param name="need">要求。</param>
    /// <returns>一行说明。</returns>
    public static string Measure(string evidence, string need) =>
        need.Length == 0 || evidence.Contains("要求") ? evidence : evidence.Length == 0 ? "要求 " + need : $"实测 {evidence}　·　要求 {need}";

    /// <summary>检测已经结束（没过）时，还在「等待」的行改成「没测到」：前面一步没过就不往下测了，这些行不会再有结果。</summary>
    /// <param name="rows">行（状态、说明）。</param>
    /// <returns>改好的行。</returns>
    public static (string State, string Note)[] Skipped((string State, string Note)[] rows) =>
        rows.Select(r => r.State == "wait" ? (Skip, "前面一步没过，这一项没测") : r).ToArray();

    /// <summary>状态归一：ok / running / fail / undetermined，其余算 wait。</summary>
    /// <param name="state">原状态。</param>
    /// <returns>归一后的状态。</returns>
    public static string Norm(string state) => state is "ok" or "running" or "fail" or "undetermined" ? state : "wait";
}
