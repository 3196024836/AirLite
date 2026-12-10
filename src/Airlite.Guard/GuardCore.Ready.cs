// GuardCore.Ready.cs — 反代就绪裁决：首页五步和 relay.set 放行用同一份结论。

using System.Text.Json.Nodes;

namespace Airlite.Guard;

/// <summary>
/// 反代就绪裁决（Guard 唯一裁决，界面只显示）：首页的“能不能开反代”和 relay.set 的放行用同一份结论。
/// 五步全过才算就绪：①本机环境闸门通过 ②导入了订阅、有节点 ③至少一个账号在它的节点上过了 Claude 检测
/// ④至少一个账号登录了 Claude ⑤开了反代的账号线路条件齐全（选了节点、确认了出口、过了 Claude 检测、没有待确认的安全事件）。
/// 开浏览器只看①（加进入时的五步检测），不看这里：否则“要先登录才能开浏览器、要先开浏览器才能登录”会死锁。
/// </summary>
internal sealed partial class GuardCore
{
    /// <summary>算反代就绪结论（每步 ok/detail/fix，外加每个账号的问题清单和合格节点）。</summary>
    /// <returns>{ ready, steps[], accounts[], qualifiedNodes[] }。</returns>
    public JsonObject Readiness()
    {
        JsonObject relay = Relay.Status(); // 反代状态（账号绑定）
        JsonArray nodes = Lines.List()["nodes"]!.AsArray(); // 节点
        HashSet<string> nodeIds = nodes.Select(n => n!["id"]!.GetValue<string>()).ToHashSet(); // 节点 id
        List<JsonObject> spaces = Workspaces.List().Select(w => w!.AsObject())
            .Where(w => w["status"]?.GetValue<string>() != "discarded").ToList(); // 没放弃的工作区
        Dictionary<string, List<string>> loginsOf = []; // 工作区 → 绑定的 Claude 账号名
        foreach (JsonNode? account in relay["accounts"]!.AsArray())
        {
            string workspace = account!["workspace"]!.GetValue<string>(); // 绑定的工作区
            (loginsOf.TryGetValue(workspace, out List<string>? names) ? names : loginsOf[workspace] = []).Add(account["email"]?.GetValue<string>() ?? account["name"]!.GetValue<string>());
        }

        bool envPassed; // 环境闸门
        string envDetail; // 环境说明
        Dictionary<string, JsonObject> stops; // 待确认的停止记录
        Dictionary<string, string> lineStates; // 只开线路会话的状态
        HashSet<string> probing; // 正在做 Claude 检测的账号（首页重新检测、或浏览器进入时的现场检测）
        lock (sync)
        {
            envPassed = env.Passed;
            envDetail = env.State switch
            {
                "pass" => "本机网络、防护规则、程序文件都通过",
                "checking" => "正在检测本机环境…",
                _ => env.Reason ?? "本机环境没通过",
            };
            stops = lastStops.Where(kv => kv.Value["needsAck"]?.GetValue<bool>() == true).ToDictionary(kv => kv.Key, kv => kv.Value);
            lineStates = sessions.Values.Where(s => s.LineOnly && !s.Probe).ToDictionary(s => s.Id, s => s.State.ToString());
            probing = sessions.Values.Where(s => s.Probe || s.State == GuardState.Checking).Select(s => s.Id).ToHashSet();
        }

        JsonArray accounts = []; // 每个账号的就绪情况
        List<string> passedNames = []; // 过了 Claude 检测的账号
        List<string> participants = []; // 开了反代的已登录账号
        List<string> lineProblems = []; // 线路问题
        HashSet<string> qualified = []; // 合格节点（有账号在它上面过了 Claude 检测）
        JsonObject? latest = null; // 最近一次 Claude 检测（首页逐项显示）
        string? latestName = null; // 它是哪个账号的
        foreach (JsonObject space in spaces)
        {
            string id = space["id"]!.GetValue<string>(); // 工作区 id
            string name = space["name"]?.GetValue<string>() ?? id; // 名字
            string? nodeId = space["nodeId"]?.GetValue<string>() is { Length: > 0 } n && nodeIds.Contains(n) ? n : null; // 还在的节点
            bool exitBound = space["expectedExit"] is JsonObject; // 确认过出口
            bool claudePassed = nodeId is not null && space["claudePassed"] is JsonObject; // 在现在的节点上过了 Claude 检测
            bool loggedIn = loginsOf.ContainsKey(id); // 登录了 Claude
            bool relayOn = space["relay"]?["enabled"]?.GetValue<bool>() == true; // 账号自己开了反代
            if (claudePassed)
            {
                qualified.Add(nodeId!);
                passedNames.Add(name);
            }

            if (space["claudeLast"] is JsonObject last
                && string.CompareOrdinal(last["at"]?.GetValue<string>(), latest?["at"]?.GetValue<string>()) > 0)
            {
                latest = last;
                latestName = name;
            }

            List<string> problems = []; // 这个账号的问题（卡片上的红色感叹号）
            if (nodeId is null)
            {
                problems.Add("没选节点");
            }
            else if (!exitBound)
            {
                problems.Add("没确认出口");
            }
            else if (!claudePassed)
            {
                problems.Add("没过 Claude 检测");
            }

            if (!loggedIn)
            {
                problems.Add("没登录 Claude");
            }

            if (stops.GetValueOrDefault(id) is { } stop)
            {
                problems.Add($"有待确认的安全事件：{stop["reason"]?.GetValue<string>()}");
            }

            if (loggedIn && relayOn)
            {
                participants.Add(name);
                if (problems.Count > 0)
                {
                    lineProblems.Add($"{name}：{string.Join("、", problems)}");
                }
            }

            accounts.Add(new JsonObject
            {
                ["id"] = id,
                ["name"] = name,
                ["nodeOk"] = nodeId is not null,
                ["exitBound"] = exitBound,
                ["claudePassed"] = claudePassed,
                ["claudeAt"] = claudePassed ? space["claudePassed"]?["at"]?.DeepClone() : null,
                ["loggedIn"] = loggedIn,
                ["logins"] = new JsonArray((loginsOf.GetValueOrDefault(id) ?? []).Select(x => (JsonNode)x).ToArray()),
                ["relayOn"] = relayOn,
                ["line"] = lineStates.GetValueOrDefault(id),
                ["claudeChecking"] = probing.Contains(id),
                ["claudeLast"] = space["claudeLast"]?.DeepClone(),
                ["problems"] = new JsonArray(problems.Select(p => (JsonNode)p).ToArray()),
            });
        }

        JsonArray steps = []; // 五步
        void Step(string key, string title, bool ok, string detail, string? fix) =>
            steps.Add(new JsonObject { ["key"] = key, ["name"] = title, ["ok"] = ok, ["detail"] = detail, ["fix"] = ok ? null : fix });

        Step("env", "本机环境", envPassed, envDetail, "看下面没过的那一项，按提示处理；修好后会自动重新检测");
        int sources = Lines.List()["sources"]!.AsArray().Count; // 订阅来源数
        Step("subscription", "订阅节点", nodes.Count > 0,
            nodes.Count > 0 ? $"{sources} 个订阅，{nodes.Count} 个节点，{qualified.Count} 个已合格" : "还没导入订阅，没有可用节点",
            "去「订阅」页粘贴 Clash 订阅链接导入");
        Step("claude", "Claude 检测", passedNames.Count > 0,
            passedNames.Count > 0 ? $"{string.Join("、", passedNames)}在所选节点上通过了 Claude 检测" : "还没有账号通过 Claude 检测",
            "点「重新检测」：首页直接做，走每个账号自己的订阅线路，不开浏览器窗口");
        JsonObject claudeStep = steps[^1]!.AsObject(); // 附上最近一次检测的各项读数（首页逐项展开）
        claudeStep["checking"] = probing.Count;
        claudeStep["pending"] = ClaudeCheck.Pending(); // 还没检测过时照样逐项列出
        claudeStep["last"] = latest is null ? null : new JsonObject
        {
            ["account"] = latestName,
            ["at"] = latest["at"]?.DeepClone(),
            ["ip"] = latest["ip"]?.DeepClone(),
            ["passed"] = latest["passed"]?.DeepClone(),
            ["summary"] = latest["summary"]?.DeepClone(),
            ["items"] = latest["items"]?.DeepClone() ?? new JsonArray(),
        };
        int logins = loginsOf.Keys.Count(k => spaces.Any(s => s["id"]!.GetValue<string>() == k)); // 登录了的账号数
        Step("login", "账号登录", logins > 0, logins > 0 ? $"{logins} 个账号登录了 Claude" : "还没有账号登录 Claude", "去账号详情点「登录」");
        bool linesOk = participants.Count > 0 && lineProblems.Count == 0; // 线路条件
        Step("lines", "账号线路", linesOk,
            participants.Count == 0 ? "还没有账号开反代" : lineProblems.Count > 0 ? string.Join("；", lineProblems) : $"{participants.Count} 个账号的线路条件齐全",
            participants.Count == 0 ? "去账号详情点「开反代」" : "按账号详情里的提示补齐");
        if (!Relay.Configured)
        {
            Step("program", "反代程序", false, Relay.MissingReason,
                wfpEnabled ? "用最新的 AirLite 安装包重新安装（会装上反代程序）" : "给开发策略加上 Cpa 程序，或改用安装包装的正式版");
        }

        return new JsonObject
        {
            ["ready"] = steps.All(s => s!["ok"]!.GetValue<bool>()),
            ["steps"] = steps,
            ["accounts"] = accounts,
            ["qualifiedNodes"] = new JsonArray(qualified.Select(q => (JsonNode)q).ToArray()),
        };
    }

    /// <summary>开反代前的裁决：环境没过沿用环境闸门的说法；其余哪一步没过就说哪一步。</summary>
    public void RequireRelayReady()
    {
        RequireEnvironment();
        JsonObject ready = Readiness(); // 就绪结论
        if (ready["ready"]!.GetValue<bool>())
        {
            return;
        }

        JsonNode first = ready["steps"]!.AsArray().First(s => !s!["ok"]!.GetValue<bool>())!; // 第一个没过的
        throw new InvalidOperationException($"还不能开反代：{first["name"]}——{first["detail"]}（{first["fix"]}）");
    }
}
