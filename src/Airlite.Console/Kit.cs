using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace AirLite.Gui;

/// <summary>
/// 页面积木（原型 08–25 反复出现的小部件）：状态胶囊、图标方块、数字卡、用量条、分区标题、分段切换、图标按钮。
/// 颜色一律挂主题资源（<see cref="PaintExt.Paint{T}"/>），深浅切换自动跟着换；不在代码里存具体颜色。
/// </summary>
internal static class Kit
{
    /// <summary>步骤圆圈直径；步骤下方的补充内容按「直径 + 间距」缩进，和步骤文字对齐。</summary>
    public const double StepCircleSize = 26;

    /// <summary>字形文字块（Segoe Fluent Icons）。</summary>
    /// <param name="glyph">字形，如 "\uE72E"。</param>
    /// <param name="size">字号。</param>
    /// <param name="key">颜色资源键；null 用默认正文色。</param>
    /// <returns>文字块。</returns>
    public static TextBlock Glyph(string glyph, double size = 14, string? key = null)
    {
        TextBlock block = new()
        {
            Text = glyph, FontSize = size, FontFamily = Ui.IconFont, VerticalAlignment = VerticalAlignment.Center,
        }; // 字形
        if (key is not null)
        {
            block.Paint(TextBlock.ForegroundProperty, key);
        }

        return block;
    }

    /// <summary>状态胶囊：小圆点 + 文字，浅底（原型卡片右上角的“已锁定 / 已放行 / 已熔断”）。</summary>
    /// <param name="text">文字。</param>
    /// <param name="tone">状态色。</param>
    /// <returns>胶囊。</returns>
    public static Border Pill(string text, Tone tone)
    {
        StackPanel row = new() { Orientation = Orientation.Horizontal }; // 圆点 + 文字
        row.Children.Add(new Ellipse { Width = 6, Height = 6, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center }
            .Paint(Shape.FillProperty, tone.Ink));
        row.Children.Add(new TextBlock { Text = text, FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center }
            .Paint(TextBlock.ForegroundProperty, tone.Ink));
        return new Border
        {
            CornerRadius = new CornerRadius(11), Height = 22, Padding = new Thickness(8, 0, 8, 0), Child = row,
            VerticalAlignment = VerticalAlignment.Center,
        }.Paint(Border.BackgroundProperty, tone.Soft);
    }

    /// <summary>图标方块：圆角方块里放一个字形或一个字（数字卡、工作区头像、检测项前面）。</summary>
    /// <param name="content">字形（图标字体）或普通文字。</param>
    /// <param name="tone">颜色：字用 Ink、底用 Soft。</param>
    /// <param name="size">边长。</param>
    /// <param name="isGlyph">content 是否是图标字形。</param>
    /// <returns>方块。</returns>
    public static Border Tile(string content, Tone tone, double size = 36, bool isGlyph = true)
    {
        TextBlock text = new()
        {
            Text = content, FontSize = isGlyph ? size * 0.42 : size * 0.4, FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        }; // 字
        if (isGlyph)
        {
            text.FontFamily = Ui.IconFont;
        }

        text.Paint(TextBlock.ForegroundProperty, tone.Ink);
        return new Border { Width = size, Height = size, CornerRadius = new CornerRadius(size * 0.28), Child = text }
            .Paint(Border.BackgroundProperty, tone.Soft);
    }

    /// <summary>工作区头像：工作区自选颜色的实心方块，里面是名字第一个字（白字）。</summary>
    /// <param name="name">工作区名字。</param>
    /// <param name="color">工作区颜色（#RRGGBB）。</param>
    /// <param name="size">边长。</param>
    /// <returns>头像。</returns>
    public static Border Avatar(string name, string color, double size = 38)
    {
        string first = name.Length > 0 ? char.IsSurrogate(name[0]) && name.Length > 1 ? name[..2] : name[..1] : "?"; // 首字
        return new Border
        {
            Width = size, Height = size, CornerRadius = new CornerRadius(size * 0.28), Background = Ui.Swatch(color),
            Child = new TextBlock
            {
                Text = first.ToUpperInvariant(), FontSize = size * 0.4, FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            }.Paint(TextBlock.ForegroundProperty, "OnAccentBrush"),
        };
    }

    /// <summary>数字卡：图标方块 + 大数字 + 一行说明（总览顶上那排）。</summary>
    /// <param name="glyph">图标字形。</param>
    /// <param name="tone">颜色。</param>
    /// <param name="number">数字文字。</param>
    /// <param name="label">说明。</param>
    /// <param name="id">自动化编号。</param>
    /// <returns>卡片。</returns>
    public static Border Stat(string glyph, Tone tone, string number, string label, string id)
    {
        DockPanel row = new(); // 图标 + 文字
        Border tile = Tile(glyph, tone, 38); // 图标
        tile.Margin = new Thickness(0, 0, 16, 0);
        row.Children.Add(tile);
        StackPanel text = new() { VerticalAlignment = VerticalAlignment.Center }; // 数字 + 说明
        text.Children.Add(new TextBlock { Text = number, FontSize = 20, FontWeight = FontWeights.SemiBold }
            .Paint(TextBlock.ForegroundProperty, "InkBrush"));
        text.Children.Add(new TextBlock { Text = label, FontSize = 12 }.Paint(TextBlock.ForegroundProperty, "MutedBrush"));
        row.Children.Add(text);
        Border card = new Border
        {
            CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1), Padding = new Thickness(16, 16, 16, 16), Child = row,
        }.Paint(Border.BackgroundProperty, "SurfaceBrush").Paint(Border.BorderBrushProperty, "LineBrush"); // 卡片
        Ui.Ids(card, id, $"{label} {number}");
        return card;
    }

    /// <summary>各用量条上次画到的读数（键见 <see cref="Usage"/>）：读数变了才从旧值长到新值，重画不重播。</summary>
    private static readonly Dictionary<string, double> UsageShown = []; // 已画读数

    /// <summary>忘掉已画读数：下次画时用量条从 0 长出来（切到页面时调用）。</summary>
    public static void ReplayUsage() => UsageShown.Clear();

    /// <summary>
    /// 用量块：左边标签、右边大号百分比，下面一条渐变用量条，再下面一行小字（重置时间）。
    /// 颜色随用量变：不到 70% 强调蓝、70–89% 琥珀、≥90% 红。percent 为 null = 没有数据：空条，数字写“—”。
    /// 条用 ScaleX 从上次读数长到这次（减少动效时直接到位）。
    /// </summary>
    /// <param name="label">标签，如“5 小时”。</param>
    /// <param name="percent">0–100；null = 没有数据。</param>
    /// <param name="note">下面的小字（如“2 小时 24 分后刷新”）。</param>
    /// <param name="key">这条用量的稳定键（账号名/窗口），用来判断读数变没变。</param>
    /// <returns>一块。</returns>
    public static StackPanel Usage(string label, double? percent, string note, string key)
    {
        double value = Math.Clamp(percent ?? 0, 0, 100); // 用量
        (string ink, string bar) = value >= 90 ? (Tone.Bad.Ink, "BarBadBrush") : value >= 70 ? (Tone.Warn.Ink, "BarWarnBrush") : ("InkBrush", "BarAccentBrush"); // 字色、条色
        StackPanel box = new() { Margin = new Thickness(0, 4, 0, 8) }; // 一块
        DockPanel top = new(); // 标签 + 数字
        StackPanel figure = new() { Orientation = Orientation.Horizontal }; // 大数字 + %
        figure.Children.Add(new TextBlock { Text = percent is null ? "—" : $"{value:0}", FontSize = 28, FontWeight = FontWeights.SemiBold }
            .Paint(TextBlock.ForegroundProperty, percent is null ? "FaintBrush" : ink));
        if (percent is not null)
        {
            figure.Children.Add(new TextBlock { Text = "%", FontSize = 14, Margin = new Thickness(2, 0, 0, 4), VerticalAlignment = VerticalAlignment.Bottom }
                .Paint(TextBlock.ForegroundProperty, "MutedBrush"));
        }

        DockPanel.SetDock(figure, Dock.Right);
        top.Children.Add(figure);
        top.Children.Add(new TextBlock { Text = label, FontSize = 13, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 4) }
            .Paint(TextBlock.ForegroundProperty, "MutedBrush"));
        box.Children.Add(top);

        Grid track = Track(value, bar, key); // 用量条
        track.Margin = new Thickness(0, 4, 0, 4);
        box.Children.Add(track);
        box.Children.Add(new TextBlock { Text = note, FontSize = 12 }.Paint(TextBlock.ForegroundProperty, "FaintBrush"));
        return box;
    }

    /// <summary>
    /// 紧凑用量行（账号卡用）：一行里左标签、中间细条、右百分比；重置时间放悬停提示。颜色规则同 <see cref="Usage"/>。
    /// </summary>
    /// <param name="label">标签，如“5 小时”。</param>
    /// <param name="percent">0–100；null = 没有数据。</param>
    /// <param name="note">悬停提示（重置时间）；空白不提示。</param>
    /// <param name="key">这条用量的稳定键（账号名/窗口）。</param>
    /// <returns>一行。</returns>
    public static DockPanel UsageLine(string label, double? percent, string note, string key)
    {
        double value = Math.Clamp(percent ?? 0, 0, 100); // 用量
        (string ink, string bar) = value >= 90 ? (Tone.Bad.Ink, "BarBadBrush") : value >= 70 ? (Tone.Warn.Ink, "BarWarnBrush") : ("InkBrush", "BarAccentBrush"); // 字色、条色
        DockPanel row = new() { Margin = new Thickness(0, 4, 0, 4) }; // 一行
        TextBlock name = new TextBlock { Text = label, FontSize = 12, Width = 48, VerticalAlignment = VerticalAlignment.Center }
            .Paint(TextBlock.ForegroundProperty, "MutedBrush"); // 标签
        DockPanel.SetDock(name, Dock.Left);
        row.Children.Add(name);
        TextBlock figure = new TextBlock { Text = percent is null ? "—" : $"{value:0}%", FontSize = 13, FontWeight = FontWeights.SemiBold, Width = 40, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center }
            .Paint(TextBlock.ForegroundProperty, percent is null ? "FaintBrush" : ink); // 百分比
        DockPanel.SetDock(figure, Dock.Right);
        row.Children.Add(figure);
        Grid track = Track(value, bar, key); // 用量条
        track.VerticalAlignment = VerticalAlignment.Center;
        track.Margin = new Thickness(0, 0, 8, 0);
        row.Children.Add(track);
        if (!string.IsNullOrWhiteSpace(note))
        {
            row.ToolTip = $"{label}：{note}";
        }

        Ui.Ids(row, "usage_" + key, $"{label} {figure.Text}");
        return row;
    }

    /// <summary>一条用量槽：底槽 + 填充，填充用 ScaleX 从上次读数长到这次。</summary>
    /// <param name="value">0–100。</param>
    /// <param name="bar">填充画刷资源名。</param>
    /// <param name="key">稳定键（判断读数变没变）。</param>
    /// <returns>用量槽。</returns>
    private static Grid Track(double value, string bar, string key)
    {
        Grid track = new() { Height = 6 }; // 底槽 + 填充
        track.Children.Add(new Border { CornerRadius = new CornerRadius(3) }.Paint(Border.BackgroundProperty, "SoftBrush"));
        ScaleTransform grow = new(UsageShown.GetValueOrDefault(key) / 100, 1); // 横向伸长
        Border fill = new Border { CornerRadius = new CornerRadius(3), RenderTransformOrigin = new Point(0, 0.5), RenderTransform = grow }
            .Paint(Border.BackgroundProperty, bar); // 填充
        track.Children.Add(fill);
        if (UsageShown.GetValueOrDefault(key, -1) != value)
        {
            Motion.To(grow, ScaleTransform.ScaleXProperty, value / 100, Motion.Fill, Motion.Out);
            UsageShown[key] = value;
        }

        return track;
    }

    /// <summary>分区小标题：淡色图标 + 文字（如“已放弃的工作区 · 1”）。</summary>
    /// <param name="glyph">图标字形；空串不画图标。</param>
    /// <param name="text">文字。</param>
    /// <returns>一行。</returns>
    public static StackPanel Section(string glyph, string text)
    {
        StackPanel row = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 16, 0, 8) }; // 一行
        if (glyph.Length > 0)
        {
            TextBlock icon = Glyph(glyph, 13, "FaintBrush"); // 图标
            icon.Margin = new Thickness(0, 0, 8, 0);
            row.Children.Add(icon);
        }

        row.Children.Add(new TextBlock { Text = text, FontSize = 13, VerticalAlignment = VerticalAlignment.Center }
            .Paint(TextBlock.ForegroundProperty, "MutedBrush"));
        return row;
    }

    /// <summary>只有图标的小按钮（卡片右下角的刷新、详情；悬停出提示）。</summary>
    /// <param name="glyph">图标字形。</param>
    /// <param name="id">自动化编号。</param>
    /// <param name="tip">提示文字（也是自动化名称）。</param>
    /// <param name="onClick">点击处理。</param>
    /// <returns>按钮。</returns>
    public static Button IconButton(string glyph, string id, string tip, RoutedEventHandler onClick)
    {
        Button button = new()
        {
            Content = glyph, ToolTip = tip, Style = (Style)Application.Current.FindResource("IconButton"),
        }; // 按钮
        Ui.Ids(button, id, tip);
        button.Click += onClick;
        return button;
    }

    /// <summary>图标 + 文字的按钮（原型里主按钮前都带一个小图标）。</summary>
    /// <param name="glyph">图标字形。</param>
    /// <param name="text">文字（也是自动化名称）。</param>
    /// <param name="id">自动化编号。</param>
    /// <param name="onClick">点击处理。</param>
    /// <param name="style">样式名；null 用默认。</param>
    /// <returns>按钮。</returns>
    public static Button Button(string glyph, string text, string id, RoutedEventHandler onClick, string? style = null)
    {
        Button button = Ui.Button(text, id, onClick, style); // 按钮
        button.Content = Label(glyph, text);
        return button;
    }

    /// <summary>按钮内容：图标 + 文字（XAML 里也可用同样结构）。</summary>
    /// <param name="glyph">图标字形。</param>
    /// <param name="text">文字。</param>
    /// <returns>内容。</returns>
    public static StackPanel Label(string glyph, string text)
    {
        StackPanel row = new() { Orientation = Orientation.Horizontal }; // 图标 + 文字
        TextBlock icon = new() { Text = glyph, FontFamily = Ui.IconFont, FontSize = 13, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center }; // 图标
        row.Children.Add(icon);
        row.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
        return row;
    }

    /// <summary>小国家码标签（IP 后面的 “JP”）。</summary>
    /// <param name="code">国家码。</param>
    /// <returns>标签。</returns>
    public static Border Tag(string code)
    {
        return new Border
        {
            CornerRadius = new CornerRadius(4), Padding = new Thickness(4, 1, 4, 1), Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = code, FontSize = 12, FontWeight = FontWeights.SemiBold }.Paint(TextBlock.ForegroundProperty, "MutedBrush"),
        }.Paint(Border.BackgroundProperty, "SoftBrush");
    }

    /// <summary>步骤圆圈：完成打勾（实心绿），进行中黄圈，失败红圈，未开始灰圈带序号。</summary>
    /// <param name="number">序号（1 起）。</param>
    /// <param name="mark">done / active / failed / todo。</param>
    /// <returns>圆圈。</returns>
    public static Border StepCircle(int number, string mark)
    {
        Tone tone = StepTone(mark); // 颜色
        Border circle = new()
        {
            Width = StepCircleSize, Height = StepCircleSize, CornerRadius = new CornerRadius(StepCircleSize / 2), BorderThickness = new Thickness(1.5), VerticalAlignment = VerticalAlignment.Center,
            Child = mark == "done"
                ? Glyph("\uE73E", 11, "OnAccentBrush")
                : new TextBlock { Text = number.ToString(System.Globalization.CultureInfo.InvariantCulture), FontSize = 12, VerticalAlignment = VerticalAlignment.Center }
                    .Paint(TextBlock.ForegroundProperty, tone.Ink),
        }; // 序号圈
        ((FrameworkElement)circle.Child).HorizontalAlignment = HorizontalAlignment.Center;
        circle.Paint(Border.BorderBrushProperty, tone.Ink);
        circle.Paint(Border.BackgroundProperty, mark == "done" ? tone.Ink : "SurfaceBrush");
        return circle;
    }

    /// <summary>竖排步骤里的一行：圆圈 + 文字 + 右侧状态字（反代授权卡、开始使用的验收进度）。</summary>
    /// <param name="number">序号（1 起）。</param>
    /// <param name="text">文字。</param>
    /// <param name="mark">done / active / failed / todo。</param>
    /// <returns>一行。</returns>
    public static DockPanel StepRow(int number, string text, string mark)
    {
        DockPanel row = new() { Height = 44 }; // 一行
        TextBlock state = Ui.Text(mark switch { "done" => "完成", "active" => "进行中", "failed" => "没成功", _ => "" }, 12, mark == "todo" ? Tone.Faint : Tone.Muted); // 右侧状态
        state.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(state, Dock.Right);
        row.Children.Add(state);
        Border circle = StepCircle(number, mark); // 圆圈
        circle.Margin = new Thickness(0, 0, 12, 0);
        row.Children.Add(circle);
        TextBlock label = Ui.Text(text, 13, mark == "todo" ? Tone.Muted : Tone.Ink_, mark == "active"); // 文字
        label.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(label);
        return row;
    }

    /// <summary>步骤状态对应的颜色。</summary>
    /// <param name="mark">done / active / failed / todo。</param>
    /// <returns>颜色。</returns>
    private static Tone StepTone(string mark) => mark switch { "done" => Tone.Ok, "active" => Tone.Warn, "failed" => Tone.Bad, _ => Tone.Faint };

    /// <summary>
    /// 横向步骤条（开始使用、迁移共用）：已过的绿圈打勾，当前的实心主题色（出错时红圈），后面的灰圈；
    /// 步骤之间用连线撑满，已过的连线变绿。
    /// </summary>
    /// <param name="host">放步骤条的网格（会清空重画）。</param>
    /// <param name="names">步骤名。</param>
    /// <param name="current">当前第几步（0 起；等于步数表示全部完成）。</param>
    /// <param name="failed">当前这步出错了。</param>
    /// <param name="idPrefix">每步的自动化编号前缀（后接 1 起的序号）。</param>
    public static void Stepper(Grid host, string[] names, int current, bool failed, string idPrefix)
    {
        host.Children.Clear();
        host.ColumnDefinitions.Clear();
        for (int i = 0; i < names.Length; i++)
        {
            bool done = i < current; // 已过
            bool now = i == current; // 当前
            StackPanel head = new() { Orientation = Orientation.Horizontal }; // 圆圈 + 名字
            Border circle = StepCircle(i + 1, done ? "done" : now && failed ? "failed" : "todo"); // 圆圈
            if (now && !failed)
            {
                circle.Paint(Border.BackgroundProperty, "AccentBrush");
                circle.Paint(Border.BorderBrushProperty, "AccentBrush");
                ((TextBlock)circle.Child).Paint(TextBlock.ForegroundProperty, "OnAccentBrush");
            }

            head.Children.Add(circle);
            TextBlock name = Ui.Text(names[i], 13, now ? failed ? Tone.Bad : Tone.Ink_ : Tone.Muted, now); // 名字
            name.Margin = new Thickness(8, 0, 0, 0);
            name.VerticalAlignment = VerticalAlignment.Center;
            head.Children.Add(name);
            Ui.Ids(head, idPrefix + (i + 1), names[i] + (done ? "（完成）" : now ? failed ? "（出错）" : "（进行中）" : "（未开始）"));
            host.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(head, host.ColumnDefinitions.Count - 1);
            host.Children.Add(head);
            if (i < names.Length - 1)
            {
                Border line = new() { Height = 1.5, MinWidth = 16, Margin = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center }; // 连线
                line.Paint(Border.BackgroundProperty, done ? Tone.Ok.Ink : "LineStrongBrush");
                host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                Grid.SetColumn(line, host.ColumnDefinitions.Count - 1);
                host.Children.Add(line);
            }
        }
    }
}
