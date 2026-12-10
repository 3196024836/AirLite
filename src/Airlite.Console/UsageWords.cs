namespace AirLite.Gui;

/// <summary>额度卡上的人话（纯函数，不碰界面，单元测试直接链接这个文件）。</summary>
internal static class UsageWords
{
    /// <summary>重置时间说人话：一小时内写“N 分钟后刷新”，一天内写“N 小时 M 分后刷新”，一周内写“周几 HH:mm 刷新”，更远写日期。</summary>
    /// <param name="iso">ISO 时间；解析不了原样返回。</param>
    /// <returns>文字。</returns>
    public static string Reset(string iso) =>
        DateTimeOffset.TryParse(iso, out DateTimeOffset at) ? Reset(at - DateTimeOffset.Now, at.LocalDateTime) : iso;

    /// <summary>重置时间说人话。</summary>
    /// <param name="left">还剩多久。</param>
    /// <param name="local">重置时刻（本地）。</param>
    /// <returns>文字。</returns>
    public static string Reset(TimeSpan left, DateTime local)
    {
        if (left <= TimeSpan.Zero)
        {
            return "马上刷新";
        }

        if (left < TimeSpan.FromHours(1))
        {
            return $"{Math.Max(1, (int)Math.Ceiling(left.TotalMinutes))} 分钟后刷新";
        }

        if (left < TimeSpan.FromHours(24))
        {
            return left.Minutes == 0 ? $"{(int)left.TotalHours} 小时后刷新" : $"{(int)left.TotalHours} 小时 {left.Minutes} 分后刷新";
        }

        return left < TimeSpan.FromDays(7) ? $"周{"日一二三四五六"[(int)local.DayOfWeek]} {local:HH:mm} 刷新" : $"{local:M月d日 HH:mm} 刷新";
    }
}
