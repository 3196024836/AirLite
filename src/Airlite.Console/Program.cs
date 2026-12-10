namespace AirLite.Gui;

/// <summary>
/// AirLite.exe 入口：第一个参数是命令行命令（status|lock|ack|repair|raw|net-selftest）就走命令行模式，
/// 否则启动界面。界面可用 --pipe 指定管道名（默认 AirLite.Guard）。
/// 同一管道已有控制台在跑时不再开第二个：默认叫它亮出窗口，带 --exit 则叫它锁定全部后退出。
/// 带 --background（开机自启用）时不弹窗口，只进托盘：照常连 Guard、自动检测环境，通过后反代自动恢复。
/// </summary>
internal static class Program
{
    /// <summary>程序入口。</summary>
    /// <param name="args">命令行参数。</param>
    /// <returns>退出码。</returns>
    [STAThread]
    public static int Main(string[] args)
    {
        if (Cli.IsCliCommand(args))
        {
            return Cli.Run(args);
        }

        GuardClient.PipeName = Cli.Option(args, "--pipe") ?? GuardClient.DefaultPipe;
        bool exit = args.Contains("--exit"); // 叫在跑的控制台退出
        bool background = args.Contains(Autostart.BackgroundArg); // 只进托盘
        using Instance? instance = Instance.Claim(GuardClient.PipeName); // 本管道唯一控制台的占位
        if (instance is null)
        {
            // 开机自启撞上已在跑的控制台：什么都不做（不把窗口亮出来）
            return background ? 0 : Instance.Signal(GuardClient.PipeName, exit) ? 0 : 1;
        }

        if (exit)
        {
            return 0; // 没有在跑的控制台，无事可做
        }

        App app = new(); // 应用
        app.InitializeComponent();
        UiPrefs.Load();
        Autostart.EnsureDefault();
        ThemeManager.Start();
        Motion.Start();
        Interact.Start();
        MainWindow window = new(); // 主窗口
        instance.Listen(
            () => window.Dispatcher.BeginInvoke(window.ShowFromTray),
            () => window.Dispatcher.BeginInvoke(() => _ = window.ExitAsync()));
        if (!background)
        {
            return app.Run(window);
        }

        // 后台启动：主窗口建好（轮询、托盘、通知都在构造里启动）但不显示；关主窗口才退出
        app.MainWindow = window;
        app.ShutdownMode = System.Windows.ShutdownMode.OnMainWindowClose;
        return app.Run();
    }
}
