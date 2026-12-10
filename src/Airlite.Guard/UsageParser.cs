using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Airlite.Guard;

/// <summary>
/// 解析 Anthropic 用量接口（/api/oauth/usage）的回复：five_hour、seven_day 各有 utilization（0–100）和 resets_at。
/// 纯函数，单元测试直接测；认不出的字段一律当没有，不抛。
/// </summary>
internal static class UsageParser
{
    /// <summary>解析回复正文。</summary>
    /// <param name="body">JSON 正文。</param>
    /// <returns>{ fiveHour: { percent, resetsAt }, sevenDay: { percent, resetsAt } }，缺的项为 null。</returns>
    public static JsonObject Parse(string body)
    {
        JsonObject? root; // 根
        try
        {
            root = JsonNode.Parse(body) as JsonObject;
        }
        catch (JsonException)
        {
            root = null;
        }

        return new JsonObject
        {
            ["fiveHour"] = Window(root?["five_hour"]),
            ["sevenDay"] = Window(root?["seven_day"]),
        };
    }

    /// <summary>查不到额度时给卡片看的一句话（原始状态码另放 errorDetail，只进悬停提示）。</summary>
    /// <param name="status">上游状态码；0 = 没连上。</param>
    /// <returns>简短说明。</returns>
    public static string Explain(int status) => status switch
    {
        401 or 403 => "登录过期了，到账号详情重新登录",
        429 => "查得太勤，过一会儿自动再查",
        _ => "暂时没连上 Claude，稍后自动再查",
    };

    /// <summary>解析一个时间窗。</summary>
    /// <param name="node">窗口节点。</param>
    /// <returns>{ percent, resetsAt } 或 null。</returns>
    private static JsonObject? Window(JsonNode? node)
    {
        if (node is not JsonObject window || !double.TryParse(window["utilization"]?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double percent))
        {
            return null;
        }

        string? resets = window["resets_at"]?.ToString(); // 恢复时间
        return new JsonObject
        {
            ["percent"] = Math.Clamp(percent, 0, 100),
            ["resetsAt"] = DateTimeOffset.TryParse(resets, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset at)
                ? at.ToString("O", CultureInfo.InvariantCulture)
                : null,
        };
    }
}
