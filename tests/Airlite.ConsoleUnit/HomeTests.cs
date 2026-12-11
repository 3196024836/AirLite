using System.Text.Json.Nodes;

using AirLite.Gui;

/// <summary>首页逐项清单（ReadyLogic.BuildHome）的属性测试：随机造 Guard 的 ready，检查恒成立的规律。</summary>
internal static class HomeTests
{
    /// <summary>跑全部检查。</summary>
    /// <param name="check">登记一项检查（名字、是否通过、失败说明）。</param>
    public static void Run(Action<string, bool, string> check)
    {
        Random rng = new(20260611); // 固定种子，失败可复现
        const int Rounds = 3000; // 随机轮数
        string[] order = ["env", "subs", "claude", "relay"]; // 段的固定顺序
        string? badOrder = null; // 第一个违反顺序的情形
        string? noNext = null; // 黄红没有下一步的情形
        string? noName = null; // Claude 没过但文案没点名的情形
        string? noTarget = null; // Claude 没过但没跳到没过账号的情形
        string? greenButton = null; // 绿灯却有按钮的情形
        string? relayCount = null; // 反代总开关不是恰好一行的情形
        string? unstable = null; // 同样输入结果不同的情形
        for (int round = 0; round < Rounds; round++)
        {
            JsonObject relay = RandomRelay(rng); // 随机输入
            bool checking = rng.Next(2) == 0; // 是否检测中
            List<ReadyLogic.HomeRow> rows = ReadyLogic.BuildHome(relay, checking); // 清单
            string dump = relay.ToJsonString(); // 复现用
            int[] rank = rows.Select(r => Array.IndexOf(order, r.Group)).ToArray(); // 各行的段序号
            if (rank.Any(r => r < 0) || rank.Zip(rank.Skip(1), (a, b) => a > b).Any(x => x))
            {
                badOrder ??= dump;
            }

            if (rows.Count(r => r.Group == "relay") != 1 || rows[^1].Group != "relay")
            {
                relayCount ??= dump;
            }

            if (!ReadyLogic.BuildHome(relay, checking).Select(r => r.Signature).SequenceEqual(rows.Select(r => r.Signature)))
            {
                unstable ??= dump;
            }

            foreach (ReadyLogic.HomeRow row in rows)
            {
                bool green = row.Light == ReadyLogic.Green; // 绿灯
                if (!green && (row.Button.Length == 0 || row.Route.Kind == "none"))
                {
                    noNext ??= $"{row.Id} {dump}";
                }

                if (green && (row.Button.Length > 0 || row.Route.Kind != "none"))
                {
                    greenButton ??= $"{row.Id} {dump}";
                }
            }

            foreach (JsonObject item in relay.O("ready").Arr("claudeItems"))
            {
                ReadyLogic.HomeRow row = rows.First(r => r.Id == "claude_" + item.S("id")); // 这一项
                List<JsonObject> failing = item.Arr("accounts").Where(a => a.S("state") != "ok").ToList(); // 没过的账号
                if (failing.Count == 0)
                {
                    continue;
                }

                if (row.Light != ReadyLogic.Red || failing.Any(f => !row.Detail.Contains(f.S("name"), StringComparison.Ordinal)))
                {
                    noName ??= $"{row.Id} {row.Detail} {dump}";
                }

                if (row.Route is not { Kind: "account", AccountId: { } id } || id != failing[0].S("id"))
                {
                    noTarget ??= $"{row.Id} {dump}";
                }
            }
        }

        check("首页清单：顺序恒为 本机→订阅→Claude→反代", badOrder is null, badOrder ?? "");
        check("首页清单：反代总开关恰好一行且排最后", relayCount is null, relayCount ?? "");
        check("首页清单：任何一项黄或红都有下一步按钮和去向", noNext is null, noNext ?? "");
        check("首页清单：绿灯没有按钮", greenButton is null, greenButton ?? "");
        check("首页清单：Claude 项没过时一定变红并点名没过的账号", noName is null, noName ?? "");
        check("首页清单：Claude 项没过时下一步跳到第一个没过的账号", noTarget is null, noTarget ?? "");
        check("首页清单：同样输入同样结果", unstable is null, unstable ?? "");
        check("首页清单：没连上 Guard 时是空清单", ReadyLogic.BuildHome(null, false).Count == 0 && ReadyLogic.BuildHome(new JsonObject(), false).Count == 0, "");

        // 几个具体场景
        JsonObject Item(string id, string state, params (string Id, string Name, string State)[] accounts) => new()
        {
            ["id"] = id, ["title"] = "检测" + id, ["state"] = state,
            ["accounts"] = new JsonArray(accounts.Select(a => (JsonNode)new JsonObject { ["id"] = a.Id, ["name"] = a.Name, ["state"] = a.State, ["evidence"] = "证据" + a.Name }).ToArray()),
        }; // 造一个 Claude 汇总项
        JsonObject RelayOf(bool canOpen, bool on, int enabled, bool running, params JsonObject[] claude) => new()
        {
            ["enabled"] = on, ["running"] = running, ["port"] = 8317,
            ["ready"] = new JsonObject
            {
                ["ready"] = canOpen, ["enabledCount"] = enabled, ["next"] = new JsonObject { ["key"] = "none" },
                ["protection"] = new JsonArray(new JsonObject { ["name"] = "防护规则", ["state"] = canOpen ? "ok" : "fail", ["detail"] = "d", ["fix"] = "f" }),
                ["steps"] = new JsonArray(new JsonObject { ["key"] = "subscription", ["ok"] = true, ["detail"] = "3 个节点" }),
                ["claudeItems"] = new JsonArray(claude.Select(c => c.DeepClone()).ToArray()),
                ["accounts"] = new JsonArray(),
            },
        }; // 造一个 relay.status
        List<ReadyLogic.HomeRow> good = ReadyLogic.BuildHome(RelayOf(true, true, 2, true, Item("ip", "ok", ("a", "甲", "ok"))), false); // 全绿
        check("全绿：每行绿灯，汇总说全部通过", good.All(r => r.Light == ReadyLogic.Green) && ReadyLogic.HomeSummary(good) == "全部通过", ReadyLogic.HomeSummary(good));
        List<ReadyLogic.HomeRow> two = ReadyLogic.BuildHome(RelayOf(true, true, 1, true, Item("ip", "fail", ("a", "甲", "ok"), ("b", "乙", "fail"))), false); // 乙没过
        check("乙没过：文案写乙不写甲，跳到乙的账号页",
            two.First(r => r.Id == "claude_ip") is { Detail: var d, Route: { Kind: "account", AccountId: "b" } } && d.Contains('乙') && !d.Contains('甲'), "");
        List<ReadyLogic.HomeRow> locked = ReadyLogic.BuildHome(RelayOf(false, false, 0, false), false); // 防护没过
        check("防护没过：红灯修复规则，总开关红灯去看防护项",
            locked is [{ Route.Kind: "repair", Light: "red" }, _, { Group: "relay", Light: "red", Route.Kind: "env" }] && ReadyLogic.FirstEnvProblem(locked) == "ready_防护规则", "");
        check("检测中：没过的防护项按黄灯、下一步重新检测",
            ReadyLogic.BuildHome(RelayOf(false, false, 0, false), true)[0] is { Light: "yellow", Route.Kind: "recheck" }, "");
    }

    /// <summary>随机造一个 relay.status（含 ready.protection / steps / claudeItems / accounts）。</summary>
    /// <param name="rng">随机源。</param>
    /// <returns>relay.status。</returns>
    private static JsonObject RandomRelay(Random rng)
    {
        string Pick(params string[] options) => options[rng.Next(options.Length)]; // 随机选一个
        JsonArray protection = []; // 本机防护
        int protections = rng.Next(0, 6); // 防护项数
        for (int i = 0; i < protections; i++)
        {
            protection.Add(new JsonObject { ["name"] = "防护" + i, ["state"] = Pick("ok", "fail", "off"), ["detail"] = "详情" + i, ["fix"] = rng.Next(2) == 0 ? "" : "修法" + i });
        }

        JsonArray steps = []; // 各段
        if (rng.Next(4) != 0)
        {
            steps.Add(new JsonObject { ["key"] = "subscription", ["ok"] = rng.Next(2) == 0, ["detail"] = "订阅说明", ["fix"] = "去导入" });
        }

        JsonArray claude = []; // Claude 汇总项
        int items = rng.Next(0, 6); // 检测项数
        for (int i = 0; i < items; i++)
        {
            JsonArray accounts = []; // 各账号结果
            int count = rng.Next(0, 5); // 账号数
            for (int a = 0; a < count; a++)
            {
                accounts.Add(new JsonObject
                {
                    ["id"] = $"id{i}_{a}", ["name"] = $"账号{i}_{a}", ["state"] = Pick("ok", "ok", "fail", "unknown"), ["evidence"] = rng.Next(2) == 0 ? "" : "证据",
                });
            }

            claude.Add(new JsonObject { ["id"] = "c" + i, ["title"] = "检测项" + i, ["state"] = Pick("ok", "fail", "pending"), ["accounts"] = accounts });
        }

        return new JsonObject
        {
            ["enabled"] = rng.Next(2) == 0, ["running"] = rng.Next(2) == 0, ["port"] = rng.Next(1000, 9999),
            ["ready"] = new JsonObject
            {
                ["ready"] = rng.Next(2) == 0, ["enabledCount"] = rng.Next(0, 3),
                ["next"] = new JsonObject { ["key"] = Pick("none", "protection", "addAccount", "accounts", "relayOn") },
                ["protection"] = protection, ["steps"] = steps, ["claudeItems"] = claude, ["accounts"] = new JsonArray(),
            },
        };
    }
}
