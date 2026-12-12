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
        string[] order = ["env", "subs", "claude"]; // 段的固定顺序（反代是顶上的大开关，不在清单里）
        string? badOrder = null; // 第一个违反顺序的情形
        string? noNext = null; // 黄红没有下一步的情形
        string? noName = null; // Claude 没过但文案没点名的情形
        string? noTarget = null; // Claude 没过但没跳到没过账号的情形
        string? greenButton = null; // 绿灯却有按钮的情形
        string? relayCount = null; // 清单里混进反代行的情形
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

            if (rows.Any(r => r.Group == "relay") || ReadyLogic.RelayRow(relay) is not { Group: "relay" })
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

        check("首页清单：顺序恒为 本机→订阅→Claude", badOrder is null, badOrder ?? "");
        check("首页清单：反代不在清单里，由大开关的一行单独给出", relayCount is null, relayCount ?? "");
        check("首页清单：任何一项黄或红都有下一步按钮和去向", noNext is null, noNext ?? "");
        check("首页清单：绿灯没有按钮", greenButton is null, greenButton ?? "");
        check("首页清单：Claude 项没过时一定变红并点名没过的账号", noName is null, noName ?? "");
        check("首页清单：Claude 项没过时下一步跳到第一个没过的账号", noTarget is null, noTarget ?? "");
        check("首页清单：同样输入同样结果", unstable is null, unstable ?? "");
        check("首页清单：没连上 Guard 时是空清单", ReadyLogic.BuildHome(null, false).Count == 0 && ReadyLogic.BuildHome(new JsonObject(), false).Count == 0
            && ReadyLogic.RelayRow(null) is null, "");
        AutoTests(check);
        CardTests(check);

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
            locked is [{ Route.Kind: "repair", Light: "red" }, _] && ReadyLogic.RelayRow(RelayOf(false, false, 0, false)) is { Light: "red", Route.Kind: "env" }
            && ReadyLogic.FirstEnvProblem(locked) == "ready_防护规则", "");
        check("检测中：没过的防护项按黄灯、下一步重新检测",
            ReadyLogic.BuildHome(RelayOf(false, false, 0, false), true)[0] is { Light: "yellow", Route.Kind: "recheck" }, "");
    }

    /// <summary>
    /// 环境防护和自动检测修复的规律：随机 ready、随机“做完一步后 Guard 变成什么样”，模拟整轮自动修复。
    /// 恒成立：每轮最多四步必停；同一步不做两次；本机防护没过时不去测订阅和 Claude；防护关着反代开不了、开着的反代随时能关。
    /// </summary>
    /// <param name="check">登记一项检查。</param>
    /// <summary>
    /// 账号卡的开关锁和一句现状（0.7 紧凑卡）：随机裁决 × 防护通没通过 × 锁死 × 浏览器开没开。
    /// 规律：开着的开关永远能关；防护没通过时关着的开关一定锁、原因点名「环境防护」；现状不在卡上重复环境问题，只说等首页。
    /// </summary>
    /// <param name="check">登记一条结果。</param>
    private static void CardTests(Action<string, bool, string> check)
    {
        Random rng = new(70701); // 固定种子
        string[] keys = ["none", "login", "authorize", "node", "confirmExit", "recheck", "enable", "protection", "checking", "ack"]; // 下一步
        string[] lights = [ReadyLogic.Green, ReadyLogic.Yellow, ReadyLogic.Red]; // 灯
        string? offLocked = null; // 开着却锁住
        string? unguarded = null; // 防护没过却能开
        string? envRepeat = null; // 卡上重复环境问题
        string? blockerLost = null; // Guard 说的打不开原因没显示
        string? greenUnguarded = null; // 防护没过却亮绿，或红灯被藏
        for (int round = 0; round < 4000; round++)
        {
            bool enabled = rng.Next(2) == 0, protectedOk = rng.Next(2) == 0, fused = rng.Next(4) == 0, open = rng.Next(2) == 0; // 随机现状
            string key = keys[rng.Next(keys.Length)]; // 下一步
            string? blocker = rng.Next(3) == 0 ? "选的节点已经不在订阅里了" : null; // 打不开的原因
            JsonObject verdict = new()
            {
                ["enabled"] = enabled, ["light"] = lights[rng.Next(3)], ["blocker"] = blocker,
                ["next"] = new JsonObject { ["key"] = key, ["text"] = rng.Next(2) == 0 ? "" : "下一步说明" + key },
            }; // 裁决
            string why = ReadyLogic.EnableLock(verdict, protectedOk, fused); // 锁的原因
            string light = ReadyLogic.CardLight(verdict, protectedOk); // 灯
            string state = ReadyLogic.CardState(verdict, light, protectedOk, open); // 现状
            string tag = verdict.ToJsonString() + $" protected={protectedOk} fused={fused}"; // 复现用
            if (enabled && why.Length > 0)
            {
                offLocked ??= tag;
            }

            if (!enabled && !protectedOk && !why.Contains("环境防护"))
            {
                unguarded ??= tag;
            }

            if (!enabled && protectedOk && !fused && blocker is not null && why != blocker)
            {
                blockerLost ??= tag;
            }

            if ((!protectedOk || key == "protection") != (state == "等首页「环境防护」通过"))
            {
                envRepeat ??= tag + " → " + state;
            }

            if (state.Length == 0)
            {
                envRepeat ??= tag + " → 空现状";
            }

            if (!protectedOk && light == ReadyLogic.Green || light == ReadyLogic.Red != (ReadyLogic.LightOf(verdict) == ReadyLogic.Red))
            {
                greenUnguarded ??= tag + " → " + light;
            }
        }

        check("账号卡：开着的启用开关永远能关（不锁）", offLocked is null, offLocked ?? "");
        check("账号卡：环境防护没通过时关着的开关一定锁，原因点名环境防护", unguarded is null, unguarded ?? "");
        check("账号卡：Guard 说的打不开原因原样显示在锁上", blockerLost is null, blockerLost ?? "");
        check("账号卡：环境问题只说等首页，且现状永远有一句话", envRepeat is null, envRepeat ?? "");
        check("账号卡：环境防护没通过时灯不亮绿（和「等首页」那句话一致），账号自己的红灯照旧", greenUnguarded is null, greenUnguarded ?? "");
        check("账号卡：没连上 Guard 时开关锁住", ReadyLogic.EnableLock(null, true, false).Length > 0, "");
    }

    private static void AutoTests(Action<string, bool, string> check)
    {
        Random rng = new(70700); // 固定种子
        string? endless = null; // 超过四步没停
        string? twice = null; // 同一步做了两次
        string? leak = null; // 防护没过却去测订阅或 Claude
        string? wrongWhy = null; // 订阅/Claude 本来就过了还去做
        string? lockBad = null; // 反代锁的规律被打破
        for (int round = 0; round < 3000; round++)
        {
            HashSet<string> tried = []; // 做过的步骤
            int steps = 0; // 步数
            while (true)
            {
                JsonObject relay = RandomRelay(rng); // 每步做完 Guard 可能变成任意样子
                JsonObject ready = relay.O("ready")!; // 裁决
                string step = ReadyLogic.AutoStep(ready, tried); // 下一步
                if (step is "done" or "stuck")
                {
                    break;
                }

                if (!ReadyLogic.AutoSteps.Contains(step) || !tried.Add(step))
                {
                    twice ??= step + " " + ready.ToJsonString();
                    break;
                }

                if (step is "lines" or "claude" && !ReadyLogic.MasterCanOpen(ready))
                {
                    leak ??= step + " " + ready.ToJsonString();
                }

                bool subOk = ready.Arr("steps").FirstOrDefault(x => x.S("key") == "subscription")?.B("ok") ?? true; // 订阅过了
                bool claudeOk = ready.Arr("claudeItems").All(i => i.S("state") == "ok" && i.Arr("accounts").All(a => a.S("state") == "ok")); // Claude 过了
                if ((step == "lines" && subOk) || (step == "claude" && claudeOk))
                {
                    wrongWhy ??= step + " " + ready.ToJsonString();
                }

                if (++steps > ReadyLogic.AutoSteps.Length)
                {
                    endless ??= string.Join(",", tried);
                    break;
                }
            }

            JsonObject sample = RandomRelay(rng); // 反代开关的随机状态
            bool intent = rng.Next(2) == 0; // 用户要防护
            string why = ReadyLogic.RelayLockReason(intent, sample); // 锁的原因
            bool shouldLock = !sample.B("enabled") && !ReadyLogic.ProtectionOn(intent, sample.O("ready")); // 关着且防护没开 → 锁
            if ((why.Length > 0) != shouldLock || (!intent && ReadyLogic.ProtectionOn(intent, sample.O("ready"))))
            {
                lockBad ??= $"intent={intent} {sample.ToJsonString()}";
            }
        }

        check("自动修复：每轮最多四步必停", endless is null, endless ?? "");
        check("自动修复：同一步一轮只做一次", twice is null, twice ?? "");
        check("自动修复：本机防护没过时不去测订阅和 Claude", leak is null, leak ?? "");
        check("自动修复：订阅、Claude 已经过了就不重做", wrongWhy is null, wrongWhy ?? "");
        check("环境防护：关着时反代开不了并说原因，开着的反代随时能关", lockBad is null, lockBad ?? "");
        check("自动修复：第一步恒为本机检测", ReadyLogic.AutoStep(null, new HashSet<string>()) == "check" && ReadyLogic.AutoStep(null, new HashSet<string> { "check" }) == "stuck", "");
        check("环境防护：反代锁住时说的是“先打开环境防护”",
            ReadyLogic.RelayLockReason(false, new JsonObject { ["enabled"] = false, ["ready"] = new JsonObject { ["ready"] = true } }).Contains("环境防护"), "");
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
