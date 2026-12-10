using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Airlite.Core;

/// <summary>仅离线审核固定的 Mihomo 配置子集；不生成、加载、保存或执行线路配置。</summary>
public static partial class MihomoReview
{
    private const int MaxBytes = 64 * 1024; // 单份输入上限，防止读取任意大的文件。
    private static readonly UTF8Encoding Utf8 = new(false, true); // 无效 UTF-8 直接拒绝。

    /// <summary>不含任何原始输入的审核结果。</summary>
    public sealed record Result(bool Accepted, string Message);

    /// <summary>只传递本程序定义的固定拒绝原因。</summary>
    private sealed class Rejected(string reason) : Exception(reason);

    /// <summary>只读检查 YAML 文件；结果不暴露路径、节点名、地址或认证值。</summary>
    /// <param name="path">用户明确指定的 YAML 文件。</param>
    /// <returns>结构审核结果，不是网络验收结果。</returns>
    public static Result InspectFile(string path)
    {
        try
        {
            // 不通过订阅地址、UNC、设备路径或数据流获取配置。
            var fullPath = Path.GetFullPath(path);
            if (fullPath.StartsWith(@"\\", StringComparison.Ordinal) ||
                fullPath.AsSpan(Path.GetPathRoot(fullPath)!.Length).Contains(':'))
            {
                return new(false, "只接受普通本地 YAML 文件。");
            }

            // 读取固定大小的缓冲区，不相信文件事先报告的长度。
            if (OperatingSystem.IsWindows() && new DriveInfo(Path.GetPathRoot(fullPath)!).DriveType is not (DriveType.Fixed or DriveType.Removable))
            {
                return new(false, "只接受普通本地 YAML 文件。");
            }

            ProfileStore.EnsureNoReparseAncestors(fullPath);
            if ((File.GetAttributes(fullPath) & FileAttributes.Device) != 0)
            {
                return new(false, "只接受普通本地 YAML 文件。");
            }

            using var file = File.OpenRead(fullPath);
            var buffer = new byte[MaxBytes + 1];
            var count = file.ReadAtLeast(buffer, buffer.Length, false);
            if (count > MaxBytes)
            {
                return new(false, "配置超过 64 KiB。");
            }

            var offset = buffer.AsSpan(0, count).StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }) ? 3 : 0;
            return Inspect(Utf8.GetString(buffer, offset, count - offset));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException)
        {
            return new(false, "文件不可读取，或不是有效的 UTF-8。");
        }
    }

    /// <summary>验证单文档、单节点和唯一的全匹配线路规则。</summary>
    /// <param name="yaml">已有的 YAML 文本；不写入日志。</param>
    /// <returns>脱敏的通过或拒绝原因。</returns>
    public static Result Inspect(string yaml)
    {
        try
        {
            if (Utf8.GetByteCount(yaml) > MaxBytes)
            {
                return new(false, "配置超过 64 KiB。");
            }

            // 解析事件补入默认标签；先在词法层拒绝显式声明的文档指令。
            var scanner = new Scanner(new StringReader(yaml));
            if (scanner.MoveNext() && scanner.MoveNext())
            {
                Require(scanner.Current is not (YamlDotNet.Core.Tokens.VersionDirective or
                    YamlDotNet.Core.Tokens.TagDirective), "不接受 YAML 指令。");
            }

            // 直接读解析事件；不做别名展开、隐式类型转化或递归读取。
            var parser = new Parser(new StringReader(yaml));
            parser.Consume<StreamStart>();
            parser.Consume<DocumentStart>();
            Map(parser);
            var keys = new HashSet<string>(StringComparer.Ordinal);
            string? node = null; // 唯一节点名，仅用于匹配规则。
            string? rule = null; // 唯一兜底规则，不进入结果。
            while (!parser.TryConsume<MappingEnd>(out _))
            {
                switch (Key(parser, keys))
                {
                    case "mode":
                        Require(Value(parser) == "rule", "只接受 rule 模式。");
                        break;
                    case "proxies":
                        Sequence(parser);
                        node = ReadNode(parser);
                        parser.Consume<SequenceEnd>();
                        break;
                    case "rules":
                        Sequence(parser);
                        rule = Value(parser);
                        parser.Consume<SequenceEnd>();
                        break;
                    default:
                        throw new Rejected("含不受支持的顶层字段；不允许监听、订阅、组或宿主接管。");
                }
            }

            parser.Consume<DocumentEnd>();
            parser.Consume<StreamEnd>();
            Require(keys.SetEquals(["mode", "proxies", "rules"]) && node is not null && rule == $"MATCH,{node}",
                "须显式指定 rule 模式，并以唯一 MATCH 规则指向唯一节点。");
            return new(true, "通过：单节点、单 MATCH、无外部资源。未进行实际联网或线路验收。");
        }
        catch (Rejected error)
        {
            return new(false, error.Message);
        }
        catch (Exception error) when (error is YamlException or ArgumentException)
        {
            // 解析器异常可能包含原始 YAML，不能直接输出。
            return new(false, "YAML 格式无效，或使用了不支持的结构。");
        }
    }

    /// <summary>只接受最小 HTTP/SOCKS5 配置，不接受协议扩展。</summary>
    /// <param name="parser">当前位置为节点映射。</param>
    /// <returns>审核后的节点名，仅供内部比对。</returns>
    private static string ReadNode(IParser parser)
    {
        Map(parser);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        string? name = null; // 节点内部标识。
        while (!parser.TryConsume<MappingEnd>(out _))
        {
            switch (Key(parser, keys))
            {
                case "name":
                    name = Value(parser);
                    Require(NodeName().IsMatch(name), "节点名须为 airlite- 加上 1–32 个小写字母、数字或连字符。");
                    break;
                case "type":
                    Require(Value(parser) is "http" or "socks5", "离线审核仅支持 HTTP 与 SOCKS5 节点。");
                    break;
                case "server":
                    var server = Value(parser);
                    Require((IPAddress.TryParse(server, out var address) && address.ScopeSafe() &&
                        string.Equals(server, address.ToString(), StringComparison.OrdinalIgnoreCase)) ||
                        DnsName().IsMatch(server), "服务器必须为 IP 或完整 ASCII 域名。");
                    break;
                case "port":
                    var port = Value(parser);
                    Require(int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
                        number is >= 1 and <= 65535 && port == number.ToString(CultureInfo.InvariantCulture),
                        "端口须为 1–65535 的规范十进制数字。");
                    break;
                case "username":
                case "password":
                    var credential = ScalarValue(parser);
                    Require(credential.Style is ScalarStyle.SingleQuoted or ScalarStyle.DoubleQuoted,
                        "认证值必须用引号包裹。");
                    break;
                default:
                    throw new Rejected("节点含不受支持的字段。");
            }
        }

        Require(name is not null && keys.IsSupersetOf(["name", "type", "server", "port"]) &&
            keys.Contains("username") == keys.Contains("password"), "节点字段不完整，认证字段须成对配置。");
        return name!;
    }

    /// <summary>读取映射开始，不允许标签或锚点。</summary>
    /// <param name="parser">当前解析器。</param>
    private static void Map(IParser parser) => Validate(parser.Consume<MappingStart>());

    /// <summary>读取序列开始，不允许标签或锚点。</summary>
    /// <param name="parser">当前解析器。</param>
    private static void Sequence(IParser parser) => Validate(parser.Consume<SequenceStart>());

    /// <summary>读取字段名并拒绝重复字段。</summary>
    /// <param name="parser">当前解析器。</param>
    /// <param name="keys">当前映射中已读的字段集合。</param>
    /// <returns>当前字段名。</returns>
    private static string Key(IParser parser, HashSet<string> keys)
    {
        var key = Value(parser);
        Require(keys.Add(key), "配置含重复字段。");
        return key;
    }

    /// <summary>只读取简单、短小且无控制字符的标量。</summary>
    /// <param name="parser">当前解析器。</param>
    /// <returns>校验后的标量事件。</returns>
    private static Scalar ScalarValue(IParser parser)
    {
        var scalar = parser.Consume<Scalar>();
        Validate(scalar);
        Require(scalar.Style is ScalarStyle.Plain or ScalarStyle.SingleQuoted or ScalarStyle.DoubleQuoted &&
            scalar.Value.Length is >= 1 and <= 512 && scalar.Value == scalar.Value.Trim() &&
            !scalar.Value.Any(char.IsControl), "配置含空值、多行块或不支持的标量。");
        return scalar;
    }

    /// <summary>读取标量文本。</summary>
    /// <param name="parser">当前解析器。</param>
    /// <returns>经过基本检查的值。</returns>
    private static string Value(IParser parser) => ScalarValue(parser).Value;

    /// <summary>拒绝 YAML 标签和锚点，减少与实际内核解析行为的差异。</summary>
    /// <param name="node">当前 YAML 节点。</param>
    private static void Validate(NodeEvent node) =>
        Require(node.Anchor.IsEmpty && node.Tag.IsEmpty, "不接受 YAML 标签、锚点或别名。");

    /// <summary>用脱敏的固定消息拒绝输入。</summary>
    /// <param name="ok">条件是否成立。</param>
    /// <param name="message">预定义拒绝原因。</param>
    private static void Require(bool ok, string message)
    {
        if (!ok)
        {
            throw new Rejected(message);
        }
    }

    /// <summary>排除带接口作用域的 IPv6 地址。</summary>
    /// <param name="address">解析出的 IP。</param>
    /// <returns>是否没有接口作用域。</returns>
    private static bool ScopeSafe(this IPAddress address) =>
        address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6 || address.ScopeId == 0;

    /// <summary>节点名显式使用项目命名空间，避免命中内置代理名。</summary>
    /// <returns>节点名匹配规则。</returns>
    [GeneratedRegex(@"\Aairlite-[a-z0-9-]{1,32}\z", RegexOptions.CultureInvariant)]
    private static partial Regex NodeName();

    /// <summary>接受完整 ASCII 域名，不接受 URL 和附加端口。</summary>
    /// <returns>域名匹配规则。</returns>
    [GeneratedRegex(@"\A(?=.{1,253}\z)(?:[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\.)+[a-zA-Z](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex DnsName();
}
