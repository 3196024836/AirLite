using System.Globalization;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace AirLite.Gui;

/// <summary>
/// 输入框附加属性：<c>gui:Field.Hint="可不填"</c> 在输入框空着时显示灰色占位字（原型里的“可不填”“或选备份 .zip”）。
/// 占位字只是视觉提示，读屏用的名字仍是 AutomationProperties.Name。
/// </summary>
public static class Field
{
    /// <summary>占位字属性。</summary>
    public static readonly DependencyProperty HintProperty = DependencyProperty.RegisterAttached(
        "Hint", typeof(string), typeof(Field), new FrameworkPropertyMetadata(""));

    /// <summary>读占位字。</summary>
    /// <param name="element">输入框。</param>
    /// <returns>占位字。</returns>
    public static string GetHint(DependencyObject element) => (string)element.GetValue(HintProperty);

    /// <summary>设占位字。</summary>
    /// <param name="element">输入框。</param>
    /// <param name="value">占位字。</param>
    public static void SetHint(DependencyObject element, string value) => element.SetValue(HintProperty, value);
}

/// <summary>界面小工具：配色、带自动化编号的控件创建、时间格式。</summary>
internal static class Ui
{
    /// <summary>图标字体（Win11 用 Fluent，Win10 退回 MDL2）。</summary>
    public static readonly System.Windows.Media.FontFamily IconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets"); // 图标字体

    /// <summary>由十六进制色值创建冻结的画刷（只用于工作区自选颜色这类数据色；界面配色一律走 <see cref="Tone"/>）。</summary>
    /// <param name="hex">如 #16a34a。</param>
    /// <returns>画刷。</returns>
    public static Brush Hex(string hex)
    {
        SolidColorBrush brush = new((Color)ColorConverter.ConvertFromString(hex)); // 画刷
        brush.Freeze();
        return brush;
    }

    /// <summary>工作区自选颜色；空或格式不对用默认蓝（#4F8EF7，和建工作区时的默认值一致）。</summary>
    /// <param name="hex">配置里的 color。</param>
    /// <returns>画刷。</returns>
    public static Brush Swatch(string hex)
    {
        try
        {
            return Hex(hex.Length > 0 ? hex : "#4F8EF7");
        }
        catch (FormatException)
        {
            return Hex("#4F8EF7");
        }
    }

    /// <summary>给控件设自动化编号和名称（界面自动化工具靠它定位）。</summary>
    /// <param name="element">控件。</param>
    /// <param name="id">自动化编号。</param>
    /// <param name="name">自动化名称；null 时沿用编号。</param>
    public static void Ids(DependencyObject element, string id, string? name = null)
    {
        AutomationProperties.SetAutomationId(element, id);
        AutomationProperties.SetName(element, name ?? id);
    }

    /// <summary>
    /// 把一个常驻控件（整页只建一次，比如反代总开关）放进新建的面板：先从旧父面板摘下来再放。
    /// 重画时旧行只是从列表里清掉，旧行自己还挂着这个控件；直接 Add 会抛“已是另一元素的逻辑子元素”，控制台整个崩掉。
    /// </summary>
    /// <param name="parent">新父面板。</param>
    /// <param name="child">常驻控件。</param>
    public static void Adopt(Panel parent, UIElement child)
    {
        if (VisualTreeHelper.GetParent(child) is Panel old && !ReferenceEquals(old, parent))
        {
            old.Children.Remove(child);
        }
        else if (LogicalTreeHelper.GetParent(child) is Panel logical && !ReferenceEquals(logical, parent))
        {
            logical.Children.Remove(child);
        }

        if (!parent.Children.Contains(child))
        {
            parent.Children.Add(child);
        }
    }

    /// <summary>创建按钮。</summary>
    /// <param name="text">文字。</param>
    /// <param name="id">自动化编号。</param>
    /// <param name="onClick">点击处理。</param>
    /// <param name="style">样式名：PrimaryButton / DangerButton；null 用默认。</param>
    /// <returns>按钮。</returns>
    public static Button Button(string text, string id, RoutedEventHandler onClick, string? style = null)
    {
        Button button = new() { Content = text }; // 按钮
        if (style is not null)
        {
            button.Style = (Style)Application.Current.FindResource(style);
        }

        Ids(button, id, text);
        button.Click += onClick;
        return button;
    }

    /// <summary>创建文字块。</summary>
    /// <param name="text">文字。</param>
    /// <param name="size">字号。</param>
    /// <param name="tone">颜色；null 用默认正文色。</param>
    /// <param name="bold">是否加粗。</param>
    /// <returns>文字块。</returns>
    public static TextBlock Text(string text, double size = 14, Tone? tone = null, bool bold = false)
    {
        TextBlock block = new() { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap }; // 文字块
        if (tone is not null)
        {
            block.Paint(TextBlock.ForegroundProperty, tone.Ink);
        }

        if (bold)
        {
            block.FontWeight = FontWeights.SemiBold;
        }

        return block;
    }

    /// <summary>把 ISO 时间显示成本地短时间（MM-dd HH:mm）；解析不了就原样返回。</summary>
    /// <param name="iso">ISO 时间文本。</param>
    /// <returns>短时间。</returns>
    public static string ShortTime(string iso)
    {
        return DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset time)
            ? time.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture)
            : iso;
    }

    /// <summary>出口策略的中文名。</summary>
    /// <param name="policy">fixed-ip / same-asn / same-country。</param>
    /// <returns>中文名。</returns>
    public static string PolicyName(string policy) => policy switch
    {
        "fixed-ip" => "固定 IP（推荐）",
        "same-asn" => "同一运营商 ASN",
        "same-country" => "同一国家",
        _ => policy,
    };

    /// <summary>出口策略的全部取值。</summary>
    public static readonly string[] Policies = ["fixed-ip", "same-asn", "same-country"]; // 出口策略
}

/// <summary>
/// 一种状态色：主色（文字、图标、圆点）+ 浅底色。值是主题资源键，界面上用 SetResourceReference 挂上，
/// 深浅切换时自动跟着换；不在代码里存具体颜色，免得切主题后留下旧色。
/// </summary>
/// <param name="Ink">主色资源键。</param>
/// <param name="Soft">浅底资源键。</param>
internal sealed record Tone(string Ink, string Soft)
{
    /// <summary>已放行 / 通过。</summary>
    public static readonly Tone Ok = new("OkBrush", "OkSoftBrush");

    /// <summary>检测中 / 需留意。</summary>
    public static readonly Tone Warn = new("WarnBrush", "WarnSoftBrush");

    /// <summary>要你处理 / 熔断 / 失败。</summary>
    public static readonly Tone Bad = new("BadBrush", "BadSoftBrush");

    /// <summary>已锁定 / 已关闭 / 未开始。</summary>
    public static readonly Tone Idle = new("IdleBrush", "IdleSoftBrush");

    /// <summary>强调（可操作、信息）。</summary>
    public static readonly Tone Accent = new("AccentInkBrush", "AccentSoftBrush");

    /// <summary>次要文字。</summary>
    public static readonly Tone Muted = new("MutedBrush", "SoftBrush");

    /// <summary>更淡的文字。</summary>
    public static readonly Tone Faint = new("FaintBrush", "SoftBrush");

    /// <summary>正文。</summary>
    public static readonly Tone Ink_ = new("InkBrush", "SoftBrush");
}

/// <summary>挂主题资源的小扩展。</summary>
internal static class PaintExt
{
    /// <summary>把元素的某个画刷属性挂到主题资源键上（主题切换自动更新）。</summary>
    /// <typeparam name="T">元素类型。</typeparam>
    /// <param name="element">元素。</param>
    /// <param name="property">属性，如 TextBlock.ForegroundProperty。</param>
    /// <param name="key">资源键，如 Tone.Ok.Ink、"LineBrush"。</param>
    /// <returns>元素本身（便于链式写）。</returns>
    public static T Paint<T>(this T element, DependencyProperty property, string key) where T : FrameworkElement
    {
        element.SetResourceReference(property, key);
        return element;
    }
}

/// <summary>
/// 把 <see cref="ClickTwice"/> 接到按钮上：第一次点把按钮文字换成提示，5 秒内再点才执行；超时或取消时恢复原文字。
/// </summary>
internal sealed class TwiceGate
{
    private readonly ClickTwice logic = new(); // 判定
    private readonly DispatcherTimer timer = new() { Interval = ClickTwice.Window }; // 超时恢复
    private readonly Action<string?> show; // 改按钮文字；null = 恢复原文字

    /// <summary>创建。</summary>
    /// <param name="show">改按钮文字的回调；传 null 表示恢复原文字。</param>
    public TwiceGate(Action<string?> show)
    {
        this.show = show;
        timer.Tick += (_, _) => Reset();
    }

    /// <summary>点一次。</summary>
    /// <param name="key">这次点的对象。</param>
    /// <param name="prompt">待确认时按钮上的提示。</param>
    /// <returns>true = 确认，应当执行。</returns>
    public bool Confirm(string key, string prompt)
    {
        if (logic.Click(key, DateTime.UtcNow))
        {
            Reset();
            return true;
        }

        show(prompt);
        timer.Stop();
        timer.Start();
        return false;
    }

    /// <summary>取消待确认并恢复原文字。</summary>
    public void Reset()
    {
        timer.Stop();
        logic.Reset();
        show(null);
    }
}
