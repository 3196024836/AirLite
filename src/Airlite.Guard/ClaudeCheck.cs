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

        void Add(string id, string title, bool? ok, string evidence)
        {
            anyFail |= ok == false;
            anyUnknown |= ok is null;
            items.Add(new JsonObject
            {
                ["id"] = id,
                ["title"] = title,
                ["state"] = ok switch { true => "ok", false => "fail", null => "unknown" },
                ["evidence"] = evidence,
            });
        }

        string? ip = Text(readings, "ip"); // 检测站看到的 IP
        Add("ip", "检测站看到的 IP", ip is null ? null : ip == exitIp, ip is null ? "页面没给出 IP" : ip == exitIp ? ip : $"{ip}，和出口 {exitIp} 不一致");

        int? score = readings["score"] is JsonValue value && value.TryGetValue(out int number) ? number : null; // 分数
        Add("score", "纯净度", score is null ? null : score >= minScore, score is null ? "页面没给出分数" : $"{score} 分（要求 ≥ {minScore}）");

        Add("region", "地区", Flag(readings, "region", "ok", "restricted"), Text(readings, "region") switch
        {
            "ok" => "Claude 支持的地区",
            "restricted" => "Claude 不支持的地区",
            _ => "页面没给出地区结论",
        });
        Add("dns", "DNS 泄露", Flag(readings, "dns", "safe", "leak"), Describe(readings, "dns", "未检测到泄露", "可能泄露"));
        Add("webrtc", "WebRTC 泄露", Flag(readings, "webrtc", "safe", "leak"), Describe(readings, "webrtc", "未检测到泄露", "可能泄露"));
        Add("claude", "claude.ai 可达", Flag(readings, "claude", "ok", "blocked"), Describe(readings, "claude", "能访问", "不可访问"));
        Add("timezone", "时区一致", Flag(readings, "timezone", "ok", "bad"), Describe(readings, "timezone", "浏览器时区和 IP 所在地一致", "时区不一致"));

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
