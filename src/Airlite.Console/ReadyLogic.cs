using System.Text.Json.Nodes;

namespace AirLite.Gui;

/// <summary>
/// 三色灯和「下一步」的界面翻译（纯函数，单元测试直接链接这个文件）。
/// 灯、下一步、就绪与否都由 Guard 的 relay.status.ready 裁决，这里只把 Guard 给的 key 对应到界面跳转和文字，不重算任何规则。
/// </summary>
internal static class ReadyLogic
{
    /// <summary>绿灯。</summary>
    public const string Green = "green";

    /// <summary>黄灯。</summary>
    public const string Yellow = "yellow";

    /// <summary>红灯。</summary>
    public const string Red = "red";

    /// <summary>下一步要去哪（Kind：env 本机环境明细 / new 添加账号 / account 某个账号页 / accounts 账号列表 / toggle 打开反代总开关 / none 没有下一步）。</summary>
    /// <param name="Kind">去向种类。</param>
    /// <param name="AccountId">去向是账号页时的账号 id。</param>
    internal readonly record struct Route(string Kind, string? AccountId = null);

    /// <summary>取灯色；Guard 没给时按黄（不乱报绿）。</summary>
    /// <param name="node">一个带 light 字段的对象（ready 或某个账号）。</param>
    /// <returns>green / yellow / red。</returns>
    public static string LightOf(JsonObject? node) => node.S("light") is Green or Yellow or Red ? node.S("light") : Yellow;

    /// <summary>灯的名字（卡片角标上的字）。</summary>
    /// <param name="light">灯色。</param>
    /// <returns>能用 / 差一步 / 有问题。</returns>
    public static string LightWord(string light) => light switch { Green => "能用", Red => "有问题", _ => "差一步" };

    /// <summary>首页大标题：只翻译 Guard 的裁决；绿灯才说“能用”。</summary>
    /// <param name="ready">relay.status 的 ready 对象。</param>
    /// <returns>一句话。</returns>
    public static string Title(JsonObject? ready) => NextKey(ready) switch
    {
        "protection" => "本机防护没通过 · 反代已锁住",
        "addAccount" or "accounts" => "反代能开 · 还没有可用账号",
        "relayOn" => "账号可用 · 反代还没开",
        _ => LightOf(ready) == Green ? $"能用 · {ready.I("enabledCount")} 个账号可用" : "还在准备",
    };

    /// <summary>Guard 给的整体下一步 key。</summary>
    /// <param name="ready">ready 对象。</param>
    /// <returns>protection / addAccount / accounts / relayOn / none；缺省 none。</returns>
    public static string NextKey(JsonObject? ready) => ready.O("next").S("key") is { Length: > 0 } key ? key : "none";

    /// <summary>首页「下一步」按钮上的字；没有下一步返回空。</summary>
    /// <param name="ready">ready 对象。</param>
    /// <returns>按钮字。</returns>
    public static string NextButton(JsonObject? ready) => NextKey(ready) switch
    {
        "protection" => "去看没过的防护项",
        "addAccount" => "添加账号",
        "accounts" => "去处理账号",
        "relayOn" => "打开反代",
        _ => "",
    };

    /// <summary>首页「下一步」去哪。</summary>
    /// <param name="ready">ready 对象。</param>
    /// <returns>去向。</returns>
    public static Route NextRoute(JsonObject? ready) => NextKey(ready) switch
    {
        "protection" => new Route("env"),
        "addAccount" => new Route("new"),
        "accounts" => FirstToFix(ready.Arr("accounts")) is { } id ? new Route("account", id) : new Route("accounts"),
        "relayOn" => new Route("toggle"),
        _ => new Route("none"),
    };

    /// <summary>第一个要处理的账号：先红后黄，都绿了返回 null。</summary>
    /// <param name="accounts">ready.accounts。</param>
    /// <returns>账号 id。</returns>
    public static string? FirstToFix(List<JsonObject> accounts) =>
        (accounts.FirstOrDefault(a => LightOf(a) == Red) ?? accounts.FirstOrDefault(a => LightOf(a) != Green))?.S("id");

    /// <summary>账号的下一步 key（Guard 给的 next.key）。</summary>
    /// <param name="account">ready.accounts 里的一项。</param>
    /// <returns>ack / none / protection / checking / login / authorize / node / confirmExit / recheck / enable。</returns>
    public static string AccountKey(JsonObject? account) => account.O("next").S("key") is { Length: > 0 } key ? key : "none";

    /// <summary>账号下一步去哪：能在账号页处理的都去账号页；本机防护的问题去首页看。</summary>
    /// <param name="account">ready.accounts 里的一项。</param>
    /// <returns>去向。</returns>
    public static Route AccountRoute(JsonObject account) => AccountKey(account) switch
    {
        "none" => new Route("none"),
        "protection" => new Route("env"),
        _ => new Route("account", account.S("id")),
    };

    /// <summary>账号下一步按钮上的字；没有下一步或只是等待返回空。</summary>
    /// <param name="account">ready.accounts 里的一项。</param>
    /// <returns>按钮字。</returns>
    public static string AccountButton(JsonObject account) => AccountKey(account) switch
    {
        "ack" => "去确认",
        "login" => "去登录",
        "authorize" => "去授权",
        "node" => "去选节点",
        "confirmExit" => "去确认出口",
        "recheck" => "去看检测",
        "enable" => "去启用",
        "protection" => "看本机防护",
        _ => "",
    };

    /// <summary>账号详情页该高亮哪一步：1 登录、2 授权、3 启用开关；0 是不在这三步里（选节点、确认出口、安全事件等，页面另有地方处理）。</summary>
    /// <param name="key">账号下一步 key。</param>
    /// <returns>步号。</returns>
    public static int HighlightStep(string key) => key switch { "login" => 1, "authorize" => 2, "enable" or "recheck" => 3, _ => 0 };

    /// <summary>账号详情页顶部的修法提示（有问题时给操作指引）；没问题返回空。</summary>
    /// <param name="account">ready.accounts 里的一项。</param>
    /// <returns>提示。</returns>
    public static string Guidance(JsonObject? account)
    {
        string text = account.O("next").S("text"); // Guard 的一句话
        return AccountKey(account) switch
        {
            "none" or "checking" => "",
            "login" => "还没登录 Claude：点下面第 ① 步「登录 Claude」，在弹出的浏览器里登录这个账号。",
            "authorize" => "还没授权反代：点下面第 ② 步「授权反代」，授权后这个账号才能走反代。",
            "node" => text + "。在「节点和出口」里选一个节点并保存。",
            "confirmExit" => text + "。",
            "recheck" => text + "。点页面里的「重新检测」，或换一个节点再试。",
            "enable" => text + "。",
            _ => text,
        };
    }

    /// <summary>某个汇总检测项该跳去哪个账号：第一个没过的账号；没有返回 null。</summary>
    /// <param name="item">ready.claudeItems 里的一项。</param>
    /// <returns>账号 id。</returns>
    public static string? ClaudeItemTarget(JsonObject item) => item.Arr("accounts").FirstOrDefault(a => a.S("state") != "ok")?.S("id");

    /// <summary>总开关能不能打开：只看本机防护（Guard 的 ready），不要求有账号通过。</summary>
    /// <param name="ready">ready 对象。</param>
    /// <returns>能开返回 true。</returns>
    public static bool MasterCanOpen(JsonObject? ready) => ready?.B("ready") == true;

    /// <summary>总开关下的说明。</summary>
    /// <param name="ready">ready 对象。</param>
    /// <returns>说明。</returns>
    public static string MasterOffHint(JsonObject? ready) => MasterCanOpen(ready)
        ? ready.I("enabledCount") > 0 ? "已关 · 打开后自动生成 key" : "已关 · 可以先打开，账号可用后自动接上"
        : "本机防护没通过，暂时打不开";

    /// <summary>是否带「没有可用账号」提醒（绿灯以外且防护已过）。</summary>
    /// <param name="ready">ready 对象。</param>
    /// <returns>要提醒返回 true。</returns>
    public static bool NoUsableAccount(JsonObject? ready) => ready?.B("ready") == true && ready.I("enabledCount") == 0;

    /// <summary>换节点要不要二次确认：账号原来已有节点、现在选了另一个才要；第一次选节点不用。</summary>
    /// <param name="oldNode">账号现在的节点 id（空 = 还没选过）。</param>
    /// <param name="newNode">新选的节点 id。</param>
    /// <returns>要确认返回 true。</returns>
    public static bool NodeChangeNeedsConfirm(string oldNode, string newNode) => oldNode.Length > 0 && newNode.Length > 0 && oldNode != newNode;

    /// <summary>换节点确认框里的风险说明。</summary>
    /// <param name="oldName">原节点名。</param>
    /// <param name="newName">新节点名。</param>
    /// <returns>说明文字。</returns>
    public static string NodeChangeWarning(string oldName, string newName) =>
        $"把节点从「{oldName}」换成「{newName}」？\n\n出口 IP 会变。Claude 看到同一个账号的出口突然换了，可能触发风控，严重时会封号。\n换了以后要重新确认出口、重新做 Claude 检测，账号会先停用，通过后才能再启用。\n\n没把握就不要换。";

    /// <summary>账号启用开关发给 Guard 后的提示（启用可能是「检测中」，一切以 Guard 的说明为准）。</summary>
    /// <param name="result">workspace.enable 的响应。</param>
    /// <returns>提示文字。</returns>
    public static string EnableNote(JsonObject? result) => result.S("detail") is { Length: > 0 } detail ? detail : result.B("enabled") ? "已启用" : "已停用";
    /// <summary>
    /// 首页的一行检测项（纯数据，界面只负责画）。
    /// Group：env 本机防护 / subs 订阅 / claude Claude 检测 / relay 反代总开关；Light：green / yellow / red。
    /// 黄、红的行一定有 Button 和不是 none 的 Route（每一处没过都有下一步）。
    /// </summary>
    /// <param name="Group">所属段。</param>
    /// <param name="Id">稳定编号（展开状态、自动化编号用）。</param>
    /// <param name="Name">名字（短）。</param>
    /// <param name="Light">灯色。</param>
    /// <param name="Detail">一句话说明；Claude 项没过时一定点名没过的账号。</param>
    /// <param name="How">怎么修（可空）。</param>
    /// <param name="Button">下一步按钮上的字；绿灯为空。</param>
    /// <param name="Route">下一步去向；绿灯为 none。</param>
    /// <param name="Lines">展开后的明细行（逐账号的证据等）。</param>
    internal sealed record HomeRow(string Group, string Id, string Name, string Light, string Detail, string How, string Button, Route Route, string[] Lines)
    {
        /// <summary>能比较的指纹：两次一样就不用重画。</summary>
        public string Signature => string.Join("|", Group, Id, Name, Light, Detail, How, Button, Route.Kind, Route.AccountId ?? "", string.Join("~", Lines));
    }

    /// <summary>
    /// 首页逐项清单，顺序恒为：本机防护（每项一行）→ 订阅有合格节点 → Claude 检测（每项一行，按账号汇总）→ 反代总开关。
    /// 灯和没过与否都照 Guard 给的字段，不重算规则。
    /// </summary>
    /// <param name="relay">relay.status（内含 ready）；没连上为 null，返回空。</param>
    /// <param name="checking">本机环境正在检测（没过的项按黄灯算，下一步是重新检测）。</param>
    /// <returns>从上到下的行。</returns>
    public static List<HomeRow> BuildHome(JsonObject? relay, bool checking)
    {
        JsonObject? ready = relay.O("ready"); // Guard 的就绪裁决
        List<HomeRow> rows = []; // 结果
        if (ready is null)
        {
            return rows;
        }

        foreach (JsonObject item in ready.Arr("protection"))
        {
            string state = item.S("state"); // ok / fail / off
            string name = item.S("name"); // 名字
            string light = state == "ok" ? Green : checking || state == "off" ? Yellow : Red; // 灯
            bool repair = light == Red && name == "防护规则"; // 规则能一键补齐
            rows.Add(new HomeRow("env", "ready_" + name, name, light, item.S("detail"), light == Green ? "" : item.S("fix"),
                light == Green ? "" : repair ? "修复规则" : "重新检测", light == Green ? new Route("none") : new Route(repair ? "repair" : "recheck"), []));
        }

        JsonObject? sub = ready.Arr("steps").FirstOrDefault(s => s.S("key") == "subscription"); // 订阅段
        if (sub is not null)
        {
            bool ok = sub.B("ok"); // 有合格节点
            rows.Add(new HomeRow("subs", "ready_subscription", "订阅有合格节点", ok ? Green : Yellow, sub.S("detail"), ok ? "" : sub.S("fix"),
                ok ? "" : "去订阅页", new Route(ok ? "none" : "subs"), []));
        }

        foreach (JsonObject item in ready.Arr("claudeItems"))
        {
            List<JsonObject> results = item.Arr("accounts"); // 各账号结果
            List<JsonObject> failing = results.Where(r => r.S("state") != "ok").ToList(); // 没过的账号
            string state = item.S("state"); // ok / fail / pending
            string[] lines = results.Select(r => $"{r.S("name")}：{(r.S("evidence").Length > 0 ? r.S("evidence") : r.S("state") == "ok" ? "通过" : "没通过")}").ToArray(); // 明细
            string title = item.S("title"); // 名字
            string id = "claude_" + item.S("id"); // 编号
            if (state == "ok" && failing.Count == 0)
            {
                rows.Add(new HomeRow("claude", id, title, Green, $"{results.Count} 个账号通过", "", "", new Route("none"), lines));
            }
            else if (state == "pending" && failing.Count == 0)
            {
                rows.Add(new HomeRow("claude", id, title, Yellow, "还没检测", "", "去检测", new Route("claude"), lines));
            }
            else
            {
                string names = string.Join("、", failing.Select(f => f.S("name"))); // 点名
                string? target = failing.Select(f => f.S("id")).FirstOrDefault(i => i.Length > 0); // 第一个没过的账号
                rows.Add(new HomeRow("claude", id, title, Red, names.Length > 0 ? $"{names} 没通过" : "没通过", "", target is null ? "去账号页" : $"去看 {failing.First(f => f.S("id") == target).S("name")}",
                    target is null ? new Route("accounts") : new Route("account", target), lines));
            }
        }

        bool canOpen = MasterCanOpen(ready); // 本机防护过了
        bool on = relay.B("enabled"); // 总开关开着
        int enabled = ready.I("enabledCount"); // 可用账号数
        if (!canOpen)
        {
            rows.Add(new HomeRow("relay", "ready_relay", "反代总开关", Red, "本机防护没通过 · 反代锁住", "", "看防护项", new Route("env"), []));
        }
        else if (!on)
        {
            rows.Add(new HomeRow("relay", "ready_relay", "反代总开关", Yellow, MasterOffHint(ready), "", "打开反代", new Route("toggle"), []));
        }
        else if (enabled == 0)
        {
            Route go = NextRoute(ready); // 去添加或处理账号
            rows.Add(new HomeRow("relay", "ready_relay", "反代总开关", Yellow, "已开 · 还没有可用账号", "",
                NextButton(ready) is { Length: > 0 } text && go.Kind != "none" ? text : "去账号页", go.Kind == "none" ? new Route("accounts") : go, []));
        }
        else if (!relay.B("running"))
        {
            rows.Add(new HomeRow("relay", "ready_relay", "反代总开关", Yellow, "已开 · 等线路连上", "", "重新检测", new Route("recheck"), []));
        }
        else
        {
            rows.Add(new HomeRow("relay", "ready_relay", "反代总开关", Green, $"运行中 · 端口 {relay.I("port")}", "", "", new Route("none"), []));
        }

        return rows;
    }

    /// <summary>清单顶上的一句：几项要处理；全绿就说全部通过。</summary>
    /// <param name="rows">清单。</param>
    /// <returns>一句话。</returns>
    public static string HomeSummary(IReadOnlyList<HomeRow> rows) =>
        rows.Count == 0 ? "" : rows.Count(r => r.Light != Green) is var n and > 0 ? $"{n} 项要处理" : "全部通过";

    /// <summary>第一行没过的本机防护（“看防护项”要展开并滚到它）；全过返回 null。</summary>
    /// <param name="rows">清单。</param>
    /// <returns>行编号。</returns>
    public static string? FirstEnvProblem(IReadOnlyList<HomeRow> rows) => rows.FirstOrDefault(r => r.Group == "env" && r.Light != Green)?.Id;
}
