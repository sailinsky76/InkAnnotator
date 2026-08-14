using System.Text;
using System.Windows;
using System.Windows.Ink;
using System.Windows.Media;
using InkAnnotator.Core.Documents;
using InkAnnotator.Core.Fonts;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;

namespace InkAnnotator.Core.Export;

/// <summary>墨迹写进 PDF 的方式。</summary>
public enum InkExportMode
{
    /// <summary>
    /// 用 <see cref="System.Windows.Ink.Stroke.GetGeometry()"/> 取 WPF 实际渲染的实心轮廓。
    /// 与屏幕完全一致，代码也最少；代价是密集手写时顶点多、PDF 偏大。
    /// </summary>
    ExactGeometry,

    /// <summary>
    /// 自己按相邻采样点的压力展开变宽多边形（<see cref="InkOutlineBuilder"/>）。
    /// 顶点少、文件小、参数可调；FitToCurve 的曲线拟合靠 Chaikin 逼近，锐角处与屏幕有细微差异。
    /// </summary>
    PressureOutline,

    /// <summary>旧行为：固定线宽折线，丢笔锋。仅用于对比排查。</summary>
    FixedWidth
}

/// <summary>一页要烧录进 PDF 的全部批注内容。</summary>
public sealed record PageExportContent(
    StrokeCollection? Strokes,
    IReadOnlyList<TextNote>? Notes,
    IReadOnlyList<StampNote>? Stamps)
{
    public bool IsEmpty =>
        (Strokes is null || Strokes.Count == 0) &&
        (Notes is null || Notes.Count == 0) &&
        (Stamps is null || Stamps.Count == 0);
}

/// <summary>
/// 把批注以矢量方式烧录进 PDF 页面内容流。
/// 坐标换算：InkCanvas 单位 = 1/96 英寸，PDF 单位 = 1/72 英寸，故 ×0.75。
///
/// 墨迹不再是固定线宽的折线：由 <see cref="InkOutlineBuilder"/> 按相邻采样点的压力
/// 展开成变宽多边形，笔锋（起收笔的提按）得以保留。多边形与圆头统一放进同一个
/// <see cref="XGraphicsPath"/> 并用 Winding 填充规则一次画完 —— 分开画的话半透明
/// 笔色会在重叠处出现深色接缝。
/// </summary>
public static class PdfInkExporter
{
    /// <summary>
    /// 少数 PdfSharp 版本会自行处理 /Rotate。若导出后发现旋转页的批注位置不对，
    /// 把这个开关置 false 再试一次即可。
    /// </summary>
    public static bool HandlePageRotation { get; set; } = true;

    /// <summary>
    /// 是否补偿页面框的原点偏移（MediaBox 原点非 (0,0)、或存在 CropBox）。
    /// PdfSharp 的 XGraphics 坐标系固定以 MediaBox 的宽高建立、不理原点，
    /// 而屏幕底图是 pdfium 按 MediaBox∩CropBox 渲染的，两者不补偿就会整体错位。
    /// 若将来某个 PdfSharp 版本自己处理了原点，把这个开关置 false 即可。
    /// </summary>
    public static bool HandlePageBoxOffset { get; set; } = true;

    /// <summary>墨迹写进 PDF 的方式，默认取 WPF 自己算好的轮廓。</summary>
    public static InkExportMode Mode { get; set; } = InkExportMode.ExactGeometry;

    /// <summary>ExactGeometry 模式下曲线展平的容差（墨迹逻辑单位）。调大出文件小、边缘略糙。</summary>
    public static double FlattenTolerance { get; set; } = 0.10;

    /// <summary>相邻顶点近于此值就丢弃（墨迹逻辑单位），用来压 PDF 体积。</summary>
    public static double MinVertexSpacing { get; set; } = 0.30;

    private const double InkToPoint = 72.0 / 96.0;

    public static void Export(string sourcePdfPath, string outputPdfPath,
        IReadOnlyList<PageExportContent> pages, CancellationToken ct = default)
    {
        WindowsFontResolver.EnsureInstalled();

        using var document = PdfReader.Open(sourcePdfPath, PdfDocumentOpenMode.Modify);

        var count = Math.Min(document.PageCount, pages.Count);
        for (var i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();

            var content = pages[i];
            if (content is null || content.IsEmpty) continue;

            var page = document.Pages[i];
            var map = PageMapping.FromPage(page);

            using var gfx = XGraphics.FromPdfPage(page, XGraphicsPdfPageOptions.Append);

            // 顺序即层次：荧光笔压在最底下，然后普通墨迹，再图章，文字框在最上面
            if (content.Strokes is not null)
            {
                foreach (var stroke in content.Strokes.Where(s => s.DrawingAttributes.IsHighlighter))
                    DrawHighlighterStroke(gfx, stroke, map);

                foreach (var stroke in content.Strokes.Where(s => !s.DrawingAttributes.IsHighlighter))
                    DrawInkStroke(gfx, stroke, map);
            }

            if (content.Stamps is not null)
                foreach (var stamp in content.Stamps)
                    DrawStamp(gfx, stamp, map);

            if (content.Notes is not null)
                foreach (var note in content.Notes)
                    DrawNote(gfx, note, map);
        }

        document.Save(outputPdfPath);
    }

    // ------------------------------------------------------------------ 墨迹

    private static void DrawHighlighterStroke(XGraphics gfx, Stroke stroke, in PageMapping map)
    {
        var da = stroke.DrawingAttributes;
        var widthPt = Math.Max(0.3, da.Width * InkToPoint);
        var c = da.Color;
        var color = XColor.FromArgb(90, c.R, c.G, c.B);

        var points = stroke.StylusPoints;
        if (points.Count == 0) return;

        if (points.Count == 1)
        {
            var p = map.MapPoint(points[0].ToPoint());
            var r = widthPt / 2.0;
            gfx.DrawEllipse(new XSolidBrush(color), p.X - r, p.Y - r, widthPt, widthPt);
            return;
        }

        var pen = new XPen(color, widthPt) { LineCap = XLineCap.Flat, LineJoin = XLineJoin.Round };

        var mapped = new XPoint[points.Count];
        for (var i = 0; i < points.Count; i++)
            mapped[i] = map.MapPoint(points[i].ToPoint());

        gfx.DrawLines(pen, mapped);
    }

    private static void DrawInkStroke(XGraphics gfx, Stroke stroke, in PageMapping map)
    {
        var da = stroke.DrawingAttributes;
        var c = da.Color;
        var color = XColor.FromArgb(c.A, c.R, c.G, c.B);

        if (Mode == InkExportMode.ExactGeometry)
        {
            if (TryDrawExactGeometry(gfx, stroke, map, color)) return;
            // 取不到几何（极少见，比如空笔迹）就退回定宽
            DrawFixedWidthStroke(gfx, stroke, map, color);
            return;
        }

        if (Mode == InkExportMode.FixedWidth || da.IgnorePressure)
        {
            DrawFixedWidthStroke(gfx, stroke, map, color);
            return;
        }

        DrawPressureOutline(gfx, stroke, map, color);
    }

    /// <summary>
    /// 直接拿 WPF 渲染用的那份实心轮廓。压感、FitToCurve 的贝塞尔拟合、笔尖形状
    /// 全都由 Ink 组件算好了，展平成多边形即可 —— 这是与屏幕最一致的一条路。
    /// </summary>
    private static bool TryDrawExactGeometry(XGraphics gfx, Stroke stroke,
        in PageMapping map, XColor color)
    {
        PathGeometry flattened;
        try
        {
            var geometry = stroke.GetGeometry();
            flattened = geometry.GetFlattenedPathGeometry(Math.Max(0.01, FlattenTolerance), ToleranceType.Absolute);
        }
        catch
        {
            return false;
        }

        if (flattened.Figures.Count == 0) return false;

        var path = new XGraphicsPath
        {
            FillMode = flattened.FillRule == FillRule.EvenOdd ? XFillMode.Alternate : XFillMode.Winding
        };

        var added = false;
        foreach (var figure in flattened.Figures)
        {
            var pts = Simplify(FigureToPoints(figure));
            if (pts.Count < 3) continue;
            path.AddPolygon(map.MapPoints(pts.ToArray()));
            added = true;
        }

        if (!added) return false;

        gfx.DrawPath(new XSolidBrush(color), path);
        return true;
    }

    /// <summary>展平后的顶点常常密到亚像素级，抽稀一遍能显著压小 PDF。</summary>
    private static List<Point> Simplify(List<Point> points)
    {
        if (points.Count < 3 || MinVertexSpacing <= 0) return points;

        var minSq = MinVertexSpacing * MinVertexSpacing;
        var result = new List<Point>(points.Count) { points[0] };

        for (var i = 1; i < points.Count; i++)
        {
            var d = points[i] - result[^1];
            if (d.LengthSquared < minSq && i != points.Count - 1) continue;
            result.Add(points[i]);
        }

        return result;
    }

    private static void DrawPressureOutline(XGraphics gfx, Stroke stroke,
        in PageMapping map, XColor color)
    {
        var brush = new XSolidBrush(color);
        var outline = InkOutlineBuilder.Build(stroke);
        if (outline.IsEmpty) return;

        var path = new XGraphicsPath { FillMode = XFillMode.Winding };
        var added = false;

        foreach (var polygon in outline.Polygons)
        {
            if (polygon.Length < 3) continue;
            path.AddPolygon(map.MapPoints(polygon));
            added = true;
        }

        foreach (var dot in outline.Dots)
        {
            if (dot.Radius <= 0.01) continue;
            // 圆用同向多边形近似：和主多边形绕向一致，Winding 填充才不会在重叠处挖洞
            path.AddPolygon(map.MapPoints(CirclePolygon(dot.Center, dot.Radius)));
            added = true;
        }

        if (added) gfx.DrawPath(brush, path);
    }

    private static void DrawFixedWidthStroke(XGraphics gfx, Stroke stroke,
        in PageMapping map, XColor color)
    {
        var widthPt = Math.Max(0.3, stroke.DrawingAttributes.Width * InkToPoint);
        var points = stroke.StylusPoints;
        if (points.Count == 0) return;

        if (points.Count == 1)
        {
            var p = map.MapPoint(points[0].ToPoint());
            var r = widthPt / 2.0;
            gfx.DrawEllipse(new XSolidBrush(color), p.X - r, p.Y - r, widthPt, widthPt);
            return;
        }

        var pen = new XPen(color, widthPt) { LineCap = XLineCap.Round, LineJoin = XLineJoin.Round };
        var mapped = new XPoint[points.Count];
        for (var i = 0; i < points.Count; i++)
            mapped[i] = map.MapPoint(points[i].ToPoint());

        gfx.DrawLines(pen, mapped);
    }

    /// <summary>顺时针（与变宽多边形同向）的圆近似。</summary>
    private static Point[] CirclePolygon(Point center, double radius)
    {
        // 半径越大分段越多，小圆点不必浪费顶点
        var segments = (int)Math.Clamp(Math.Round(radius * 6), 10, 36);
        var pts = new Point[segments];
        for (var i = 0; i < segments; i++)
        {
            var a = -2.0 * Math.PI * i / segments;
            pts[i] = new Point(center.X + radius * Math.Cos(a), center.Y + radius * Math.Sin(a));
        }
        return pts;
    }

    // ------------------------------------------------------------------ 图章

    private static void DrawStamp(XGraphics gfx, StampNote stamp, in PageMapping map)
    {
        if (stamp.Size <= 0) return;

        var geometry = StampLibrary.CreatePlacedGeometry(stamp);
        var flattened = geometry.GetFlattenedPathGeometry(0.06, ToleranceType.Absolute);
        if (flattened.Figures.Count == 0) return;

        var path = new XGraphicsPath
        {
            FillMode = flattened.FillRule == FillRule.EvenOdd ? XFillMode.Alternate : XFillMode.Winding
        };

        var added = false;
        foreach (var figure in flattened.Figures)
        {
            var pts = FigureToPoints(figure);
            if (pts.Count < 3) continue;
            path.AddPolygon(map.MapPoints(pts.ToArray()));
            added = true;
        }

        if (!added) return;

        var c = stamp.Color;
        gfx.DrawPath(new XSolidBrush(XColor.FromArgb(c.A, c.R, c.G, c.B)), path);
    }

    private static List<Point> FigureToPoints(PathFigure figure)
    {
        var pts = new List<Point> { figure.StartPoint };
        foreach (var segment in figure.Segments)
        {
            switch (segment)
            {
                case LineSegment line:
                    pts.Add(line.Point);
                    break;
                case PolyLineSegment poly:
                    pts.AddRange(poly.Points);
                    break;
                // GetFlattenedPathGeometry 之后只会剩下上面两种，这里不做兜底
            }
        }
        return pts;
    }

    // ------------------------------------------------------------------ 文字批注框

    private static void DrawNote(XGraphics gfx, TextNote note, in PageMapping map)
    {
        if (note.Width <= 0 || note.Height <= 0) return;

        // 锚点取批注框左上角在 PDF 上的落点；旋转页面时把坐标系转回"屏幕直立"方向，
        // 这样文字排版逻辑和非旋转页完全一样，不用为每种旋转各写一套。
        var anchor = map.MapPoint(new Point(note.X, note.Y));

        var state = gfx.Save();
        try
        {
            if (map.Rotate != 0) gfx.RotateAtTransform(-map.Rotate, anchor);

            var x = anchor.X;
            var y = anchor.Y;
            var w = note.Width * InkToPoint;
            var h = note.Height * InkToPoint;

            var bg = note.Background;
            var bd = note.BorderColor;

            gfx.DrawRoundedRectangle(
                new XSolidBrush(XColor.FromArgb(bg.A, bg.R, bg.G, bg.B)), x, y, w, h, 5, 5);
            gfx.DrawRoundedRectangle(
                new XPen(XColor.FromArgb(bd.A, bd.R, bd.G, bd.B), 0.75), x, y, w, h, 5, 5);

            var headerH = Math.Min(TextNote.HeaderHeight * InkToPoint, h);
            var header = Shade(bg, 0.90);
            gfx.DrawRectangle(new XSolidBrush(XColor.FromArgb(header.A, header.R, header.G, header.B)),
                x + 0.6, y + 0.6, Math.Max(0.1, w - 1.2), Math.Max(0.1, headerH - 0.6));

            if (string.IsNullOrEmpty(note.Text)) return;

            var padPt = TextNote.Padding * InkToPoint;
            var textX = x + padPt;
            var textY = y + headerH;
            var maxWidth = w - padPt * 2;
            var maxHeight = h - headerH - padPt * 0.5;
            if (maxWidth <= 1 || maxHeight <= 1) return;

            var font = new XFont(WindowsFontResolver.DefaultFace, note.FontSize * InkToPoint);
            var fg = note.Foreground;
            var brush = new XSolidBrush(XColor.FromArgb(fg.A, fg.R, fg.G, fg.B));

            var lineHeight = font.GetHeight();
            if (lineHeight <= 0) lineHeight = note.FontSize * InkToPoint * 1.35;

            double offset = 0;
            foreach (var line in WrapText(gfx, font, note.Text, maxWidth))
            {
                if (offset + lineHeight > maxHeight) break;   // 溢出的部分不画，免得压到正文上
                if (line.Length > 0)
                {
                    gfx.DrawString(line, font, brush, new XPoint(textX, textY + offset), XStringFormats.TopLeft);
                    if (note.Bold)   // 字体解析器只提供一种字重，用微偏移模拟加粗
                        gfx.DrawString(line, font, brush, new XPoint(textX + 0.22, textY + offset), XStringFormats.TopLeft);
                }
                offset += lineHeight;
            }
        }
        finally
        {
            gfx.Restore(state);
        }
    }

    /// <summary>
    /// 按宽度断行。中文没有空格，PdfSharp 自带的 XTextFormatter 按空格断词，
    /// 中文段落会整段冲出框外，所以这里自己逐字符量。
    /// </summary>
    private static IEnumerable<string> WrapText(XGraphics gfx, XFont font, string text, double maxWidth)
    {
        foreach (var paragraph in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            if (paragraph.Length == 0)
            {
                yield return string.Empty;
                continue;
            }

            var line = new StringBuilder();
            var lastBreak = -1;      // line 内可以断开的位置（西文单词边界 / 中文字后）

            foreach (var ch in paragraph)
            {
                line.Append(ch);

                if (gfx.MeasureString(line.ToString(), font).Width <= maxWidth)
                {
                    if (ch == ' ' || IsCjk(ch)) lastBreak = line.Length;
                    continue;
                }

                // 超宽了：优先在词边界断，没有就硬断
                if (lastBreak > 0 && lastBreak < line.Length)
                {
                    var head = line.ToString(0, lastBreak);
                    var tail = line.ToString(lastBreak, line.Length - lastBreak);
                    yield return head.TrimEnd();
                    line.Clear();
                    line.Append(tail);
                }
                else if (line.Length > 1)
                {
                    var head = line.ToString(0, line.Length - 1);
                    yield return head;
                    line.Clear();
                    line.Append(ch);
                }

                lastBreak = -1;
            }

            if (line.Length > 0) yield return line.ToString();
        }
    }

    private static bool IsCjk(char c)
        => (c >= 0x4E00 && c <= 0x9FFF)     // 中日韩统一表意文字
           || (c >= 0x3000 && c <= 0x303F)  // 中文标点
           || (c >= 0xFF00 && c <= 0xFFEF); // 全角字符

    private static Color Shade(Color color, double factor)
        => Color.FromArgb(
            color.A,
            (byte)Math.Clamp(color.R * factor, 0, 255),
            (byte)Math.Clamp(color.G * factor, 0, 255),
            (byte)Math.Clamp(color.B * factor, 0, 255));

    // ------------------------------------------------------------------ 坐标映射

    /// <summary>
    /// 一页的坐标映射参数：把"屏幕上看到的直立页面"坐标（左上原点、y 向下、
    /// 单位 1/96 英寸）映射到 PdfSharp 的 XGraphics 坐标（单位 pt）。
    ///
    /// 有两件事必须对齐 pdfium，否则批注会整体偏移：
    ///
    /// 1. <b>可见区取的是 MediaBox∩CropBox</b>。pdfium 的 GetPageWidth/Height 返回的
    ///    正是这个交集的尺寸，屏幕底图和 InkCanvas 的逻辑尺寸都由它算出来，
    ///    所以旋转换算必须用交集的宽高，而不是 MediaBox 的宽高。
    ///
    /// 2. <b>PdfSharp 不管页面框的原点</b>。它建立的坐标系是"左上角 = (0, page.Height)
    ///    在用户空间"，等价于假设页面框从 (0,0) 起。扫描件和印刷排版件里
    ///    MediaBox 原点非零、或存在偏移的 CropBox 都不罕见，必须自己补一个平移。
    ///
    /// 补偿量的推导：PdfSharp 写进内容流的变换是 <c>1 0 0 -1 0 H</c>（H = page.Height），
    /// 即 graphics(gx, gy) → user(gx, H − gy)。我们要的落点是 user(box.X1 + p, box.Y2 − q)
    /// （p、q 为页面框内的局部坐标）。两式相等解得
    /// <c>OffsetX = box.X1</c>、<c>OffsetY = H − box.Y2</c>。
    /// 用 page.Height 而不是 MediaBox.Height 来算，是为了和 PdfSharp 实际发出的
    /// 那个 H 保持自洽（TrimMargins / 朝向等因素都由它自己兜住）。
    ///
    /// 常规页面（MediaBox 从 (0,0) 起、无 CropBox）两个偏移都算出 0，行为与旧版完全一致。
    /// </summary>
    private readonly struct PageMapping
    {
        /// <summary>/Rotate，已归一到 0 / 90 / 180 / 270。</summary>
        public int Rotate { get; }

        /// <summary>可见页面框（未旋转方向）的宽，pt。</summary>
        public double BoxWidth { get; }

        /// <summary>可见页面框（未旋转方向）的高，pt。</summary>
        public double BoxHeight { get; }

        public double OffsetX { get; }
        public double OffsetY { get; }

        private PageMapping(int rotate, double boxWidth, double boxHeight, double offsetX, double offsetY)
        {
            Rotate = rotate;
            BoxWidth = boxWidth;
            BoxHeight = boxHeight;
            OffsetX = offsetX;
            OffsetY = offsetY;
        }

        public static PageMapping FromPage(PdfPage page)
        {
            var flipHeight = page.Height.Point;

            // MediaBox：按继承链找，找不到就退回 PdfSharp 报出的页面尺寸
            // （此时偏移必然算成 0，行为等同旧版）
            var media = FindBox(page, "/MediaBox")
                        ?? new Box(0, 0, page.Width.Point, flipHeight);

            // CropBox 与 MediaBox 求交 —— 和 pdfium 的 m_BBox 算法一致
            var box = media;
            var crop = FindBox(page, "/CropBox");
            if (crop is not null)
            {
                var clipped = Box.Intersect(media, crop.Value);
                if (clipped is not null) box = clipped.Value;
            }

            var rotate = 0;
            if (HandlePageRotation)
            {
                try { rotate = ((page.Elements.GetInteger("/Rotate") % 360) + 360) % 360; }
                catch { rotate = 0; }

                // /Rotate 允许任意 90 的倍数，非法值一律当 0
                if (rotate is not (0 or 90 or 180 or 270)) rotate = 0;
            }

            double offsetX = 0, offsetY = 0;
            if (HandlePageBoxOffset)
            {
                offsetX = box.X1;
                offsetY = flipHeight - box.Y2;

                // 亚点级的零头忽略掉，免得给常规页面引入无意义的变换
                if (Math.Abs(offsetX) < 0.01) offsetX = 0;
                if (Math.Abs(offsetY) < 0.01) offsetY = 0;
            }

            return new PageMapping(rotate, box.Width, box.Height, offsetX, offsetY);
        }

        public XPoint MapPoint(Point inkPoint)
        {
            var u = inkPoint.X * InkToPoint;
            var v = inkPoint.Y * InkToPoint;

            // 先在"页面框局部坐标"里做旋转换算（四种旋转都是保向变换，
            // 多边形绕向不会被翻转），再整体平移到页面框的实际位置
            var (x, y) = Rotate switch
            {
                90 => (v, BoxHeight - u),
                180 => (BoxWidth - u, BoxHeight - v),
                270 => (BoxWidth - v, u),
                _ => (u, v)
            };

            return new XPoint(x + OffsetX, y + OffsetY);
        }

        public XPoint[] MapPoints(Point[] points)
        {
            var result = new XPoint[points.Length];
            for (var i = 0; i < points.Length; i++)
                result[i] = MapPoint(points[i]);
            return result;
        }

        // --------------------------------------------------------------- 页面框读取

        private readonly record struct Box(double X1, double Y1, double X2, double Y2)
        {
            public double Width => X2 - X1;
            public double Height => Y2 - Y1;

            public static Box? Intersect(Box a, Box b)
            {
                var r = new Box(
                    Math.Max(a.X1, b.X1), Math.Max(a.Y1, b.Y1),
                    Math.Min(a.X2, b.X2), Math.Min(a.Y2, b.Y2));
                return r.Width > 0.5 && r.Height > 0.5 ? r : null;
            }
        }

        /// <summary>
        /// PDF 的矩形数组不保证 X1 &lt; X2、Y1 &lt; Y2（规范允许任意对角两点），
        /// 排一下序再用。顺便滤掉退化矩形。
        ///
        /// 不经 PdfSharp 的 <c>PdfRectangle</c>：6.1.1 里它只有
        /// (XPoint, XPoint) / (XPoint, XSize) / (XRect) 这几个构造函数，
        /// 没有收四个 double 的那个，而这里本来也不需要它。
        /// </summary>
        private static Box? Normalize(double x1, double y1, double x2, double y2)
        {
            var box = new Box(
                Math.Min(x1, x2), Math.Min(y1, y2),
                Math.Max(x1, x2), Math.Max(y1, y2));
            return box.Width > 0.5 && box.Height > 0.5 ? box : null;
        }

        /// <summary>
        /// 沿 /Parent 链找页面框。PdfSharp 打开文档时通常已经把继承属性摊平到每页，
        /// 这里往上多走几层只是保险，遇到没摊平的文件也不会错。
        /// 故意不走 page.MediaBox / page.CropBox 属性：那两个 getter 带
        /// ValueCreationFlag.Create，键不存在时会往页字典里写一个空矩形，
        /// 而这份文档是要原样另存出去的，不能污染。
        /// </summary>
        private static Box? FindBox(PdfDictionary page, string key)
        {
            PdfDictionary? dict = page;
            for (var depth = 0; dict is not null && depth < 32; depth++)
            {
                if (dict.Elements.ContainsKey(key))
                {
                    try
                    {
                        var array = dict.Elements.GetArray(key);
                        if (array is null || array.Elements.Count < 4) return null;

                        return Normalize(
                            array.Elements.GetReal(0), array.Elements.GetReal(1),
                            array.Elements.GetReal(2), array.Elements.GetReal(3));
                    }
                    catch
                    {
                        return null;
                    }
                }

                try { dict = dict.Elements.GetDictionary("/Parent"); }
                catch { return null; }
            }

            return null;
        }
    }
}
