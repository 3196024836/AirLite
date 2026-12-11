using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AirLite.Gui.Pages;

/// <summary>
/// 订阅页的一个节点：标题行（状态图标 + 名字 + 一句原因 + 状态字，右边延迟）整块可点展开；
/// 展开后是出口、基础五步、Claude 七项（实测 · 要求 · 修法），住宅节点多一个删除按钮。展开内容第一次打开才建。
/// 跨刷新复用，状态变了才播动画。
/// </summary>
internal sealed class NodeView
{
    /// <summary>延迟条满格对应的毫秒数。</summary>
    private const double BarFullMs = 250;

    /// <summary>延迟条宽度（像素）。</summary>
    private const double BarWidth = 64;

    private readonly string id; // 节点 id
    private readonly string key; // 自动化编号用的短键
    private readonly CheckRow head; // 标题行
    private readonly StackPanel body = new() { Margin = new Thickness(40, 0, 0, 8) }; // 展开内容
    private readonly TextBlock ms = new() { FontSize = 12, Width = 72, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center }; // 延迟字
    private readonly ScaleTransform fill = new(0, 1); // 延迟条长度
    private readonly Border bar = new() { Height = 4, CornerRadius = new CornerRadius(2), RenderTransformOrigin = new Point(0, 0.5) }; // 延迟条
    private readonly StackPanel latency = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center }; // 延迟（条 + 字）
    private readonly Fold fold; // 可展开
    private readonly Func<string, string, Task> deleteResidential; // 删住宅 IP
    private CheckRow[] steps = []; // 五步（展开后才有）
    private CheckRow[] items = []; // 七项（展开后才有）
    private TextBlock? exitLine; // 出口行
    private TextBlock? reasonLine; // 结论行
    private JsonObject node; // 最新节点数据
    private NodeLive.Row row; // 最新显示内容

    /// <summary>建一个节点行。</summary>
    /// <param name="node">节点。</param>
    /// <param name="index">序号（自动化编号用，节点 id 可能很长）。</param>
    /// <param name="deleteResidential">删除住宅 IP（节点 id、节点名）。</param>
    public NodeView(JsonObject node, int index, Func<string, string, Task> deleteResidential)
    {
        this.node = node;
        this.deleteResidential = deleteResidential;
        id = node.S("id");
        key = "n" + index;
        string tag = node.S("tag"); // 住宅标签
        string title = (tag.Length > 0 ? tag + " · " : "") + node.S("name"); // 名字
        head = new CheckRow(key, title, "subs", "node_");
        Grid track = new() { Width = BarWidth, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 8, 0) }; // 延迟槽
        track.Children.Add(new Border { Height = 4, CornerRadius = new CornerRadius(2) }.Paint(Border.BackgroundProperty, "LineBrush"));
        bar.RenderTransform = fill;
        track.Children.Add(bar);
        ms.Paint(TextBlock.FontFamilyProperty, "FontMono");
        latency.Children.Add(track);
        latency.Children.Add(ms);
        Ui.Ids(latency, "latency_" + key, "");
        DockPanel headRow = new(); // 标题行：延迟也在可点区域里，整行一个焦点框
        DockPanel.SetDock(latency, Dock.Right);
        headRow.Children.Add(latency);
        headRow.Children.Add(head.Box);
        fold = new Fold(headRow, body, "node_" + key, node.S("name"));
        fold.Toggled += open =>
        {
            if (open)
            {
                Fill();
            }
        };
        row = NodeLive.Of(node, null);
        Root = fold.Root;
    }

    /// <summary>整块。</summary>
    public FrameworkElement Root { get; }

    /// <summary>节点 id。</summary>
    public string Id => id;

    /// <summary>按最新数据和检测进度更新。</summary>
    /// <param name="next">节点（lines.list）。</param>
    /// <param name="status">lines.checkStatus（没有为 null）。</param>
    /// <returns>显示内容（页面拿去排序和计数）。</returns>
    public NodeLive.Row Update(JsonObject next, JsonNode? status)
    {
        node = next;
        row = NodeLive.Of(next, status);
        string state = row.Phase switch
        {
            NodeLive.Passed => "ok",
            NodeLive.Failed => "fail",
            NodeLive.Running => "running",
            _ => "wait",
        }; // 图标状态
        string sub = row.Note.Length > 0 ? row.Note : row.Phase == NodeLive.Pending ? node.S("type") + " · 还没做完整检测" : node.S("type"); // 一句话
        head.Update(state, sub.Split('\n')[0], row.Word);
        if (body.Children.Count > 0)
        {
            Fill();
        }

        return row;
    }

    /// <summary>更新延迟。</summary>
    /// <param name="ok">通没通；null 是没测或 UDP。</param>
    /// <param name="latencyMs">毫秒。</param>
    /// <param name="detail">说明。</param>
    /// <param name="tested">测过。</param>
    public void Latency(bool? ok, double latencyMs, string detail, bool tested)
    {
        (string text, string level) = tested ? NodeFilter.Latency(ok, latencyMs, detail) : ("未测", "none"); // 文字和档位
        Tone tone = level switch { "ok" => Tone.Ok, "warn" => Tone.Warn, "bad" => Tone.Bad, _ => Tone.Faint }; // 颜色
        ms.Text = text;
        ms.ToolTip = detail.Length > 0 ? detail : null;
        ms.Paint(TextBlock.ForegroundProperty, (level == "bad" ? Tone.Bad : level == "none" ? Tone.Faint : Tone.Ink_).Ink);
        bar.Paint(Border.BackgroundProperty, tone.Ink);
        double scale = ok == true ? Math.Clamp(latencyMs / BarFullMs, 0.05, 1) : 0; // 条长
        Motion.To(fill, ScaleTransform.ScaleXProperty, scale, Motion.State, Motion.Out);
        Ui.Ids(latency, "latency_" + key, "延迟：" + text);
    }

    /// <summary>建（或刷新）展开内容。</summary>
    private void Fill()
    {
        if (body.Children.Count == 0)
        {
            exitLine = Ui.Text("", 12, Tone.Muted);
            exitLine.Margin = new Thickness(0, 4, 0, 4);
            body.Children.Add(exitLine);
            steps = NetCheckView.BaseSteps.Select(s => new CheckRow(s.Id, s.Title, "subs", $"{key}_step_")).ToArray();
            foreach (CheckRow r in steps)
            {
                body.Children.Add(r.Box);
            }

            TextBlock itemsTitle = Ui.Text("Claude 环境七项", 13, Tone.Ink_, true); // 七项标题
            itemsTitle.Margin = new Thickness(0, 12, 0, 0);
            body.Children.Add(itemsTitle);
            items = NetCheckView.ClaudeItems.Select(s => new CheckRow(s.Id, s.Title, "subs", $"{key}_item_")).ToArray();
            foreach (CheckRow r in items)
            {
                body.Children.Add(r.Box);
            }

            reasonLine = Ui.Text("", 12, Tone.Muted);
            reasonLine.TextWrapping = TextWrapping.Wrap;
            reasonLine.Margin = new Thickness(0, 8, 0, 0);
            body.Children.Add(reasonLine);
            if (node.S("tag").Length > 0)
            {
                string mode = node.S("mode") == "chain" ? "经机场节点链式" : "直连"; // 连接方式
                TextBlock res = Ui.Text($"住宅 · {mode} · 账号 {node.S("userMask")}（密码在保管库）", 12, Tone.Muted); // 住宅说明
                res.Margin = new Thickness(0, 8, 0, 0);
                body.Children.Add(res);
                string nodeName = node.S("name"); // 节点名（只含地址端口，不含账密）
                Button delete = Kit.Button("\ue74d", "删除这条住宅 IP", "btnResDelete_" + key, async (_, _) => await deleteResidential(id, nodeName), "GhostButton"); // 删除
                delete.HorizontalAlignment = HorizontalAlignment.Left;
                delete.Margin = new Thickness(0, 8, 0, 0);
                body.Children.Add(delete);
            }
        }

        for (int i = 0; i < steps.Length; i++)
        {
            steps[i].Update(row.Steps[i].State, row.Steps[i].Note);
        }

        for (int i = 0; i < items.Length; i++)
        {
            items[i].Update(row.Items[i].State, row.Items[i].Note);
        }

        JsonObject? check = node.O("check"); // 检测记录
        string state = NodeFilter.State(node); // 记录状态
        JsonObject? exit = check.O("exit"); // 出口
        exitLine!.Text = exit is null || row.Phase is NodeLive.Running or NodeLive.Queued ? "出口：检测后显示" : $"出口 {exit.S("ip")} · {exit.S("country")} · {exit.S("asn")}";
        (string verdict, string level) = NodeFilter.Verdict(state, check.S("reason")); // 结论
        bool show = check.S("reason").Length > 0 && row.Phase is NodeLive.Passed or NodeLive.Failed; // 有结论
        reasonLine!.Text = show ? verdict : "";
        reasonLine.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        reasonLine.Paint(TextBlock.ForegroundProperty, (level == "ok" ? Tone.Ok : level == "bad" ? Tone.Bad : Tone.Muted).Ink);
    }
}
