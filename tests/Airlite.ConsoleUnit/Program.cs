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

JsonObject Session(string state, int pid = 0, bool firstEntry = false, bool lineOnly = false) =>
    new() { ["id"] = "w1", ["state"] = state, ["browserPid"] = pid, ["lineOnly"] = lineOnly, ["firstEntry"] = firstEntry }; // 会话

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
Check("第一次进入不用人确认出口：Claude 检测中就是 Claude，通过就是 Open", GateLogic.Decide(Status(Session("Checking", 0, true)), "w1", true) == Gate.Claude
    && GateLogic.Decide(Status(Session("Open", 42, true)), "w1", true) == Gate.Open);
Check("别的工作区的会话不算", GateLogic.Decide(Status(Session("Open", 42)), "w2", true) == Gate.Locked);
Check("status 为 null 不崩", GateLogic.Decide(null, "w1", true) == Gate.Locked);
Check("StopAt 取 lastStops.at", GateLogic.StopAt(Status(null, new JsonObject { ["at"] = "T1" }), "w1") == "T1");

// ---------- 1b. 托盘颜色：所有工作区里最要紧的那个 ----------
Check("托盘：没有工作区 → 灰", GateLogic.TrayOf([]) == TrayState.Idle);
Check("托盘：单个工作区逐项映射",
    GateLogic.TrayOf([Gate.Empty]) == TrayState.Idle && GateLogic.TrayOf([Gate.Locked]) == TrayState.Idle
    && GateLogic.TrayOf([Gate.Checking]) == TrayState.Warn && GateLogic.TrayOf([Gate.Claude]) == TrayState.Warn
    && GateLogic.TrayOf([Gate.Open]) == TrayState.Ok && GateLogic.TrayOf([Gate.Line]) == TrayState.Ok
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
// 规律：画面显示着 ⇔ 已放行 ∧ 在眼前 ∧ 自从“换账号或离开放行”以来、在放行状态下对当前账号完成放行复核。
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

    Check("放行开关：随机 3000 条序列，画面只在本次放行完成放行复核后显示", violations == 0, $"{violations} 条违规，第一条：{firstViolation}");
}

// ---------- 3b. 首页结论：没全部就绪绝不说“正常/就绪”，总开关没就绪不能开 ----------
// 规律：只有 已连上 + 环境 pass + Guard ready.ready==true 才算就绪；文字、托盘绿、开关可开三者都只在就绪时出现。
{
    Random random = new(20261210); // 固定种子
    string[] envStates = ["pass", "fail", "checking", "", "unknown"]; // 环境闸门状态
    Gate[] allGates = Enum.GetValues<Gate>(); // 全部闸门
    int bad = 0; // 反例数
    string firstBad = ""; // 第一个反例
    for (int i = 0; i < 20000; i++)
    {
        bool connected = random.Next(5) > 0; // 连着 Guard
        string env = envStates[random.Next(envStates.Length)]; // 环境
        JsonObject? status = random.Next(8) == 0 ? null : new JsonObject { ["env"] = new JsonObject { ["state"] = env } }; // status
        int stepCount = random.Next(6); // 步数
        JsonArray steps = []; // 准备清单
        for (int s = 0; s < stepCount; s++)
        {
            steps.Add(new JsonObject { ["ok"] = random.Next(3) > 0 });
        }

        JsonNode? readyFlag = random.Next(5) switch { 0 => null, 1 => "true", 2 => 1, _ => random.Next(2) == 0 }; // ready 字段（含字符串、数字）
        JsonObject? relay = random.Next(8) == 0 ? null : new JsonObject
        {
            ["enabled"] = random.Next(2) == 0,
            ["ready"] = random.Next(10) == 0 ? null : new JsonObject { ["ready"] = readyFlag, ["steps"] = steps },
        }; // relay.status
        bool truthReady = connected && status is not null && env == "pass" && relay?["ready"] is JsonObject && string.Equals(readyFlag?.ToString(), "true", StringComparison.OrdinalIgnoreCase); // 真就绪（与 Json.B 同口径）
        Health health = HealthLogic.Of(status, relay, connected); // 结论
        string text = HealthLogic.Headline(health, HealthLogic.Missing(relay)); // 文字
        List<Gate> gates = Enumerable.Range(0, random.Next(4)).Select(_ => allGates[random.Next(allGates.Length)]).ToList(); // 各账号闸门
        bool on = relay?.B("enabled") == true; // 开着
        bool busy = random.Next(6) == 0; // 忙
        List<string> wrong = []; // 本组违规
        if (HealthLogic.IsReady(health) != truthReady)
        {
            wrong.Add($"IsReady={HealthLogic.IsReady(health)}");
        }

        if (!truthReady && (text.Contains("正常", StringComparison.Ordinal) || text.Contains("已通过", StringComparison.Ordinal) || text.Contains("能用", StringComparison.Ordinal) || text.Contains("反代能开", StringComparison.Ordinal) || text.Contains("反代已开", StringComparison.Ordinal)))
        {
            wrong.Add($"没就绪却说「{text}」");
        }

        if (text.Contains("正常", StringComparison.Ordinal))
        {
            wrong.Add($"出现“正常”：{text}");
        }

        if (!truthReady && HealthLogic.Tray(health, gates) == TrayState.Ok)
        {
            wrong.Add("没就绪托盘却是绿");
        }

        if (!truthReady && !on && HealthLogic.CanToggle(health, on, false, relay is not null))
        {
            wrong.Add("没就绪、关着，开关却能点");
        }

        if (on && !busy && relay is not null && !HealthLogic.CanToggle(health, on, busy, true))
        {
            wrong.Add("开着却不能关");
        }

        if (busy && HealthLogic.CanToggle(health, on, busy, relay is not null))
        {
            wrong.Add("忙时开关还能点");
        }

        if (wrong.Count > 0)
        {
            bad++;
            firstBad = firstBad.Length > 0 ? firstBad : $"connected={connected} env={env} relay={relay?.ToJsonString()} → {string.Join("；", wrong)}";
        }
    }

    Check("属性：2 万组随机状态，没全部就绪绝不说“正常/就绪”、托盘不绿、开关不能开；开着永远能关", bad == 0, $"{bad} 组反例，第一组：{firstBad}");
    JsonObject readyRelay = new() { ["enabled"] = false, ["ready"] = new JsonObject { ["ready"] = true, ["steps"] = new JsonArray() } }; // 就绪
    JsonObject passStatus = new() { ["env"] = new JsonObject { ["state"] = "pass" } }; // 环境通过
    Check("就绪时开关可开、文字是「本机防护已通过 · 反代能开」",
        HealthLogic.CanToggle(HealthLogic.Of(passStatus, readyRelay, true), false, false, true)
        && HealthLogic.Headline(HealthLogic.Of(passStatus, readyRelay, true), 0) == "本机防护已通过 · 反代能开");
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
    ["ToggleButton"] = ["ToggleButton", "CheckBox", "RadioButton", "ActionSwitch"], ["CheckBox"] = ["ActionSwitch"], ["Control"] = ["*"], ["FrameworkElement"] = ["*"],
}; // 目标类型 → 也能用的派生控件
List<(string File, string Control, string Key)> uses = [];
foreach (string file in sources.Where(f => f.EndsWith(".cs", StringComparison.Ordinal)))
{
    string text = File.ReadAllText(file); // 源码
    uses.AddRange(Regex.Matches(text, @"(?:new (\w+)\s*(?:\(\))?|(\w+) \w+ = new\(\))\s*\{[^{}]*?FindResource\(""(\w+)""\)")
        .Select(m => (file, m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value, m.Groups[3].Value)));
    // 字段先声明、后面再赋样式：private readonly CheckBox master = new(); … master.Style = (Style)FindResource("SwitchCheck");
    Dictionary<string, string> fieldTypes = Regex.Matches(text, @"(\w+) (\w+) = new\(")
        .GroupBy(m => m.Groups[2].Value).ToDictionary(g => g.Key, g => g.First().Groups[1].Value); // 变量名 → 类型
    uses.AddRange(Regex.Matches(text, @"(\w+)\.Style = \(Style\)FindResource\(""(\w+)""\)")
        .Where(m => fieldTypes.ContainsKey(m.Groups[1].Value))
        .Select(m => (file, fieldTypes[m.Groups[1].Value], m.Groups[2].Value)));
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

// 间距和字号只用设计档位（airlite-ui 技能）；零碎值（15/17、13.5…）会让各页对不齐
HashSet<double> spaceScale = [0, 1, 2, 4, 8, 12, 16, 24, 32, 40, 48]; // 间距档位（0/1/2 用于细线和微调）
HashSet<double> fontScale = [12, 13, 14, 16, 18, 20, 22, 28]; // 字号档位
List<string> offScale = [];
foreach (string file in sources.Where(f => !f.Contains($"{Path.DirectorySeparatorChar}Themes{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
{
    string[] lines = File.ReadAllLines(file); // 行
    for (int i = 0; i < lines.Length; i++)
    {
        string line = lines[i]; // 当前行
        IEnumerable<string> spaces = Regex.Matches(line, @"\b(?:Margin|Padding)=""([-\d., ]+)""").Select(m => m.Groups[1].Value)
            .Concat(Regex.Matches(line, @"(?:Margin|Padding) = new Thickness\(([-\d., ]+)\)").Select(m => m.Groups[1].Value)); // 间距写法
        bool bad = spaces.SelectMany(v => v.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries))
            .Any(n => !spaceScale.Contains(Math.Abs(double.Parse(n, System.Globalization.CultureInfo.InvariantCulture))));
        bool glyph = line.Contains("Icon", StringComparison.Ordinal) || line.Contains("Glyph", StringComparison.Ordinal) || line.Contains("\\u", StringComparison.Ordinal); // 图标字体不算正文字号
        bad |= !glyph && Regex.Matches(line, @"FontSize(?:=""| = )([\d.]+)").Any(m => !fontScale.Contains(double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)));
        if (bad)
        {
            offScale.Add($"{Path.GetFileName(file)}:{i + 1}");
        }
    }
}

Check("页面间距、字号都在设计档位上", offScale.Count == 0, string.Join(", ", offScale));

// 各页内容同一个最大宽度：2026-12-10 实拍首页 920、订阅 1120、向导 760，切页时左边缘跳 20~100px
List<string> pageWidths = sources.Where(f => f.EndsWith(".xaml", StringComparison.Ordinal) && Path.GetFileName(Path.GetDirectoryName(f)) == "Pages")
    .Select(f => (File: f, Scroll: XDocument.Load(f).Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "ScrollViewer")))
    .Where(p => p.Scroll is not null)
    .Where(p => p.Scroll!.Elements().FirstOrDefault(e => !e.Name.LocalName.Contains('.'))?.Attribute("MaxWidth")?.Value != "{StaticResource PageWidth}")
    .Select(p => Path.GetFileName(p.File)).ToList(); // 页宽没用共用值的页
bool blocksShared = File.ReadAllText(Path.Combine(consoleDir, "Pages", "Blocks.cs")).Contains("SetResourceReference(FrameworkElement.MaxWidthProperty, \"PageWidth\")", StringComparison.Ordinal); // 代码页同一个页宽
// 可点的东西必须是按钮：只挂鼠标事件的卡片键盘点不了、读屏读不出、UIA 也点不了（2026-12-10 账号卡片就是这样）
List<string> mouseOnly = sources.Where(f => f.EndsWith(".cs", StringComparison.Ordinal))
    .SelectMany(f => File.ReadAllLines(f).Select((line, i) => (f, line, i)))
    .Where(x => Regex.IsMatch(x.line, @"\.(?:Preview)?Mouse(?:LeftButton)?(?:Up|Down) \+="))
    .Select(x => $"{Path.GetFileName(x.f)}:{x.i + 1}").ToList(); // 只靠鼠标事件的点击
Check("没有只靠鼠标事件的点击（可点的都用 Button）", mouseOnly.Count == 0, string.Join(", ", mouseOnly));

Check("所有页面用同一个页宽 PageWidth", pageWidths.Count == 0 && blocksShared, string.Join(", ", pageWidths) + (blocksShared ? "" : " Blocks.Page 没用 PageWidth"));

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
    "winMain", "browserFrame", "btnStopAll", "btnAckAlert", "btnDismissError", "btnNewBack", "btnCheckAccounts", "modeFixed",
    "txtAlert", "btnDetailAccounts", "txtError", "txtInfo", "btnBrowserAccounts", "btnCloseBrowser", "swProtect", "btnCheckAll", "btnReverify", "btnAckStop", "btnBusy",
    "txtClaudeCount", "alertBanner", "gateCard", "btnTheme", "chkReduceMotion",
    "pillEnv", "txtEnvTop", "btnOpenImport", "cardAuthorization", "modeVariable", // v8：标题栏保留单一状态入口
    "txtEnvState", "btnRecheck", "noteEnvLocked", "swRelayMaster", "btnAddAccount", // v3 环境门（v4：横幅撤掉，反代开关并进首页总开关）
    "btnBackAccounts", "btnBrowserBack", "txtBarRelay", "txtCardRelay", "btnBackAccount", "btnCopyAddress", "btnCopyFreshKey", "btnSaveQuota", // v4 账号详情、浏览器顶条、反代页
    "btnTestAll", "chkAutostart", "btnCheckUpdate", "btnOpenBackup", "chkAutoEnable", // v3 订阅、设置
]; // 浏览器通过后直接显示，进入按钮改为浏览器标签
Check("v8 不再重复连接、浏览器标签和底栏状态", new[] { "dotConnection", "txtConnection", "tabBrowser", "txtStatusEnv", "txtStatusRelay", "txtStatusBrowsers" }
    .All(id => !all.Contains($"\"{id}\"", StringComparison.Ordinal)));
List<string> lost = requiredIds.Where(id => !all.Contains($"\"{id}\"", StringComparison.Ordinal)).ToList(); // 丢了的
Check("0.7 主要操作和状态的自动化编号齐全", lost.Count == 0, string.Join(", ", lost));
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

    string guardDir = Path.Combine(root, "src", "Airlite.Guard"); // Guard 源码
    string[] leftovers = [.. Directory.GetFiles(guardDir, "*.cs", SearchOption.TopDirectoryOnly)
        .Concat(Directory.GetFiles(consoleDir, "*.cs", SearchOption.AllDirectories).Where(f => !f.Contains(@"\obj\", StringComparison.Ordinal)))
        .Where(f => Regex.IsMatch(File.ReadAllText(f), @"CredUIPromptForWindowsCredentials|LsaLogonUser|UserConsentVerifier|test\.presence|AllowSetForegroundWindow"))
        .Select(f => Path.GetFileName(f))]; // 确认框残留
    Check("Guard 和控制台里不再有 Windows 确认框代码（CredUI、LsaLogonUser、Hello、test.presence）", leftovers.Length == 0, string.Join(", ", leftovers));
}

// —— 额度卡的重置时间：随机剩余时长，文字恒为一句“…刷新”，且档位和时长对得上 ——
{
    Random random = new(11); // 随机源
    DateTime origin = new(2026, 12, 10, 9, 30, 0); // 基准时刻
    List<string> bad = []; // 反例
    for (int i = 0; i < 20000; i++)
    {
        TimeSpan left = TimeSpan.FromSeconds(random.NextDouble() * 40 * 86400 - 3600); // -1 小时 .. 40 天
        string text = UsageWords.Reset(left, origin + left); // 文字
        bool shape = left <= TimeSpan.Zero ? text == "马上刷新"
            : left < TimeSpan.FromHours(1) ? text.EndsWith(" 分钟后刷新") && int.Parse(text.Split(' ')[0]) is >= 1 and <= 60
            : left < TimeSpan.FromDays(1) ? text.EndsWith("后刷新") && int.Parse(text.Split(' ')[0]) == (int)left.TotalHours
            : left < TimeSpan.FromDays(7) ? text.StartsWith('周') && text.EndsWith(" 刷新") && text.Contains((origin + left).ToString("HH:mm"))
            : text.Contains('月') && text.EndsWith(" 刷新"); // 档位对
        if (!shape || text.Contains('-') || text.Length > 16)
        {
            bad.Add($"{left} → {text}");
        }
    }

    Check("额度：两万组随机剩余时长，重置文字都落在对的档位（分钟/小时/周几/日期），不出负数", bad.Count == 0, string.Join("；", bad.Take(3)));
    Check("额度：2 小时 24 分 / 36 分钟 / 刚好 3 小时 的写法",
        UsageWords.Reset(TimeSpan.FromMinutes(144), origin) == "2 小时 24 分后刷新"
        && UsageWords.Reset(TimeSpan.FromMinutes(35.2), origin) == "36 分钟后刷新"
        && UsageWords.Reset(TimeSpan.FromHours(3), origin) == "3 小时后刷新");
}

// 首页重新检测的提示：响应形状照 Guard 的 ClaudeRecheck（started 是账号名字符串数组，skipped 是 {name, why}）。
// 不变量：有账号开始检测时，提示里的个数等于开始检测的个数，绝不说“还没有账号”。
{
    Random random = new(20261211); // 固定种子
    List<string> bad = []; // 反例
    for (int round = 0; round < 20000 && bad.Count < 3; round++)
    {
        int startCount = random.Next(0, 5); // 开始检测数
        int skipCount = random.Next(0, 3); // 跳过数
        JsonArray started = []; // 账号名
        for (int i = 0; i < startCount; i++)
        {
            started.Add($"号{random.Next(1000)}");
        }

        JsonArray skipped = []; // 跳过的
        for (int i = 0; i < skipCount; i++)
        {
            skipped.Add(new JsonObject { ["name"] = $"跳{i}", ["why"] = "没选节点" });
        }

        string note = RecheckWords.Note(new JsonObject { ["started"] = started, ["skipped"] = skipped }); // 提示
        string want = startCount > 0 ? $"正在后台做 Claude 检测（{startCount} 个账号）"
            : skipCount > 0 ? "Claude 检测没做：跳0——没选节点" : "还没有账号，Claude 检测没做"; // 期望
        if (note != want)
        {
            bad.Add($"开始 {startCount}、跳过 {skipCount} → {note}");
        }
    }

    Check("重新检测提示：两万组随机响应，开始检测的个数如实写出，有账号在测时不说“还没有账号”", bad.Count == 0, string.Join("；", bad));
}

// Arr 只收对象元素，用在字符串数组上会悄悄数成 0（实测两处：重新检测提示、首页「去处理」找账号）。
// 规则：Guard 发的字符串数组字段一律用 Texts 读；同一个字段名不能既用 Arr 又用 Texts。
{
    string[] stringArrays = ["started", "problems", "logins", "qualifiedNodes"]; // Guard 发的字符串数组字段
    Dictionary<string, HashSet<string>> shapes = []; // 字段名 → 用到的读法
    foreach (string file in Directory.GetFiles(Path.Combine(root, "src", "Airlite.Console"), "*.cs", SearchOption.AllDirectories))
    {
        foreach (Match match in Regex.Matches(File.ReadAllText(file), @"\.(Arr|Texts)\(""(\w+)""\)"))
        {
            (shapes.TryGetValue(match.Groups[2].Value, out HashSet<string>? set) ? set : shapes[match.Groups[2].Value] = []).Add(match.Groups[1].Value);
        }
    }

    List<string> wrong = shapes.Where(p => p.Value.Count > 1 || (p.Value.Contains("Arr") && stringArrays.Contains(p.Key)))
        .Select(p => p.Key).ToList(); // 读法不对的字段
    Check("字符串数组字段不用 Arr 读（会数成 0）", wrong.Count == 0, string.Join("、", wrong));
}

// 总开关三态：开着永远能关；锁着（条件不满足）且是关的，点了不改值；其余点一下翻转
{
    Random random = new(20261211); // 固定种子
    List<string> bad = []; // 反例
    for (int i = 0; i < 20000; i++)
    {
        bool enabled = random.Next(2) == 0; // 现在开着
        bool locked = random.Next(2) == 0; // 条件不满足
        SwitchState state = SwitchLogic.Of(enabled, locked); // 三态
        bool next = SwitchLogic.Click(enabled, locked); // 点一下后的值
        bool lockedOff = !enabled && locked;
        if (enabled && (state != SwitchState.On || next))
        {
            bad.Add($"开着却关不掉：locked={locked}");
        }
        else if (lockedOff && (state != SwitchState.Locked || next || !SwitchLogic.Blocked(enabled, locked)))
        {
            bad.Add("锁着的开关被点开了");
        }
        else if (!enabled && !locked && (state != SwitchState.Off || !next || SwitchLogic.Blocked(enabled, locked)))
        {
            bad.Add("没锁的关着开关打不开");
        }
    }

    Check("总开关三态：两万组随机，开着永远能关、锁着点不开、没锁点得开", bad.Count == 0, string.Join("；", bad.Take(3)));
}

// 提示条归属：只有可见、且发出提示的页面不是目标页面时才清掉；同页换页（目标相同）不清
{
    Random random = new(20261212); // 固定种子
    string[] pages = ["env", "accounts", "account", "enter", "relay"]; // 页面键
    List<string> bad = []; // 反例
    for (int i = 0; i < 20000; i++)
    {
        bool visible = random.Next(2) == 0; // 提示条可见
        string owner = pages[random.Next(pages.Length)]; // 发出提示的页面
        string target = pages[random.Next(pages.Length)]; // 要去的页面
        if (ToastLogic.ShouldClear(visible, owner, target) != (visible && owner != target))
        {
            bad.Add($"{visible}/{owner}/{target}");
        }
    }

    Check("提示条归属：看不见的不用清，本页的不清，别页的一定清", bad.Count == 0 && !ToastLogic.ShouldClear(true, "env", "env") && ToastLogic.ShouldClear(true, "env", "accounts"), string.Join("；", bad.Take(3)));
}

// 账号锁死动画：没锁不播；只有亲眼看到“没锁→锁”且没开减少动效才播砸锁，其余直接画终态
{
    Random random = new(20261213); // 固定种子
    bool?[] previous = [null, false, true]; // 上次状态
    List<string> bad = []; // 反例
    for (int i = 0; i < 20000; i++)
    {
        bool? before = previous[random.Next(previous.Length)]; // 上次
        bool locked = random.Next(2) == 0; // 现在锁着
        bool reduced = random.Next(2) == 0; // 减少动效
        LockPlay plan = LockLogic.Plan(before, locked, reduced); // 方案
        LockPlay want = !locked ? LockPlay.None : before == false && !reduced ? LockPlay.Drop : LockPlay.Still; // 期望
        if (plan != want || (reduced && plan == LockPlay.Drop) || (!locked && plan != LockPlay.None))
        {
            bad.Add($"{before}/{locked}/{reduced} → {plan}");
        }
    }

    Check("账号锁死动画：两万组随机，减少动效绝不播，首次看到直接终态，没锁不画锁", bad.Count == 0, string.Join("；", bad.Take(3)));
}

// ---------- 点了就叫 Guard 做事的开关：读屏切换不能绕过 ----------
// 根因：普通 CheckBox 的 UIA 切换只改勾选外观、不触发 Click，也绕过锁（反代总开关看着关了，其实还开着）。
// 规律：控制台源码里，凡是接了 Click 的开关都得是 ActionSwitch（它让读屏切换等同点一下）。
{
    List<string> plain = []; // 接了 Click 却还是普通 CheckBox 的变量
    foreach (string file in Directory.GetFiles(consoleDir, "*.cs", SearchOption.AllDirectories).Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
    {
        string text = File.ReadAllText(file); // 源码
        foreach (Match declared in Regex.Matches(text, @"\bCheckBox\s+(\w+)\s*="))
        {
            string name = declared.Groups[1].Value; // 变量名
            if (Regex.IsMatch(text, $@"\b{name}\.Click\s*\+="))
            {
                plain.Add($"{Path.GetFileName(file)}:{name}");
            }
        }
    }

    Check("接 Click 的开关都是 ActionSwitch（读屏切换也走 Click 和锁）", plain.Count == 0, string.Join(", ", plain));
}

NodeFilterTests.Run((name, ok, detail) => Check(name, ok, detail)); // 节点筛选与延迟文字
string linesPage = File.ReadAllText(Path.Combine(consoleDir, "Pages", "LinesPage.xaml.cs")) + File.ReadAllText(Path.Combine(consoleDir, "Pages", "NodeView.cs")); // 订阅页源码（节点行在 NodeView）
Check("节点详情的结论行走 NodeFilter.Verdict（合格的不写“原因”、不标红）", linesPage.Contains("NodeFilter.Verdict(state,") && !linesPage.Contains("\"原因：\" + check.S(\"reason\")"), "");
string motionSource = File.ReadAllText(Path.Combine(consoleDir, "Motion.cs")); // 动效源码
string mainWindowSource = File.ReadAllText(Path.Combine(consoleDir, "MainWindow.xaml.cs"));
Check("v8 外壳没有常驻心跳动画", !motionSource.Contains("HeartFrameRate") &&
    !mainWindowSource.Contains("RepeatBehavior.Forever") && !mainWindowSource.Contains("Motion.Heart"));
string interactSource = File.ReadAllText(Path.Combine(consoleDir, "Interact.cs")); // 开关动效源码（只给 CheckBox 挂处理器）
string controlsXaml = File.ReadAllText(Path.Combine(consoleDir, "Themes", "Controls.xaml")); // 控件样式
int switchStart = controlsXaml.IndexOf("x:Key=\"SwitchCheck\"", StringComparison.Ordinal); // 开关样式起点
string switchStyle = switchStart < 0 ? "" : controlsXaml[switchStart..controlsXaml.IndexOf("</Style>", switchStart, StringComparison.Ordinal)]; // 开关样式整段
Check("开关模板静止位置与动画终点一致，光带完全退出轨道",
    switchStyle.Contains("Width\" Value=\"48\"") && switchStyle.Contains("TranslateTransform X=\"21\"")
    && interactSource.Contains("KnobTravel = 21;") && interactSource.Contains("FlowEnd = 48;"));
List<string> partNames = System.Text.RegularExpressions.Regex.Matches(interactSource, @"FindName\(""(\w+)""").Select(m => m.Groups[1].Value).Distinct().ToList(); // Interact 要找的模板部件
List<string> missingParts = partNames.Where(n => !switchStyle.Contains($"x:Name=\"{n}\"")).ToList(); // 开关样式里缺的部件（缺了就静默不画，比如锁）
Check("开关样式有 Interact 要的全部部件（锁住状态真能画出锁）", partNames.Contains("lockMark") && missingParts.Count == 0, "缺：" + string.Join(",", missingParts));
List<string> loadedClassHandlers = Directory.EnumerateFiles(consoleDir, "*.cs", SearchOption.AllDirectories)
    .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
    .Where(f => System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(f), @"RegisterClassHandler\([^;]*LoadedEvent")).Select(Path.GetFileName).ToList()!; // 挂了 Loaded 类处理器的文件
Check("不靠 Loaded 类处理器（WPF 不给它广播，锁住的开关加载后不画锁）", loadedClassHandlers.Count == 0 && interactSource.Contains("box.Loaded += once"), string.Join(",", loadedClassHandlers));
string envPageSource = File.ReadAllText(Path.Combine(consoleDir, "Pages", "EnvPage.cs")); // 首页源码
List<string> idleDots = Regex.Matches(envPageSource, @"[^\n]*Blocks\.Dot\(Tone\.Idle[^\n]*").Select(m => m.Value.Trim()).ToList(); // 首页里画灰灯的行
bool idleOnlyWhileScanning = idleDots.All(line => line.Contains("scan ?", StringComparison.Ordinal)) && envPageSource.Contains("Motion.To(waiting, OpacityProperty, 0", StringComparison.Ordinal); // 灰灯只在扫描时垫、亮灯时退掉
Check("首页状态灯：灰灯不常驻在真色灯下面（真色灯底色半透明，会透出灰点把勾染脏）", idleOnlyWhileScanning, string.Join(" | ", idleDots));
ReadyTests.Run((name, ok, detail) => Check(name, ok, detail)); // 三色灯与下一步映射
HomeTests.Run((name, ok, detail) => Check(name, ok, detail)); // 首页逐项清单
NetCheckTests.Run((name, ok, detail) => Check(name, ok, detail)); // 账号网络检测
NodeLiveTests.Run((name, ok, detail) => Check(name, ok, detail)); // 订阅页完整检测
LayoutTests.Run((name, ok, detail) => Check(name, ok, detail)); // 自适应排版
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
