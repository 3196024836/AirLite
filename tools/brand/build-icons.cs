#:property TargetFramework=net10.0-windows
#:property UseWPF=true
#:property PublishAot=false
#:property Nullable=enable
#:property TreatWarningsAsErrors=true
#:property InvariantGlobalization=true

// AirLite 图标生成器：assets\brand\*.svg（源文件）→ assets\brand\airlite.ico（16/20/24/32/40/48/64/256）
// 和 src\Airlite.Console\Themes\Brand.xaml（界面左上角 logo，和 32px 图标同一份图形）。
// 小尺寸各用自己按像素网格画的 SVG，不是把大图缩小。只用 WPF 自带的渲染，不装包。
// 只认本项目 SVG 用到的子集：linearGradient（objectBoundingBox）、rect（x/y/width/height/rx）、path（d），fill + opacity。
// 用法：dotnet run tools\brand\build-icons.cs [-- --report <预览输出目录>]
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;

int exit = 1; // 退出码
Thread sta = new(() => exit = IconBuild.Run(args)); // WPF 渲染要 STA 线程
sta.SetApartmentState(ApartmentState.STA);
sta.Start();
sta.Join();
return exit;

/// <summary>图标生成：解析 SVG 子集、渲染、打包 ICO、写界面 logo 资源、自检和预览拼图。</summary>
internal static class IconBuild
{
    /// <summary>ICO 里的尺寸 → 用哪份 SVG（小尺寸单独画）。</summary>
    private static readonly (int Size, string Svg)[] Frames =
    [
        (16, "airlite-mark-16.svg"),
        (20, "airlite-mark-20.svg"),
        (24, "airlite-mark-24.svg"),
        (32, "airlite-mark-32.svg"),
        (40, "airlite-mark.svg"),
        (48, "airlite-mark.svg"),
        (64, "airlite-mark.svg"),
        (256, "airlite-mark.svg"),
    ];

    /// <summary>界面 logo 用的 SVG（和 32px 图标同一份）。</summary>
    private const string LogoSvg = "airlite-mark-32.svg"; // logo 源

    /// <summary>SVG 命名空间。</summary>
    private static readonly XNamespace Svg = "http://www.w3.org/2000/svg"; // SVG 命名空间

    /// <summary>主流程。</summary>
    /// <param name="args">命令行（可选 --report 目录）。</param>
    /// <returns>0 成功，1 失败。</returns>
    public static int Run(string[] args)
    {
        string root = FindRoot(); // 仓库根目录
        string brand = Path.Combine(root, "assets", "brand"); // SVG 和 ICO 目录
        int at = Array.IndexOf(args, "--report"); // 预览输出参数位置
        string? report = at >= 0 && at + 1 < args.Length ? args[at + 1] : null; // 预览输出目录

        // 渲染每个尺寸
        List<(int Size, BitmapSource Image)> rendered = []; // 各尺寸位图（直通 alpha）
        foreach ((int size, string svg) in Frames)
        {
            DrawingGroup drawing = (DrawingGroup)XamlReader.Parse(ToXaml(Path.Combine(brand, svg), withNamespace: true));
            rendered.Add((size, Render(drawing, ViewBoxOf(Path.Combine(brand, svg)), size)));
        }

        // 打包 ICO、写界面 logo 资源
        string ico = Path.Combine(brand, "airlite.ico"); // ICO 输出
        File.WriteAllBytes(ico, PackIco(rendered));
        string logo = Path.Combine(root, "src", "Airlite.Console", "Themes", "Brand.xaml"); // logo 资源
        File.WriteAllText(logo, LogoDictionary(Path.Combine(brand, LogoSvg)), new UTF8Encoding(true));
        Console.WriteLine($"写入 {ico}（{new FileInfo(ico).Length} 字节）");
        Console.WriteLine($"写入 {logo}");

        // 自检：读回 ICO，尺寸齐全、像素和渲染结果一致
        List<string> problems = Verify(ico, rendered); // 自检问题
        foreach (string problem in problems)
        {
            Console.WriteLine("[失败] " + problem);
        }

        if (problems.Count == 0)
        {
            Console.WriteLine($"自检通过：{rendered.Count} 个尺寸（{string.Join("/", rendered.Select(r => r.Size))}），读回像素一致");
        }

        // 预览拼图（深浅底各一）
        if (report is not null)
        {
            Directory.CreateDirectory(report);
            foreach ((int size, BitmapSource image) in rendered)
            {
                SavePng(image, Path.Combine(report, $"frame-{size}.png"));
            }

            SavePng(Preview(rendered, dark: true), Path.Combine(report, "preview-dark.png"));
            SavePng(Preview(rendered, dark: false), Path.Combine(report, "preview-light.png"));
            Console.WriteLine($"预览写入 {report}");
        }

        return problems.Count == 0 ? 0 : 1;
    }

    /// <summary>从当前目录往上找仓库根（有 assets\brand 的那层）。</summary>
    /// <returns>仓库根目录。</returns>
    private static string FindRoot()
    {
        for (DirectoryInfo? dir = new(Environment.CurrentDirectory); dir is not null; dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "assets", "brand")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("找不到仓库根目录（需要在仓库目录下运行）");
    }

    /// <summary>读 SVG 的 viewBox 边长（本项目都是正方形、原点 0）。</summary>
    /// <param name="path">SVG 路径。</param>
    /// <returns>边长。</returns>
    private static double ViewBoxOf(string path)
    {
        string[] box = XDocument.Load(path).Root!.Attribute("viewBox")!.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries); // viewBox 四个数
        if (box[0] != "0" || box[1] != "0" || box[2] != box[3])
        {
            throw new InvalidDataException($"{path}：viewBox 必须是 0 0 N N");
        }

        return Num(box[2]);
    }

    /// <summary>SVG 子集 → WPF DrawingGroup 的 XAML（先垫一块透明底，让图形边界等于整个 viewBox）。</summary>
    /// <param name="path">SVG 路径。</param>
    /// <param name="withNamespace">是否带 xmlns（单独解析时要，放进资源字典时不要）。</param>
    /// <returns>XAML 文本。</returns>
    private static string ToXaml(string path, bool withNamespace)
    {
        XElement svg = XDocument.Load(path).Root!; // 根元素
        double box = ViewBoxOf(path); // 边长
        Dictionary<string, XElement> gradients = svg.Descendants(Svg + "linearGradient").ToDictionary(g => g.Attribute("id")!.Value); // 渐变表
        StringBuilder xaml = new(); // 输出
        string ns = withNamespace ? " xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\"" : ""; // 命名空间
        xaml.AppendLine($"<DrawingGroup{ns}>");
        xaml.AppendLine($"  <GeometryDrawing Brush=\"Transparent\" Geometry=\"M0,0 H{F(box)} V{F(box)} H0 Z\" />");

        // 逐个形状：rect → RectangleGeometry，path → 路径语法（WPF 和 SVG 的 d 写法兼容）
        foreach (XElement shape in svg.Elements().Where(e => e.Name == Svg + "rect" || e.Name == Svg + "path"))
        {
            string geometry = shape.Name.LocalName == "rect"
                ? $"<RectangleGeometry Rect=\"{F(Attr(shape, "x"))},{F(Attr(shape, "y"))},{F(Attr(shape, "width"))},{F(Attr(shape, "height"))}\" RadiusX=\"{F(Attr(shape, "rx"))}\" RadiusY=\"{F(Attr(shape, "rx"))}\" />"
                : $"<PathGeometry Figures=\"{shape.Attribute("d")!.Value}\" />"; // 几何
            xaml.AppendLine("  <GeometryDrawing>");
            xaml.AppendLine($"    <GeometryDrawing.Brush>{BrushXaml(shape, gradients)}</GeometryDrawing.Brush>");
            xaml.AppendLine($"    <GeometryDrawing.Geometry>{geometry}</GeometryDrawing.Geometry>");
            xaml.AppendLine("  </GeometryDrawing>");
        }

        xaml.AppendLine("</DrawingGroup>");
        return xaml.ToString();
    }

    /// <summary>fill（纯色或 url(#渐变)）+ opacity → WPF 画刷 XAML。</summary>
    /// <param name="shape">形状元素。</param>
    /// <param name="gradients">渐变表。</param>
    /// <returns>画刷 XAML。</returns>
    private static string BrushXaml(XElement shape, Dictionary<string, XElement> gradients)
    {
        string fill = shape.Attribute("fill")!.Value; // 填充
        string opacity = F(shape.Attribute("opacity") is { } o ? Num(o.Value) : 1); // 透明度
        if (!fill.StartsWith("url(#", StringComparison.Ordinal))
        {
            return $"<SolidColorBrush Color=\"{fill}\" Opacity=\"{opacity}\" />";
        }

        XElement g = gradients[fill[5..^1]]; // 渐变定义
        StringBuilder brush = new($"<LinearGradientBrush Opacity=\"{opacity}\" StartPoint=\"{F(Attr(g, "x1"))},{F(Attr(g, "y1"))}\" EndPoint=\"{F(Attr(g, "x2"))},{F(Attr(g, "y2"))}\">"); // 渐变画刷
        foreach (XElement stop in g.Elements(Svg + "stop"))
        {
            brush.Append($"<GradientStop Offset=\"{F(Attr(stop, "offset"))}\" Color=\"{stop.Attribute("stop-color")!.Value}\" />");
        }

        return brush.Append("</LinearGradientBrush>").ToString();
    }

    /// <summary>界面 logo 资源字典（DrawingImage，键 BrandMark）。</summary>
    /// <param name="svg">SVG 路径。</param>
    /// <returns>XAML 文本。</returns>
    private static string LogoDictionary(string svg)
    {
        string group = string.Join(Environment.NewLine, ToXaml(svg, withNamespace: false).TrimEnd().Split('\n').Select(l => "            " + l.TrimEnd('\r'))); // 缩进后的图形
        return $"""
            <!-- 自动生成，别手改：tools\brand\build-icons.cs 从 assets\brand\{LogoSvg} 生成（和 32px 程序图标同一份图形） -->
            <ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                                xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
                <DrawingImage x:Key="BrandMark">
                    <DrawingImage.Drawing>
            {group}
                    </DrawingImage.Drawing>
                </DrawingImage>
            </ResourceDictionary>

            """;
    }

    /// <summary>把图形渲染成 size×size 位图（直通 alpha）。</summary>
    /// <param name="drawing">图形。</param>
    /// <param name="box">viewBox 边长。</param>
    /// <param name="size">输出边长。</param>
    /// <returns>Bgra32 位图。</returns>
    private static BitmapSource Render(Drawing drawing, double box, int size)
    {
        DrawingVisual visual = new(); // 画板
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.PushTransform(new ScaleTransform(size / box, size / box));
            dc.DrawDrawing(drawing);
        }

        RenderTargetBitmap target = new(size, size, 96, 96, PixelFormats.Pbgra32); // 预乘 alpha 画布
        target.Render(visual);
        FormatConvertedBitmap straight = new(target, PixelFormats.Bgra32, null, 0); // ICO 要直通 alpha
        straight.Freeze();
        return straight;
    }

    /// <summary>打包 ICO：256 用 PNG，其余用 32 位 BMP（老程序也认）。</summary>
    /// <param name="frames">各尺寸位图。</param>
    /// <returns>ICO 字节。</returns>
    private static byte[] PackIco(List<(int Size, BitmapSource Image)> frames)
    {
        List<byte[]> blobs = frames.Select(f => f.Size >= 256 ? PngBytes(f.Image) : Dib(f.Image)).ToList(); // 各帧数据
        using MemoryStream stream = new(); // 输出
        using BinaryWriter w = new(stream);
        w.Write((short)0);
        w.Write((short)1);
        w.Write((short)frames.Count);
        int offset = 6 + 16 * frames.Count; // 第一帧数据位置
        for (int i = 0; i < frames.Count; i++)
        {
            int size = frames[i].Size; // 边长
            w.Write((byte)(size >= 256 ? 0 : size));
            w.Write((byte)(size >= 256 ? 0 : size));
            w.Write((byte)0);
            w.Write((byte)0);
            w.Write((short)1);
            w.Write((short)32);
            w.Write(blobs[i].Length);
            w.Write(offset);
            offset += blobs[i].Length;
        }

        foreach (byte[] blob in blobs)
        {
            w.Write(blob);
        }

        return stream.ToArray();
    }

    /// <summary>一帧的 BMP 数据：BITMAPINFOHEADER + 自下而上的 BGRA + AND 掩码（全透明处置 1）。</summary>
    /// <param name="image">位图。</param>
    /// <returns>字节。</returns>
    private static byte[] Dib(BitmapSource image)
    {
        int size = image.PixelWidth; // 边长
        byte[] pixels = Pixels(image); // 自上而下的 BGRA
        int maskStride = (size + 31) / 32 * 4; // 掩码每行字节（按 4 字节对齐）
        using MemoryStream stream = new(); // 输出
        using BinaryWriter w = new(stream);
        w.Write(40);
        w.Write(size);
        w.Write(size * 2);
        w.Write((short)1);
        w.Write((short)32);
        w.Write(0);
        w.Write(size * size * 4 + maskStride * size);
        w.Write(0L);
        w.Write(0L);
        for (int y = size - 1; y >= 0; y--)
        {
            w.Write(pixels, y * size * 4, size * 4);
        }

        for (int y = size - 1; y >= 0; y--)
        {
            byte[] row = new byte[maskStride]; // 一行掩码
            for (int x = 0; x < size; x++)
            {
                if (pixels[(y * size + x) * 4 + 3] == 0)
                {
                    row[x / 8] |= (byte)(0x80 >> (x % 8));
                }
            }

            w.Write(row);
        }

        return stream.ToArray();
    }

    /// <summary>读回 ICO：尺寸集合和期望一致、每帧像素和渲染结果一致（BMP 帧逐字节，PNG 帧逐字节）。</summary>
    /// <param name="ico">ICO 路径。</param>
    /// <param name="expected">渲染结果。</param>
    /// <returns>问题列表（空 = 通过）。</returns>
    private static List<string> Verify(string ico, List<(int Size, BitmapSource Image)> expected)
    {
        List<string> problems = []; // 问题
        using FileStream file = File.OpenRead(ico); // ICO 文件
        IconBitmapDecoder decoder = new(file, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad); // 系统 ICO 解码器
        List<BitmapFrame> frames = [.. decoder.Frames]; // 读回的帧
        string got = string.Join("/", frames.Select(f => f.PixelWidth).Order()); // 读回尺寸（解码器会自己排序，按尺寸比）
        string want = string.Join("/", expected.Select(e => e.Size).Order()); // 期望尺寸
        if (got != want || frames.Any(f => f.PixelWidth != f.PixelHeight))
        {
            problems.Add($"尺寸不对：读回 {got}，应为 {want}");
            return problems;
        }

        foreach ((int size, BitmapSource image) in expected)
        {
            BitmapFrame frame = frames.Single(f => f.PixelWidth == size); // 读回的同尺寸帧
            byte[] back = Pixels(new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0)); // 读回像素
            byte[] made = Pixels(image); // 渲染像素
            int diff = back.Zip(made, (a, b) => Math.Abs(a - b)).DefaultIfEmpty(0).Max(); // 最大差
            if (back.Length != made.Length || diff > 0)
            {
                problems.Add($"{size}px 读回像素不一致（最大差 {diff}）");
            }
        }

        return problems;
    }

    /// <summary>预览拼图：每个尺寸画原大 + 放大 8 倍（最近邻，看清像素），底色用设计令牌的画布色。</summary>
    /// <param name="frames">各尺寸位图。</param>
    /// <param name="dark">深色底还是浅色底。</param>
    /// <returns>拼图。</returns>
    private static BitmapSource Preview(List<(int Size, BitmapSource Image)> frames, bool dark)
    {
        const int Zoom = 8; // 放大倍数（≤32px 的帧）
        const int Gap = 24; // 间距
        Color bg = dark ? Color.FromRgb(0x0B, 0x0F, 0x17) : Color.FromRgb(0xFF, 0xFF, 0xFF); // 底色：深色画布 / 资源管理器白
        Color ink = dark ? Color.FromRgb(0x8A, 0x96, 0xAD) : Color.FromRgb(0x58, 0x63, 0x79); // 文字色
        List<(int Size, BitmapSource Image)> small = frames.Where(f => f.Size <= 32).ToList(); // 放大看的小尺寸
        int width = Gap + small.Sum(f => f.Size * Zoom + Gap); // 宽：第一行放大的小尺寸
        width = Math.Max(width, Gap + frames.Sum(f => f.Size + Gap));
        int height = Gap + 32 * Zoom + 30 + Gap + 256 + 30 + Gap; // 高：放大行 + 原大行
        Typeface face = new("Segoe UI"); // 字体
        DrawingVisual visual = new(); // 画板
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(bg), null, new Rect(0, 0, width, height));

            // 第一行：16/20/24/32 放大 8 倍（最近邻）
            double x = Gap; // 当前横坐标
            foreach ((int size, BitmapSource image) in small)
            {
                DrawingGroup zoomed = new(); // 最近邻放大
                RenderOptions.SetBitmapScalingMode(zoomed, BitmapScalingMode.NearestNeighbor);
                zoomed.Children.Add(new ImageDrawing(image, new Rect(x, Gap, size * Zoom, size * Zoom)));
                dc.DrawDrawing(zoomed);
                dc.DrawText(Label($"{size}px ×{Zoom}", face, ink), new Point(x, Gap + size * Zoom + 6));
                x += size * Zoom + Gap;
            }

            // 第二行：全部尺寸原大
            double y = Gap + 32 * Zoom + 30 + Gap; // 原大行纵坐标
            x = Gap;
            foreach ((int size, BitmapSource image) in frames)
            {
                dc.DrawImage(image, new Rect(x, y, size, size));
                dc.DrawText(Label($"{size}", face, ink), new Point(x, y + size + 6));
                x += size + Gap;
            }
        }

        RenderTargetBitmap target = new(width, height, 96, 96, PixelFormats.Pbgra32); // 画布
        target.Render(visual);
        return target;
    }

    /// <summary>预览图上的说明文字。</summary>
    /// <param name="text">文字。</param>
    /// <param name="face">字体。</param>
    /// <param name="ink">颜色。</param>
    /// <returns>排好的文字。</returns>
    private static FormattedText Label(string text, Typeface face, Color ink) =>
        new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, 13, new SolidColorBrush(ink), 1.0);

    /// <summary>位图像素（自上而下 BGRA）。</summary>
    /// <param name="image">Bgra32 位图。</param>
    /// <returns>字节。</returns>
    private static byte[] Pixels(BitmapSource image)
    {
        byte[] pixels = new byte[image.PixelWidth * image.PixelHeight * 4]; // 像素
        image.CopyPixels(pixels, image.PixelWidth * 4, 0);
        return pixels;
    }

    /// <summary>位图 → PNG 字节。</summary>
    /// <param name="image">位图。</param>
    /// <returns>PNG 字节。</returns>
    private static byte[] PngBytes(BitmapSource image)
    {
        PngBitmapEncoder encoder = new(); // PNG 编码
        encoder.Frames.Add(BitmapFrame.Create(image));
        using MemoryStream stream = new(); // 输出
        encoder.Save(stream);
        return stream.ToArray();
    }

    /// <summary>存 PNG 文件。</summary>
    /// <param name="image">位图。</param>
    /// <param name="path">路径。</param>
    private static void SavePng(BitmapSource image, string path) => File.WriteAllBytes(path, PngBytes(image));

    /// <summary>取数值属性（缺省 0）。</summary>
    /// <param name="element">元素。</param>
    /// <param name="name">属性名。</param>
    /// <returns>数值。</returns>
    private static double Attr(XElement element, string name) => element.Attribute(name) is { } a ? Num(a.Value) : 0;

    /// <summary>解析数字（支持百分号）。</summary>
    /// <param name="text">文本。</param>
    /// <returns>数值。</returns>
    private static double Num(string text) =>
        text.EndsWith('%') ? double.Parse(text[..^1], CultureInfo.InvariantCulture) / 100 : double.Parse(text, CultureInfo.InvariantCulture);

    /// <summary>数字 → XAML 文本（不带区域格式）。</summary>
    /// <param name="value">数值。</param>
    /// <returns>文本。</returns>
    private static string F(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}
