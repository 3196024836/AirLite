using System.ComponentModel;

using Microsoft.Web.WebView2.WinForms;

namespace Airlite.Browser;

/// <summary>一个标签页：承载一个 WebView2，并记住“真实网址”和锁定页状态。</summary>
internal sealed class BrowserTab : Panel
{
    /// <summary>浏览器控件。</summary>
    public WebView2 View { get; } = new() { Dock = DockStyle.Fill };

    /// <summary>真实网址：锁定前正在看的页面，或锁定期间用户想打开的页面。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string RealUrl { get; set; }

    /// <summary>尚未真正加载过（放行后自动加载，不需要点按钮）。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Pending { get; set; } = true;

    /// <summary>当前显示的是壳内锁定页。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool ShowingLock { get; set; }

    /// <summary>当前显示的是 Claude 检测页（只在检测中、或检测没过时保留给你看）。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool ShowingCheck { get; set; }

    /// <summary>当前锁定页的内容签名，用来避免相同状态反复刷新。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string LockSignature { get; set; } = string.Empty;

    /// <summary>标签上的小图标（地球 / 锁 / 盾牌），由 BrowserForm 按状态设置，TabStrip 画。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string Glyph { get; set; } = "\uE774";

    /// <summary>创建标签页。</summary>
    /// <param name="url">初始网址。</param>
    public BrowserTab(string url)
    {
        RealUrl = url;
        Text = "新标签页";
        AccessibleRole = AccessibleRole.PageTab;
        Padding = new Padding(0);
        Controls.Add(View);
    }
}
