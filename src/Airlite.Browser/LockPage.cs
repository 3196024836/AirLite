using System.Net;
using System.Text;

namespace Airlite.Browser;

/// <summary>
/// 壳内锁定页（不含任何网络资源，用 NavigateToString 显示）。
/// 画成“关着的门加状态卡”：两扇门板在中线合拢，中间一张状态卡。颜色全部来自 Palette（与控制台令牌同值），CSS 内联。
/// 平时被控制台的 WPF 门挡着看不到；只有浏览器窗口万一露出来时才是兜底画面。
/// 测试依赖：id="lock"、id="reason"、已放行时的 id="reload"（postMessage('reload')），以及“需要在控制台确认”“时间：”字样。
/// </summary>
internal static class LockPage
{
    /// <summary>生成锁定页 HTML。</summary>
    /// <param name="state">当前状态。</param>
    /// <param name="url">被锁定前（或被锁定期间想打开）的网址。</param>
    /// <param name="color">工作区颜色。</param>
    /// <param name="when">锁定页生成时间。</param>
    /// <param name="dark">是否深色。</param>
    /// <returns>HTML 文本。</returns>
    public static string Build(BrowserState state, string url, string color, DateTime when, bool dark)
    {
        string title; // 标题
        string detail; // 说明
        string tone; // 状态令牌名：Ok / Warn / Bad
        if (state.IsOpen)
        {
            title = "已放行";
            detail = "出口已通过核对，可以继续访问。";
            tone = "Ok";
        }
        else if (state.State == "Verifying")
        {
            title = "检测中";
            detail = state.Reason ?? "正在逐项检测，请稍候。";
            tone = "Warn";
        }
        else if (state.State == "Checking")
        {
            title = "Claude 检测中";
            detail = "第一个标签正在打开 Claude 检测页，全部通过后自动进入。";
            tone = "Warn";
        }
        else
        {
            title = "已锁定";
            detail = state.Reason ?? "出口环境异常，已暂停联网。";
            tone = "Bad";
        }

        IReadOnlyDictionary<string, uint> t = Palette.Of(dark); // 这套颜色
        string C(string name) => Palette.Css(t[name]);
        StringBuilder html = new(); // 页面
        html.Append("<!doctype html><html><head><meta charset=\"utf-8\"><title>AirLite</title><style>");
        html.Append("*{box-sizing:border-box}");
        html.Append("body{margin:0;height:100vh;overflow:hidden;font-family:'Microsoft YaHei UI','Segoe UI',sans-serif;font-size:13px;");
        html.Append("background:").Append(C("Bg")).Append(";color:").Append(C("Ink")).Append(";display:flex;align-items:center;justify-content:center}");
        // 两扇门板：各占一半，中线一道接缝，门板上淡淡的竖向纹理
        html.Append(".d{position:fixed;top:0;bottom:0;width:50%;background:").Append(C("Chrome"));
        html.Append(";background-image:repeating-linear-gradient(90deg,transparent 0 46px,").Append(C("Line")).Append(" 46px 47px)}");
        html.Append(".l{left:0;border-right:1px solid ").Append(C("LineStrong")).Append("}.r{right:0;border-left:1px solid ").Append(C("LineStrong")).Append("}");
        html.Append(".c{position:relative;width:min(440px,calc(100vw - 48px));background:").Append(C("Surface"));
        html.Append(";border:1px solid ").Append(C("Line")).Append(";border-radius:14px;padding:24px 28px;box-shadow:0 12px 40px rgba(0,0,0,").Append(dark ? "0.45" : "0.12").Append(")}");
        html.Append(".bar{position:absolute;left:0;top:18px;bottom:18px;width:3px;border-radius:0 3px 3px 0;background:").Append(WebUtility.HtmlEncode(color)).Append("}");
        html.Append(".pill{display:inline-flex;align-items:center;gap:8px;height:26px;padding:0 12px;border-radius:13px;font-weight:600;");
        html.Append("background:").Append(C(tone + "Soft")).Append(";color:").Append(C(tone)).Append("}");
        html.Append(".dot{width:7px;height:7px;border-radius:50%;background:").Append(C(tone)).Append("}");
        html.Append("h1{margin:14px 0 6px;font-size:20px;font-weight:600}p{margin:6px 0;line-height:1.6}");
        html.Append(".ack{color:").Append(C("Bad")).Append(";font-weight:600}");
        html.Append(".s{color:").Append(C("Muted")).Append(";font-size:12px;word-break:break-all}");
        html.Append("button{margin-top:16px;height:34px;padding:0 20px;font:inherit;font-weight:600;border:0;border-radius:6px;cursor:pointer;");
        html.Append("background:").Append(C("Accent")).Append(";color:").Append(C("OnAccent")).Append("}");
        html.Append("button:hover{filter:brightness(1.08)}");
        html.Append("</style></head><body><div class=\"d l\"></div><div class=\"d r\"></div>");
        html.Append("<div class=\"c\" id=\"lock\"><div class=\"bar\"></div>");
        html.Append("<span class=\"pill\"><span class=\"dot\"></span>").Append(WebUtility.HtmlEncode(title)).Append("</span>");
        html.Append("<h1>").Append(state.IsOpen ? "可以继续了" : "浏览器已暂停").Append("</h1>");
        html.Append("<p id=\"reason\">").Append(WebUtility.HtmlEncode(detail)).Append("</p>");
        if (!state.IsOpen && (state.NeedsAck || state.LockClass == "Security"))
        {
            html.Append("<p class=\"ack\">需要在控制台确认后才能恢复。</p>");
        }

        html.Append("<p class=\"s\">时间：").Append(when.ToString("yyyy-MM-dd HH:mm:ss")).Append("</p>");
        if (url.Length > 0 && url != "about:blank")
        {
            html.Append("<p class=\"s\">要打开的页面：").Append(WebUtility.HtmlEncode(url)).Append("</p>");
        }

        if (state.IsOpen)
        {
            html.Append("<button id=\"reload\" onclick=\"window.chrome.webview.postMessage('reload')\">重新加载</button>");
        }

        html.Append("</div></body></html>");
        return html.ToString();
    }
}
