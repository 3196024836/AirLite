using System.IO;
using System.Text;

namespace AirLite.Gui;

/// <summary>
/// 界面日志：%LOCALAPPDATA%\AirLite\Console\ui-管道名.log，毫秒时间戳。
/// 记浏览器框显示/隐藏和熔断"先断后播"的先后，作为验收证据。写不了就算了，不影响界面。
/// </summary>
internal static class UiLog
{
    /// <summary>串行写文件用的锁。</summary>
    private static readonly Lock Gate = new(); // 写锁

    /// <summary>日志文件路径。</summary>
    public static string Path { get; } = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AirLite", "Console",
        $"ui-{GuardClient.PipeTag}.log");

    /// <summary>追加一行。</summary>
    /// <param name="line">内容。</param>
    public static void Write(string line)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
                File.AppendAllText(Path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {line}\n", new UTF8Encoding(false));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _ = error; // 日志写不了不影响界面
        }
    }
}
