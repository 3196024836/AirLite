using System.Text.Json.Nodes;
using System.Windows.Controls;

namespace AirLite.Gui;

/// <summary>从 lines.list 取节点，填进下拉框（工作区详情和开始使用共用）。</summary>
internal static class NodeChoices
{
    /// <summary>读取节点列表。</summary>
    /// <returns>节点对象列表；失败（错误已在横幅显示）返回 null。</returns>
    public static async Task<List<JsonObject>?> LoadAsync()
    {
        JsonNode? data = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "lines.list" }); // 响应
        return data is null ? null : data.Arr("nodes");
    }

    /// <summary>一批最多测几个节点（和订阅页一致）。</summary>
    private const int TestChunk = 20;

    /// <summary>给可选节点测延迟（lines.test，按批）。</summary>
    /// <param name="nodes">全部节点。</param>
    /// <returns>节点 id → 延迟文字；某批调用失败（错误已在横幅显示），那几个写“未检测”。</returns>
    public static async Task<Dictionary<string, string>> LatencyAsync(IEnumerable<JsonObject> nodes)
    {
        List<string> wanted = NodeFilter.Choosable(nodes).Select(n => n.S("id")).ToList(); // 要测的节点
        Dictionary<string, string> latency = wanted.ToDictionary(id => id, _ => NodeFilter.Latency(null, 0, "").Text); // 结果（先全写未检测）
        foreach (string[] chunk in wanted.Chunk(TestChunk))
        {
            JsonArray ids = new(chunk.Select(i => (JsonNode)JsonValue.Create(i)!).ToArray()); // 这批 id
            JsonNode? data = await MainWindow.Current.CallAsync(new JsonObject { ["cmd"] = "lines.test", ["ids"] = ids }); // 响应
            foreach (JsonObject item in data.Arr("items"))
            {
                bool? ok = item["ok"] is null ? null : item.B("ok"); // 通没通
                double ms = double.TryParse(item.S("ms"), System.Globalization.CultureInfo.InvariantCulture, out double v) ? v : 0; // 延迟
                latency[item.S("id")] = NodeFilter.Latency(ok, ms, item.S("detail")).Text;
            }
        }

        return latency;
    }

    /// <summary>
    /// 把可选节点填进下拉框；Tag 存节点 id。只列合格的固定节点（策略组、没过完整检测的都不列）；
    /// 账号当前用的节点即使不合格也保留一项，标明状态，免得保存时被悄悄换掉。
    /// </summary>
    /// <param name="combo">下拉框。</param>
    /// <param name="nodes">全部节点（lines.list 的 nodes）。</param>
    /// <param name="selectedId">要选中的节点 id；可空。</param>
    /// <param name="latency">节点 id → 延迟文字（还没测完的显示“测延迟…”）。</param>
    public static void Fill(ComboBox combo, List<JsonObject> nodes, string selectedId, IReadOnlyDictionary<string, string> latency)
    {
        combo.Items.Clear();
        combo.Items.Add(new ComboBoxItem { Content = "（未选择）", Tag = "" });
        foreach (JsonObject node in NodeFilter.Choosable(nodes))
        {
            combo.Items.Add(new ComboBoxItem
            {
                Content = $"{(node.S("tag").Length > 0 ? "[" + node.S("tag") + "] " : "")}{node.S("name")} · {NodeFilter.Detail(node, latency)}",
                Tag = node.S("id"),
            });
        }

        if (selectedId.Length > 0 && !combo.Items.OfType<ComboBoxItem>().Any(i => (string)i.Tag == selectedId))
        {
            JsonObject? current = nodes.FirstOrDefault(n => n.S("id") == selectedId); // 当前节点
            string why = current is null ? $"节点 {selectedId} 已不在列表里" : NodeFilter.IsPolicy(current) ? $"{current.S("name")}（策略组，不能用）" : $"{current.S("name")}（未合格）"; // 说明
            combo.Items.Add(new ComboBoxItem { Content = $"（当前：{why}）", Tag = selectedId });
        }

        combo.SelectedIndex = 0;
        foreach (ComboBoxItem item in combo.Items)
        {
            if ((string)item.Tag == selectedId)
            {
                combo.SelectedItem = item;
            }
        }
    }

    /// <summary>读下拉框当前选中的节点 id。</summary>
    /// <param name="combo">下拉框。</param>
    /// <returns>节点 id；没选返回空串。</returns>
    public static string Selected(ComboBox combo) => (combo.SelectedItem as ComboBoxItem)?.Tag as string ?? "";

    /// <summary>把出口策略填进下拉框；Tag 存策略值。</summary>
    /// <param name="combo">下拉框。</param>
    /// <param name="selected">要选中的策略。</param>
    public static void FillPolicies(ComboBox combo, string selected)
    {
        combo.Items.Clear();
        foreach (string policy in Ui.Policies)
        {
            ComboBoxItem item = new() { Content = Ui.PolicyName(policy), Tag = policy }; // 选项
            combo.Items.Add(item);
            if (policy == selected)
            {
                combo.SelectedItem = item;
            }
        }

        if (combo.SelectedItem is null)
        {
            combo.SelectedIndex = 0;
        }
    }
}
