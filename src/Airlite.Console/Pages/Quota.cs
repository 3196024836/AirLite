using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;

namespace AirLite.Gui.Pages;

/// <summary>
/// 额度：账号卡和账号详情共用的 5 小时 / 7 天用量条、重置时间，以及 relay.usage 的缓存。
/// Guard 端 60 秒限流，反代没运行时只给缓存；这里只存最近一次拿到的结果。
/// </summary>
internal static class Quota
{
    /// <summary>两个额度窗口：键、显示名。</summary>
    private static readonly (string Key, string Label)[] Windows = [("fiveHour", "5 小时"), ("sevenDay", "7 天")]; // 窗口

    /// <summary>工作区 id → 额度条目。</summary>
    private static Dictionary<string, List<JsonObject>> byWorkspace = []; // 缓存

    /// <summary>某个工作区下某个 Claude 账号的额度；没有为 null。</summary>
    /// <param name="workspace">工作区 id。</param>
    /// <param name="name">Claude 账号名。</param>
    /// <returns>额度条目。</returns>
    public static JsonObject? Of(string workspace, string name) =>
        byWorkspace.GetValueOrDefault(workspace)?.FirstOrDefault(u => u.S("name") == name);

    /// <summary>拉一次额度。</summary>
    /// <returns>拿到了返回 true（调用方再重画）。</returns>
    public static async Task<bool> RefreshAsync()
    {
        if (await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "relay.usage", ["refresh"] = true }) is not JsonObject data)
        {
            return false;
        }

        byWorkspace = data.Arr("items").GroupBy(i => i.S("workspace")).ToDictionary(g => g.Key, g => g.ToList());
        return true;
    }

    /// <summary>一个 Claude 账号的额度块：（多个账号时）邮箱，再两条用量条，各带重置时间。</summary>
    /// <param name="account">relay.status 里的 Claude 账号。</param>
    /// <param name="q">额度；没有为 null。</param>
    /// <param name="named">显示邮箱和供额度状态（详情页、反代页，或一张卡上绑了多个 Claude 账号时）；账号卡片只显示用量和重置时间，问题交给红色「!」。</param>
    /// <returns>一块。</returns>
    public static StackPanel Block(JsonObject account, JsonObject? q, bool named)
    {
        StackPanel box = new(); // 一块
        string email = account.S("email").Length > 0 ? account.S("email") : account.S("name"); // 邮箱
        if (named)
        {
            DockPanel title = new() { Margin = new Thickness(0, 0, 0, 4) }; // 标题行
            if (account.B("disabled"))
            {
                Border off = Kit.Pill("暂停供额度", Tone.Warn); // 停用（原因多种：线路没开、额度到线、有事要处理）
                off.ToolTip = "这个账号现在不给反代供额度：线路没开、额度到了停止线，或账号有事要处理（看账号详情）";
                DockPanel.SetDock(off, Dock.Right);
                title.Children.Add(off);
            }

            TextBlock who = Ui.Text(email, 12, Tone.Muted); // 邮箱
            who.TextTrimming = TextTrimming.CharacterEllipsis;
            who.VerticalAlignment = VerticalAlignment.Center;
            title.Children.Add(who);
            box.Children.Add(title);
        }

        foreach ((string key, string label) in Windows)
        {
            JsonObject? window = q.O(key); // 这一窗口
            double? percent = window?["percent"] is JsonValue v && v.TryGetValue(out double p) ? p : null; // 百分比
            string reset = window.S("resetsAt"); // 重置时间
            box.Children.Add(Kit.Usage(label, percent, reset.Length > 0 ? UsageWords.Reset(reset) : " ", $"{account.S("name")}/{key}")); // 没有重置时间也占一行，卡片等高
        }

        if (q.S("error").Length > 0)
        {
            TextBlock error = Ui.Text(q.S("error"), 12, Tone.Warn); // 一句话原因（Guard 已译成人话）
            error.TextTrimming = TextTrimming.CharacterEllipsis;
            string at = q.S("at"); // 上次读到的时间
            error.ToolTip = (q.S("errorDetail").Length > 0 ? q.S("errorDetail") : q.S("error"))
                + (DateTime.TryParse(at, out DateTime read) ? $"；上面是 {read:M月d日 HH:mm} 的读数" : "");
            box.Children.Add(error);
        }
        else if (q is null)
        {
            box.Children.Add(Ui.Text("还没有额度数据（反代运行时每分钟刷新）", 12, Tone.Faint));
        }

        Ui.Ids(box, "quota_" + account.S("name"), email);
        return box;
    }
}
