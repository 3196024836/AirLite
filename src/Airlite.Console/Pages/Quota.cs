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

    /// <summary>一条用量条最窄多宽（卡片里放得下两条才并排）。</summary>
    private const double UsageMin = 260;

    /// <summary>两条用量条并排时中间的空隙（比卡片间距宽，免得左条的百分比和右条标题挤在一起）。</summary>
    private const double UsageGap = 32;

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
    /// <param name="compact">紧凑（账号卡）：每个窗口一行细条，重置时间放悬停提示。</param>
    /// <returns>一块。</returns>
    public static StackPanel Block(JsonObject account, JsonObject? q, bool named, bool compact = false)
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

        // 两条用量条：卡片宽到放得下两条（每条不窄于 UsageMin）就左右并排，免得宽屏上一条拉满整张卡、右边全是空白
        System.Windows.Controls.Primitives.UniformGrid bars = new() { Columns = 1, Margin = new Thickness(-UsageGap / 2, 0, -UsageGap / 2, 0) }; // 用量条
        bars.SizeChanged += (_, e) =>
        {
            if (e.WidthChanged && !compact)
            {
                bars.Columns = Math.Clamp((int)(e.NewSize.Width / (UsageMin + UsageGap)), 1, Windows.Length); // 每格 = 条宽 + 两侧各半个空隙
            }
        };
        foreach ((string key, string label) in Windows)
        {
            JsonObject? window = q.O(key); // 这一窗口
            double? percent = window?["percent"] is JsonValue v && v.TryGetValue(out double p) ? p : null; // 百分比
            string reset = window.S("resetsAt").Length > 0 ? UsageWords.Reset(window.S("resetsAt")) : " "; // 重置时间（没有也占一行，卡片等高）
            string slot = $"{account.S("name")}/{key}"; // 稳定键
            FrameworkElement bar = compact ? Kit.UsageLine(label, percent, reset, slot) : Kit.Usage(label, percent, reset, slot); // 一条
            bar.Margin = new Thickness(UsageGap / 2, bar.Margin.Top, UsageGap / 2, bar.Margin.Bottom);
            bars.Children.Add(bar);
            if (compact) break; // 账号卡仅显示 5 小时，两个窗口的详情都在账号页
        }

        box.Children.Add(bars);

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
