"""变异测试：把被测代码故意改坏（一次一处），确认 Airlite.ConsoleUnit 每次都失败；最后用原代码再跑一次确认通过。
用法：python -I run_mutants.py   （临时副本放 用户目录/Downloads/airlite-mutants，不改源码）"""
import os, shutil, subprocess, sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent.parent
CONSOLE = ROOT / "src" / "Airlite.Console"
DOTNET = shutil.which("dotnet") or "dotnet"
EXE = HERE / "bin" / "Debug" / "net10.0-windows" / "win-x64" / "Airlite.ConsoleUnit.exe"
WORK = Path.home() / "Downloads" / "airlite-mutants"

# (名字, 原文, 改成, 第二处原文, 第二处改成) —— 改 GateLogic.cs 副本
GATE_MUTANTS = [
    ("离开放行不作废点击", "if (newId != id || gate != Gate.Open)", "if (newId != id)", None, None),
    ("换账号不作废点击", "if (newId != id || gate != Gate.Open)", "if (gate != Gate.Open)", None, None),
    ("不在眼前也显示", "return revealed && gate == Gate.Open && shown;", "return revealed && gate == Gate.Open;", None, None),
    ("检测中点进入也算数", "if (currentId == id && gate == Gate.Open)", "if (currentId == id)", None, None),
    ("浏览器没起来也算放行", '"Open" when session.I("browserPid") > 0 => Gate.Open,', '"Open" when session.I("browserPid") >= 0 => Gate.Open,', None, None),
    ("只开线路当成浏览器检测中", 'session.B("lineOnly") ? Gate.Line : Gate.Checking', "Gate.Checking", None, None),
    ("浏览器没起来都当线路在用", 'session.B("lineOnly") ? Gate.Line : Gate.Checking', "Gate.Line", None, None),
    ("待确认的断开当已锁定", "? Gate.Fused : Gate.Locked", "? Gate.Locked : Gate.Locked", None, None),
    ("没就绪也能开总开关", "!busy && hasRelay && (on || IsReady(health))", "!busy && hasRelay", None, None),
    ("开着也不能关", "!busy && hasRelay && (on || IsReady(health))", "!busy && hasRelay && IsReady(health)", None, None),
    ("没就绪也说能开", 'Health.NotReady => missing > 0 ? $"还在准备 · 差 {missing} 步" : "还在准备",', 'Health.NotReady => "本机防护已通过 · 反代能开",', None, None),
    ("不看 Guard 的 ready", 'if (relay.O("ready")?.B("ready") != true)', 'if (relay.O("ready") is null)', None, None),
]
# (名字, 相对文件, 原文, 改成) —— 改控制台源码副本，测 lint / 主题一致 / 编号
DIR_MUTANTS = [
    ("页面写死颜色", "Pages/LinesPage.xaml", 'Foreground="{DynamicResource MutedBrush}"', 'Foreground="#6b7280"'),
    ("颜色用 StaticResource", "Pages/LinesPage.xaml", 'Foreground="{DynamicResource MutedBrush}"', 'Foreground="{StaticResource MutedBrush}"'),
    ("引用不存在的颜色键", "Pages/LinesPage.xaml", 'Foreground="{DynamicResource MutedBrush}"', 'Foreground="{DynamicResource SubBrush}"'),
    ("浅色主题少一个键", "Themes/Tokens.Light.xaml", 'x:Key="HoverBrush"', 'x:Key="HoverBrushX"'),
    ("丢了环境状态编号", "MainWindow.xaml", '"pillEnv"', '"pillEnvX"'),
    ("外壳和页面编号重名", "MainWindow.xaml", '"txtPageTitle"', '"btnCheckUpdate"'),
    ("开关用错样式（运行时才崩）", "Pages/EnvPage.cs", 'FindResource("SwitchCheck")', 'FindResource("SwitchButton")'),
    ("代码里用零碎间距", "Pages/LinesPage.xaml.cs", "Margin = new Thickness(32, 8, 0, 0)", "Margin = new Thickness(30, 8, 0, 0)"),
    ("XAML 用零碎字号", "Pages/LinesPage.xaml", 'Text="导入" FontSize="{DynamicResource FsLead}"', 'Text="导入" FontSize="11"'),
    ("某页自己写页宽", "Pages/LinesPage.xaml", '<StackPanel MaxWidth="{StaticResource PageWidth}">', '<StackPanel MaxWidth="920">'),
    ("卡片只挂鼠标事件", "Pages/AccountsPage.cs", "open.Click += (_, _) =>", "card.MouseLeftButtonUp += (_, _) =>"),
    ("XAML 控件用错样式", "Pages/SettingsPage.xaml", 'x:Name="ChkAutostart" DockPanel.Dock="Right" Style="{StaticResource SwitchCheck}"', 'x:Name="ChkAutostart" DockPanel.Dock="Right" Style="{StaticResource PlainButton}"'),
]


def build(gate_source=None):
    args = [DOTNET, "build", "-nologo", "-v", "q", str(HERE)]
    if gate_source:
        args.append(f"-p:GateSource={gate_source}")
    r = subprocess.run(args, capture_output=True, text=True, encoding="utf-8", errors="replace")
    if r.returncode != 0:
        print(r.stdout[-2000:])
        sys.exit(f"构建失败（{gate_source}），变异本身写错了")


def run(env_dir=None):
    env = dict(os.environ)
    if env_dir:
        env["AIRLITE_CONSOLE_DIR"] = str(env_dir)
    r = subprocess.run([str(EXE)], capture_output=True, text=True, encoding="utf-8", errors="replace", env=env)
    first = next((l for l in r.stdout.splitlines() if l.startswith("[失败]")), "")
    return r.returncode, first


def main():
    sys.stdout.reconfigure(encoding="utf-8")  # -I 下 PYTHONIOENCODING 不生效，固定 UTF-8 输出
    shutil.rmtree(WORK, ignore_errors=True)
    WORK.mkdir(parents=True)
    original = (CONSOLE / "GateLogic.cs").read_text(encoding="utf-8-sig")
    survived = 0
    for i, (name, old, new, old2, new2) in enumerate(GATE_MUTANTS):
        assert original.count(old) == 1, name
        src = original.replace(old, new)
        if old2:
            assert src.count(old2) == 1, name
            src = src.replace(old2, new2)
        path = WORK / f"GateLogic.m{i}.cs"
        path.write_text(src, encoding="utf-8")
        build(path)
        code, first = run()
        killed = code != 0
        survived += not killed
        print(f"{'抓到' if killed else '漏掉'}  {name}  {first}")
    build()  # 换回原代码
    for i, (name, rel, old, new) in enumerate(DIR_MUTANTS):
        copy = WORK / f"console.d{i}"
        shutil.copytree(CONSOLE, copy, ignore=shutil.ignore_patterns("bin", "obj"))
        f = copy / rel
        text = f.read_text(encoding="utf-8-sig")
        assert old in text, name
        f.write_text(text.replace(old, new, 1), encoding="utf-8")
        code, first = run(copy)
        killed = code != 0
        survived += not killed
        print(f"{'抓到' if killed else '漏掉'}  {name}  {first}")
    code, _ = run()
    print(f"原代码：{'通过' if code == 0 else '失败'}；变异 {len(GATE_MUTANTS) + len(DIR_MUTANTS)} 个，漏掉 {survived} 个")
    shutil.rmtree(WORK, ignore_errors=True)
    return 0 if code == 0 and survived == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
