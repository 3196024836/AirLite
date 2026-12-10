using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace AirLite.Gui;

/// <summary>
/// 浏览器容器：控制台里的一个空白子窗口，句柄交给 Guard（workspace.open 的 parentHwnd），
/// 浏览器进程把自己挂到它下面、铺满它。浏览器仍是独立进程；容器被隐藏时浏览器跟着隐藏，容器销毁（控制台关了或崩了）时浏览器自己关。
/// </summary>
internal sealed class BrowserContainer : HwndHost
{
    private const int WsChild = 0x40000000;
    private const int WsVisible = 0x10000000;
    private const int WsClipChildren = 0x02000000;

    /// <summary>容器句柄（还没建好为 0）。</summary>
    public IntPtr Hwnd { get; private set; }

    /// <summary>建窗口：一个 STATIC 子窗口。</summary>
    /// <param name="parent">父窗口。</param>
    /// <returns>句柄。</returns>
    protected override HandleRef BuildWindowCore(HandleRef parent)
    {
        Hwnd = CreateWindowEx(0, "STATIC", "", WsChild | WsVisible | WsClipChildren, 0, 0, 10, 10, parent.Handle,
            IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        return new HandleRef(this, Hwnd);
    }

    /// <summary>销毁窗口。</summary>
    /// <param name="hwnd">句柄。</param>
    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        DestroyWindow(hwnd.Handle);
        Hwnd = IntPtr.Zero;
    }

    /// <summary>容器位置或大小变了（含 DPI 变化后的重排）：马上把挂在下面的浏览器窗口铺满，不等浏览器自己发现。</summary>
    /// <param name="rcBoundingBox">新位置（设备无关单位）。</param>
    protected override void OnWindowPositionChanged(Rect rcBoundingBox)
    {
        base.OnWindowPositionChanged(rcBoundingBox);
        FitChild();
        RoundCorners();
    }

    /// <summary>
    /// 把容器窗口裁成圆角（和工作台窗口的内侧圆角一致）。原生子窗口不吃 WPF 的 Clip，
    /// 不裁的话浏览器的直角会盖住窗口圆角和边框。区域交给系统后由系统负责释放。
    /// </summary>
    private void RoundCorners()
    {
        if (Hwnd == IntPtr.Zero || !GetClientRect(Hwnd, out Native rect))
        {
            return;
        }

        int diameter = (int)Math.Round(Pages.EnterView.InnerRadius * 2 * VisualTreeHelper.GetDpi(this).DpiScaleX); // 圆角直径（物理像素）
        IntPtr region = CreateRoundRectRgn(0, 0, rect.Right + 1, rect.Bottom + 1, diameter, diameter); // 圆角区域
        if (region != IntPtr.Zero && SetWindowRgn(Hwnd, region, true) == 0)
        {
            DeleteObject(region); // 没交出去，自己释放
        }
    }

    /// <summary>换到不同缩放的显示器：按新 DPI 重新测量、排版（容器窗口按物理像素重摆，浏览器随之铺满）。</summary>
    /// <param name="oldDpi">原 DPI。</param>
    /// <param name="newDpi">新 DPI。</param>
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        UiLog.Write($"浏览器容器 DPI {oldDpi.PixelsPerDip:0.##} → {newDpi.PixelsPerDip:0.##}");
        InvalidateMeasure();
        InvalidateArrange();
    }

    /// <summary>浏览器窗口铺满容器客户区。</summary>
    private void FitChild()
    {
        IntPtr child = Hwnd == IntPtr.Zero ? IntPtr.Zero : GetWindow(Hwnd, GwChild); // 浏览器窗口
        if (child != IntPtr.Zero && GetClientRect(Hwnd, out Native rect))
        {
            SetWindowPos(child, IntPtr.Zero, 0, 0, rect.Right, rect.Bottom, SwpNoZOrder | SwpNoActivate | SwpAsync);
        }
    }

    private const uint GwChild = 5;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpAsync = 0x4000;

    /// <summary>Win32 RECT。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Native
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hwnd, out Native rect);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(int exStyle, string className, string windowName, int style, int x, int y,
        int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hwnd, IntPtr region, bool redraw);
}
