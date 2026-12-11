using System.Globalization;

namespace Airlite.Core.Lines;

/// <summary>一条住宅 IP：协议、地址、端口、账号、密码。</summary>
/// <param name="Type">mihomo 类型：socks5 或 http。</param>
/// <param name="Host">主机（域名或 IP，IPv6 不带方括号）。</param>
/// <param name="Port">端口。</param>
/// <param name="User">用户名。</param>
/// <param name="Password">密码。</param>
/// <param name="Tls">https 代理（mihomo 的 http 类型 + tls）。</param>
public sealed record ResidentialEntry(string Type, string Host, ushort Port, string User, string Password, bool Tls);

/// <summary>
/// 住宅 IP 多行文本解析。四种写法：host:port:user:pass、socks5://user:pass@host:port、http://…、https://…。
/// 第一种以前三个冒号切开，密码可以含冒号，用户名不能含冒号；URI 写法里账密中的特殊字符要按 %XX 编码（最后一个 @ 才是分隔）。
/// 所有错误说明只含行号，不含账密。
/// </summary>
public static class ResidentialParser
{
    /// <summary>认得的协议头。</summary>
    private static readonly HashSet<string> Schemes = new(StringComparer.OrdinalIgnoreCase) { "socks5", "socks5h", "socks", "http", "https" }; // 协议头

    /// <summary>每次最多导入的行数。</summary>
    public const int MaxLines = 500;

    /// <summary>解析多行文本；空行和 # 开头的行跳过。</summary>
    /// <param name="text">粘贴的文本。</param>
    /// <returns>解析出的条目，和脱敏的拒绝说明（只含行号）。</returns>
    public static (List<ResidentialEntry> Entries, List<string> Rejected) Parse(string text)
    {
        List<ResidentialEntry> entries = []; // 条目
        List<string> rejected = []; // 拒绝说明
        string[] lines = text.Replace("\r", "").Split('\n'); // 行
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].Trim(); // 当前行
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            if (entries.Count >= MaxLines)
            {
                rejected.Add($"超过 {MaxLines} 行上限，第 {i + 1} 行起未导入");
                break;
            }

            ResidentialEntry? entry = ParseLine(line); // 条目
            if (entry is null)
            {
                rejected.Add($"第 {i + 1} 行：格式无法识别");
            }
            else
            {
                entries.Add(entry);
            }
        }

        return (entries, rejected);
    }

    /// <summary>解析一行。</summary>
    /// <param name="line">一行文字（已去首尾空白）。</param>
    /// <returns>条目；格式不对返回 null。</returns>
    public static ResidentialEntry? ParseLine(string line)
    {
        int schemeEnd = line.IndexOf("://", StringComparison.Ordinal); // 协议结束位置
        if (schemeEnd >= 0 && !Schemes.Contains(line[..schemeEnd]))
        {
            schemeEnd = -1; // 密码里碰巧有 ://，不是协议头
        }

        if (schemeEnd < 0)
        {
            string[] parts = line.Split(':', 4); // host、port、user、pass
            if (parts.Length == 4 && ushort.TryParse(parts[1].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out _))
            {
                return Build("socks5", parts[0], parts[1], parts[2], parts[3], false);
            }

            // 第四种写法 user:pass@host:port（没有协议头，按 socks5）
            return line.Contains('@') ? ParseLine("socks5://" + line) : null;
        }

        string scheme = line[..schemeEnd].ToLowerInvariant(); // 协议
        (string type, bool tls)? kind = scheme switch
        {
            "socks5" or "socks5h" or "socks" => ("socks5", false),
            "http" => ("http", false),
            "https" => ("http", true),
            _ => null,
        }; // 协议对应的 mihomo 类型
        string rest = line[(schemeEnd + 3)..]; // 协议后面的部分
        int at = rest.LastIndexOf('@'); // 最后一个 @ 才是账密和地址的分隔
        if (kind is null || at <= 0)
        {
            return null;
        }

        string info = rest[..at]; // 账密
        string hostPort = rest[(at + 1)..]; // 地址和端口
        int cut = hostPort.IndexOfAny(['/', '?', '#']); // 路径等尾巴
        if (cut >= 0)
        {
            hostPort = hostPort[..cut];
        }

        int colon = info.IndexOf(':'); // 账密分隔
        int portColon = hostPort.LastIndexOf(':'); // 端口分隔
        if (colon <= 0 || portColon <= 0)
        {
            return null;
        }

        string host = hostPort[..portColon]; // 主机
        if (host.StartsWith('[') && host.EndsWith(']'))
        {
            host = host[1..^1];
        }

        return Build(kind.Value.type, host, hostPort[(portColon + 1)..], Uri.UnescapeDataString(info[..colon]),
            Uri.UnescapeDataString(info[(colon + 1)..]), kind.Value.tls);
    }

    /// <summary>校验各字段并生成条目。</summary>
    /// <param name="type">mihomo 类型。</param>
    /// <param name="host">主机。</param>
    /// <param name="port">端口文字。</param>
    /// <param name="user">用户名。</param>
    /// <param name="password">密码。</param>
    /// <param name="tls">是否 TLS。</param>
    /// <returns>条目；字段不合法返回 null。</returns>
    private static ResidentialEntry? Build(string type, string host, string port, string user, string password, bool tls)
    {
        host = host.Trim();
        if (host.Length == 0 || host.Any(c => char.IsWhiteSpace(c) || c is '/' or '@')
            || !ushort.TryParse(port.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out ushort p) || p == 0 || user.Length == 0)
        {
            return null;
        }

        return new ResidentialEntry(type, host, p, user, password, tls);
    }

    /// <summary>界面用的打码用户名：只露前两个字符。</summary>
    /// <param name="user">用户名。</param>
    /// <returns>形如 ab*** 的文字。</returns>
    public static string MaskUser(string user)
    {
        int keep = Math.Min(2, user.Length / 3); // 露出的字符数（短名字少露）
        return user[..keep] + "***";
    }
}
