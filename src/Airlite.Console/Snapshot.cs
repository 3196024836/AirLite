using System.Text.Json.Nodes;

namespace AirLite.Gui;

/// <summary>每次轮询得到的一份快照：Guard 的 status 加上工作区配置列表。</summary>
internal sealed class Snapshot
{
    /// <summary>status 响应的 data。</summary>
    public JsonObject Status { get; }

    /// <summary>workspace.list 返回的全部工作区配置（含已放弃的）。</summary>
    public List<JsonObject> Configs { get; }

    /// <summary>relay.status 的 data；没取到为 null。</summary>
    public JsonObject? Relay { get; }

    /// <summary>快照指纹（不含每秒都变的计时字段），用来判断界面要不要重画。</summary>
    public string Key { get; }

    /// <summary>创建快照。</summary>
    /// <param name="status">status 的 data。</param>
    /// <param name="configs">工作区配置。</param>
    /// <param name="relay">relay.status 的 data。</param>
    public Snapshot(JsonObject status, List<JsonObject> configs, JsonObject? relay = null)
    {
        Status = status;
        Configs = configs;
        Relay = relay;
        JsonObject copy = JsonNode.Parse(status.ToJsonString())!.AsObject(); // 去掉易变字段的副本
        foreach (JsonNode? item in copy["workspaces"] as JsonArray ?? [])
        {
            (item as JsonObject)?.Remove("leaseRemainingMs");
        }

        copy.Remove("leaseRemainingMs");
        copy.Remove("lastRenewAgoMs");
        copy.Remove("rulesCheckedAgoMs");
        (copy["env"] as JsonObject)?.Remove("nextCheckInMs");
        Key = copy.ToJsonString() + "|" + string.Join("|", configs.Select(c => c.ToJsonString())) + "|" + relay?.ToJsonString();
    }

    /// <summary>优先显示正在阻断的会话，其次是已结束、仍需处理的账号检测。</summary>
    public (string Id, string Name, string Reason, bool ShowGate)? AccountIssue
    {
        get
        {
            foreach (JsonObject account in Configs.Where(c => !IsDiscarded(c)))
            {
                string id = account.S("id");
                Gate gate = GateLogic.Decide(Status, id, true);
                if (gate is Gate.Fail or Gate.Fused)
                {
                    JsonObject? state = gate == Gate.Fail ? Session(id) : Status.O("lastStops").O(id);
                    string reason = state.S("reason");
                    return (id, account.S("name"), reason.Length > 0 ? reason : GateLogic.TextOf(gate), true);
                }
            }

            foreach (JsonObject item in Relay.O("ready").Arr("accounts"))
            {
                if (item.S("light") != "red" || item.B("claudeChecking") || Config(item.S("id")) is not { } config || IsDiscarded(config)) continue;
                string reason = item.Texts("problems").FirstOrDefault() ?? item.O("next").S("text");
                return (item.S("id"), config.S("name"), reason, false);
            }

            return null;
        }
    }

    public int AuthorizedCount => Relay.O("ready").Arr("accounts").Count(a => a.B("loggedIn") && a.B("relayOn"));

    public static string Authorization(JsonObject? account)
    {
        if (account.B("loggedIn") && account.B("relayOn"))
        {
            return "已授权";
        }
        return account.B("loggedIn") ? "待授权" : "未登录";
    }

    /// <summary>全局警报（规则被外部改了等）；没有返回 null。</summary>
    public JsonObject? Alert => Status.O("alert");

    /// <summary>当前打开（有会话）的工作区状态。</summary>
    public List<JsonObject> Sessions => Status.Arr("workspaces");

    /// <summary>取某工作区的会话状态；没打开返回 null。</summary>
    /// <param name="id">工作区 id。</param>
    /// <returns>会话状态。</returns>
    public JsonObject? Session(string id) => Sessions.FirstOrDefault(s => s.S("id") == id);

    /// <summary>会话有没有浏览器（只开线路的会话给反代用，没有浏览器）。</summary>
    /// <param name="session">会话状态；null 表示没打开。</param>
    /// <returns>有浏览器返回 true。</returns>
    public static bool HasBrowser(JsonObject? session) => session is not null && !session.B("lineOnly");

    /// <summary>开着浏览器的会话数（不算只开线路的）。</summary>
    public int BrowserCount => Sessions.Count(s => HasBrowser(s) && s.S("state") == "Open" && s.I("browserPid") > 0);

    /// <summary>取某工作区配置。</summary>
    /// <param name="id">工作区 id。</param>
    /// <returns>配置；没有返回 null。</returns>
    public JsonObject? Config(string id) => Configs.FirstOrDefault(c => c.S("id") == id);

    /// <summary>是不是已放弃的工作区。</summary>
    /// <param name="config">工作区配置。</param>
    /// <returns>已放弃返回 true。</returns>
    public static bool IsDiscarded(JsonObject config) => config.S("status") == "discarded";

    /// <summary>把会话状态翻成界面上的文字和颜色。</summary>
    /// <param name="session">会话状态；null 表示没打开。</param>
    /// <returns>状态文字和状态色（检测中统一琥珀色，含 Claude 检测）。</returns>
    public static (string Text, Tone Tone) Describe(JsonObject? session)
    {
        if (session is null)
        {
            return ("已关闭", Tone.Idle);
        }

        if (session.B("needsAck"))
        {
            return ("要你处理", Tone.Bad);
        }

        return session.S("state") switch
        {
            "Open" => ("已放行", Tone.Ok),
            "Verifying" => ("检测中", Tone.Warn),
            "Checking" => ("Claude 检测中", Tone.Warn),
            "Locked" => ("已锁定", Tone.Idle),
            string other => (other.Length == 0 ? "未知" : other, Tone.Idle),
        };
    }
}
