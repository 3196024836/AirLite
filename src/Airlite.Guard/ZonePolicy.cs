using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Airlite.Guard;

/// <summary>
/// 隔离浏览器的时区：一律跟出口走，不看也不改电脑的时区。
/// 先用出口核对查到的时区；Claude 检测页说“时区不一致”时，按检测页报出的 Claude 出口时区自动改正一次再测
/// （机场对 Claude 可能走另一个落地出口，它的时区和通用出口不一定一样）。
/// </summary>
internal static partial class ZonePolicy
{
    /// <summary>只信上次通过的时区；重测中的记录只使用单独保存的历史提示。</summary>
    /// <param name="check">节点检测记录。</param>
    /// <returns>同一次检测的出口与时区；旧版、失败或缺字段时返回空。</returns>
    internal static (string? Ip, string? Zone) NodeHint(JsonObject? check)
    {
        JsonNode? endpoint = check?["state"]?.GetValue<string>() switch
        {
            "passed" => check["exit"],
            "running" => check["priorExit"],
            _ => null,
        };
        if (endpoint is JsonObject obj && obj["ip"] is JsonValue ip && ip.TryGetValue(out string? address)
            && !string.IsNullOrWhiteSpace(address) && obj["timezone"] is JsonValue tz && tz.TryGetValue(out string? zone) && Valid(zone))
        {
            return (address, zone);
        }
        return default;
    }

    /// <summary>选浏览器时区（优先级从高到低）。</summary>
    /// <param name="manual">账号里手动填的时区（有就用它，不自动改）。</param>
    /// <param name="corrected">本次会话按检测页改正过的时区。</param>
    /// <param name="liveIp">本次核对到的出口 IP。</param>
    /// <param name="liveZone">本次核对到的出口时区。</param>
    /// <param name="boundIp">绑定的出口 IP。</param>
    /// <param name="boundZone">绑定时记下的时区（可能是检测页改正过的）。</param>
    /// <param name="country">出口国家（最后的兜底）。</param>
    /// <param name="node">该节点上次通过时的出口和时区。</param>
    /// <returns>IANA 时区名。</returns>
    public static string Pick(string? manual, string? corrected, string? liveIp, string? liveZone, string? boundIp, string? boundZone, string? country,
        (string? Ip, string? Zone) node = default)
    {
        if (Valid(manual))
        {
            return manual!;
        }

        if (Valid(corrected))
        {
            return corrected!;
        }

        if (Valid(boundZone) && !string.IsNullOrWhiteSpace(boundIp) && boundIp == liveIp)
        {
            return boundZone!; // 同一个出口：沿用上次检测页认可的时区
        }

        if (!string.IsNullOrWhiteSpace(liveIp) && node.Ip == liveIp && Valid(node.Zone))
        {
            return node.Zone!;
        }

        if (Valid(liveZone))
        {
            return liveZone!;
        }

        return Locale.TimezoneOf(country);
    }

    /// <summary>从检测页的时区说明里取 Claude 出口时区（例：“时区不一致 本地: America/New_York Claude出口: America/Los_Angeles”）。</summary>
    /// <param name="detail">检测页时区一行的原文。</param>
    /// <returns>IANA 时区名；认不出为 null。</returns>
    public static string? ClaudeZoneOf(string? detail)
    {
        if (detail is null)
        {
            return null;
        }

        Match match = ClaudeZonePattern().Match(detail); // 匹配
        return match.Success && Valid(match.Groups[1].Value) ? match.Groups[1].Value : null;
    }

    /// <summary>检测页说时区不一致时，要不要改正后重测。</summary>
    /// <param name="timezoneState">检测页时区结论（ok / bad / 其它）。</param>
    /// <param name="detail">时区一行的原文。</param>
    /// <param name="current">浏览器当前时区。</param>
    /// <param name="manual">手动时区（有就不改）。</param>
    /// <param name="retried">这一轮已经改正过一次。</param>
    /// <returns>改成的时区；不需要或不能改时为 null。</returns>
    public static string? Correction(string? timezoneState, string? detail, string current, string? manual, bool retried)
    {
        if (timezoneState != "bad" || Valid(manual) || retried)
        {
            return null;
        }

        string? zone = ClaudeZoneOf(detail); // 检测页报出的 Claude 出口时区
        return zone is not null && zone != current ? zone : null;
    }

    /// <summary>像不像 IANA 时区名（UTC，或 Area/City 且 Area 是 IANA 的大区）。
    /// 不用 TimeZoneInfo 查：Guard 开了 InvariantGlobalization，Windows 上查不到 IANA 名。</summary>
    /// <param name="zone">时区名。</param>
    /// <returns>是否可用。</returns>
    public static bool Valid(string? zone) =>
        zone is { Length: > 0 and < 64 } && (zone == "UTC" || IanaPattern().IsMatch(zone) && Areas.Contains(zone[..zone.IndexOf('/')]));

    private static readonly HashSet<string> Areas =
        ["Africa", "America", "Antarctica", "Arctic", "Asia", "Atlantic", "Australia", "Europe", "Indian", "Pacific", "Etc"]; // IANA 大区

    [GeneratedRegex(@"Claude\s*出口\s*[:：]\s*([A-Za-z]+(?:/[A-Za-z0-9_+\-]+){1,2}|UTC)")]
    private static partial Regex ClaudeZonePattern();

    [GeneratedRegex(@"^[A-Za-z]+(?:/[A-Za-z0-9_+\-]+){1,2}$")]
    private static partial Regex IanaPattern();
}
