using System.Text.Json.Nodes;

namespace Airlite.Guard;

/// <summary>
/// Claude 检测站判定（D12）：浏览器在工作区自己的线路里打开检测页，抓取页面上的读数交给 Guard，由 Guard 按固定标准判定。
/// 读数缺一项就是“无法判定”，和“不通过”一样不放行。浏览器只负责读，不负责判。
/// </summary>
internal static class ClaudeCheck
{
    public const string DefaultUrl = "https://ip.net.coffee/claude/"; // 默认检测站
    public const int DefaultMinScore = 80; // 默认最低纯净度分数
    public const int TimeoutMs = 45_000; // 等浏览器交读数的上限（含页面加载）

    /// <summary>检测项（顺序即显示顺序）和每项的要求：判定和首页“还没检测”的占位共用这一份。分数的要求按 minScore 另填。</summary>
    private static readonly (string Id, string Title, string Need)[] Template =
    [
        ("ip", "检测站看到的 IP", "能读到 IP"), ("score", "纯净度", "≥ 80 分"), ("region", "地区", "Claude 支持的地区"),
        ("dns", "DNS 泄露", "不泄露"), ("webrtc", "WebRTC 泄露", "不泄露"), ("claude", "claude.ai 可达", "能访问"),
        ("timezone", "时区一致", "浏览器时区和 IP 所在地一致"),
    ];

    /// <summary>还没检测过时的各项占位（首页照样逐项列出）。</summary>
    /// <returns>各项，state = pending。</returns>
    public static JsonArray Pending() => new(Template.Select(t => (JsonNode)new JsonObject
    {
        ["id"] = t.Id, ["title"] = t.Title, ["state"] = "pending", ["evidence"] = "还没检测", ["need"] = t.Need,
    }).ToArray());

    /// <summary>判定。</summary>
    /// <param name="readings">浏览器抓到的读数。</param>
    /// <param name="exitIp">工作区核对过的出口 IP。</param>
    /// <param name="minScore">最低分。</param>
    /// <returns>(结论：true 通过 / false 不通过 / null 无法判定, 各项)。</returns>
    public static (bool? Passed, JsonArray Items) Evaluate(JsonObject readings, string? exitIp, int minScore)
    {
        JsonArray items = []; // 各项
        bool anyFail = false; // 有不通过
        bool anyUnknown = false; // 有读不到

        void Add(string id, bool? ok, string evidence)
        {
            (string Id, string Title, string Need) template = Template.First(t => t.Id == id); // 这一项的名字和要求
            anyFail |= ok == false;
            anyUnknown |= ok is null;
            items.Add(new JsonObject
            {
                ["id"] = id,
                ["title"] = template.Title,
                ["state"] = ok switch { true => "ok", false => "fail", null => "unknown" },
                ["evidence"] = evidence, // 实测
                ["need"] = id == "score" ? $"≥ {minScore} 分" : template.Need, // 要求
            });
        }

        string? ip = Text(readings, "ip"); // 检测站看到的 IP
        // 只要求读到 IP：机场常对 Claude 走另一个落地出口（和通用出口 IP 不同），这不是泄露。
        // 线路隔离由 WFP 保证（浏览器只能走本工作区的 Mihomo）；真走了国内直连会被“地区”一项拦下。
        Add("ip", ip is null ? null : true, ip is null ? "页面没给出 IP"
            : ip == exitIp || exitIp is null ? ip : $"{ip}（机场给 Claude 走的落地出口，和通用出口 {exitIp} 不同，正常）");

        int? score = readings["score"] is JsonValue value && value.TryGetValue(out int number) ? number : null; // 分数
        Add("score", score is null ? null : score >= minScore, score is null ? "页面没给出分数" : $"{score} 分（要求 ≥ {minScore}）");

        Add("region", Flag(readings, "region", "ok", "restricted"), Text(readings, "region") switch
        {
            "ok" => "Claude 支持的地区",
            "restricted" => "Claude 不支持的地区",
            _ => "页面没给出地区结论",
        });
        Add("dns", Flag(readings, "dns", "safe", "leak"), Describe(readings, "dns", "未检测到泄露", "可能泄露"));
        Add("webrtc", Flag(readings, "webrtc", "safe", "leak"), Describe(readings, "webrtc", "未检测到泄露", "可能泄露"));
        Add("claude", Flag(readings, "claude", "ok", "blocked"), Describe(readings, "claude", "能访问", "不可访问"));
        Add("timezone", Flag(readings, "timezone", "ok", "bad"), Describe(readings, "timezone", "浏览器时区和 IP 所在地一致", "时区不一致"));

        bool? passed = anyFail ? false : anyUnknown ? null : true; // 结论
        return (passed, items);
    }

    /// <summary>失败项的一句话汇总（锁定原因用）。</summary>
    /// <param name="passed">结论。</param>
    /// <param name="items">各项。</param>
    /// <returns>原因。</returns>
    public static string Summary(bool? passed, JsonArray items)
    {
        IEnumerable<string> bad = items.Select(i => i!.AsObject())
            .Where(i => i["state"]!.GetValue<string>() != "ok")
            .Select(i => $"{i["title"]}：{i["evidence"]}"); // 没过的项
        return passed switch
        {
            true => "Claude 检测通过",
            false => $"Claude 检测未通过：{string.Join("；", bad)}",
            null => $"Claude 检测无法判定：{string.Join("；", bad)}",
        };
    }

    /// <summary>取文本读数。</summary>
    private static string? Text(JsonObject readings, string key) =>
        readings[key] is JsonValue value && value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;

    /// <summary>二值读数：好值为 true、坏值为 false、其它（含缺失）为 null。</summary>
    private static bool? Flag(JsonObject readings, string key, string good, string bad) => Text(readings, key) switch
    {
        var t when t == good => true,
        var t when t == bad => false,
        _ => null,
    };

    /// <summary>二值读数的说明。</summary>
    private static string Describe(JsonObject readings, string key, string good, string bad) => Flag(readings, key, KeyGood(key), KeyBad(key)) switch
    {
        true => good,
        false => bad + (Text(readings, key + "Detail") is { } detail ? $"（{detail}）" : ""),
        null => "页面没给出结论",
    };

    private static string KeyGood(string key) => key switch { "claude" => "ok", "timezone" => "ok", _ => "safe" };

    private static string KeyBad(string key) => key switch { "claude" => "blocked", "timezone" => "bad", _ => "leak" };
}
