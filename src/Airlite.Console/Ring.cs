using System.Windows;
using System.Windows.Media;

namespace AirLite.Gui;

/// <summary>
/// 进度圆弧：从 12 点顺时针画到 Progress（0..1），圆头。Progress 是依赖属性，可以直接被 DoubleAnimation 驱动，
/// 只重画自己（AffectsRender），不触发布局。转圈指示器 = 一段固定长度的 Ring + 旋转变换。
/// </summary>
internal sealed class Ring : FrameworkElement
{
    /// <summary>进度 0..1。</summary>
    public static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(
        nameof(Progress), typeof(double), typeof(Ring), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>线宽。</summary>
    public static readonly DependencyProperty ThicknessProperty = DependencyProperty.Register(
        nameof(Thickness), typeof(double), typeof(Ring), new FrameworkPropertyMetadata(6.0, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>描边画刷。</summary>
    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
        nameof(Stroke), typeof(Brush), typeof(Ring), new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>进度 0..1。</summary>
    public double Progress
    {
        get => (double)GetValue(ProgressProperty);
        set => SetValue(ProgressProperty, value);
    }

    /// <summary>线宽。</summary>
    public double Thickness
    {
        get => (double)GetValue(ThicknessProperty);
        set => SetValue(ThicknessProperty, value);
    }

    /// <summary>描边画刷。</summary>
    public Brush Stroke
    {
        get => (Brush)GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    /// <summary>画圆弧。</summary>
    /// <param name="dc">绘图上下文。</param>
    protected override void OnRender(DrawingContext dc)
    {
        double p = Math.Clamp(Progress, 0, 1); // 进度
        if (p <= 0.001)
        {
            return;
        }

        double t = Thickness; // 线宽
        double r = (Math.Min(ActualWidth, ActualHeight) - t) / 2; // 半径
        Point c = new(ActualWidth / 2, ActualHeight / 2); // 圆心
        Pen pen = new(Stroke, t) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }; // 画笔

        // 满圈直接画圆，避免起点终点重合时弧段退化
        if (p >= 0.999)
        {
            dc.DrawEllipse(null, pen, c, r, r);
            return;
        }

        double a = p * 2 * Math.PI; // 弧度
        Point start = new(c.X, c.Y - r); // 12 点
        Point end = new(c.X + r * Math.Sin(a), c.Y - r * Math.Cos(a)); // 终点
        StreamGeometry g = new(); // 弧
        using (StreamGeometryContext ctx = g.Open())
        {
            ctx.BeginFigure(start, false, false);
            ctx.ArcTo(end, new Size(r, r), 0, p > 0.5, SweepDirection.Clockwise, true, false);
        }

        g.Freeze();
        dc.DrawGeometry(null, pen, g);
    }
}
