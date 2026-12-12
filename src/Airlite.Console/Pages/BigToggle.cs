using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AirLite.Gui.Pages;

/// <summary>首页双开关。插图使用设计稿的矢量路径，跟随卡片宽度缩放。</summary>
internal sealed class BigToggle
{
    private readonly bool shield;
    private readonly TextBlock titleText;
    private readonly TextBlock detail = new() { FontSize = 14, TextWrapping = TextWrapping.Wrap, MaxHeight = 48, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock status = new() { FontSize = 16, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly Image art = new() { Stretch = Stretch.Uniform, IsHitTestVisible = false };
    private bool? lastActive;

    public Border Box { get; }
    public ActionSwitch Switch { get; } = new();

    /// <summary>开关状态由 Guard 快照驱动，切换动画不参与放行。</summary>
    public BigToggle(bool protection, string title, string id)
    {
        shield = protection;
        Switch.Style = (Style)Application.Current.FindResource("SwitchCheck");
        Switch.LayoutTransform = new ScaleTransform(1.5, 1.5);
        Switch.VerticalAlignment = VerticalAlignment.Center;
        Switch.Margin = new Thickness(0, 0, 12, 0);
        Ui.Ids(Switch, id, title);
        titleText = Ui.Text(title, 25, Tone.Ink_, true);
        titleText.Margin = new Thickness(0, 0, 0, 8);
        Ui.Ids(detail, id + "Detail", title + "现状");

        Grid content = new() { Height = 192 };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.55, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Image field = new() { Source = Waves(protection), Stretch = Stretch.Fill, IsHitTestVisible = false, Margin = new Thickness(12) };
        Grid.SetColumnSpan(field, 2);
        content.Children.Add(field);
        StackPanel words = new() { Margin = new Thickness(24, 24, 0, 0) };
        words.Children.Add(titleText);
        words.Children.Add(detail);
        content.Children.Add(words);
        TranslateTransform lift = new();
        art.RenderTransform = lift;
        Grid.SetColumn(art, 1);
        content.Children.Add(art);
        StackPanel controls = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(24, 0, 0, 24), Children = { Switch, status } };
        Grid.SetColumnSpan(controls, 2);
        content.Children.Add(controls);
        Box = Blocks.Card(content, id + "Tile", title);
        Box.CornerRadius = new CornerRadius(20);
        Box.Margin = Box.Padding = Box.BorderThickness = new Thickness(0);
        Box.MouseEnter += (_, _) => Motion.To(lift, TranslateTransform.YProperty, -3, 500, Motion.Out);
        Box.MouseLeave += (_, _) => Motion.To(lift, TranslateTransform.YProperty, 0, 500, Motion.Out);
        Paint(Tone.Idle, "正在连接…");
    }

    /// <summary>防护只有实际放行才用蓝底；等待账号不等于反代已关闭。</summary>
    public void Paint(Tone tone, string text)
    {
        bool active = shield ? tone == Tone.Ok : Switch.IsChecked == true;
        bool hot = shield && active;
        detail.Text = text;
        detail.ToolTip = text;
        status.Text = active ? "已开启" : tone == Tone.Bad ? "已阻断" : tone == Tone.Warn ? "检测中" :
            !shield && Interact.GetLocked(Switch) ? "已锁定" : "未开启";
        Box.Paint(Border.BackgroundProperty, !shield ? "RelayTileBrush" : hot ? "GuardOnBrush" : tone == Tone.Bad ? "BadSoftBrush" : "GuardOffBrush");
        titleText.Paint(TextBlock.ForegroundProperty, hot ? "OnAccentBrush" : "InkBrush");
        detail.Paint(TextBlock.ForegroundProperty, hot ? "OnAccentBrush" : "MutedBrush");
        status.Paint(TextBlock.ForegroundProperty, hot ? "OnAccentBrush" : tone == Tone.Bad ? "BadBrush" : "InkBrush");
        if (lastActive != active)
        {
            lastActive = active;
            art.Source = Artwork(shield, active);
            Motion.To(art, UIElement.OpacityProperty, 1, Motion.State, Motion.Out, .72);
        }
    }

    /// <summary>装饰曲线只生成一次，不用定时器重绘。</summary>
    private static DrawingImage Waves(bool shield)
    {
        DrawingGroup group = new();
        using (DrawingContext dc = group.Open())
        {
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, 600, 216));
            dc.PushClip(new RectangleGeometry(new Rect(0, 0, 600, 216)));
            Pen pen = new(new SolidColorBrush(shield ? Color.FromArgb(40, 92, 157, 245) : Color.FromArgb(34, 148, 129, 250)), .85);
            for (int i = 0; i < 17; i++)
            {
                dc.DrawGeometry(null, pen, Geometry.Parse($"M-8 {190+i*4} C145 {235-i*5} 184 {80+i*7} 311 {138+i*4} S468 {47+i*6} 618 {79+i*5}"));
            }
        }
        group.Freeze();
        return new DrawingImage(group);
    }

    /// <summary>气闸盾、三层双向箭头和轨道。在高 DPI 下仍然用矢量绘制。</summary>
    private static DrawingImage Artwork(bool shield, bool active)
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
            if (shield)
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
            else
            {
                for (int i = 0; i < 3; i++)
                {
                    dc.PushTransform(new TranslateTransform(0, 46 - i * 31));
                    dc.DrawGeometry(Gloss("#D4CFFF", "#9386FF", "#564CDF"), null, Geometry.Parse("m48 92 64-34q10-5 20 0l65 34v12q0 5-8 9l-58 31q-9 5-18 0l-58-31q-7-4-7-9Z"));
                    dc.DrawGeometry(Gloss("#F9F9FF", "#BDAEFF", "#8B7AFA"), White(1.8), Geometry.Parse("M56 84 112 54Q122 49 132 54L190 84Q205 92 190 100L132 131Q122 136 112 131L56 100Q40 92 56 84Z"));
                    dc.DrawEllipse(Brushes.White, null, new Point(171, 116), 2.4, 2.4);
                    if (i == 2)
                    {
                        dc.DrawGeometry(null, White(5), Geometry.Parse("M93 88h51l-12-7m19 17h-51l12 7"));
                    }
                    dc.Pop();
                }
            }
            dc.DrawGeometry(Brushes.White, null, Geometry.Parse("m196 31 2.7 8.3L207 42l-8.3 2.7L196 53l-2.7-8.3L185 42l8.3-2.7Z M56 150l2 6 6 2-6 2-2 6-2-6-6-2 6-2Z"));
        }
        group.Freeze();
        return new DrawingImage(group);
    }
}
