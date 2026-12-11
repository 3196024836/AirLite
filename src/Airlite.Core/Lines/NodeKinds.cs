namespace Airlite.Core.Lines;

/// <summary>节点类型的分类：账号只能绑一个固定出口的节点，策略组（自动选择、负载均衡等）不是节点。</summary>
public static class NodeKinds
{
    /// <summary>策略组和内置出口的类型名（Clash/Mihomo 的 proxy-groups 与内置项）。</summary>
    private static readonly HashSet<string> Policy = new(StringComparer.OrdinalIgnoreCase)
    {
        "select", "selector", "url-test", "urltest", "fallback", "load-balance", "loadbalance", "relay",
        "direct", "reject", "reject-drop", "pass", "dns", "compatible",
    }; // 策略组类型

    /// <summary>策略组常用名字（去掉符号、空格、emoji 后整名相同才算）。</summary>
    private static readonly HashSet<string> PolicyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "自动选择", "负载均衡", "故障转移", "手动选择", "节点选择", "自动切换", "延迟最低", "urltest", "fallback", "loadbalance", "select", "direct", "reject",
    }; // 策略组名字

    /// <summary>这个类型是不是策略组或内置出口（不能当固定节点用）。</summary>
    /// <param name="type">节点类型。</param>
    /// <returns>是策略组返回 true。</returns>
    public static bool IsPolicy(string? type) => string.IsNullOrWhiteSpace(type) || Policy.Contains(type.Trim());

    /// <summary>这个名字是不是策略组的名字（有些机场把策略组也塞进 proxies 里，伪装成节点）。</summary>
    /// <param name="name">节点名。</param>
    /// <returns>是策略组名返回 true。</returns>
    public static bool IsPolicyName(string? name) =>
        name is not null && PolicyNames.Contains(new string(name.Where(char.IsLetterOrDigit).ToArray()));

    /// <summary>类型或名字任一像策略组，就不能当固定节点。</summary>
    /// <param name="type">节点类型。</param>
    /// <param name="name">节点名。</param>
    /// <returns>不能当固定节点返回 true。</returns>
    public static bool IsPolicy(string? type, string? name) => IsPolicy(type) || IsPolicyName(name);
}
