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

    /// <summary>把节点填进下拉框；Tag 存节点 id。</summary>
    /// <param name="combo">下拉框。</param>
    /// <param name="nodes">节点列表。</param>
    /// <param name="selectedId">要选中的节点 id；可空。</param>
    public static void Fill(ComboBox combo, List<JsonObject> nodes, string selectedId)
    {
        combo.Items.Clear();
        combo.Items.Add(new ComboBoxItem { Content = "（未选择）", Tag = "" });
        foreach (JsonObject node in nodes)
        {
            combo.Items.Add(new ComboBoxItem
            {
                Content = $"{node.S("name")} · {node.S("type")}{(node.B("udp") ? " · UDP" : "")}", Tag = node.S("id"),
            });
        }

        if (selectedId.Length > 0 && !nodes.Any(n => n.S("id") == selectedId))
        {
            combo.Items.Add(new ComboBoxItem { Content = $"（节点 {selectedId} 已不在列表里）", Tag = selectedId });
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
