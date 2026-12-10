using System.Globalization;
using System.Text.Json.Nodes;

namespace AirLite.Gui;

/// <summary>一条快到期的提醒：哪个工作区、什么到期、哪天、还剩几天（负数 = 已过期）。</summary>
/// <param name="WorkspaceId">工作区 id。</param>
/// <param name="Name">工作区名字。</param>
/// <param name="Kind">种类：renew（续费）、resets（重置次数）、fableResets（Fable 重置次数）。</param>
/// <param name="Label">界面上显示的短名。</param>
/// <param name="Date">到期日 yyyy-MM-dd。</param>
/// <param name="Days">距今天数，负数已过期。</param>
internal sealed record ExpiryItem(string WorkspaceId, string Name, string Kind, string Label, string Date, int Days)
{
    /// <summary>一句话描述，如“续费 2026-12-10（明天）”。</summary>
    public string Text => $"{Label} {Date}（{Describe(Days)}）";

    /// <summary>把天数翻成人话。</summary>
    /// <param name="days">距今天数。</param>
    /// <returns>人话。</returns>
    private static string Describe(int days) => days switch
    {
        < 0 => $"已过 {-days} 天",
        0 => "今天",
        1 => "明天",
        _ => $"{days} 天后",
    };
}

/// <summary>从工作区配置里找出“续费日”和“重置次数到期日”落在提醒天数内（含已过期）的项目；总览红条和系统通知共用。</summary>
internal static class Expiry
{
    /// <summary>日期格式。</summary>
    public const string DateFormat = "yyyy-MM-dd"; // 日期格式

    /// <summary>收集快到期的项目，按剩余天数从小到大排。</summary>
    /// <param name="configs">工作区配置。</param>
    /// <param name="warnDays">提前几天提醒（0 = 只提醒当天和已过期）。</param>
    /// <returns>提醒列表。</returns>
    public static List<ExpiryItem> Collect(IEnumerable<JsonObject> configs, int warnDays)
    {
        List<ExpiryItem> items = []; // 结果
        DateTime today = DateTime.Today; // 今天
        foreach (JsonObject config in configs)
        {
            if (Snapshot.IsDiscarded(config))
            {
                continue;
            }

            JsonObject? billing = config.O("billing"); // 账单
            Add(items, config, "renew", "续费", billing.S("renewAt"), today, warnDays);
            if (billing.I("resets") > 0)
            {
                Add(items, config, "resets", "重置次数到期", billing.S("resetsExpireAt"), today, warnDays);
            }

            Add(items, config, "fableResets", "Fable 重置次数到期", billing.S("fableResetsExpireAt"), today, warnDays);
        }

        return items.OrderBy(i => i.Days).ToList();
    }

    /// <summary>日期有效且在提醒天数内就加一条。</summary>
    /// <param name="items">结果列表。</param>
    /// <param name="config">工作区配置。</param>
    /// <param name="kind">种类。</param>
    /// <param name="label">短名。</param>
    /// <param name="date">到期日文字。</param>
    /// <param name="today">今天。</param>
    /// <param name="warnDays">提前天数。</param>
    private static void Add(List<ExpiryItem> items, JsonObject config, string kind, string label, string date, DateTime today, int warnDays)
    {
        if (!DateTime.TryParseExact(date, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime parsed))
        {
            return;
        }

        int days = (int)(parsed.Date - today).TotalDays; // 剩余天数
        if (days <= warnDays)
        {
            items.Add(new ExpiryItem(config.S("id"), config.S("name"), kind, label, date, days));
        }
    }

    /// <summary>把续费日往后推一个月（“已续费”按钮用）；原日期无效时从今天算。</summary>
    /// <param name="renewAt">原续费日。</param>
    /// <returns>新续费日 yyyy-MM-dd。</returns>
    public static string NextRenew(string renewAt)
    {
        DateTime from = DateTime.TryParseExact(renewAt, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime parsed)
            ? parsed
            : DateTime.Today; // 起点
        return from.AddMonths(1).ToString(DateFormat, CultureInfo.InvariantCulture);
    }
}
