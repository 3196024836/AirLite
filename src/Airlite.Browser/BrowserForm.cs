using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

using Microsoft.Web.WebView2.Core;

namespace Airlite.Browser;

/// <summary>
/// 浏览器外壳主窗口：颜色条、工具栏、状态牌、标签页，以及按 Guard 状态切换锁定页。
/// Claude 检测中（Checking）：第一个标签只开检测页，读数交给 Guard 判定；其它导航一律拦下。
/// 嵌入模式（--parent）：做成控制台容器窗口的子窗口，跟着容器大小走，容器没了就自己关（进程仍独立）。
/// </summary>
internal sealed partial class BrowserForm : Form
{
    private readonly SessionInfo session; // 会话参数
    private readonly GuardClient guard; // Guard 客户端
    private readonly string workspace; // 工作区 id
    private readonly Panel pageHost = new() { Dock = DockStyle.Fill }; // 页面区（各标签的 WebView2 放这里）
    private readonly TabStrip tabs; // 标签栏（自己画的圆角标签）
    private readonly Panel toolbar = new() { Dock = DockStyle.Top, Height = 44, Padding = new Padding(8, 4, 8, 4) }; // 工具栏
    private readonly Panel toolbarLine = new() { Dock = DockStyle.Top, Height = 1 }; // 工具栏下沿
    private readonly AddressBar addressBar = new(); // 地址栏（圆角框）
    private readonly Badge badge = new("安全状态"); // 安全徽章：已放行 / 检测中 / 锁定
    // WinForms 的 Flat 按钮禁用时会忽略 ForeColor，深色工具栏上变成黑字。
    private sealed class CheckPageButton : Button
    {
        protected override void OnPaint(PaintEventArgs e)
        {
            if (Enabled || !Chrome.IsDark)
            {
                base.OnPaint(e);
                return;
            }

            e.Graphics.Clear(Chrome.Bar);
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, Chrome.Sub,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }
    }

    private readonly CheckPageButton checkPage = new()
    {
        Dock = DockStyle.Right, AutoSize = true, FlatStyle = FlatStyle.Flat, Enabled = false,
        Text = "打开 Claude 检测页面", AccessibleName = "打开 Claude 检测页面", Cursor = Cursors.Hand,
    };
    private readonly Badge exitBadge = new("出口") { MaxWidth = 260 }; // 出口徽章：地区 · IP
    private readonly IconButton back = new("\uE72B", "后退"); // 后退
    private readonly IconButton forward = new("\uE72A", "前进"); // 前进
    private readonly IconButton reload = new("\uE72C", "刷新"); // 刷新
    private readonly System.Windows.Forms.Timer poll = new() { Interval = 1000 }; // 状态轮询
    private CoreWebView2Environment? environment; // 共享的浏览器环境
    private BrowserState state = new("Verifying", "正在连接 Guard", null, false, null, null); // 当前状态
    private DateTime stateSince = DateTime.Now; // 当前状态开始时间
    private bool polling; // 上一次轮询还没结束
    private readonly IntPtr parent; // 嵌入的容器窗口（0 = 顶层窗口）
    private readonly bool hidden; // 只做 Claude 检测（首页重新检测）：后台无窗口，不进任务栏、不抢焦点、不弹框
    private readonly System.Windows.Forms.Timer fit = new() { Interval = 200 }; // 嵌入模式：跟随容器大小、发现容器消失
    private BrowserTab? checkTab; // 显示 Claude 检测页的标签
    private bool checkRejected; // 失败已由 Guard 确认；快速重试时，两次状态查询之间可能错过 Locked
    private bool checkSent; // 本轮检测读数已交
    private DateTime checkSince = DateTime.Now; // 本轮检测开始时刻
    private string lastReadings = string.Empty; // 上一次抓到的完整读数（连续两次一致才交，避免页面还在变）
    private string timezone; // 当前时区（起始按出口；Claude 检测页说不一致时 Guard 会让它改成 Claude 出口的时区）

    /// <summary>创建主窗口。</summary>
    /// <param name="session">会话参数。</param>
    /// <param name="guard">Guard 客户端。</param>
    /// <param name="workspace">工作区 id。</param>
    /// <param name="parentHwnd">控制台容器窗口句柄；0 为顶层窗口。</param>
    /// <param name="hidden">后台无窗口（只做 Claude 检测）。</param>
    public BrowserForm(SessionInfo session, GuardClient guard, string workspace, long parentHwnd = 0, bool hidden = false)
    {
        this.session = session;
        timezone = session.Timezone;
        this.guard = guard;
        this.workspace = workspace;
        this.hidden = hidden;
        parent = new IntPtr(parentHwnd);
        if (hidden)
        {
            // 窗口放在屏幕外：内核照常加载、执行检测页脚本（隐藏窗口里 WebView2 不渲染，Show 之前也建不起来）
            ShowInTaskbar = false;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-20000, -20000);
        }

        if (parent != IntPtr.Zero)
        {
            // 不当顶层窗体：顶层窗体会被 WinForms 设所有者（GWL_HWNDPARENT），子窗口因此被挂回它自己的隐藏窗口下
            TopLevel = false;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            fit.Tick += (_, _) => FitToParent();
        }

        Text = "AirLite · " + session.Name; // 标题不含任何密码
        using (Stream brand = typeof(BrowserForm).Assembly.GetManifestResourceStream("AirLite.ico")!)
        {
            Icon = new Icon(brand); // 整份多尺寸图标：标题栏、任务栏各取对应的帧
        }

        Width = 1200;
        Height = 800;
        Font = new Font("Microsoft YaHei UI", 9f);

        // 从上到下：（顶层窗口才有的）工作区颜色条、标签栏、工具栏、页面区。嵌入控制台时颜色已由控制台表达，不再画条
        tabs = new TabStrip(pageHost);
        Panel gap = new() { Dock = DockStyle.Left, Width = 8 }; // 按钮和地址栏之间的空隙
        Panel badgeGap = new() { Dock = DockStyle.Right, Width = 4 }; // 地址栏和徽章之间的空隙
        toolbar.Controls.Add(addressBar);
        toolbar.Controls.Add(gap);
        toolbar.Controls.Add(badgeGap);
        checkPage.FlatAppearance.BorderSize = 0;
        checkPage.Click += async (_, _) =>
        {
            if (state.IsOpen) await AddTabAsync(session.CheckUrl);
        };
        toolbar.Controls.Add(checkPage);
        toolbar.Controls.Add(exitBadge);
        toolbar.Controls.Add(badge);
        toolbar.Controls.Add(reload);
        toolbar.Controls.Add(forward);
        toolbar.Controls.Add(back);
        Controls.Add(pageHost);
        Controls.Add(toolbarLine);
        Controls.Add(toolbar);
        Controls.Add(tabs);
        if (parent == IntPtr.Zero)
        {
            Controls.Add(new Panel { Dock = DockStyle.Top, Height = 4, BackColor = ParseColor(session.Color) }); // 颜色条
        }

        back.Click += (_, _) => CurrentCore()?.GoBack();
        forward.Click += (_, _) => CurrentCore()?.GoForward();
        reload.Click += (_, _) => ReloadCurrent();
        tabs.AddRequested += (_, _) => _ = AddTabAsync("about:blank");
        tabs.CloseRequested += (_, tab) => CloseTab(tab);
        addressBar.Box.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                if (tabs.Selected is BrowserTab tab)
                {
                    addressBar.Box.Modified = false;
                    Go(tab, NormalizeUrl(addressBar.Box.Text));
                    SyncAddress();
                }
            }
        };
        // 首次显示时系统会自动聚焦输入框。仅保护本标签尚未提交的编辑。
        void ResetAddress()
        {
            addressBar.Box.Modified = false;
            SyncAddress();
        }
        tabs.SelectedChanged += (_, _) => ResetAddress();
        addressBar.Box.Leave += (_, _) => ResetAddress();
        addressBar.Box.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape)
            {
                e.SuppressKeyPress = true;
                ResetAddress();
            }
        };
        poll.Tick += (_, _) => _ = PollAsync();
        Shown += async (_, _) => await StartAsync();
        FormClosed += (_, _) =>
        {
            poll.Stop();
            fit.Stop();
        };
        PaintTheme();
        UpdateBadge();
    }

    /// <summary>快捷键：Ctrl+T 新标签，Ctrl+W 关当前标签（标签栏上的 + 和 × 是自己画的，键盘也要能用）。</summary>
    /// <param name="msg">消息。</param>
    /// <param name="keyData">按键。</param>
    /// <returns>是否已处理。</returns>
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == (Keys.Control | Keys.T))
        {
            _ = AddTabAsync("about:blank");
            return true;
        }

        if (keyData == (Keys.Control | Keys.W) && tabs.Selected is BrowserTab tab)
        {
            CloseTab(tab);
            return true;
        }

        return base.ProcessCmdKey(ref msg, keyData);
    }

    /// <summary>按 Chrome 当前那套颜色刷一遍外壳（工具栏、地址栏、标签栏、徽章、按钮）。</summary>
    private void PaintTheme()
    {
        BackColor = Chrome.Tok("Bg");
        pageHost.BackColor = Chrome.Tok("Bg");
        toolbar.BackColor = Chrome.Bar;
        toolbarLine.BackColor = Chrome.Line;
        checkPage.ForeColor = Chrome.Ink;
        checkPage.FlatAppearance.MouseOverBackColor = Chrome.Hover;
        addressBar.ApplyTheme();
        foreach (Control control in toolbar.Controls)
        {
            control.BackColor = Chrome.Bar;
            control.Invalidate();
        }

        tabs.Invalidate();
    }

    /// <summary>主题变了：换颜色、重画外壳，并让锁定页按新颜色重出。</summary>
    /// <param name="theme">dark 或 light。</param>
    private void SwitchTheme(string theme)
    {
        bool dark = theme == "dark"; // 是否深色
        if (dark == Chrome.IsDark)
        {
            return;
        }

        Chrome.Use(dark);
        PaintTheme();
        foreach (BrowserTab tab in tabs.Pages)
        {
            tab.View.DefaultBackgroundColor = Chrome.Tok("Bg");
            tab.LockSignature = string.Empty; // 签名里不含主题：清掉，ApplyToTab 会按新颜色重画锁定页
        }
    }

    /// <summary>嵌入模式：建窗口时就是容器的子窗口（无边框、不进任务栏）。
    /// 不能先建顶层窗口再改样式——WinForms 会重建句柄，把窗口停到自己的隐藏停靠窗口下。</summary>
    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams; // 默认参数
            if (parent != IntPtr.Zero)
            {
                cp.Parent = parent;
                cp.Style = (int)((cp.Style | WsChild | WsClipChildren) & ~(WsPopup | WsCaption | WsThickFrame));
                cp.ExStyle &= ~WsExAppWindow;
            }
            else if (hidden)
            {
                cp.ExStyle = (cp.ExStyle | WsExToolWindow | WsExNoActivate) & ~WsExAppWindow; // 不进任务栏和 Alt+Tab、不抢焦点
            }

            return cp;
        }
    }

    /// <summary>嵌入模式：窗口句柄建好后确认挂在容器下，开始跟随容器大小。</summary>
    /// <param name="e">参数。</param>
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (parent == IntPtr.Zero)
        {
            return;
        }

        if (!IsWindow(parent))
        {
            BeginInvoke(Close); // 容器已经没了
            return;
        }

        if (GetParent(Handle) != parent)
        {
            SetParent(Handle, parent); // CreateParams 已指定父窗口；万一 WinForms 重建句柄时没带上，再挂一次
        }

        FitToParent();
        fit.Start();
    }

    /// <summary>嵌入模式：铺满容器客户区；容器消失（控制台关了或崩了）就正常关闭，让内核写盘。</summary>
    private void FitToParent()
    {
        if (!IsWindow(parent))
        {
            fit.Stop();
            poll.Stop();
            if (IsHandleCreated)
            {
                Close(); // 容器正常关闭：自己的窗口还在，走正常关闭让内核写盘
            }

            Application.ExitThread(); // 容器进程崩了：系统已连带销毁本窗口，Close 无从发起，直接退出消息循环
            return;
        }

        if (GetClientRect(parent, out Rect rect) && (Left != 0 || Top != 0 || Width != rect.Right || Height != rect.Bottom))
        {
            SetWindowPos(Handle, IntPtr.Zero, 0, 0, rect.Right, rect.Bottom, SwpNoZOrder | SwpNoActivate);
        }
    }

    private const long WsChild = 0x40000000L;
    private const long WsPopup = 0x80000000L;
    private const long WsCaption = 0x00C00000L;
    private const long WsThickFrame = 0x00040000L;
    private const long WsClipChildren = 0x02000000L;
    private const int WsExAppWindow = 0x00040000;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;

    /// <summary>后台检测窗口显示时不抢焦点。</summary>
    protected override bool ShowWithoutActivation => hidden;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetParent(IntPtr child, IntPtr newParent);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out Rect rect);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    /// <summary>解析 #RRGGBB 颜色，失败时用默认蓝。</summary>
    /// <param name="text">颜色文本。</param>
    /// <returns>颜色。</returns>
    private static Color ParseColor(string text)
    {
        try
        {
            return ColorTranslator.FromHtml(text);
        }
        catch (Exception)
        {
            return Color.FromArgb(0x4F, 0x8E, 0xF7);
        }
    }

    /// <summary>创建浏览器环境、打开首个标签并开始轮询状态。</summary>
    /// <returns>异步任务。</returns>
    private async Task StartAsync()
    {
        try
        {
            Directory.CreateDirectory(session.UserDataDir);
            Directory.CreateDirectory(session.DownloadsDir);
            CoreWebView2EnvironmentOptions options = new()
            {
                AdditionalBrowserArguments = BuildBrowserArguments(),
                Language = session.Language,
            }; // 环境选项
            environment = await CoreWebView2Environment.CreateAsync(session.RuntimeDir, session.UserDataDir, options);
        }
        catch (Exception error)
        {
            if (!hidden)
            {
                MessageBox.Show("浏览器内核启动失败：" + error.Message, "AirLite", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }

            Close(); // 后台检测：不弹框，Guard 到点按无法判定记下
            return;
        }

        poll.Start();
        _ = PollAsync();
        await AddTabAsync(session.HomeUrl == "about:blank" && !hidden ? "https://claude.ai/" : session.HomeUrl);
        if (session.TestUrls is not null)
        {
            _ = RunTestHookAsync();
        }
    }

    /// <summary>拼出浏览器启动参数。代理密码不在其中（走 BasicAuthenticationRequested）。</summary>
    /// <returns>参数字符串。</returns>
    private string BuildBrowserArguments()
    {
        // MAP * ~NOTFOUND 会把代理地址 127.0.0.1 本身也映射成“找不到”（实测：不加 EXCLUDE 时所有请求都报
        // ERR_PROXY_CONNECTION_FAILED，代理收不到任何连接），所以要 EXCLUDE 127.0.0.1；域名仍全部不在本地解析。
        // 关闭 DoH：Chromium 里 DoH 由功能开关 DnsOverHttps 控制（net/dns 的 features::kDnsOverHttps，
        // 对应 chrome://flags 的 dns-over-https）；用 --disable-features 关闭。是否真正出现在浏览器进程命令行，由自测核对。
        return string.Join(' ',
            $"--proxy-server=http://127.0.0.1:{session.ProxyPort}",
            "--proxy-bypass-list=<-loopback>",
            "--host-resolver-rules=\"MAP * ~NOTFOUND , EXCLUDE 127.0.0.1\"",
            "--disable-quic",
            "--force-webrtc-ip-handling-policy=disable_non_proxied_udp",
            "--webrtc-ip-handling-policy=disable_non_proxied_udp",
            $"--accept-lang={session.Language}",
            "--disable-background-networking",
            "--disable-component-update",
            "--disable-sync",
            "--disable-domain-reliability",
            "--no-pings",
            "--disable-features=DnsOverHttps",
            hidden ? "--disable-backgrounding-occluded-windows --disable-renderer-backgrounding" : string.Empty); // 屏幕外的检测窗口不降速
    }

    /// <summary>当前标签的浏览器核心。</summary>
    /// <returns>核心；没有则 null。</returns>
    private CoreWebView2? CurrentCore()
    {
        return tabs.Selected?.View.CoreWebView2;
    }

    /// <summary>把输入的文本规范成可导航的网址（只允许 http、https、about:blank）。</summary>
    /// <param name="text">用户输入。</param>
    /// <returns>网址。</returns>
    private static string NormalizeUrl(string text)
    {
        string input = text.Trim(); // 输入
        if (input == "about:blank")
        {
            return input;
        }

        if (!input.Contains("://", StringComparison.Ordinal))
        {
            input = "https://" + input;
        }

        return Uri.TryCreate(input, UriKind.Absolute, out Uri? uri) && uri.Scheme is "http" or "https"
            ? uri.AbsoluteUri
            : "about:blank";
    }

    /// <summary>新建标签页并初始化浏览器核心。</summary>
    /// <param name="url">初始网址。</param>
    /// <returns>新标签。</returns>
    private async Task<BrowserTab> AddTabAsync(string url)
    {
        BrowserTab tab = new(url); // 新标签
        tab.View.DefaultBackgroundColor = Chrome.Tok("Bg");
        tabs.Add(tab);
        await tab.View.EnsureCoreWebView2Async(environment);
        CoreWebView2 core = tab.View.CoreWebView2; // 核心
        ConfigureCore(tab, core);
        await InstallTimezoneAsync(core);
        ApplyToTab(tab);
        if (url == "about:blank" && state.IsOpen && !hidden && tabs.Selected == tab && !addressBar.Box.Modified)
        {
            ActiveControl = addressBar.Box;
            addressBar.Box.SelectAll();
        }
        return tab;
    }

    /// <summary>设置标签的功能开关并挂上拦截事件。</summary>
    /// <param name="tab">标签。</param>
    /// <param name="core">浏览器核心。</param>
    private void ConfigureCore(BrowserTab tab, CoreWebView2 core)
    {
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.IsPasswordAutosaveEnabled = false;
        core.Settings.IsGeneralAutofillEnabled = false;

        // 代理 407：只对“来自代理的挑战”回答。事件的 Uri 对代理挑战是代理服务器地址，网站的 401 则是网站地址。
        core.BasicAuthenticationRequested += (_, e) =>
        {
            if (Uri.TryCreate(e.Uri, UriKind.Absolute, out Uri? uri) && uri.Host == "127.0.0.1" && uri.Port == session.ProxyPort)
            {
                e.Response.UserName = session.ProxyUser;
                e.Response.Password = session.ProxyPass;
            }
            else
            {
                e.Cancel = true; // 网站的 401 不给代理密码
            }
        };
        core.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;
        core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        core.DownloadStarting += (_, e) =>
        {
            e.ResultFilePath = UniqueDownloadPath(e.ResultFilePath);
            e.Handled = true; // 不弹系统下载条，也不自动打开
        };
        core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true; // 一律在壳内开新标签
            string target = NormalizeUrl(e.Uri); // 目标网址
            BeginInvoke(() => _ = AddTabAsync(target));
        };
        core.NavigationStarting += (_, e) => OnNavigationStarting(tab, e);
        core.NavigationCompleted += (_, e) => OnNavigationCompleted(tab, e);
        core.SourceChanged += (_, _) =>
        {
            string source = core.Source; // 当前网址
            if (!tab.ShowingLock && state.IsOpen && !source.StartsWith("data:", StringComparison.Ordinal))
            {
                tab.RealUrl = source;
                SyncAddress();
            }
        };
        core.DocumentTitleChanged += (_, _) =>
        {
            if (!tab.ShowingLock)
            {
                tab.Text = Shorten(core.DocumentTitle);
            }
        };
        core.WebMessageReceived += (_, e) =>
        {
            if (tab.ShowingLock && state.IsOpen && e.TryGetWebMessageAsString() == "reload")
            {
                Restore(tab);
            }
        };
    }

    /// <summary>把下载文件名固定到下载目录内（只取文件名、重名加序号）。</summary>
    /// <param name="requested">浏览器给的默认路径。</param>
    /// <returns>最终路径。</returns>
    private string UniqueDownloadPath(string requested)
    {
        string name = Path.GetFileName(requested); // 只取文件名，防止路径穿越
        if (string.IsNullOrWhiteSpace(name))
        {
            name = "download";
        }

        string path = Path.Combine(session.DownloadsDir, name); // 目标路径
        for (int i = 1; File.Exists(path); i++)
        {
            path = Path.Combine(session.DownloadsDir, $"{Path.GetFileNameWithoutExtension(name)} ({i}){Path.GetExtension(name)}");
        }

        return path;
    }

    /// <summary>缩短标签标题。</summary>
    /// <param name="title">标题。</param>
    /// <returns>不超过 20 个字符的标题。</returns>
    private static string Shorten(string title)
    {
        return title.Length <= 20 ? title : title[..20] + "…";
    }

    /// <summary>导航开始：锁定期间拦下非锁定页的导航，放行期间记录真实网址。</summary>
    /// <param name="tab">标签。</param>
    /// <param name="e">事件参数。</param>
    private void OnNavigationStarting(BrowserTab tab, CoreWebView2NavigationStartingEventArgs e)
    {
        if (e.Uri.StartsWith("data:text/html", StringComparison.Ordinal))
        {
            return; // 壳内锁定页自己的导航
        }

        if (tab.ShowingCheck)
        {
            if (!(state.State == "Checking" && tab == checkTab && SameSite(e.Uri, session.CheckUrl)))
            {
                e.Cancel = true; // 检测页上只许走检测站自己的页面
            }

            return;
        }

        if (IsOAuthCallback(e.Uri))
        {
            e.Cancel = true; // 授权回调不走网络：交给 Guard，由它核对后转给登录进程
            string callback = e.Uri; // 回调地址
            _ = ForwardCallbackAsync(tab, callback);
            return;
        }

        tab.RealUrl = e.Uri;
        if (!state.IsOpen)
        {
            e.Cancel = true;
            tab.LockSignature = string.Empty;
            BeginInvoke(() => ApplyToTab(tab));
            return;
        }

        tab.ShowingLock = false;
        tab.Pending = false;
        SyncAddress();
    }

    /// <summary>是不是反代授权登录的回调地址（http://localhost:54545/callback）。</summary>
    /// <param name="url">网址。</param>
    /// <returns>是否。</returns>
    private static bool IsOAuthCallback(string url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback
            && uri.Port == 54545 && uri.AbsolutePath == "/callback";
    }

    /// <summary>把授权回调交给 Guard，在标签里显示结果。</summary>
    /// <param name="tab">标签。</param>
    /// <param name="url">回调地址。</param>
    /// <returns>异步任务。</returns>
    private async Task ForwardCallbackAsync(BrowserTab tab, string url)
    {
        string message; // 显示给用户的结果
        try
        {
            JsonObject request = new() { ["cmd"] = "browser.oauthCallback", ["url"] = url }; // 请求
            JsonObject response = await Task.Run(() => guard.Call(request)); // 响应
            message = response["ok"]?.GetValue<bool>() == true
                ? "授权已交给 AirLite，正在完成登录，可以关掉这个标签。"
                : $"授权回调被拒绝：{response["error"]?.GetValue<string>()}";
        }
        catch (Exception error)
        {
            message = $"授权回调没交出去：{error.Message}";
        }

        tab.View.CoreWebView2?.NavigateToString(
            $"<html><body style=\"font-family:Segoe UI,Microsoft YaHei;padding:48px;background:{Palette.Css(Palette.Of(Chrome.IsDark)["Bg"])};color:{Palette.Css(Palette.Of(Chrome.IsDark)["Ink"])}\"><h2>AirLite 反代授权</h2><p>{System.Net.WebUtility.HtmlEncode(message)}</p></body></html>");
    }

    /// <summary>两个网址是不是同一站点（协议 + 主机）。</summary>
    /// <param name="url">网址。</param>
    /// <param name="site">站点网址。</param>
    /// <returns>是否同站。</returns>
    private static bool SameSite(string url, string site)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out Uri? a) && Uri.TryCreate(site, UriKind.Absolute, out Uri? b)
            && a.Scheme == b.Scheme && string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>导航完成时只处理当前已放行的页面；后台检测和迟到的旧导航不应抢焦点。</summary>
    /// <param name="tab">标签。</param>
    /// <param name="e">事件参数。</param>
    private void OnNavigationCompleted(BrowserTab tab, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (e.IsSuccess && !hidden && state.IsOpen && tab.View.CoreWebView2?.Source is string source
            && !source.StartsWith("data:", StringComparison.Ordinal) && source != "about:blank")
        {
            FocusLoadedPage(tab);
        }
        NavigationDone?.Invoke(tab, e);
    }

    /// <summary>只改变当前窗体内的活动控件，不激活窗口，也不打断用户正在输入的新地址。</summary>
    /// <param name="tab">完成导航的标签。</param>
    private void FocusLoadedPage(BrowserTab tab)
    {
        if (tabs.Selected == tab && !tab.ShowingLock && !tab.ShowingCheck && !tab.IsDisposed
            && !addressBar.Box.Modified && tab.RealUrl != "about:blank")
        {
            ActiveControl = tab.View;
        }
    }

    /// <summary>地址栏输入的导航：锁定期间只显示锁定页。</summary>
    /// <param name="tab">标签。</param>
    /// <param name="url">网址。</param>
    private void Go(BrowserTab tab, string url)
    {
        tab.RealUrl = url;
        tab.Pending = false;
        if (!state.IsOpen)
        {
            tab.LockSignature = string.Empty;
            ApplyToTab(tab);
            return;
        }

        tab.ShowingLock = false;
        tab.View.CoreWebView2?.Navigate(url);
    }

    /// <summary>从锁定页恢复到真实网址。</summary>
    /// <param name="tab">标签。</param>
    private void Restore(BrowserTab tab)
    {
        tab.ShowingLock = false;
        tab.Pending = false;
        tab.LockSignature = string.Empty;
        tab.View.CoreWebView2.Navigate(tab.RealUrl);
        LogEvent("restore", tab, null);
    }

    /// <summary>刷新当前标签；锁定页上已放行时等同点“重新加载”。</summary>
    private void ReloadCurrent()
    {
        if (tabs.Selected is not BrowserTab tab || tab.View.CoreWebView2 is null)
        {
            return;
        }

        if (tab.ShowingLock)
        {
            if (state.IsOpen)
            {
                Restore(tab);
            }

            return;
        }

        tab.View.CoreWebView2.Reload();
    }

    /// <summary>关闭一个标签；最后一个标签不关。</summary>
    /// <param name="tab">标签。</param>
    private void CloseTab(BrowserTab tab)
    {
        if (tabs.Pages.Count > 1)
        {
            if (checkTab == tab)
            {
                checkTab = null;
            }

            tabs.Remove(tab);
            tab.View.Dispose();
            tab.Dispose();
        }
    }

    /// <summary>让地址栏显示当前标签的真实网址。</summary>
    private void SyncAddress()
    {
        if (tabs.Selected is BrowserTab tab)
        {
            addressBar.Glyph = tab.RealUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? "\uE72E" : "\uE774";
            if (!addressBar.Box.Focused || !addressBar.Box.Modified)
            {
                addressBar.Box.Text = tab.RealUrl;
            }
        }
    }

    /// <summary>按当前 Guard 状态调整一个标签：锁定页、放行后自动加载或显示“重新加载”。</summary>
    /// <param name="tab">标签。</param>
    private void ApplyToTab(BrowserTab tab)
    {
        CoreWebView2? core = tab.View.CoreWebView2; // 核心
        if (core is null)
        {
            return;
        }

        if (state.State == "Checking" && (checkTab ?? tab) == tab)
        {
            checkTab = tab;
            if (!tab.ShowingCheck)
            {
                tab.ShowingCheck = true;
                tab.ShowingLock = false;
                tab.LockSignature = string.Empty;
                tab.Text = "Claude 检测";
                tab.Glyph = "\uE721";
                core.Navigate(session.CheckUrl);
                LogEvent("checkPage", tab, session.CheckUrl);
            }

            return;
        }

        if (tab.ShowingCheck)
        {
            if (state is { State: "Locked", Kind: "claude-check" })
            {
                return; // 检测没过：留着检测页给你看是哪项（线路已断，页面不会再变）
            }

            tab.ShowingCheck = false;
            checkTab = null;
            tab.Pending = state.IsOpen; // 通过了就自动打开原来要去的页面
        }

        if (state.IsOpen && tab.Pending)
        {
            tab.Pending = false;
            tab.ShowingLock = false;
            tab.Glyph = "\uE774";
            core.Navigate(tab.RealUrl);
            return;
        }

        if (!state.IsOpen || tab.ShowingLock)
        {
            string signature = $"{state.State}|{state.Reason}|{state.LockClass}|{state.NeedsAck}|{tab.RealUrl}"; // 内容签名
            if (tab.ShowingLock && tab.LockSignature == signature)
            {
                return;
            }

            tab.ShowingLock = true;
            tab.LockSignature = signature;
            tab.Text = state.IsOpen ? "已放行" : "已锁定";
            tab.Glyph = state.IsOpen ? "\uE774" : "\uE72E";
            tabs.Invalidate();
            core.NavigateToString(LockPage.Build(state, tab.RealUrl, session.Color, stateSince, Chrome.IsDark));
            LogEvent("lockPage", tab, null);
        }
    }

    /// <summary>每秒向 Guard 查询状态，更新状态牌和各标签。</summary>
    /// <returns>异步任务。</returns>
    private async Task PollAsync()
    {
        if (polling)
        {
            return;
        }

        polling = true;
        try
        {
            BrowserState next; // 新状态
            try
            {
                JsonObject request = new() { ["cmd"] = "browser.state", ["workspace"] = workspace }; // 请求
                JsonObject response = await Task.Run(() => guard.Call(request)); // 响应
                next = response["ok"]?.GetValue<bool>() == true
                    ? BrowserState.Parse(response["data"]!.AsObject())
                    : BrowserState.Unreachable(response["error"]?.GetValue<string>() ?? "Guard 拒绝");
            }
            catch (Exception error)
            {
                next = BrowserState.Unreachable(error.Message);
            }

            if (next.Theme is { } theme)
            {
                SwitchTheme(theme);
            }

            if (next.State == "Closed")
            {
                // Guard 已撤放行并要求关闭：正常关窗，让内核把 Cookie、localStorage 写盘后退出（不等被强杀）。
                poll.Stop();
                Close();
                return;
            }

            if (next.State == "Checking" && (state.State != "Checking" || checkRejected))
            {
                checkRejected = false;
                checkSent = false;
                lastReadings = string.Empty;
                checkSince = DateTime.Now;
                if (checkTab is not null)
                {
                    checkTab.ShowingCheck = false; // 新一轮检测（如点了「重新检测」）：重新加载检测页，不读上一轮留下的结果
                }
            }

            if (next != state)
            {
                if (next.State != state.State || next.Reason != state.Reason)
                {
                    stateSince = DateTime.Now;
                }

                state = next;
            }

            if (next.Navigate is { } target && next.IsOpen)
            {
                await AddTabAsync(target); // 反代授权页：新开标签
            }

            UpdateBadge();
            foreach (BrowserTab tab in tabs.Pages.ToList())
            {
                ApplyToTab(tab);
            }

            if (state.State == "Checking")
            {
                await ReportCheckAsync();
            }
        }
        finally
        {
            polling = false;
        }
    }

    /// <summary>
    /// 抓检测页读数：七项齐了且连续两次一致就交给 Guard；快到 Guard 的上限还没齐，就把已有的交上去（缺项由 Guard 算“无法判定”）。
    /// 每轮检测只交一次。
    /// </summary>
    /// <returns>异步任务。</returns>
    private async Task ReportCheckAsync()
    {
        if (checkSent || checkTab is not { ShowingCheck: true } tab || tab.View.CoreWebView2 is not { } core)
        {
            return;
        }

        JsonObject readings; // 读数
        try
        {
            string raw = await core.ExecuteScriptAsync(ClaudeScraper.Script); // 脚本返回的 JSON 字符串字面量
            readings = JsonNode.Parse(JsonNode.Parse(raw)?.GetValue<string>() ?? "{}") as JsonObject ?? [];
        }
        catch (Exception)
        {
            readings = []; // 页面还没好或换页中
        }

        string text = readings.ToJsonString(); // 本次读数
        bool complete = ClaudeScraper.Keys.All(readings.ContainsKey); // 七项齐了
        bool stable = complete && text == lastReadings; // 和上次一样
        bool late = (DateTime.Now - checkSince).TotalMilliseconds > session.CheckTimeoutMs - 5000; // 快超时
        lastReadings = complete ? text : string.Empty;
        if (!stable && !late)
        {
            return;
        }

        checkSent = true;
        LogEvent("claudeCheck", tab, text);
        try
        {
            JsonObject request = new() { ["cmd"] = "browser.claudeCheck", ["workspace"] = workspace, ["readings"] = readings }; // 请求
            JsonObject response = await Task.Run(() => guard.Call(request)); // 响应
            LogEvent("claudeVerdict", tab, response.ToJsonString());
            JsonNode? verdict = response["data"] ?? response; // 判定
            // 临时检测的最终回执就是关窗通知，不再多等一次状态查询。重测回执不含 closed。
            if (hidden && verdict["closed"]?.GetValue<bool>() == true)
            {
                poll.Stop();
                Close();
                return;
            }
            // 时区重试由下方立即导航一次，不能再被下一次状态更新当成拒绝而重复刷新。
            checkRejected = verdict["accepted"]?.GetValue<bool>() == true && verdict["retry"]?.GetValue<bool>() != true
                && verdict["passed"]?.GetValue<bool>() != true;
            if (verdict["retry"]?.GetValue<bool>() == true && verdict["timezone"]?.GetValue<string>() is { Length: > 0 } zone)
            {
                await ChangeTimezoneAsync(zone); // 时区对齐到 Claude 出口后重新加载检测页再测
                checkSent = false;
                lastReadings = string.Empty;
                checkSince = DateTime.Now;
                tab.ShowingCheck = false;
                ApplyToTab(tab);
            }
        }
        catch (Exception error)
        {
            LogEvent("claudeVerdict", tab, "error: " + error.Message); // 交不上：Guard 到点按无法判定处理
        }
    }

    /// <summary>刷新安全徽章和出口徽章（颜色用状态四色：放行绿、检测黄、锁定红；出口是中性信息）。</summary>
    private void UpdateBadge()
    {
        string exit = string.Join(" · ", new[] { state.ExitCountry, state.ExitIp }.Where(part => !string.IsNullOrEmpty(part))); // 出口
        checkPage.Enabled = state.IsOpen;
        exitBadge.Set("\uE774", exit, "Neutral");
        if (state.IsOpen)
        {
            badge.Set(string.Empty, "已放行", "Ok");
        }
        else if (state.State == "Checking")
        {
            badge.Set(string.Empty, "Claude 检测中", "Warn");
        }
        else if (state.State == "Verifying")
        {
            badge.Set(string.Empty, "检测中" + (string.IsNullOrEmpty(state.Reason) ? string.Empty : "：" + state.Reason), "Warn");
        }
        else
        {
            bool ack = state.NeedsAck || state.LockClass == "Security"; // 需要控制台确认
            badge.Set(string.Empty, "锁定：" + (state.Reason ?? "出口环境异常") + (ack ? " · 需要在控制台确认" : string.Empty), "Bad");
        }
    }
}
