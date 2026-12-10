using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;

using AirLite.Gui;

// 控制台界面纯逻辑测试（不开窗口、不连 Guard）：闸门状态映射、门导演的安全不变量（随机序列）、
// 深浅主题键一致、自动化编号齐全、页面不写死颜色。失败时退出码为 1。
Console.OutputEncoding = Encoding.UTF8;
int passed = 0; // 通过项数
int failed = 0; // 失败项数

void Check(string name, bool ok, string detail = "")
{
    if (ok)
    {
        passed++;
    }
    else
    {
        failed++;
        Console.WriteLine($"[失败] {name}{(detail.Length > 0 ? "：" + detail : "")}");
    }
}

string root = FindRoot(); // 仓库根目录
string consoleDir = Environment.GetEnvironmentVariable("AIRLITE_CONSOLE_DIR") ?? Path.Combine(root, "src", "Airlite.Console"); // 控制台源码（变异测试可指向改坏的副本）

// ---------- 1. 闸门状态映射 ----------
JsonObject Status(JsonObject? session = null, JsonObject? stop = null) => new()
{
    ["workspaces"] = session is null ? new JsonArray() : new JsonArray(session),
    ["lastStops"] = stop is null ? new JsonObject() : new JsonObject { ["w1"] = stop },
};

JsonObject Session(string state, int pid = 0, bool bind = false, bool lineOnly = false)
{
    JsonObject session = new() { ["id"] = "w1", ["state"] = state, ["browserPid"] = pid, ["lineOnly"] = lineOnly }; // 会话
    if (bind)
    {
        session["pendingBind"] = new JsonObject { ["ip"] = "203.0.113.1" };
    }

    return session;
}

Check("没配置 → Empty", GateLogic.Decide(Status(), "w1", false) == Gate.Empty);
Check("空 id → Empty", GateLogic.Decide(Status(), "", true) == Gate.Empty);
Check("没会话没断开 → Locked", GateLogic.Decide(Status(), "w1", true) == Gate.Locked);
Check("没会话、断开已确认 → Locked", GateLogic.Decide(Status(null, new JsonObject { ["needsAck"] = false }), "w1", true) == Gate.Locked);
Check("没会话、断开待确认 → Fused", GateLogic.Decide(Status(null, new JsonObject { ["needsAck"] = true }), "w1", true) == Gate.Fused);
Check("Verifying → Checking", GateLogic.Decide(Status(Session("Verifying")), "w1", true) == Gate.Checking);
Check("Checking → Claude", GateLogic.Decide(Status(Session("Checking")), "w1", true) == Gate.Claude);
Check("Open 有浏览器 → Open", GateLogic.Decide(Status(Session("Open", 42)), "w1", true) == Gate.Open);
Check("Open 浏览器没起 → Checking（不放行画面）", GateLogic.Decide(Status(Session("Open")), "w1", true) == Gate.Checking);
Check("Open 只开线路（反代用）→ Line", GateLogic.Decide(Status(Session("Open", 0, false, true)), "w1", true) == Gate.Line);
Check("Open 只开线路后又开了浏览器 → Open", GateLogic.Decide(Status(Session("Open", 42, false, true)), "w1", true) == Gate.Open);
Check("只开线路还在检测 → Checking", GateLogic.Decide(Status(Session("Verifying", 0, false, true)), "w1", true) == Gate.Checking);
Check("只开线路没过 → Fail", GateLogic.Decide(Status(Session("Locked", 0, false, true)), "w1", true) == Gate.Fail);
Check("Locked 会话 → Fail", GateLogic.Decide(Status(Session("Locked")), "w1", true) == Gate.Fail);
Check("待确认出口优先 → Bind", GateLogic.Decide(Status(Session("Open", 42, true)), "w1", true) == Gate.Bind);
Check("别的工作区的会话不算", GateLogic.Decide(Status(Session("Open", 42)), "w2", true) == Gate.Locked);
Check("status 为 null 不崩", GateLogic.Decide(null, "w1", true) == Gate.Locked);
Check("StopAt 取 lastStops.at", GateLogic.StopAt(Status(null, new JsonObject { ["at"] = "T1" }), "w1") == "T1");

// ---------- 1b. 托盘颜色：所有工作区里最要紧的那个 ----------
Check("托盘：没有工作区 → 灰", GateLogic.TrayOf([]) == TrayState.Idle);
Check("托盘：单个工作区逐项映射",
    GateLogic.TrayOf([Gate.Empty]) == TrayState.Idle && GateLogic.TrayOf([Gate.Locked]) == TrayState.Idle
    && GateLogic.TrayOf([Gate.Checking]) == TrayState.Warn && GateLogic.TrayOf([Gate.Claude]) == TrayState.Warn
    && GateLogic.TrayOf([Gate.Bind]) == TrayState.Warn && GateLogic.TrayOf([Gate.Open]) == TrayState.Ok && GateLogic.TrayOf([Gate.Line]) == TrayState.Ok
    && GateLogic.TrayOf([Gate.Fail]) == TrayState.Bad && GateLogic.TrayOf([Gate.Fused]) == TrayState.Bad);
{
    Random trayRandom = new(20261209); // 固定种子，失败可复现
    Gate[] trayGates = Enum.GetValues<Gate>(); // 全部闸门状态
    string firstBad = ""; // 第一条反例
    int bad = 0; // 反例数
    for (int round = 0; round < 5000; round++)
    {
        List<Gate> sample = Enumerable.Range(0, trayRandom.Next(0, 8)).Select(_ => trayGates[trayRandom.Next(trayGates.Length)]).ToList(); // 随机工作区
        TrayState got = GateLogic.TrayOf(sample); // 结果
        List<Gate> shuffled = sample.OrderBy(_ => trayRandom.Next()).ToList(); // 打乱顺序
        Gate extra = trayGates[trayRandom.Next(trayGates.Length)]; // 再加一个
        bool ok = GateLogic.TrayOf(shuffled) == got // 与顺序无关
            && GateLogic.TrayOf([.. sample, extra]) >= got // 多一个工作区不会变得更不要紧
            && (sample.Count == 0 || sample.Any(g => GateLogic.TrayOf([g]) == got)) // 一定是某个工作区自己的颜色
            && sample.All(g => GateLogic.TrayOf([g]) <= got); // 不比任何一个工作区轻
        if (!ok && bad++ == 0)
        {
            firstBad = string.Join(",", sample) + " → " + got;
        }
    }

    Check("托盘：随机 5000 组，与顺序无关、取最要紧、单调", bad == 0, $"{bad} 组反例，第一组：{firstBad}");
}

// ---------- 2. 进入页放行开关：确定场景 ----------
{
    EnterGate gate = new(); // 放行开关
    Check("没点进入：放行了也不显示", !gate.Update("w1", Gate.Open, true));
    Check("检测中点进入不算数", !gate.Reveal("w1", Gate.Checking) && !gate.Update("w1", Gate.Checking, true));
    gate.Update("w1", Gate.Open, true);
    Check("放行后点进入：显示", gate.Reveal("w1", Gate.Open) && gate.Update("w1", Gate.Open, true));
    Check("切到别的页：不显示", !gate.Update("w1", Gate.Open, false));
    Check("切回来：仍显示（同一次放行）", gate.Update("w1", Gate.Open, true));
    Check("熔断：立刻不显示", !gate.Update("w1", Gate.Fused, true));
    Check("熔断后再放行：要重新点", !gate.Update("w1", Gate.Open, true));
    gate.Reveal("w1", Gate.Open);
    Check("换账号：不显示，且换回来也要重新点", !gate.Update("w2", Gate.Open, true) && !gate.Update("w1", Gate.Open, true));
    Check("别的账号的点击不算数", !gate.Reveal("w2", Gate.Open));
}

// ---------- 3. 进入页放行开关：随机序列下的不变量 ----------
// 规律：画面显示着 ⇔ 已放行 ∧ 在眼前 ∧ 自从“换账号或离开放行”以来、在放行状态下对当前账号点过进入。
{
    Random random = new(20261210); // 固定种子，可复现
    string[] ids = ["w1", "w2"]; // 账号
    Gate[] gates = Enum.GetValues<Gate>(); // 全部状态
    int violations = 0; // 违规数
    string firstViolation = ""; // 第一条违规
    for (int s = 0; s < 3000; s++)
    {
        EnterGate gate = new(); // 被测
        string id = ""; // 模型：当前账号
        Gate current = Gate.Empty; // 模型：当前状态
        bool clicked = false; // 模型：本次放行点过
        List<string> trace = []; // 本序列步骤
        for (int step = 0; step < 50; step++)
        {
            if (random.NextDouble() < 0.3)
            {
                string who = random.NextDouble() < 0.8 ? id : ids[random.Next(ids.Length)]; // 点的是哪个账号
                gate.Reveal(who, current);
                clicked |= who == id && current == Gate.Open;
                trace.Add($"点{who}");
                continue;
            }

            string newId = random.NextDouble() < 0.85 && id.Length > 0 ? id : ids[random.Next(ids.Length)]; // 多数时候不换
            Gate newGate = random.NextDouble() < 0.5 ? Gate.Open : gates[random.Next(gates.Length)]; // 偏向放行
            bool shown = random.NextDouble() < 0.85; // 多数时候在眼前
            if (newId != id || newGate != Gate.Open)
            {
                clicked = false;
            }

            id = newId;
            current = newGate;
            bool visible = gate.Update(newId, newGate, shown); // 被测结果
            trace.Add($"{newId}/{newGate}/{(shown ? "眼前" : "不在")}");
            bool expected = clicked && newGate == Gate.Open && shown; // 模型结果
            if (visible != expected || visible && newGate != Gate.Open)
            {
                violations++;
                if (firstViolation.Length == 0)
                {
                    firstViolation = $"得到 {visible} 应为 {expected}；{string.Join(" → ", trace.TakeLast(6))}";
                }

                break;
            }
        }
    }

    Check("放行开关：随机 3000 条序列，画面只在本次放行点过进入后显示", violations == 0, $"{violations} 条违规，第一条：{firstViolation}");
}

// ---------- 4. 深浅主题键一致 ----------
XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml"; // x: 命名空间
Dictionary<string, string> Keys(string file) => XDocument.Load(Path.Combine(consoleDir, "Themes", file)).Root!.Elements()
    .Where(e => e.Attribute(xaml + "Key") is not null)
    .ToDictionary(e => e.Attribute(xaml + "Key")!.Value, e => e.Name.LocalName);
Dictionary<string, string> dark = Keys("Tokens.Dark.xaml"); // 深色键
Dictionary<string, string> light = Keys("Tokens.Light.xaml"); // 浅色键
Check("深浅主题键数相同且不为空", dark.Count == light.Count && dark.Count > 20, $"深 {dark.Count} 浅 {light.Count}");
Check("深色有的键浅色都有", dark.Keys.Except(light.Keys).ToList() is { Count: 0 }, string.Join(",", dark.Keys.Except(light.Keys)));
Check("浅色有的键深色都有", light.Keys.Except(dark.Keys).ToList() is { Count: 0 }, string.Join(",", light.Keys.Except(dark.Keys)));
Check("同名键类型相同", dark.All(p => light.GetValueOrDefault(p.Key) == p.Value),
    string.Join(",", dark.Where(p => light.GetValueOrDefault(p.Key) != p.Value).Select(p => p.Key)));

// 控件样式里引用的颜色键必须在主题里有（否则运行时才崩）
string[] sources = Directory.GetFiles(consoleDir, "*.*", SearchOption.AllDirectories)
    .Where(f => (f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".xaml", StringComparison.Ordinal))
        && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
    .ToArray(); // 控制台源码文件
HashSet<string> styleKeys = Directory.GetFiles(Path.Combine(consoleDir, "Themes"), "*.xaml")
    .Where(f => !Path.GetFileName(f).StartsWith("Tokens", StringComparison.Ordinal))
    .SelectMany(f => XDocument.Load(f).Descendants().Select(e => e.Attribute(xaml + "Key")?.Value))
    .OfType<string>().ToHashSet(); // 控件样式和尺寸键
// 页面自己 Resources 里定义的键只在本页有效，按文件分开算
Dictionary<string, HashSet<string>> localKeys = sources.Where(f => f.EndsWith(".xaml", StringComparison.Ordinal))
    .ToDictionary(f => f, f => XDocument.Load(f).Descendants().Select(e => e.Attribute(xaml + "Key")?.Value).OfType<string>().ToHashSet()); // 各页本地键
List<string> missing = sources
    .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"(?:Static|Dynamic)Resource (\w+)").Select(m => (File: f, Key: m.Groups[1].Value)))
    .Where(r => !dark.ContainsKey(r.Key) && !styleKeys.Contains(r.Key) && !(localKeys.GetValueOrDefault(r.File)?.Contains(r.Key) ?? false))
    .Select(r => $"{Path.GetFileName(r.File)}:{r.Key}").Distinct().ToList(); // 引用了不存在的键
Check("XAML 引用的资源键都存在", missing.Count == 0, string.Join(", ", missing));

// 样式按名字取，编译器不查类型；TargetType 和控件对不上要到运行时才崩，这里逐个核对
Dictionary<string, string> styleTargets = Directory.GetFiles(Path.Combine(consoleDir, "Themes"), "*.xaml")
    .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"x:Key=""(\w+)""\s+TargetType=""\{x:Type (\w+)\}""").Select(m => (Key: m.Groups[1].Value, Type: m.Groups[2].Value)))
    .ToDictionary(p => p.Key, p => p.Type); // 样式名 → 目标类型
Dictionary<string, string[]> derived = new()
{
    ["ToggleButton"] = ["ToggleButton", "CheckBox", "RadioButton"], ["Control"] = ["*"], ["FrameworkElement"] = ["*"],
}; // 目标类型 → 也能用的派生控件
List<(string File, string Control, string Key)> uses = [];
foreach (string file in sources.Where(f => f.EndsWith(".cs", StringComparison.Ordinal)))
{
    string text = File.ReadAllText(file); // 源码
    uses.AddRange(Regex.Matches(text, @"(?:new (\w+)\s*(?:\(\))?|(\w+) \w+ = new\(\))\s*\{[^{}]*?FindResource\(""(\w+)""\)")
        .Select(m => (file, m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value, m.Groups[3].Value)));
}

foreach (string file in sources.Where(f => f.EndsWith(".xaml", StringComparison.Ordinal)))
{
    uses.AddRange(XDocument.Load(file).Descendants()
        .Select(e => (e, m: Regex.Match(e.Attribute("Style")?.Value ?? "", @"^\{(?:Static|Dynamic)Resource (\w+)\}$")))
        .Where(p => p.m.Success).Select(p => (file, p.e.Name.LocalName, p.m.Groups[1].Value)));
}

List<string> mismatched = uses
    .Where(u => styleTargets.TryGetValue(u.Key, out string? target) && u.Control != target
                && !(derived.GetValueOrDefault(target) is { } ok && (ok.Contains("*") || ok.Contains(u.Control))))
    .Select(u => $"{Path.GetFileName(u.File)}:{u.Control}←{u.Key}({styleTargets[u.Key]})").Distinct().ToList(); // 类型对不上
Check($"样式的 TargetType 和控件对得上（核对 {uses.Count} 处）", mismatched.Count == 0 && uses.Count > 50, string.Join(", ", mismatched));

// ---------- 5. 页面不写死颜色（主题切换才跟得上） ----------
List<string> hardcoded = [];
foreach (string file in sources.Where(f => f.EndsWith(".xaml", StringComparison.Ordinal) && !f.Contains($"{Path.DirectorySeparatorChar}Themes{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
{
    string[] lines = File.ReadAllLines(file); // 行
    for (int i = 0; i < lines.Length; i++)
    {
        if (Regex.IsMatch(lines[i], @"\b(Foreground|Background|BorderBrush|Fill|Stroke)=""(#|White|Black|Red|Gray)")
            || Regex.IsMatch(lines[i], @"StaticResource \w+Brush"))
        {
            hardcoded.Add($"{Path.GetFileName(file)}:{i + 1}");
        }
    }
}

Check("页面 XAML 不写死颜色、颜色用 DynamicResource", hardcoded.Count == 0, string.Join(", ", hardcoded));

// 文本框 / 密码框的文字视图自己按 Padding 缩进；模板里文字宿主（PART_ContentHost）和它的外层再套一次 Padding，
// 文字就比占位字多缩一截、框比下拉框高一截（2026-12-09：文本框 49px，下拉框 35px）
List<string> doubledPadding = sources.Where(f => f.EndsWith(".xaml", StringComparison.Ordinal))
    .SelectMany(f => XDocument.Load(f).Descendants().Where(e => e.Attribute(xaml + "Name")?.Value == "PART_ContentHost")
        .SelectMany(host => host.AncestorsAndSelf().TakeWhile(e => e.Name.LocalName != "ControlTemplate"))
        .Where(e => e.Attributes().Any(a => a.Name.LocalName is "Margin" or "Padding" && a.Value.Replace(" ", "") == "{TemplateBindingPadding}"))
        .Select(e => $"{Path.GetFileName(f)}:{e.Name.LocalName}"))
    .ToList(); // 套了两次 Padding 的地方
Check("文本框、密码框的 Padding 不在文字宿主外再套一次", doubledPadding.Count == 0, string.Join(", ", doubledPadding));

// ---------- 6. 自动化编号（测试脚本和 UI 自动化靠它定位，改版不能丢） ----------
string all = string.Join("\n", sources.Select(File.ReadAllText)); // 全部源码
string[] requiredIds =
[
    "winMain", "browserFrame", "btnStopAll", "btnAckAlert", "btnDismissError", "dotConnection",
    "txtAlert", "txtConnection", "txtError", "txtInfo", "btnEnter", "btnBind", "btnReverify", "btnAckStop", "btnBusy",
    "txtClaudeCount", "alertBanner", "gateCard", "btnTheme", "chkReduceMotion",
    "pillEnv", "txtEnvTop", "txtStatusEnv", "txtStatusRelay", "txtStatusBrowsers", // v3 外壳：环境状态常驻
    "txtEnvState", "btnRecheck", "noteEnvLocked", "bannerEnvLocked", "btnRelayToggle", "btnAddAccount", // v3 环境门
    "btnTestAll", "chkAutostart", "btnCheckUpdate", "btnMigrate", // v3 订阅、设置
]; // 12.1 必须保留的编号
List<string> lost = requiredIds.Where(id => !all.Contains($"\"{id}\"", StringComparison.Ordinal)).ToList(); // 丢了的
Check("12.1 自动化编号全部还在", lost.Count == 0, string.Join(", ", lost));
Check("导航编号前缀还在", all.Contains("\"nav_\" +", StringComparison.Ordinal));
// 同一时刻在屏幕上的不能重名：外壳（MainWindow）和任一页面之间、同一个文件之内。不同页面之间可以同名（一次只显示一页）。
HashSet<string> IdsIn(string file) => Regex.Matches(File.ReadAllText(file), @"AutomationId=""(\w+)""").Select(m => m.Groups[1].Value).ToHashSet();
List<string> Dupes(string file) => Regex.Matches(File.ReadAllText(file), @"AutomationId=""(\w+)""").Select(m => m.Groups[1].Value)
    .GroupBy(v => v).Where(g => g.Count() > 1).Select(g => $"{Path.GetFileName(file)}:{g.Key}").ToList();
string[] xamlFiles = sources.Where(f => f.EndsWith(".xaml", StringComparison.Ordinal)).ToArray(); // 全部 XAML
HashSet<string> shellIds = IdsIn(Path.Combine(consoleDir, "MainWindow.xaml")); // 外壳编号
List<string> dupes = xamlFiles.SelectMany(Dupes)
    .Concat(xamlFiles.Where(f => !f.EndsWith("MainWindow.xaml", StringComparison.Ordinal))
        .SelectMany(f => IdsIn(f).Intersect(shellIds).Select(id => $"外壳和 {Path.GetFileName(f)}:{id}")))
    .ToList(); // 同屏重名
Check("同屏自动化编号不重复", dupes.Count == 0, string.Join(", ", dupes));

// ---------- 6. 浏览器外壳的颜色和控制台令牌同名同值 ----------
// 浏览器外壳（WinForms）不能引用 WPF 资源，颜色抄在 Airlite.Browser\Palette.cs；这里逐项比对，防止改一边忘另一边
Dictionary<string, uint> TokenColors(string file) => XDocument.Load(Path.Combine(consoleDir, "Themes", file)).Root!.Elements()
    .Where(e => e.Name.LocalName == "Color" && e.Attribute(xaml + "Key")?.Value.EndsWith("Color", StringComparison.Ordinal) == true)
    .ToDictionary(e => e.Attribute(xaml + "Key")!.Value[..^"Color".Length], e => ArgbOf(e.Value.Trim()));
foreach ((string themeName, string file, IReadOnlyDictionary<string, uint> palette) in new[]
{
    ("深色", "Tokens.Dark.xaml", Airlite.Browser.Palette.Dark),
    ("浅色", "Tokens.Light.xaml", Airlite.Browser.Palette.Light),
})
{
    Dictionary<string, uint> tokens = TokenColors(file); // 控制台令牌
    List<string> differ = palette.Where(p => !tokens.TryGetValue(p.Key, out uint v) || v != p.Value)
        .Select(p => $"{p.Key}: 外壳 {p.Value:X8} / 控制台 {(tokens.TryGetValue(p.Key, out uint v) ? v.ToString("X8") : "没有")}").ToList(); // 不一致的
    Check($"浏览器外壳{themeName}颜色与控制台令牌同名同值（{palette.Count} 项）", palette.Count >= 20 && differ.Count == 0, string.Join("; ", differ));
}

Check("外壳状态胶囊要用的令牌都在（四色 + Soft）", new[] { "Idle", "Warn", "Ok", "Bad" }
    .All(n => Airlite.Browser.Palette.Dark.ContainsKey(n) && Airlite.Browser.Palette.Dark.ContainsKey(n + "Soft")
        && Airlite.Browser.Palette.Light.ContainsKey(n) && Airlite.Browser.Palette.Light.ContainsKey(n + "Soft")));
Check("CSS 转换：不透明 → #RRGGBB，半透明 → rgba", Airlite.Browser.Palette.Css(0xFF111723) == "#111723"
    && Airlite.Browser.Palette.Css(0x24F5A524) == "rgba(245,165,36,0.141)", Airlite.Browser.Palette.Css(0x24F5A524));

// ---------- 7. 程序图标（assets\brand\airlite.ico 由 tools\brand\build-icons.cs 从 SVG 生成） ----------
// 三个 exe 都挂同一份图标；控制台（托盘）和浏览器（窗口）把整份 .ico 嵌进程序按尺寸取帧；ICO 里 8 个尺寸齐全
string icoPath = Path.Combine(root, "assets", "brand", "airlite.ico"); // 图标
byte[] ico = File.Exists(icoPath) ? File.ReadAllBytes(icoPath) : []; // 图标字节
int frameCount = ico.Length >= 6 ? BitConverter.ToUInt16(ico, 4) : 0; // 帧数
List<string> badFrames = []; // 不合格的帧
List<int> frameSizes = []; // 各帧边长
for (int i = 0; i < frameCount && ico.Length >= 6 + 16 * (i + 1); i++)
{
    int entry = 6 + 16 * i; // 目录项位置
    int size = ico[entry] == 0 ? 256 : ico[entry]; // 边长
    int bytes = BitConverter.ToInt32(ico, entry + 8); // 数据长度
    int offset = BitConverter.ToInt32(ico, entry + 12); // 数据位置
    frameSizes.Add(size);
    bool inside = offset > 0 && bytes > 0 && (long)offset + bytes <= ico.Length; // 数据在文件内
    bool png = inside && ico[offset] == 0x89 && ico[offset + 1] == (byte)'P'; // PNG 帧
    bool bmp = inside && BitConverter.ToInt32(ico, offset) == 40 && BitConverter.ToInt32(ico, offset + 4) == size
        && BitConverter.ToInt32(ico, offset + 8) == size * 2 && BitConverter.ToInt16(ico, offset + 14) == 32; // 32 位 BMP 帧
    if (BitConverter.ToInt16(ico, entry + 6) != 32 || !(size == 256 ? png : bmp))
    {
        badFrames.Add(size.ToString());
    }
}

Check("airlite.ico 有 16/20/24/32/40/48/64/256 八个尺寸", ico.Length >= 6 && BitConverter.ToUInt16(ico, 2) == 1
    && string.Join("/", frameSizes.Order()) == "16/20/24/32/40/48/64/256", string.Join("/", frameSizes));
Check("airlite.ico 每帧都是 32 位（256 为 PNG，其余 BMP）且数据在文件内", frameCount > 0 && badFrames.Count == 0, string.Join(", ", badFrames));
foreach (string project in new[] { "Airlite.Console", "Airlite.Browser", "Airlite.Guard" })
{
    XDocument proj = XDocument.Load(Path.Combine(root, "src", project, project + ".csproj")); // 项目文件
    string? icon = proj.Descendants("ApplicationIcon").FirstOrDefault()?.Value; // 程序图标
    bool same = icon is not null && Path.GetFullPath(Path.Combine(root, "src", project, icon)) == Path.GetFullPath(icoPath); // 指向同一份
    bool embedded = project == "Airlite.Guard" || proj.Descendants("EmbeddedResource").Any(e => e.Attribute("LogicalName")?.Value == "AirLite.ico"
        && Path.GetFullPath(Path.Combine(root, "src", project, e.Attribute("Include")!.Value)) == Path.GetFullPath(icoPath)); // 嵌进程序
    Check($"{project} 的程序图标是 assets\\brand\\airlite.ico" + (project == "Airlite.Guard" ? "" : "，并嵌进程序"), same && embedded, icon ?? "没有 ApplicationIcon");
}

string brandXaml = Path.Combine(consoleDir, "Themes", "Brand.xaml"); // 界面 logo 资源
Check("界面 logo（BrandMark）是生成的、已并进 App.xaml、侧栏在用", File.Exists(brandXaml)
    && File.ReadAllText(brandXaml).Contains("build-icons.cs", StringComparison.Ordinal) && File.ReadAllText(brandXaml).Contains("x:Key=\"BrandMark\"", StringComparison.Ordinal)
    && File.ReadAllText(Path.Combine(consoleDir, "App.xaml")).Contains("Themes/Brand.xaml", StringComparison.Ordinal)
    && File.ReadAllText(Path.Combine(consoleDir, "MainWindow.xaml")).Contains("{StaticResource BrandMark}", StringComparison.Ordinal));

// ---------- 命令行权限（反例 A3）：同用户程序借 AirLite.exe 命令行冒用控制台身份 ----------
{
    string[] prodAliases = ["AirLite.Guard", "airlite.guard", "AIRLITE.GUARD", @"\\.\pipe\AirLite.Guard", "AirLite.Guard.", "AirLite.Guard..x",
        "AirLite.Guard./x", @"AirLite.Guard.\..\AirLite.Guard", "AirLite.Guard.x y", "airlite.guard.s2dev", ""]; // 不算开发管道的写法
    foreach (string name in prodAliases)
    {
        Check($"非提权进程对 \"{name}\" 发 raw 读密钥被拒", !PipePolicy.IsAllowed("vault.reveal", name, elevated: false));
    }

    foreach (string name in new[] { "AirLite.Guard.s2dev", "AirLite.Guard.v2dev", "AirLite.Guard.s6ui", "AirLite.Guard.dev", "AirLite.Guard.tray", "AirLite.Guard.s2profile" })
    {
        Check($"开发管道 {name} 照常可用", PipePolicy.IsAllowed("vault.reveal", name, elevated: false) && PipePolicy.IsAllowed("ack", name, false));
    }

    Check("正式管道上 status、lock-all 不受限", PipePolicy.IsAllowed("status", "AirLite.Guard", false) && PipePolicy.IsAllowed("lock-all", "AirLite.Guard", false));
    Check("已提权（管理员测试）对正式管道照常可用", PipePolicy.IsAllowed("vault.reveal", "AirLite.Guard", elevated: true));

    // 属性：随机管道名和命令，非提权时放行 ⇔ 只读/收紧命令 或 开发管道；开发管道永远不会和正式管道同名（管道名不分大小写）
    Random cliRandom = new(20261209); // 固定种子
    const string alphabet = "AirLte.GudLITEGUARD.\\/ _-x0"; // 偏向正式名附近的字符
    string[] cmds = ["status", "lock-all", "ack", "repair", "vault.reveal", "vault.put", "backup.restore", "Status", "lock", ""];
    int cliViolations = 0; // 反例数
    for (int i = 0; i < 200_000; i++)
    {
        string name = cliRandom.Next(3) == 0 ? "AirLite.Guard" + new string(Enumerable.Range(0, cliRandom.Next(5)).Select(_ => alphabet[cliRandom.Next(alphabet.Length)]).ToArray())
            : new string(Enumerable.Range(0, cliRandom.Next(16)).Select(_ => alphabet[cliRandom.Next(alphabet.Length)]).ToArray()); // 管道名
        string cmd = cmds[cliRandom.Next(cmds.Length)]; // 命令
        bool dev = PipePolicy.IsDevPipe(name); // 是否开发管道
        bool expected = cmd is "status" or "lock-all" || dev; // 期望
        if (PipePolicy.IsAllowed(cmd, name, false) != expected || (dev && string.Equals(name.Trim(), PipePolicy.ProductionPipe, StringComparison.OrdinalIgnoreCase))
            || (dev && name.IndexOfAny(['\\', '/', ' ']) >= 0) || !PipePolicy.IsAllowed(cmd, name, true))
        {
            cliViolations++;
        }
    }

    Check("属性：20 万组随机管道名/命令，权限判断无反例", cliViolations == 0, $"{cliViolations} 个反例");

    string cliSource = File.ReadAllText(Path.Combine(consoleDir, "Cli.cs")); // 命令行源码
    Check("命令行所有管道调用都先过 PipePolicy.IsAllowed", Regex.Matches(cliSource, @"GuardClient\.CallRawAsync").Count == 1
        && cliSource.Contains("PipePolicy.IsAllowed(cmd, pipeName, IsElevated())", StringComparison.Ordinal));
    // 反例 A4：客户端原来只在名字和正式名逐字相等时核对服务端，"airlite.guard" 连的是同一个正式管道却不核对
    foreach (string client in new[] { Path.Combine(consoleDir, "GuardClient.cs"), Path.Combine(root, "src", "Airlite.Browser", "GuardClient.cs") })
    {
        string source = File.ReadAllText(client); // 客户端源码
        Check($"{Path.GetFileName(Path.GetDirectoryName(client))} 的客户端除开发管道外一律核对服务端（不按名字逐字比较）",
            source.Contains("PipePolicy.IsDevPipe(", StringComparison.Ordinal) && !Regex.IsMatch(source, @"[nN]ame\s*[!=]=\s*DefaultPipe"));
    }

    foreach (string project in new[] { "Airlite.Console", "Airlite.Browser" })
    {
        string csproj = File.ReadAllText(Path.Combine(root, "src", project, project + ".csproj")); // 项目文件
        Check($"{project} 关掉了 DOTNET_STARTUP_HOOKS 注入", csproj.Contains("<StartupHookSupport>false</StartupHookSupport>", StringComparison.Ordinal));
    }
}

// ---------- 不可逆操作“再点一次确认”（没有 Windows 确认框，删除/覆盖/放弃靠它防手滑） ----------
{
    // 属性：随机点击序列里，一次点击被当作“确认” ⇔ 上一次点击是同一对象、它没被确认掉、间隔在 [0, 5 秒) 内、中间没取消。
    Random twiceRandom = new(20261210); // 固定种子
    string[] keys = ["a", "b", "key:x", ""]; // 对象
    int twiceBad = 0, confirms = 0; // 反例数、确认次数
    for (int run = 0; run < 2000; run++)
    {
        ClickTwice gate = new(); // 被测
        DateTime now = new(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc); // 时钟
        string? lastKey = null; // 模型：待确认对象
        DateTime lastAt = now; // 模型：待确认时刻
        for (int step = 0; step < 60; step++)
        {
            now += TimeSpan.FromMilliseconds(twiceRandom.Next(-500, 8000)); // 时钟也可能往回拨
            if (twiceRandom.Next(8) == 0)
            {
                gate.Reset();
                lastKey = null;
                continue;
            }

            string key = keys[twiceRandom.Next(keys.Length)]; // 这次点的对象
            bool expected = lastKey == key && now >= lastAt && now - lastAt < TimeSpan.FromSeconds(5); // 模型
            bool actual = gate.Click(key, now); // 实际
            twiceBad += actual == expected ? 0 : 1;
            confirms += actual ? 1 : 0;
            lastKey = expected ? null : key;
            lastAt = now;
        }
    }

    Check("属性：12 万次随机点击，“再点一次确认”只在 5 秒内对同一对象第二次点时成立，确认后要重新开始", twiceBad == 0 && confirms > 1000,
        $"{twiceBad} 个反例，确认 {confirms} 次");
    ClickTwice once = new(); // 单点
    DateTime t = DateTime.UtcNow; // 时刻
    Check("第一次点永远不执行；连点三次只执行一次", !once.Click("k", t) && once.Click("k", t.AddSeconds(1)) && !once.Click("k", t.AddSeconds(2)));

    string settings = File.ReadAllText(Path.Combine(consoleDir, "Pages", "SettingsPage.xaml.cs")); // 设置页源码
    Check("删除密钥、覆盖已有密钥都过 TwiceGate", settings.Contains("deleteGate.Confirm(name", StringComparison.Ordinal)
        && settings.Contains("vaultNames.Contains(name) && !putGate.Confirm(name", StringComparison.Ordinal));
    string guardDir = Path.Combine(root, "src", "Airlite.Guard"); // Guard 源码
    string[] leftovers = [.. Directory.GetFiles(guardDir, "*.cs", SearchOption.TopDirectoryOnly)
        .Concat(Directory.GetFiles(consoleDir, "*.cs", SearchOption.AllDirectories).Where(f => !f.Contains(@"\obj\", StringComparison.Ordinal)))
        .Where(f => Regex.IsMatch(File.ReadAllText(f), @"CredUIPromptForWindowsCredentials|LsaLogonUser|UserConsentVerifier|test\.presence|AllowSetForegroundWindow"))
        .Select(f => Path.GetFileName(f))]; // 确认框残留
    Check("Guard 和控制台里不再有 Windows 确认框代码（CredUI、LsaLogonUser、Hello、test.presence）", leftovers.Length == 0, string.Join(", ", leftovers));
}

Console.WriteLine($"通过 {passed}，失败 {failed}");
return failed == 0 ? 0 : 1;

// XAML 颜色文本（#RRGGBB 或 #AARRGGBB）转 ARGB
static uint ArgbOf(string text)
{
    uint value = Convert.ToUInt32(text.TrimStart('#'), 16); // 数值
    return text.Length == 7 ? 0xFF000000 | value : value;
}

// 从程序目录往上找仓库根目录（有 src/Airlite.Console 的那层）
static string FindRoot()
{
    DirectoryInfo? dir = new(AppContext.BaseDirectory); // 当前目录
    while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "Airlite.Console")))
    {
        dir = dir.Parent;
    }

    return dir?.FullName ?? throw new DirectoryNotFoundException("找不到仓库根目录");
}
