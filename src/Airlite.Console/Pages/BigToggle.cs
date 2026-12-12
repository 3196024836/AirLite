using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AirLite.Gui.Pages;

/// <summary>首页双开关。插图使用设计稿的矢量路径，跟随卡片宽度缩放。</summary>
internal sealed class BigToggle
{
    private readonly bool shield;
    private readonly TextBlock detail = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap, MaxHeight = 40,
        TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock status = new() { FontSize = 13, Margin = new Thickness(12, 0, 0, 0),
        VerticalAlignment = VerticalAlignment.Center };
    private readonly Image art = new() { Stretch = Stretch.Uniform, IsHitTestVisible = false };
    private bool? lastActive;

    public Border Box { get; }
    public ActionSwitch Switch { get; } = new();

    /// <summary>开关状态由 Guard 快照驱动，切换动画不参与放行。</summary>
    public BigToggle(bool protection, string title, string id)
    {
        shield = protection;
        Switch.Style = (Style)Application.Current.FindResource("SwitchCheck");
        Switch.VerticalAlignment = VerticalAlignment.Center;
        Ui.Ids(Switch, id, title);
        Ui.Ids(detail, id + "Detail", title + "现状");
        DockPanel row = new() { MinHeight = 96, Margin = new Thickness(0, 0, 12, 0) };
        DockPanel.SetDock(Switch, Dock.Right);
        row.Children.Add(Switch);
        Border tile = Kit.Tile(shield ? "\ue72e" : "\ue8ab", Tone.Accent, 44);
        tile.VerticalAlignment = VerticalAlignment.Center;
        tile.Margin = new Thickness(0, 0, 16, 0);
        row.Children.Add(tile);
        StackPanel head = new() { Orientation = Orientation.Horizontal };
        head.Children.Add(Ui.Text(title, 18, Tone.Ink_, true));
        head.Children.Add(status);
        detail.Margin = new Thickness(0, 8, 12, 0);
        row.Children.Add(new StackPanel { VerticalAlignment = VerticalAlignment.Center,
            Children = { head, detail.Paint(TextBlock.ForegroundProperty, "MutedBrush") } });
        Box = new Border { Child = row, BorderThickness = new Thickness(0, 0, 0, shield ? 1 : 0) };
        Box.Paint(Border.BorderBrushProperty, "LineBrush");
        Ui.Ids(Box, id + "Tile", title);
        Paint(Tone.Idle, "正在连接…");
    }

    public Border Hero(BigToggle relay, UIElement metrics)
    {
        Grid body = new();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.15, GridUnitType.Star), MinWidth = 430 });
        body.ColumnDefinitions.Add(new ColumnDefinition());
        body.Children.Add(new StackPanel { Margin = new Thickness(32, 12, 0, 12), Children = { Box, relay.Box } });
        Image waves = new() { Source = Waves(), Stretch = Stretch.Fill, IsHitTestVisible = false };
        Grid.SetColumn(waves, 1);
        Grid.SetColumn(art, 1);
        art.Height = 210;
        body.Children.Add(waves);
        body.Children.Add(art);
        Border top = new() { Child = body, CornerRadius = new CornerRadius(16, 16, 0, 0) };
        top.Paint(Border.BackgroundProperty, "HeroBrush");
        Border card = Blocks.Card(new StackPanel { Children = { top, metrics } }, "cardOverview", "防护和反代");
        card.Padding = new Thickness(0);
        return card;
    }

    public void Paint(Tone tone, string text)
    {
        bool active = Switch.IsChecked == true;
        detail.Text = text;
        detail.ToolTip = text;
        status.Text = !shield && active && tone == Tone.Warn ? (text.Contains("待授权") ? "待授权" : "待连接") :
            tone == Tone.Bad ? "已阻断" : active ? "已开启" : tone == Tone.Warn ? "检测中" : "未开启";
        status.Paint(TextBlock.ForegroundProperty, tone == Tone.Bad ? "BadBrush" : tone == Tone.Warn ? "WarnBrush" : "MutedBrush");
        if (shield && lastActive != active)
        {
            lastActive = active;
            art.Source = Artwork(active);
        }
    }

    /// <summary>装饰曲线只生成一次，不用定时器重绘。</summary>
    private static DrawingImage Waves()
    {
        DrawingGroup group = new();
        using (DrawingContext dc = group.Open())
        {
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, 600, 216));
            dc.PushClip(new RectangleGeometry(new Rect(0, 0, 600, 216)));
            Pen pen = new(new SolidColorBrush(Color.FromArgb(58, 92, 157, 245)), .85);
            for (int i = 0; i < 17; i++)
            {
                dc.DrawGeometry(null, pen, Geometry.Parse($"M-8 {190+i*4} C145 {235-i*5} 184 {80+i*7} 311 {138+i*4} S468 {47+i*6} 618 {79+i*5}"));
            }
        }
        group.Freeze();
        return new DrawingImage(group);
    }

    /// <summary>气闸盾、三层双向箭头和轨道。在高 DPI 下仍然用矢量绘制。</summary>
    private static DrawingImage Artwork(bool active)
    {
        static Color Hex(string hex) => (Color)ColorConverter.ConvertFromString(hex);
        static LinearGradientBrush Gloss(string a, string b, string c) => new(
            new GradientStopCollection { new(Hex(a), 0), new(Hex(b), .5), new(Hex(c), 1) }, new Point(.15, 0), new Point(.8, 1));
        static Pen White(double width) => new(Brushes.White, width) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        DrawingGroup group = new();
        using (DrawingContext dc = group.Open())
        {
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, 244, 216));
            dc.PushTransform(new RotateTransform(-24, 123, 117));
            foreach (int radius in new[] { 58, 78, 100, 127 })
            {
                dc.PushOpacity(.65 - radius * .003);
                dc.DrawEllipse(null, White(1), new Point(123, 117), radius, radius * .59);
                dc.Pop();
            }
            dc.Pop();
            {
                dc.PushTransform(new TranslateTransform(6, 0));
                dc.PushTransform(new RotateTransform(8, 121, 104));
                dc.DrawGeometry(Gloss("#FFFFFF", "#B4DDFF", "#6099FA"), White(2), Geometry.Parse("M117 25 184 50V97Q184 150 117 185Q51 150 51 97V50Z"));
                dc.DrawGeometry(Gloss("#B8E9FF", "#5EA2FF", "#2252D9"), null, Geometry.Parse("M117 34 176 56V96Q176 144 117 175Q59 144 59 96V56Z"));
                dc.DrawGeometry(Gloss("#B0FFFFFF", "#44FFFFFF", "#00FFFFFF"), null, Geometry.Parse("M66 61 117 41V166Q66 138 66 93Z"));
                if (active)
                {
                    dc.DrawGeometry(null, White(13), Geometry.Parse("M90 102L108 120 145 77"));
                }
                else
                {
                    dc.DrawGeometry(null, White(8), Geometry.Parse("M100 96V82A17 17 0 1 1 134 82V96"));
                    dc.DrawRoundedRectangle(Brushes.White, null, new Rect(89, 91, 56, 42), 10, 10);
                    dc.DrawRoundedRectangle(Brushes.CornflowerBlue, null, new Rect(114, 105, 6, 15), 3, 3);
                }
                dc.Pop();
                dc.Pop();
            }
            dc.DrawGeometry(Brushes.White, null, Geometry.Parse("m196 31 2.7 8.3L207 42l-8.3 2.7L196 53l-2.7-8.3L185 42l8.3-2.7Z M56 150l2 6 6 2-6 2-2 6-2-6-6-2 6-2Z"));
        }
        group.Freeze();
        return new DrawingImage(group);
    }
}
