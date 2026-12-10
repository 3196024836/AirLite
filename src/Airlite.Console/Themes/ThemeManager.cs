using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace AirLite.Gui;

/// <summary>
/// 深浅主题：默认跟随系统（读 AppsUseLightTheme，监听 SystemEvents.UserPreferenceChanged，不轮询），
/// 也可以在设置页或左栏按钮手动指定。切换就是把 App 资源里第 0 个字典（颜色令牌）整本换掉，
/// 界面上所有颜色都是 DynamicResource，自动跟着变；窗口标题栏用 DWM 深色属性跟着变。
/// </summary>
internal static class ThemeManager
{
    /// <summary>系统主题注册表位置。</summary>
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    /// <summary>DWMWA_USE_IMMERSIVE_DARK_MODE。</summary>
    private const int DwmUseDarkMode = 20;

    /// <summary>已经装上的令牌字典是不是深色；还没换过为 null（App.xaml 默认装的那本不算数，启动时一定换一次）。</summary>
    private static bool? applied; // 已应用

    /// <summary>当前是不是深色。</summary>
    public static bool IsDark { get; private set; }

    /// <summary>主题切换后通知（少数要手动重算的地方用，例如左栏的深浅按钮图标）。</summary>
    public static event Action? Applied;

    /// <summary>启动时调用一次：按偏好上色，并开始监听系统主题和偏好变化。</summary>
    public static void Start()
    {
        Apply();
        SystemEvents.UserPreferenceChanged += OnSystemChanged;
        UiPrefs.Changed += Apply;
    }

    /// <summary>退出时解除系统事件（SystemEvents 是静态事件，不解除会让窗口一直被引用）。</summary>
    public static void Stop()
    {
        SystemEvents.UserPreferenceChanged -= OnSystemChanged;
        UiPrefs.Changed -= Apply;
    }

    /// <summary>系统设置变了：深浅色属于 General 类（部分版本报 Color / VisualStyle）。</summary>
    private static void OnSystemChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle)
        {
            Application.Current?.Dispatcher.BeginInvoke(Apply); // 系统事件在别的线程上来
        }
    }

    /// <summary>读系统的应用主题：1 = 浅色，0 = 深色；读不到按浅色。</summary>
    /// <returns>系统要深色返回 true。</returns>
    public static bool SystemPrefersDark()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(PersonalizeKey); // 个性化设置
        return key?.GetValue("AppsUseLightTheme") is int light && light == 0;
    }

    /// <summary>按偏好和系统设置决定深浅，换掉颜色令牌字典（没变就不动）。</summary>
    public static void Apply()
    {
        bool dark = UiPrefs.Theme switch
        {
            "dark" => true,
            "light" => false,
            _ => SystemPrefersDark(),
        }; // 要不要深色
        Application? app = Application.Current; // 应用
        if (app is null)
        {
            return;
        }

        if (applied == dark)
        {
            return;
        }

        applied = dark;
        IsDark = dark;
        app.Resources.MergedDictionaries[0] = new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/AirLite;component/Themes/Tokens.{(dark ? "Dark" : "Light")}.xaml"),
        };
        foreach (Window window in app.Windows)
        {
            PaintTitleBar(window);
        }

        UiLog.Write($"主题 {(dark ? "深色" : "浅色")}（偏好={UiPrefs.Theme}）");
        Applied?.Invoke();
    }

    /// <summary>让窗口标题栏跟着深浅（Win10 2004+ / Win11 支持；不支持就忽略）。</summary>
    /// <param name="window">窗口。</param>
    public static void PaintTitleBar(Window window)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle; // 窗口句柄
        if (hwnd != IntPtr.Zero)
        {
            int value = IsDark ? 1 : 0; // 深色开关
            _ = DwmSetWindowAttribute(hwnd, DwmUseDarkMode, ref value, sizeof(int));
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
