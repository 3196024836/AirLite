using System.Text;

namespace Airlite.Guard;

/// <summary>
/// Guard 运行日志：写入 Data\logs\guard.log，控制台模式同时打印到标准输出。
/// 按值脱敏（§10.1）：保管库里的密钥、订阅链接、代理口令注册进来后，任何日志行出现这些值都替换成 ***。
/// </summary>
internal static class Log
{
    private const int MinSecretLength = 6; // 太短的值不登记（避免误伤普通文字）

    private static readonly object sync = new(); // 写文件互斥
    private static readonly HashSet<string> secrets = new(StringComparer.Ordinal); // 要脱敏的值
    private static string? filePath; // 日志文件路径，未初始化时只打到控制台

    /// <summary>设置日志目录并创建文件。</summary>
    /// <param name="directory">日志目录。</param>
    public static void Init(string directory)
    {
        Directory.CreateDirectory(directory);
        filePath = Path.Combine(directory, "guard.log");
    }

    /// <summary>登记一个敏感值：以后日志里出现它（含 URL 编码形式）一律替换。</summary>
    /// <param name="value">敏感值。</param>
    public static void AddSecret(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length < MinSecretLength)
        {
            return;
        }

        lock (sync)
        {
            secrets.Add(value);
            secrets.Add(Uri.EscapeDataString(value));
        }
    }

    /// <summary>把文本里登记过的敏感值替换掉（也给管道响应、报告用）。</summary>
    /// <param name="text">原文。</param>
    /// <returns>脱敏后的文本。</returns>
    public static string Redact(string text)
    {
        lock (sync)
        {
            foreach (string secret in secrets.OrderByDescending(s => s.Length))
            {
                text = text.Replace(secret, "***", StringComparison.Ordinal);
            }
        }

        return text;
    }

    /// <summary>写一行带时间戳的日志（先脱敏）。</summary>
    /// <param name="message">日志内容。</param>
    public static void Write(string message)
    {
        string line = Redact($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{Environment.CurrentManagedThreadId}] {message}"); // 完整行
        lock (sync)
        {
            Console.WriteLine(line);
            if (filePath is null)
            {
                return;
            }

            try
            {
                File.AppendAllText(filePath, line + Environment.NewLine, Encoding.UTF8);
            }
            catch (IOException)
            {
                // 日志写失败不影响安全动作。
            }
        }
    }

    /// <summary>Guard 日志的最后几行（新的在前；写入时已脱敏）。</summary>
    /// <param name="limit">行数（1–1000）。</param>
    /// <returns>文本行。</returns>
    public static List<string> Tail(int limit) => filePath is null ? [] : TailFile(filePath, limit);

    /// <summary>读文本文件最后几行（新的在前），只读末尾 1 MB，不锁住写入方。</summary>
    /// <param name="path">文件。</param>
    /// <param name="limit">行数（1–1000）。</param>
    /// <returns>文本行。</returns>
    public static List<string> TailFile(string path, int limit)
    {
        limit = Math.Clamp(limit, 1, 1000);
        if (!File.Exists(path))
        {
            return [];
        }

        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); // 共享读
        long start = Math.Max(0, stream.Length - 1_048_576); // 起点
        stream.Seek(start, SeekOrigin.Begin);
        using StreamReader reader = new(stream, Encoding.UTF8); // 读取器
        List<string> lines = [.. reader.ReadToEnd().Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0)]; // 全部行
        if (start > 0 && lines.Count > 0)
        {
            lines.RemoveAt(0); // 第一行可能被截断
        }

        lines.Reverse();
        return lines.Take(limit).ToList();
    }
}
