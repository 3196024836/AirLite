using System.Text.Json.Nodes;

using AirLite.Gui;

/// <summary>三色灯与「下一步」映射的测试（只验证界面翻译，不重算 Guard 的规则）。</summary>
internal static class ReadyTests
{
    /// <summary>跑全部检查。</summary>
    /// <param name="check">登记一项检查（名字、是否通过、失败说明）。</param>
    public static void Run(Action<string, bool, string> check)
    {
        JsonObject Account(string id, string light, string key) => new()
        {
            ["id"] = id, ["light"] = light, ["next"] = new JsonObject { ["key"] = key, ["text"] = key },
        }; // 造一个账号
        JsonObject Ready(string light, string key, bool ready, int enabled, params JsonObject[] accounts) => new()
        {
            ["light"] = light, ["next"] = new JsonObject { ["key"] = key, ["text"] = key }, ["ready"] = ready, ["enabledCount"] = enabled,
            ["accounts"] = new JsonArray(accounts.Select(a => a.DeepClone()).ToArray()),
        }; // 造一个 ready

        // 首页一句话和 ReadyLogic 同一套说法：防护没过 = “本机防护没通过 · 反代已锁住”，没就绪不说“能用”
        string lockedLine = HealthLogic.Headline(Health.Locked, 0); // 锁死那句
        check("首页一句话：锁死和 ReadyLogic 的防护没过同一说法", lockedLine == ReadyLogic.Title(Ready("red", "protection", false, 0)), lockedLine);
        check("首页一句话：没就绪不说“能用”", new[] { Health.Connecting, Health.Checking, Health.Locked, Health.NotReady }
            .All(h => !HealthLogic.Headline(h, 2).Contains("能用", StringComparison.Ordinal)), "");

        // 没账号：黄灯，下一步是添加账号，总开关仍能开
        JsonObject none = Ready("yellow", "addAccount", true, 0); // 没账号
        check("没账号：下一步去添加账号", ReadyLogic.NextRoute(none).Kind == "new" && ReadyLogic.NextButton(none) == "添加账号", "");
        check("没账号：总开关能开（只看本机防护）", ReadyLogic.MasterCanOpen(none) && ReadyLogic.NoUsableAccount(none), "");
        check("没账号：标题不说“能用”", !ReadyLogic.Title(none).StartsWith("能用"), ReadyLogic.Title(none));

        // 防护没过：红灯，总开关锁住，下一步去看防护项
        JsonObject locked = Ready("red", "protection", false, 0); // 防护没过
        check("防护没过：总开关锁住", !ReadyLogic.MasterCanOpen(locked), "");
        check("防护没过：下一步去环境明细", ReadyLogic.NextRoute(locked).Kind == "env", "");

        // 只差授权：卡片黄灯，点下一步进账号页，账号页高亮第 ② 步
        JsonObject auth = Account("a1", "yellow", "authorize"); // 只差授权
        check("只差授权：去账号页", ReadyLogic.AccountRoute(auth) is { Kind: "account", AccountId: "a1" }, "");
        check("只差授权：高亮第 ② 步", ReadyLogic.HighlightStep(ReadyLogic.AccountKey(auth)) == 2, "");
        check("只差授权：按钮写去授权", ReadyLogic.AccountButton(auth) == "去授权", "");

        // 有账号但都没好：下一步直接打开第一个要处理的账号，红的排在黄的前面
        JsonObject yellowOne = Account("y", "yellow", "login"); // 黄
        JsonObject redOne = Account("r", "red", "enable"); // 红（自动停用）
        JsonObject greenOne = Account("g", "green", "none"); // 绿
        JsonObject pending = Ready("yellow", "accounts", true, 0, greenOne, yellowOne, redOne); // 有账号没可用
        check("有账号没可用：先去红的", ReadyLogic.NextRoute(pending) is { Kind: "account", AccountId: "r" }, "");
        check("自动停用的账号是红灯", ReadyLogic.LightOf(redOne) == "red" && ReadyLogic.LightWord("red") == "有问题", "");

        // 一个绿账号：首页绿灯，没有下一步
        JsonObject good = Ready("green", "none", true, 1, greenOne); // 一个绿账号
        check("一个绿账号：首页绿灯、没有下一步", ReadyLogic.LightOf(good) == "green" && ReadyLogic.NextRoute(good).Kind == "none", "");
        check("一个绿账号：标题说能用", ReadyLogic.Title(good).StartsWith("能用"), ReadyLogic.Title(good));
        check("绿账号没有下一步按钮", ReadyLogic.AccountButton(greenOne).Length == 0 && ReadyLogic.AccountRoute(greenOne).Kind == "none", "");

        // 账号可用但反代没开：下一步是打开总开关
        JsonObject off = Ready("yellow", "relayOn", true, 1, greenOne); // 反代没开
        check("反代没开：下一步打开总开关", ReadyLogic.NextRoute(off).Kind == "toggle", "");

        // Guard 没给灯：按黄，不乱报绿
        check("缺灯按黄", ReadyLogic.LightOf(new JsonObject()) == "yellow" && ReadyLogic.LightOf(null) == "yellow", "");

        // 检测项汇总：点名没过的账号并能跳过去
        JsonObject item = new()
        {
            ["accounts"] = new JsonArray(
                new JsonObject { ["id"] = "x", ["state"] = "ok" }, new JsonObject { ["id"] = "z", ["state"] = "fail" }),
        }; // 一个检测项
        check("检测项跳到第一个没过的账号", ReadyLogic.ClaudeItemTarget(item) == "z", "");
        check("检测项全过没有跳转", ReadyLogic.ClaudeItemTarget(new JsonObject { ["accounts"] = new JsonArray() }) is null, "");

        // 换节点：第一次选不用确认，换成别的才要
        check("第一次选节点不用确认", !ReadyLogic.NodeChangeNeedsConfirm("", "n1"), "");
        check("换成别的节点要确认", ReadyLogic.NodeChangeNeedsConfirm("n1", "n2"), "");
        check("没换不用确认", !ReadyLogic.NodeChangeNeedsConfirm("n1", "n1"), "");
        check("确认框说清风控风险", ReadyLogic.NodeChangeWarning("A", "B").Contains("风控"), "");

        // 启用结果：以 Guard 的话为准
        check("启用结果照抄 Guard 的说明", ReadyLogic.EnableNote(new JsonObject { ["detail"] = "正在检测" }) == "正在检测", "");

        // 每个黄红 key 都有去向（防止 Guard 加了新 key 界面没接）
        foreach (string key in new[] { "ack", "protection", "checking", "login", "authorize", "node", "confirmExit", "recheck", "enable" })
        {
            JsonObject account = Account("k", "yellow", key); // 各 key 的账号
            bool wait = key == "checking"; // 等待态只提示，不给按钮
            check($"账号 key「{key}」有去向", ReadyLogic.AccountRoute(account).Kind != "none" && (wait || ReadyLogic.AccountButton(account).Length > 0), "");
        }
    }
}
