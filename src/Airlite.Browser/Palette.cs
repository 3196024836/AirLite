namespace Airlite.Browser;

/// <summary>
/// 浏览器壳的两套颜色。键名和值与控制台 Themes\Tokens.Dark.xaml / Tokens.Light.xaml 的同名令牌（去掉 Color 后缀）完全一致，
/// ConsoleUnit 有测试逐项比对，改了一边忘了另一边构建测试就过不去。
/// 本文件不引用 WinForms，测试工程直接链接它。
/// </summary>
internal static class Palette
{
    /// <summary>深色：令牌名 → ARGB。</summary>
    public static readonly IReadOnlyDictionary<string, uint> Dark = new Dictionary<string, uint>
    {
        ["Bg"] = 0xFF101521,
        ["Chrome"] = 0xFF191F2F,
        ["Surface"] = 0xFF191F2F,
        ["Soft"] = 0xFF1C2536,
        ["Selected"] = 0xFF27365E,
        ["Line"] = 0xFF2C354C,
        ["LineStrong"] = 0xFF33415C,
        ["Ink"] = 0xFFEEF2FF,
        ["Muted"] = 0xFF9CAEC9,
        ["Faint"] = 0xFF5B6780,
        ["Accent"] = 0xFF365BEA,
        ["OnAccent"] = 0xFFFFFFFF,
        ["Idle"] = 0xFF7C8AA5,
        ["IdleSoft"] = 0x247C8AA5,
        ["Warn"] = 0xFFF7C572,
        ["WarnSoft"] = 0x24F5A524,
        ["Ok"] = 0xFF65DDB1,
        ["OkSoft"] = 0x212FD27A,
        ["Bad"] = 0xFFFF98A3,
        ["BadSoft"] = 0x24F04461,
        ["PageBg"] = 0xFFF7F8FA,
    };

    /// <summary>浅色：令牌名 → ARGB。</summary>
    public static readonly IReadOnlyDictionary<string, uint> Light = new Dictionary<string, uint>
    {
        ["Bg"] = 0xFFF5F7FB,
        ["Chrome"] = 0xFFFFFFFF,
        ["Surface"] = 0xFFFFFFFF,
        ["Soft"] = 0xFFF1F4F9,
        ["Selected"] = 0xFFEAF0FF,
        ["Line"] = 0xFFE2E8F2,
        ["LineStrong"] = 0xFFCBD3DF,
        ["Ink"] = 0xFF192641,
        ["Muted"] = 0xFF64738D,
        ["Faint"] = 0xFF8E97A8,
        ["Accent"] = 0xFF365BEA,
        ["OnAccent"] = 0xFFFFFFFF,
        ["Idle"] = 0xFF64748B,
        ["IdleSoft"] = 0x1F64748B,
        ["Warn"] = 0xFF99600E,
        ["WarnSoft"] = 0x1FD97706,
        ["Ok"] = 0xFF087955,
        ["OkSoft"] = 0x1C16A34A,
        ["Bad"] = 0xFFBD3545,
        ["BadSoft"] = 0x1AD92D4A,
        ["PageBg"] = 0xFFF7F8FA,
    };

    /// <summary>取一套颜色。</summary>
    /// <param name="dark">是否深色。</param>
    /// <returns>令牌表。</returns>
    public static IReadOnlyDictionary<string, uint> Of(bool dark) => dark ? Dark : Light;

    /// <summary>令牌转成 CSS 颜色（#RRGGBB 或 rgba(...)），给锁定页内联用。</summary>
    /// <param name="argb">ARGB。</param>
    /// <returns>CSS 颜色文本。</returns>
    public static string Css(uint argb)
    {
        uint a = argb >> 24; // 透明度
        uint r = (argb >> 16) & 0xFF; // 红
        uint g = (argb >> 8) & 0xFF; // 绿
        uint b = argb & 0xFF; // 蓝
        return a == 0xFF
            ? $"#{r:X2}{g:X2}{b:X2}"
            : $"rgba({r},{g},{b},{(a / 255.0).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)})";
    }
}
