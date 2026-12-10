using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace AirLite.Gui;

/// <summary>
/// 保管库值的显示控件（02 安全设计 10.1）：默认只显示 Guard 给的打码值；点「查看」才向 Guard 要明文
/// （只有已安装的 AirLite.exe 能要到），在只读文本框里显示 30 秒后自动打码。
/// 打码状态下控件里根本没有明文（文本框被整个移除并清空），界面自动化也读不到。
/// 窗口失去焦点、最小化、切换页面时调用 <see cref="MaskAll"/> 立即打码。
/// 布局是一行三格（值 | 查看 | 复制）：位置窄时值这一格省略号截断，按钮始终完整可见。
/// </summary>
internal sealed class SecretView : Grid
{
    /// <summary>明文显示时长。</summary>
    private static readonly TimeSpan ShowTime = TimeSpan.FromSeconds(30); // 明文显示时长

    /// <summary>所有存活的控件（弱引用），用来统一打码。</summary>
    private static readonly List<WeakReference<SecretView>> Live = []; // 存活控件

    /// <summary>保管库记录名。</summary>
    private readonly string vaultName; // 记录名

    /// <summary>自动化编号后缀。</summary>
    private readonly string suffix; // 编号后缀

    /// <summary>打码文字。</summary>
    private readonly TextBlock maskedText; // 打码文字

    /// <summary>查看/隐藏按钮。</summary>
    private readonly Button revealButton; // 查看按钮

    /// <summary>明文文本框；打码时为 null。</summary>
    private TextBox? plainBox; // 明文框

    /// <summary>30 秒自动打码计时器。</summary>
    private readonly DispatcherTimer hideTimer; // 自动打码计时

    /// <summary>创建控件。</summary>
    /// <param name="vaultName">保管库记录名。</param>
    /// <param name="masked">Guard 给的打码值。</param>
    /// <param name="allowCopy">是否带复制按钮。</param>
    public SecretView(string vaultName, string masked, bool allowCopy = true)
    {
        this.vaultName = vaultName;
        suffix = vaultName.Replace(':', '_').Replace(' ', '_');
        HorizontalAlignment = HorizontalAlignment.Left; // 宽度跟内容走，只在放不下时截断值
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        maskedText = new TextBlock
        {
            Text = masked.Length == 0 ? "（空）" : masked, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0), FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Ui.Ids(maskedText, "txtMasked_" + suffix);
        revealButton = Ui.Button("查看", "btnReveal_" + suffix, async (_, _) => await ToggleAsync());
        Children.Add(maskedText);
        SetColumn(revealButton, 1);
        Children.Add(revealButton);
        if (allowCopy)
        {
            Button copy = Ui.Button("复制", "btnCopy_" + suffix, async (_, _) => await CopyAsync()); // 复制按钮
            SetColumn(copy, 2);
            Children.Add(copy);
        }

        hideTimer = new DispatcherTimer { Interval = ShowTime };
        hideTimer.Tick += (_, _) => Mask();
        Live.Add(new WeakReference<SecretView>(this));
    }

    /// <summary>让所有控件立即打码。</summary>
    public static void MaskAll()
    {
        foreach (WeakReference<SecretView> reference in Live.ToArray())
        {
            if (reference.TryGetTarget(out SecretView? view))
            {
                view.Mask();
            }
            else
            {
                Live.Remove(reference);
            }
        }
    }

    /// <summary>向 Guard 取明文（查看、复制共用）。</summary>
    /// <param name="vaultName">记录名。</param>
    /// <returns>明文；没通过或失败返回 null（原因已显示在错误横幅）。</returns>
    public static async Task<string?> FetchAsync(string vaultName)
    {
        MainWindow window = MainWindow.Current; // 主窗口
        JsonNode? data = await window.CallAsync(new JsonObject { ["cmd"] = "vault.reveal", ["name"] = vaultName }); // 明文响应
        string value = data.S("value"); // 明文
        return value.Length == 0 ? null : value;
    }

    /// <summary>打码状态点击就查看，明文状态点击就隐藏。</summary>
    /// <returns>异步任务。</returns>
    private async Task ToggleAsync()
    {
        if (plainBox is not null)
        {
            Mask();
            return;
        }

        string? value = await FetchAsync(vaultName); // 明文
        if (value is null)
        {
            return;
        }

        plainBox = new TextBox
        {
            Text = value, IsReadOnly = true, MinWidth = 160, MaxWidth = 560, Margin = new Thickness(0, 0, 12, 0),
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
        };
        Ui.Ids(plainBox, "txtSecret_" + suffix);
        maskedText.Visibility = Visibility.Collapsed;
        Children.Add(plainBox); // 第 0 格，和打码文字同位置
        revealButton.Content = "隐藏";
        hideTimer.Stop();
        hideTimer.Start();
    }

    /// <summary>复制到剪贴板（不显示明文）。</summary>
    /// <returns>异步任务。</returns>
    private async Task CopyAsync()
    {
        string? value = await FetchAsync(vaultName); // 明文
        if (value is null)
        {
            return;
        }

        if (await SecretClipboard.CopyAsync(value))
        {
            MainWindow.Current.Info("已复制，30 秒后自动清除剪贴板。");
        }
        else
        {
            MainWindow.Current.ReportError("剪贴板正被别的程序占用，复制失败，请重试。");
        }
    }

    /// <summary>打码：移除明文框并清空文本。</summary>
    public void Mask()
    {
        hideTimer.Stop();
        if (plainBox is not null)
        {
            plainBox.Text = "";
            Children.Remove(plainBox);
            plainBox = null;
        }

        maskedText.Visibility = Visibility.Visible;
        revealButton.Content = "查看";
    }
}

/// <summary>
/// 复制明文到剪贴板：标记为不进剪贴板历史、不跨设备同步，30 秒后如果剪贴板里还是这个值就清空。
/// 只记值的哈希，不留明文副本。
/// </summary>
internal static class SecretClipboard
{
    /// <summary>清除计时器。</summary>
    private static readonly DispatcherTimer Timer = new() { Interval = TimeSpan.FromSeconds(30) }; // 清除计时

    /// <summary>当前放进去的值的哈希。</summary>
    private static byte[] ourHash = []; // 值哈希

    /// <summary>绑定计时器事件。</summary>
    static SecretClipboard()
    {
        Timer.Tick += (_, _) => ClearIfOurs();
    }

    /// <summary>把文本放进剪贴板（带排除历史/云同步标记）。</summary>
    /// <param name="text">文本。</param>
    /// <returns>成功返回 true。</returns>
    public static async Task<bool> CopyAsync(string text)
    {
        DataObject data = new(); // 剪贴板数据
        data.SetText(text, TextDataFormat.UnicodeText);
        data.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream(BitConverter.GetBytes(1)));
        data.SetData("CanIncludeInClipboardHistory", new MemoryStream(BitConverter.GetBytes(0)));
        data.SetData("CanUploadToCloudClipboard", new MemoryStream(BitConverter.GetBytes(0)));
        for (int attempt = 0; attempt < 6; attempt++)
        {
            try
            {
                Clipboard.SetDataObject(data, true);
                ourHash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
                Timer.Stop();
                Timer.Start();
                return true;
            }
            catch (COMException)
            {
                await Task.Delay(100); // 别的程序正占着剪贴板
            }
        }

        return false;
    }

    /// <summary>剪贴板里还是我们放的值就清空。</summary>
    private static void ClearIfOurs()
    {
        Timer.Stop();
        try
        {
            if (Clipboard.ContainsText()
                && SHA256.HashData(Encoding.UTF8.GetBytes(Clipboard.GetText())).AsSpan().SequenceEqual(ourHash))
            {
                Clipboard.Clear();
            }
        }
        catch (COMException)
        {
            // 剪贴板被占用，放弃这次清理
        }

        ourHash = [];
    }
}
