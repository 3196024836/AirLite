using System.Text.Json.Nodes;

namespace AirLite.Gui;

/// <summary>节点筛选和延迟文字（纯逻辑，不碰界面，单测直接链接这个文件）：账号只能选合格的固定节点，策略组一律不算。</summary>
internal static class NodeFilter
{
    /// <summary>策略组和内置出口的类型名（Guard 的 NodeKinds 同一份清单；Guard 本来就不列出它们，这里再挡一道）。</summary>
    private static readonly HashSet<string> PolicyTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "select", "selector", "url-test", "urltest", "fallback", "load-balance", "loadbalance", "relay",
        "direct", "reject", "reject-drop", "pass", "dns", "compatible",
    }; // 策略组类型

    /// <summary>策略组常用名（去掉符号和空格后整名相同才算）。</summary>
    private static readonly HashSet<string> PolicyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "自动选择", "负载均衡", "故障转移", "手动选择", "节点选择", "自动切换", "延迟最低", "urltest", "fallback", "loadbalance", "select", "direct", "reject",
    }; // 策略组名字

    /// <summary>是不是策略组（不能当固定出口）。</summary>
    /// <param name="node">lines.list 里的节点。</param>
    /// <returns>是策略组返回 true。</returns>
    public static bool IsPolicy(JsonObject node)
    {
        string type = node.S("type").Trim(); // 类型
        string name = new(node.S("name").Where(char.IsLetterOrDigit).ToArray()); // 去掉符号后的名字
        return type.Length == 0 || PolicyTypes.Contains(type) || PolicyNames.Contains(name);
    }

    /// <summary>检测状态：pending / running / passed / failed；没有 check 字段按 pending。</summary>
    /// <param name="node">节点。</param>
    /// <returns>状态文字。</returns>
    public static string State(JsonObject node) => node.O("check") is { } check && check.S("state").Length > 0 ? check.S("state") : "pending";

    /// <summary>是不是合格节点（完整检测通过）。</summary>
    /// <param name="node">节点。</param>
    /// <returns>合格返回 true。</returns>
    public static bool IsQualified(JsonObject node) => State(node) == "passed";

    /// <summary>可选的节点：固定节点（非策略组）且合格。</summary>
    /// <param name="node">节点。</param>
    /// <returns>可选返回 true。</returns>
    public static bool IsChoosable(JsonObject node) => !IsPolicy(node) && IsQualified(node);

    /// <summary>账号能选的节点列表。</summary>
    /// <param name="nodes">全部节点。</param>
    /// <returns>可选节点，保持原顺序。</returns>
    public static List<JsonObject> Choosable(IEnumerable<JsonObject> nodes) => nodes.Where(IsChoosable).ToList();

    /// <summary>还没拿到延迟结果时显示的字。</summary>
    public const string LatencyPending = "测延迟…";

    /// <summary>节点的一行说明：类型 · UDP · 分数 · 延迟（每个可选节点都带延迟）。</summary>
    /// <param name="node">lines.list 里的节点。</param>
    /// <param name="latency">节点 id → 延迟文字；没有这个节点就写“测延迟…”。</param>
    /// <returns>说明文字。</returns>
    public static string Detail(JsonObject node, IReadOnlyDictionary<string, string> latency)
    {
        List<string> parts = [node.S("type")]; // 各段
        if (node.B("udp"))
        {
            parts.Add("UDP");
        }

        if (node.O("check")?.S("score") is { Length: > 0 } score)
        {
            parts.Add($"{score} 分");
        }

        parts.Add(latency.TryGetValue(node.S("id"), out string? text) ? text : LatencyPending);
        return string.Join(" · ", parts);
    }

    /// <summary>选节点时的候选（开始使用页卡片、账号详情下拉共用）：只列合格的固定节点，每项带分数和延迟。</summary>
    /// <param name="nodes">全部节点（lines.list 的 nodes）。</param>
    /// <param name="latency">节点 id → 延迟文字。</param>
    /// <returns>候选（id、名字、说明），顺序和 lines.list 一致。</returns>
    public static List<(string Id, string Name, string Detail)> Choices(IEnumerable<JsonObject> nodes, IReadOnlyDictionary<string, string> latency) =>
        Choosable(nodes).Select(n => (n.S("id"), n.S("name"), Detail(n, latency))).ToList();

    /// <summary>节点详情里检测结论那一行：合格时是“结论”、用通过色；只有没过才叫“原因”、用红色。</summary>
    /// <param name="state">节点状态（passed / failed / running / pending）。</param>
    /// <param name="reason">Guard 给的说明。</param>
    /// <returns>显示文字，和档位 ok / bad / none。</returns>
    public static (string Text, string Level) Verdict(string state, string reason) => state switch
    {
        "passed" => ("结论：" + reason, "ok"),
        "failed" => ("原因：" + reason, "bad"),
        _ => ("说明：" + reason, "none"),
    };

    /// <summary>延迟结果的显示文字和颜色档。</summary>
    /// <param name="ok">连通检测结果：true 通、false 不通、null 没测或不适用。</param>
    /// <param name="ms">延迟毫秒。</param>
    /// <param name="detail">Guard 给的说明。</param>
    /// <returns>文字，和档位 ok / warn / bad / none。</returns>
    public static (string Text, string Level) Latency(bool? ok, double ms, string detail)
    {
        if (ok is null)
        {
            return (detail.Contains("UDP", StringComparison.OrdinalIgnoreCase) ? "UDP 不测" : "未检测", "none");
        }

        if (ok == true)
        {
            return (ms < 0.5 ? "<1 ms" : $"{ms:0} ms", ms < 150 ? "ok" : "warn"); // 不到 1 毫秒（本机、局域网）写“<1 ms”，不写像没连上的“0 ms”
        }

        bool timeout = detail.Contains("秒内") || detail.Contains("超时") || detail.Contains("timed out", StringComparison.OrdinalIgnoreCase); // 是超时
        return (timeout ? "超时" : "不通", "bad");
    }
}
