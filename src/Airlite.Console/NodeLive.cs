using System.Text.Json.Nodes;

namespace AirLite.Gui;

/// <summary>
/// 订阅页「完整检测」每个节点该显示什么（纯逻辑，单元测试直接测）：排队 / 检测中（第几步）/ 通过 / 没过（具体原因）/ 待检测；
/// 展开后五步 + Claude 七项，每项写实测和要求。数据来自 lines.list 的 check 记录和 lines.checkStatus 的 queued / active / live。
/// 不变量：没过一定有原因；通过时五步全绿；五步 5 行、七项 7 行。
/// </summary>
internal static class NodeLive
{
    /// <summary>排队中。</summary>
    public const string Queued = "queued";

    /// <summary>正在测。</summary>
    public const string Running = "running";

    /// <summary>通过。</summary>
    public const string Passed = "passed";

    /// <summary>没过。</summary>
    public const string Failed = "failed";

    /// <summary>还没测（或上次没测完）。</summary>
    public const string Pending = "pending";

    /// <summary>一个节点的显示内容。</summary>
    /// <param name="Phase">阶段（Queued / Running / Passed / Failed / Pending）。</param>
    /// <param name="Word">右侧状态字（“检测中 · 第 3/5 步”“通过 · 82 分”“没过”）。</param>
    /// <param name="Note">一句原因（没过时必有；其余可空）。</param>
    /// <param name="Steps">五步：状态和说明。</param>
    /// <param name="Items">七项：状态和说明（实测 · 要求，没过加修法）。</param>
    public sealed record Row(string Phase, string Word, string Note, (string State, string Note)[] Steps, (string State, string Note)[] Items);

    /// <summary>检测总进度。</summary>
    /// <param name="Running">正在检测。</param>
    /// <param name="Done">这一轮测完的个数。</param>
    /// <param name="Total">这一轮要测的个数。</param>
    /// <param name="Passed">合格个数（全部节点里）。</param>
    /// <param name="Failed">没过个数（全部节点里）。</param>
    /// <param name="Queued">排队个数。</param>
    /// <param name="Active">正在测的个数。</param>
    /// <param name="Untested">还没测的个数（全部节点里，不含排队和正在测）。</param>
    public sealed record Progress(bool Running, int Done, int Total, int Passed, int Failed, int Queued, int Active, int Untested);

    /// <summary>算一个节点的显示内容。</summary>
    /// <param name="node">lines.list 的节点（带 check）。</param>
    /// <param name="status">lines.checkStatus 的结果（没拿到为 null）。</param>
    /// <returns>显示内容。</returns>
    public static Row Of(JsonObject node, JsonNode? status)
    {
        string id = node.S("id"); // 节点 id
        JsonObject? check = node.O("check"); // 上次结论
        string state = NodeFilter.State(node); // passed / failed / running / pending
        bool active = status.Texts("active").Contains(id); // 正在测
        bool queued = !active && status.Texts("queued").Contains(id); // 排队
        string phase = active ? Running : queued ? Queued : state is Passed or Failed ? state : Pending; // 阶段
        JsonObject? live = status.O("live").O(id); // 正在测的进度
        List<JsonObject> stepSource = phase == Running ? live.Arr("steps") : phase == Queued ? [] : check.Arr("steps"); // 步骤来源
        (string State, string Note)[] steps = NetCheckView.BaseSteps.Select(s =>
        {
            JsonObject? step = stepSource.FirstOrDefault(x => x.S("id") == s.Id); // 这一步
            string st = NetCheckView.Norm(step.S("state")); // 状态
            if (phase == Passed || phase == Failed && st == "running")
            {
                st = phase == Passed ? "ok" : "fail"; // 记结论时还没收尾的那步，以结论为准
            }

            return (st, step.S("detail"));
        }).ToArray();
        List<JsonObject> itemSource = phase is Running or Queued ? [] : check.Arr("items"); // 七项来源
        (string State, string Note)[] items = NetCheckView.ClaudeItems.Select(c =>
        {
            JsonObject? item = itemSource.FirstOrDefault(x => x.S("id") == c.Id); // 这一项
            string st = NetCheckView.Norm(item.S("state") switch { "unknown" => "undetermined", "pending" => "wait", string s => s }); // 状态
            string note = NetCheckView.Measure(item.S("evidence"), item.S("need")); // 实测 · 要求
            string fix = st == "fail" ? NetCheckView.Fixes.GetValueOrDefault(c.Id, "") : st == "undetermined" ? "页面没读出这一项，按无法判定处理" : ""; // 修法
            return (st, fix.Length > 0 ? (note.Length > 0 ? note + "\n" : "") + fix : note);
        }).ToArray();

        if (phase == Failed)
        {
            steps = NetCheckView.Skipped(steps);
            items = NetCheckView.Skipped(items);
        }

        int attempt = live?["attempt"] is JsonValue a && a.TryGetValue(out int n) ? n : 1; // 第几次测
        int at = Array.FindIndex(steps, s => s.State == "running"); // 正在做的步
        int step = at >= 0 ? at + 1 : Math.Min(5, steps.Count(s => s.State == "ok") + 1); // 第几步
        string score = check.S("score"); // 分数
        string word = phase switch
        {
            Running => $"检测中 · 第 {step}/5 步" + (attempt > 1 ? $"（第 {attempt} 次）" : ""),
            Queued => "排队中",
            Passed => score.Length > 0 ? $"通过 · {score} 分" : "通过",
            Failed => "没过",
            _ => "待检测",
        };
        string note = phase switch
        {
            Running => NetCheckView.BaseSteps[step - 1].Title + (at >= 0 && steps[at].Note.Length > 0 ? "：" + steps[at].Note : ""),
            Failed => FailReason(check, steps, items),
            Queued => status.S("waiting") is { Length: > 0 } wait ? "还没开始：" + wait + "（空出来就自动接着测）" : "等前面的节点测完",
            Pending => state == "pending" && check.S("reason").Length > 0 ? check.S("reason") : "",
            _ => "",
        };
        return new Row(phase, word, note, steps, items);
    }

    /// <summary>没过的原因：先说第一个没过的检测项（名字 + 实测 · 要求），没有检测项就用 Guard 的结论。</summary>
    /// <param name="check">检测记录。</param>
    /// <param name="items">七项显示内容。</param>
    /// <returns>原因（不会为空）。</returns>
    private static string FailReason(JsonObject? check, (string State, string Note)[] steps, (string State, string Note)[] items)
    {
        int bad = Array.FindIndex(items, i => i.State == "fail"); // 第一个没过的项
        if (bad >= 0)
        {
            JsonObject? item = check.Arr("items").FirstOrDefault(x => x.S("id") == NetCheckView.ClaudeItems[bad].Id); // 原始项
            string measure = NetCheckView.Measure(item.S("evidence"), item.S("need")); // 实测 · 要求
            int more = items.Count(i => i.State == "fail") - 1; // 还有几项没过
            return NetCheckView.ClaudeItems[bad].Title + (measure.Length > 0 ? "：" + measure : "没过") + (more > 0 ? $"（另有 {more} 项没过）" : "");
        }

        int step = Array.FindIndex(steps, s => s.State == "fail"); // 七项之前就卡住的那步（如出口连不上）
        if (step >= 0 && NetCheckView.BaseSteps[step].Id != "claude" && steps[step].Note.Length > 0)
        {
            return NetCheckView.BaseSteps[step].Title + "：" + steps[step].Note;
        }

        string reason = check.S("reason"); // Guard 的结论
        return reason.Length > 0 ? reason : "检测没通过（Guard 没给原因）";
    }

    /// <summary>算总进度。</summary>
    /// <param name="nodes">全部节点（策略组不算）。</param>
    /// <param name="status">lines.checkStatus 的结果（没拿到为 null）。</param>
    /// <returns>总进度。</returns>
    public static Progress Sum(IReadOnlyList<JsonObject> nodes, JsonNode? status)
    {
        List<Row> rows = nodes.Select(n => Of(n, status)).ToList(); // 每个节点
        bool running = status.B("running"); // 正在检测
        int total = running ? status.I("total", 0) : 0; // 这一轮
        int done = running ? Math.Clamp(status.I("done", 0), 0, total) : 0; // 测完
        return new Progress(running, done, total,
            rows.Count(r => r.Phase == Passed), rows.Count(r => r.Phase == Failed),
            rows.Count(r => r.Phase == Queued), rows.Count(r => r.Phase == Running), rows.Count(r => r.Phase == Pending));
    }
}
