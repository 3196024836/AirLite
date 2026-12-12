using System.Text.Json.Nodes;

using Airlite.Guard;

namespace Airlite.GuardUnit;

/// <summary>
/// 时区属性测试：任何出口国家 / 时区下，隔离浏览器最后报出的时区都等于 Claude 出口的时区。
/// 根因（0.5.1）：绑定出口不存时区、进入前用国家表兜底（美国一律 New_York），机场对 Claude 走的落地出口时区也可能不同。
/// </summary>
internal static class ZoneTests
{
    private static readonly string[] Zones =
    [
        "America/New_York", "America/Los_Angeles", "America/Chicago", "America/Denver", "America/Phoenix", "America/Anchorage",
        "Pacific/Honolulu", "America/Toronto", "America/Vancouver", "America/Sao_Paulo", "America/Argentina/Buenos_Aires",
        "America/Mexico_City", "Europe/London", "Europe/Berlin", "Europe/Paris", "Europe/Amsterdam", "Europe/Moscow",
        "Europe/Istanbul", "Asia/Tokyo", "Asia/Seoul", "Asia/Singapore", "Asia/Hong_Kong", "Asia/Taipei", "Asia/Shanghai",
        "Asia/Kolkata", "Asia/Dubai", "Asia/Bangkok", "Asia/Ho_Chi_Minh", "Asia/Jakarta", "Australia/Sydney", "Australia/Perth",
        "Pacific/Auckland", "Africa/Johannesburg", "UTC",
    ]; // 出口可能落在的时区

    private static readonly string?[] Countries = ["US", "JP", "DE", "GB", "SG", "HK", "TW", "KR", "CA", "AU", "BR", "AR", "ZA", null]; // 出口国家

    /// <summary>跑全部时区测试。</summary>
    /// <param name="check">断言。</param>
    public static void Run(Action<string, bool> check)
    {
        check("时区：认得检测页原文里的 Claude 出口时区",
            ZonePolicy.ClaudeZoneOf("时区不一致 本地: America/New_York Claude出口: America/Los_Angeles") == "America/Los_Angeles"
            && ZonePolicy.ClaudeZoneOf("时区不一致 本地：Asia/Shanghai Claude 出口：America/Argentina/Buenos_Aires") == "America/Argentina/Buenos_Aires"
            && ZonePolicy.ClaudeZoneOf("时区一致") is null && ZonePolicy.ClaudeZoneOf("Claude出口: Not/AZone") is null);
        check("时区：手动指定的不自动改", ZonePolicy.Correction("bad", "本地: A Claude出口: Asia/Tokyo", "Europe/Paris", "Europe/Paris", false) is null);
        check("时区：一轮只改一次", ZonePolicy.Correction("bad", "Claude出口: Asia/Tokyo", "Europe/Paris", null, true) is null);

        ExitInfo exit = new("203.0.113.11", "US", null, "lab", "America/Los_Angeles"); // 已确认的出口
        JsonArray items = [new JsonObject { ["state"] = "ok" }];
        JsonObject record = GuardCore.NodeCheckRecord(true, items, null, "", exit, 95);
        check("通过记录包含同一出口的时区", record["exit"]?["timezone"]?.GetValue<string>() == exit.Timezone);
        check("失败记录不带时区", GuardCore.NodeCheckRecord(false, items, null, "", exit, 95)["exit"]?["timezone"] is null);
        Random random = new(7312); // 可复现的节点缓存优先级测试
        bool consistent = true;
        for (int i = 0; i < 20_000; i++)
        {
            string liveIp = $"203.0.113.{random.Next(1, 255)}";
            string oldIp = random.Next(2) == 0 ? liveIp : "192.0.2.1";
            string? manual = random.Next(5) == 0 ? "Asia/Seoul" : null;
            string? corrected = random.Next(5) == 0 ? "Europe/London" : null;
            string? bound = random.Next(4) == 0 ? "Asia/Tokyo" : null;
            string? cached = random.Next(4) == 0 ? null : Zones[random.Next(Zones.Length)];
            string? live = random.Next(3) == 0 ? null : "Europe/Paris";
            string expected = manual ?? corrected ?? (oldIp == liveIp ? bound ?? cached : null) ?? live ?? "UTC";
            consistent &= ZonePolicy.Pick(manual, corrected, liveIp, live, oldIp, bound, null, (oldIp, cached)) == expected;
        }
        check("时区属性：20000 组手动、本轮修正、绑定、同出口节点、实测、兜底优先级", consistent);
        check("时区：空 IP、错误时区、失败结果都不能复用",
            ZonePolicy.Pick(null, null, "", "UTC", null, null, null, ("", "Asia/Tokyo")) == "UTC"
            && ZonePolicy.Pick(null, null, exit.Ip, "UTC", null, null, null, (exit.Ip, "wrong")) == "UTC"
            && ZonePolicy.NodeHint(new JsonObject { ["state"] = "failed", ["exit"] = record["exit"]!.DeepClone() }) == default);
        (int failures, string? example) = Property(fixedFlow: true, rounds: 20_000, seed: 20261211);
        check($"时区属性（20000 组随机出口）：浏览器时区最终 = Claude 出口时区，检测项通过{(example is null ? "" : "；反例 " + example)}", failures == 0);
        (int oldFailures, _) = Property(fixedFlow: false, rounds: 2_000, seed: 7);
        check($"时区属性对旧逻辑确实会失败（{oldFailures}/2000 组不一致）", oldFailures > 0);
    }

    /// <summary>
    /// 模拟一次进入：出口核对查到时区（可能查不到）→ 浏览器按策略定时区 → 检测页比对 Claude 出口时区 →
    /// Guard 判定，不一致就按检测页改正一次重测。
    /// </summary>
    /// <param name="fixedFlow">true 用新逻辑；false 用 0.5.1 的逻辑（绑定不存时区、国家表兜底、不改正）。</param>
    /// <param name="rounds">组数。</param>
    /// <param name="seed">随机种子。</param>
    /// <returns>(失败组数, 第一个反例)。</returns>
    private static (int Failures, string? Example) Property(bool fixedFlow, int rounds, int seed)
    {
        Random random = new(seed); // 随机源
        int failures = 0; // 失败组数
        string? example = null; // 第一个反例
        for (int i = 0; i < rounds; i++)
        {
            string? country = Countries[random.Next(Countries.Length)]; // 出口国家
            string liveIp = $"203.0.113.{random.Next(1, 255)}"; // 通用出口
            string? liveZone = random.Next(5) == 0 ? null : Zones[random.Next(Zones.Length)]; // 出口端点给的时区（有时查不到）
            string claudeZone = liveZone is not null && random.Next(3) > 0 ? liveZone : Zones[random.Next(Zones.Length)]; // Claude 看到的落地出口时区
            bool bound = random.Next(2) == 0; // 已绑定过
            string? boundIp = bound ? (random.Next(2) == 0 ? liveIp : "198.51.100.9") : null; // 绑定的出口
            string? boundZone = bound && random.Next(2) == 0 ? Zones[random.Next(Zones.Length)] : null; // 绑定时记下的时区

            string zone = fixedFlow
                ? ZonePolicy.Pick(null, null, liveIp, liveZone, boundIp, boundZone, country)
                : Locale.TimezoneOf(country); // 0.5.1：绑定不存时区，永远落到国家表
            bool retried = false; // 本轮改正过
            bool passed = false; // 时区一项通过
            for (int attempt = 0; attempt < 3; attempt++)
            {
                JsonObject readings = Page(zone, claudeZone); // 检测页读数
                (_, JsonArray items) = ClaudeCheck.Evaluate(readings, liveIp, 80);
                if (items.First(item => item!["id"]!.GetValue<string>() == "timezone")!["state"]!.GetValue<string>() == "ok")
                {
                    passed = true;
                    break;
                }

                string? next = fixedFlow
                    ? ZonePolicy.Correction(readings["timezone"]?.GetValue<string>(), readings["timezoneDetail"]?.GetValue<string>(), zone, null, retried)
                    : null; // 改正后的时区
                if (next is null)
                {
                    break;
                }

                retried = true;
                zone = next;
            }

            if (!passed || zone != claudeZone)
            {
                failures++;
                example ??= $"国家 {country ?? "?"}，出口时区 {liveZone ?? "查不到"}，Claude 出口时区 {claudeZone}，浏览器 {zone}";
            }
        }

        return (failures, example);
    }

    /// <summary>检测页（ip.net.coffee/claude/ 同款）对时区一行的结论和原文。</summary>
    /// <param name="browserZone">浏览器时区。</param>
    /// <param name="claudeZone">Claude 出口时区。</param>
    /// <returns>读数（其余各项都是好的）。</returns>
    private static JsonObject Page(string browserZone, string claudeZone)
    {
        JsonObject readings = new()
        {
            ["ip"] = "203.0.113.11", ["score"] = 95, ["region"] = "ok", ["dns"] = "safe", ["webrtc"] = "safe", ["claude"] = "ok",
        }; // 读数
        if (browserZone == claudeZone)
        {
            readings["timezone"] = "ok";
        }
        else
        {
            readings["timezone"] = "bad";
            readings["timezoneDetail"] = $"时区不一致 本地: {browserZone} Claude出口: {claudeZone}";
        }

        return readings;
    }
}
