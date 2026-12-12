// GuardCore.Ready.cs — 首页裁决：本机防护（决定反代总开关能不能开）+ 订阅和各账号检测项（只提示）。

using System.Text.Json.Nodes;

namespace Airlite.Guard;

/// <summary>
/// 首页裁决（Guard 唯一裁决，界面只显示）。
/// 反代总开关只看本机防护：①本机环境闸门（Guard、防护规则、警报、网络、程序文件、保管库……阻断项）②反代程序装好了。
/// 没有账号通过也能开，只是暂时没有账号可用。订阅、各账号的 Claude 检测项只做提示：哪个账号哪一项没过、点了去账号页。
/// 每个账号能不能真正被反代用，看它自己的启用开关（GuardCore.Accounts.cs）。
/// </summary>
internal sealed partial class GuardCore
{
    /// <summary>算首页结论。</summary>
    /// <returns>{ ready, protection[], steps[], claudeItems[], accounts[], qualifiedNodes[], autoEnable }。</returns>
    public JsonObject Readiness()
    {
        JsonObject relay = Relay.Status(); // 反代状态（账号绑定）
        HashSet<string> bound = Relay.BoundWorkspaces(); // 绑了 Claude 授权的工作区（锁顺序 gate → sync：先取）
        JsonObject lines = Lines.List();
        JsonArray nodes = lines["nodes"]!.AsArray(); // 节点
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
        string envState; // 环境闸门状态
        string envDetail; // 环境说明
        JsonArray envList; // 最近一轮环境检测项
        Dictionary<string, JsonObject> stops; // 待确认的停止记录
        Dictionary<string, string> lockedAccounts; // 当前检测失败优先于上次通过记录
        Dictionary<string, string> lineStates; // 只开线路会话的状态
        HashSet<string> probing; // 正在做 Claude 检测的账号
        lock (sync)
        {
            envPassed = RelayAllowed;
            envState = env.State;
            envDetail = alertReason ?? (env.State switch
            {
                "pass" => "Guard、防护规则、本机网络、程序文件都通过",
                "checking" => "正在检测本机环境…",
                _ => env.Reason ?? "本机环境没通过",
            });
            envList = (JsonArray)envItems.DeepClone();
            stops = lastStops.Where(kv => kv.Value["needsAck"]?.GetValue<bool>() == true).ToDictionary(kv => kv.Key, kv => kv.Value);
            lineStates = sessions.Values.Where(s => s.LineOnly && !s.Probe).ToDictionary(s => s.Id, s => s.State.ToString());
            lockedAccounts = sessions.Values.Where(s => !s.NodeCheck && s.State == GuardState.Locked)
                .ToDictionary(s => s.Id, s => s.Reason ?? "账号线路已阻断");
            // 断线熔断会移除会话。下一次重连前仍应显示故障，不能退回历史通过。
            foreach (var (id, stop) in lastStops)
            {
                if (IsAccountProblem(stop["kind"]?.GetValue<string>()))
                    lockedAccounts.TryAdd(id, stop["reason"]?.GetValue<string>() ?? "账号线路已断开");
            }
            probing = sessions.Values.Where(s => !s.NodeCheck && s.State is GuardState.Verifying or GuardState.Checking)
                .Select(s => s.Id).ToHashSet();
        }

        // 本机防护：环境检测里的阻断项逐项列出（开发模式没开 WFP 的“防护规则”照实显示为未启用，不阻断），再加反代程序。
        JsonArray protection = []; // 本机防护各项
        foreach (JsonObject item in envList.OfType<JsonObject>().Where(i => i["blocking"]?.GetValue<bool>() == true || i["name"]?.GetValue<string>() is "Guard 服务" or "防护规则"))
        {
            bool blocking = item["blocking"]?.GetValue<bool>() == true; // 是否阻断
            protection.Add(new JsonObject
            {
                ["name"] = item["name"]?.DeepClone(),
                ["ok"] = item["ok"]?.DeepClone(),
                ["state"] = item["ok"]?.GetValue<bool>() == true ? "ok" : blocking ? "fail" : "off",
                ["detail"] = item["detail"]?.DeepClone(),
                ["fix"] = item["fix"]?.DeepClone(),
                ["blocking"] = blocking,
            });
        }

        protection.Add(new JsonObject
        {
            ["name"] = "反代程序",
            ["ok"] = Relay.Configured,
            ["state"] = Relay.Configured ? "ok" : "fail",
            ["detail"] = Relay.Configured ? "已装好" : Relay.MissingReason,
            ["fix"] = Relay.Configured ? null : wfpEnabled ? "用最新的 AirLite 安装包重新安装（会装上反代程序）" : "给开发策略加上 Cpa 程序，或改用安装包装的正式版",
            ["blocking"] = true,
        });

        JsonArray accounts = []; // 每个账号
        HashSet<string> qualified = nodes.OfType<JsonObject>().Where(IsQualifiedNode).Select(n => n["id"]!.GetValue<string>()).ToHashSet(); // 合格节点：和订阅页、建账号选节点同一个判据（完整检测通过）
        Dictionary<string, List<JsonObject>> perItem = []; // 检测项 id → 各账号在这一项上的结果
        int enabledCount = 0; // 开着的账号数
        foreach (JsonObject space in spaces)
        {
            string id = space["id"]!.GetValue<string>(); // 工作区 id
            string name = space["name"]?.GetValue<string>() ?? id; // 名字
            string? nodeId = space["nodeId"]?.GetValue<string>() is { Length: > 0 } n && nodeIds.Contains(n) ? n : null; // 还在的节点
            string? currentFailure = lockedAccounts.GetValueOrDefault(id) ?? stops.GetValueOrDefault(id)?["reason"]?.GetValue<string>();
            if (currentFailure is null && nodeId is not null && space["exitPolicy"]?.GetValue<string>() == "fixed-ip" && !qualified.Contains(nodeId))
                currentFailure = "固定出口尚未通过稳定性检测，请到订阅页完整检测或切换为出口可变。";
            if (currentFailure is null && !probing.Contains(id) && space["claudeLast"] is JsonObject last &&
                last["passed"] is null && last["summary"]?.GetValue<string>() is { Length: > 0 } incomplete)
                currentFailure = incomplete;
            bool claudePassed = currentFailure is null && !probing.Contains(id) && nodeId is not null && space["claudePassed"] is JsonObject; // 在现在的节点上过了 Claude 检测
            bool enabled = IsEnabled(space); // 账号开关
            enabledCount += enabled ? 1 : 0;
            string? blocker = EnableBlocker(space, bound, stops.ContainsKey(id)); // 打不开的静态原因
            if (blocker is null && space["nodeId"]?.GetValue<string>() is { Length: > 0 } && nodeId is null)
            {
                blocker = "选的节点已经不在订阅里了：换一个节点";
            }

            List<string> problems = []; // 这个账号的问题（卡片上的红色标记）
            // 登录、授权是新账号的正常待办，不当作故障重复标红。启用条件仍由 blocker 裁决。
            if (blocker is not null && !blocker.StartsWith("第 ① 步") && !blocker.StartsWith("第 ② 步"))
            {
                problems.Add(blocker);
            }

            if (stops.GetValueOrDefault(id) is { } stop && blocker?.StartsWith("有待确认") != true)
            {
                problems.Add($"有待确认的安全事件：{stop["reason"]?.GetValue<string>()}");
            }

            JsonArray lastItems = currentFailure is not null || probing.Contains(id) ? [] : space["claudeLast"]?["items"] as JsonArray ?? []; // 最近一次检测各项
            foreach (JsonObject item in lastItems.OfType<JsonObject>())
            {
                string itemId = item["id"]?.GetValue<string>() ?? ""; // 检测项 id
                string state = item["state"]?.GetValue<string>() ?? "unknown"; // 结果
                (perItem.TryGetValue(itemId, out List<JsonObject>? list) ? list : perItem[itemId] = []).Add(new JsonObject
                {
                    ["id"] = id, ["name"] = name, ["state"] = state, ["evidence"] = item["evidence"]?.DeepClone(),
                });
                if (state != "ok")
                {
                    problems.Add($"{item["title"]?.GetValue<string>()}{(state == "fail" ? "没过" : "读不到")}：{item["evidence"]?.GetValue<string>()}");
                }
            }

            if (currentFailure is null && !probing.Contains(id) && lastItems.Count == 0 && space["claudeLast"]?["summary"]?.GetValue<string>() is { } summary && space["claudeLast"]?["passed"]?.GetValue<bool>() != true)
            {
                problems.Add($"上次检测没完成：{summary}");
            }

            if (!enabled && space["disabledReason"]?.GetValue<string>() is { Length: > 0 } reason && space["enabledBy"]?.GetValue<string>() == "auto")
            {
                problems.Insert(0, $"已自动停用：{reason}");
            }

            (string light, string nextKey, string nextText) = AccountLight(space, enabled, blocker, stops.ContainsKey(id), probing.Contains(id), envPassed); // 状态灯和下一步
            if (currentFailure is not null)
            {
                if (!problems.Any(p => p.Contains(currentFailure))) problems.Insert(0, currentFailure);
                (light, nextKey, nextText) = stops.ContainsKey(id)
                    ? ("red", "ack", "请查看并确认安全提示")
                    : ("red", "recheck", "请查看账号检测结果");
            }

            accounts.Add(new JsonObject
            {
                ["id"] = id,
                ["name"] = name,
                ["light"] = light,
                ["next"] = new JsonObject { ["key"] = nextKey, ["text"] = nextText },
                ["enabled"] = enabled,
                ["enabledBy"] = space["enabledBy"]?.DeepClone(),
                ["disabledReason"] = space["disabledReason"]?.DeepClone(),
                ["blocker"] = blocker,
                ["currentFailure"] = currentFailure,
                ["canEnable"] = currentFailure is null && blocker is null && envPassed,
                ["nodeOk"] = nodeId is not null && (space["exitPolicy"]?.GetValue<string>() != "fixed-ip" || qualified.Contains(nodeId)),
                ["exitBound"] = space["expectedExit"] is JsonObject,
                ["claudePassed"] = claudePassed,
                ["claudeAt"] = claudePassed ? space["claudePassed"]?["at"]?.DeepClone() : null,
                ["loggedIn"] = bound.Contains(id),
                ["logins"] = new JsonArray((loginsOf.GetValueOrDefault(id) ?? []).Select(x => (JsonNode)x).ToArray()),
                ["relayOn"] = space["relay"]?["enabled"]?.GetValue<bool>() == true,
                ["line"] = lineStates.GetValueOrDefault(id),
                ["claudeChecking"] = probing.Contains(id),
                ["claudeLast"] = space["claudeLast"]?.DeepClone(),
                ["problems"] = new JsonArray(problems.Select(p => (JsonNode)p).ToArray()),
            });
        }

        // 各 Claude 检测项按账号汇总：一个账号没过就标没过，并点名是哪个账号。
        JsonArray claudeItems = []; // 汇总后的检测项
        foreach (JsonObject template in ClaudeCheck.Pending().OfType<JsonObject>())
        {
            string itemId = template["id"]!.GetValue<string>(); // 检测项 id
            List<JsonObject> results = perItem.GetValueOrDefault(itemId) ?? []; // 各账号结果
            List<string> failing = results.Where(r => r["state"]!.GetValue<string>() != "ok").Select(r => r["name"]!.GetValue<string>()).ToList(); // 没过的账号
            string state = results.Count == 0 ? "pending" : failing.Count > 0 ? "fail" : "ok"; // 汇总结果
            claudeItems.Add(new JsonObject
            {
                ["id"] = itemId,
                ["title"] = template["title"]!.DeepClone(),
                ["state"] = state,
                ["detail"] = state switch
                {
                    "pending" => "还没有账号检测过",
                    "ok" => $"{results.Count} 个账号都通过",
                    _ => $"{string.Join("、", failing)} 没通过",
                },
                ["failing"] = new JsonArray(failing.Select(f => (JsonNode)f).ToArray()),
                ["accounts"] = new JsonArray(results.Select(r => (JsonNode)r).ToArray()),
            });
        }

        JsonArray steps = []; // 首页各段（blocking = 决定反代总开关）
        void Step(string key, string title, bool ok, bool blocking, string detail, string? fix) =>
            steps.Add(new JsonObject { ["key"] = key, ["name"] = title, ["ok"] = ok, ["blocking"] = blocking, ["detail"] = detail, ["fix"] = ok ? null : fix });

        Step("env", "本机防护", envPassed, true, envDetail, "看下面没过的那一项，按提示处理；修好后会自动重新检测");
        steps[^1]!["state"] = envState;
        if (!Relay.Configured)
        {
            Step("program", "反代程序", false, true, Relay.MissingReason, protection[^1]!["fix"]!.GetValue<string>());
        }

        int sources = lines["sources"]!.AsArray().Count; // 订阅来源数
        Step("subscription", "订阅节点", qualified.Count > 0, false,
            nodes.Count > 0 ? $"{sources} 个订阅，{nodes.Count} 个节点，{qualified.Count} 个已合格" : "还没导入订阅，没有可用节点",
            nodes.Count > 0 ? "去「订阅」页点「完整检测」，通过的节点就算合格" : "去「订阅」页粘贴订阅链接或 Clash 配置导入");
        int failingItems = claudeItems.Count(i => i!["state"]!.GetValue<string>() == "fail"); // 没过的检测项数
        bool anyResult = claudeItems.Any(i => i!["state"]!.GetValue<string>() != "pending"); // 有检测结果
        int blocked = accounts.Count(a => a?["light"]?.GetValue<string>() == "red");
        Step("claude", "账号检测", blocked == 0 && probing.Count == 0 && anyResult && failingItems == 0, false,
            blocked > 0 ? $"{blocked} 个账号检测未通过" : probing.Count > 0 ? $"{probing.Count} 个账号正在检测" : !anyResult ? "还没有账号检测过" : failingItems > 0 ? $"{failingItems} 项有账号没通过" : "所有账号的检测项都通过",
            "去「账号」页看是哪个账号、哪一项，按提示处理");
        JsonObject claudeStep = steps[^1]!.AsObject(); // 附上检测进度
        claudeStep["checking"] = probing.Count;
        Step("accounts", "可用账号", enabledCount > 0, false,
            enabledCount > 0 ? $"{enabledCount} 个账号已启用" : spaces.Count == 0 ? "还没有账号" : "还没有启用的账号：反代能开，但暂时没账号可用",
            "如需反代，去「账号」页关联账号、授权反代，检测通过后打开账号开关");

        bool relayOn = relay["enabled"]?.GetValue<bool>() == true; // 反代总开关
        (string overall, string overallKey, string overallText) = !(envPassed && Relay.Configured)
            ? (envState == "checking" ? "yellow" : "red", "protection", envState == "checking" ? "正在检测本机防护" : "本机防护没通过：看下面没过的那一项")
            : blocked > 0 ? ("red", "accounts", $"{blocked} 个账号检测未通过：去账号页处理")
            : probing.Count > 0 ? ("yellow", "accounts", $"{probing.Count} 个账号正在检测")
            : spaces.Count == 0 ? ("yellow", "addAccount", "还没有可用账号：去添加账号")
            : enabledCount == 0 ? ("yellow", "accounts", "还没有可用账号：去账号页按提示完成")
            : !relayOn ? ("yellow", "relayOn", "有可用账号了：打开反代就能用")
            : ("green", "none", $"能用：{enabledCount} 个账号可用");
        return new JsonObject
        {
            ["light"] = overall,
            ["next"] = new JsonObject { ["key"] = overallKey, ["text"] = overallText },
            ["ready"] = envPassed && Relay.Configured,
            ["protection"] = protection,
            ["steps"] = steps,
            ["claudeItems"] = claudeItems,
            ["accounts"] = accounts,
            ["enabledCount"] = enabledCount,
            ["autoEnable"] = Settings.Get()["autoEnableAccounts"]?.GetValue<bool>() != false,
            ["qualifiedNodes"] = new JsonArray(qualified.Select(q => (JsonNode)q).ToArray()),
        };
    }

    /// <summary>
    /// 账号卡片的状态灯：绿 = 开着能用；红 = 出了问题被停（自动停用、待确认的安全事件、检测没过）；黄 = 不拦路但还差一步。
    /// 每个黄或红都配一个下一步（key 给界面决定按钮，text 是按钮上的话）。
    /// </summary>
    /// <param name="space">工作区配置。</param>
    /// <param name="enabled">开关开着。</param>
    /// <param name="blocker">打不开的静态原因。</param>
    /// <param name="needsAck">有待确认的安全事件。</param>
    /// <param name="checking">正在检测。</param>
    /// <param name="envPassed">本机防护通过。</param>
    /// <returns>(灯, 下一步代号, 下一步说明)。</returns>
    internal static (string Light, string Key, string Text) AccountLight(JsonObject space, bool enabled, string? blocker, bool needsAck, bool checking, bool envPassed)
    {
        bool autoOff = !enabled && space["enabledBy"]?.GetValue<string>() == "auto" && space["disabledReason"]?.GetValue<string>() is { Length: > 0 }; // 被自动停用
        bool lastFailed = space["claudeLast"]?["passed"]?.GetValue<bool>() == false; // 上次检测明确没过
        if (needsAck)
        {
            return ("red", "ack", "有安全事件待确认：去确认");
        }

        if (checking) return ("yellow", "checking", "正在检测…");
        if (lastFailed) return ("red", "recheck", "Claude 检测未通过：查看失败项后重新检测");
        if (enabled)
        {
            return envPassed ? ("green", "none", "能用") : ("yellow", "protection", "本机防护没通过：账号暂停，修好后自动恢复");
        }

        string? step = blocker switch
        {
            null => null,
            _ when blocker.StartsWith("第 ① 步") => "login",
            _ when blocker.StartsWith("第 ② 步") => "authorize",
            _ when blocker.StartsWith("还没选节点") || blocker.StartsWith("选的节点") => "node",
            _ when blocker.StartsWith("还没确认出口") => "confirmExit",
            _ => "ack",
        }; // 下一步
        string light = autoOff ? "red" : "yellow"; // 出过问题的是红，单纯没做完的是黄
        return step switch
        {
            "login" => (light, step, "反代未关联账号，不影响网页登录"),
            "authorize" => (light, step, "未授权反代：去授权"),
            "node" => (light, step, blocker!.StartsWith("选的节点") ? "节点不在了：换一个节点" : "未选节点：去选节点"),
            "confirmExit" => (light, step, "还没检测过：做一次检测"),
            "ack" => ("red", step, blocker!),
            _ when autoOff => ("red", "enable", $"已自动停用：{space["disabledReason"]!.GetValue<string>()}"),
            _ => ("yellow", "enable", "都准备好了：打开启用开关"),
        };
    }

    /// <summary>在检查放行条件的同一把锁里保存开关，避免关防护后旧请求又打开反代。</summary>
    /// <param name="enabled">是否开反代。</param>
    public void SetRelayEnabled(bool enabled)
    {
        lock (sync)
        {
            if (enabled)
            {
                RequireOpenable();
                if (!Relay.Configured)
                {
                    throw new InvalidOperationException($"还不能开反代：反代程序——{Relay.MissingReason}");
                }
            }

            Settings.Set(new JsonObject { ["relayEnabled"] = enabled });
        }
    }
}
