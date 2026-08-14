using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace InkAnnotator.Core.Documents;

/// <summary>
/// 图章的矢量几何。
///
/// 关键约定：每个图章的几何都被归一化到 <b>100 × 100</b> 的方盒内（等比缩放 + 居中 + 留边），
/// 实际绘制时统一按 <c>Size / 100</c> 缩放并平移到 (X, Y)。
/// 屏幕（Path + RenderTransform）、打印（几何 Transform）、PDF 导出（展平成多边形）
/// 三条路径都走这同一个约定，因此三者像素级一致。
///
/// 汉字图章走 FormattedText.BuildGeometry 转成路径，
/// 好处是导出的 PDF 不需要嵌入中文字体，也不会因为对方机器缺字体而变成方框。
/// </summary>
public static class StampLibrary
{
    /// <summary>归一化盒子的边长。</summary>
    public const double Box = 100.0;

    public sealed record StampInfo(StampKind Kind, string Display, string ToolTip, Color DefaultColor);

    private static readonly object Gate = new();
    private static readonly Dictionary<StampKind, Geometry> Cache = new();

    public static IReadOnlyList<StampInfo> All { get; } = new[]
    {
        new StampInfo(StampKind.Check,       "对勾",  "对勾 ✓",   Color.FromRgb(0x2E, 0x7D, 0x32)),
        new StampInfo(StampKind.Cross,       "叉",    "叉 ✗",     Color.FromRgb(0xD3, 0x2F, 0x2F)),
        new StampInfo(StampKind.Question,    "问号",  "问号 ？",  Color.FromRgb(0xE6, 0x7E, 0x22)),
        new StampInfo(StampKind.Circle,      "圈",    "圈出",     Color.FromRgb(0xD3, 0x2F, 0x2F)),
        new StampInfo(StampKind.Triangle,    "三角",  "半对 △",   Color.FromRgb(0x19, 0x76, 0xD2)),
        new StampInfo(StampKind.Star,        "星",    "加星 ★",   Color.FromRgb(0xE6, 0x7E, 0x22)),
        new StampInfo(StampKind.Exclamation, "叹号",  "注意 ！",  Color.FromRgb(0xD3, 0x2F, 0x2F)),
        new StampInfo(StampKind.Excellent,   "优",    "评级：优", Color.FromRgb(0x2E, 0x7D, 0x32)),
        new StampInfo(StampKind.Good,        "良",    "评级：良", Color.FromRgb(0x19, 0x76, 0xD2)),
        new StampInfo(StampKind.Reviewed,    "阅",    "已阅",     Color.FromRgb(0x6A, 0x1B, 0x9A)),
        new StampInfo(StampKind.Correct,     "订正",  "需订正",   Color.FromRgb(0xD3, 0x2F, 0x2F))
    };

    public static Color DefaultColorOf(StampKind kind)
        => All.FirstOrDefault(s => s.Kind == kind)?.DefaultColor ?? Colors.Red;

    /// <summary>取归一化后的（已 Freeze，可跨线程）几何。</summary>
    public static Geometry GetGeometry(StampKind kind)
    {
        lock (Gate)
        {
            if (Cache.TryGetValue(kind, out var cached)) return cached;
            var geo = Normalize(BuildRaw(kind), PadOf(kind));
            Cache[kind] = geo;
            return geo;
        }
    }

    /// <summary>
    /// 把归一化几何摆到页面坐标上：先按 Size/100 缩放，再平移到 (X, Y)。
    /// 打印与 PDF 导出都用这个，保证和屏幕上看到的一模一样。
    /// </summary>
    public static Geometry CreatePlacedGeometry(StampNote stamp)
    {
        var basis = GetGeometry(stamp.Kind);
        var scale = stamp.Size / Box;

        var group = new TransformGroup();
        group.Children.Add(new ScaleTransform(scale, scale));
        group.Children.Add(new TranslateTransform(stamp.X, stamp.Y));

        // basis 是冻结的共享几何，Clone 出可改的副本再叠变换；
        // 副本自带归一化变换，必须接在前面，顺序不能反。
        var placed = basis.Clone();
        placed.Transform = Compose(placed.Transform, group);
        placed.Freeze();
        return placed;
    }

    /// <summary>
    /// 把新的变换接在几何原有变换之后。
    /// WPF 没有 TransformedGeometry 类型，几何自身的 Transform 属性就是干这个的。
    /// </summary>
    private static Transform Compose(Transform? existing, Transform appended)
    {
        if (existing is null || existing.Value.IsIdentity) return appended;

        var composed = new TransformGroup();
        composed.Children.Add(existing);   // 先原有的
        composed.Children.Add(appended);   // 再新加的
        return composed;
    }

    // ---------------------------------------------------------------- 几何构造

    private static double PadOf(StampKind kind) => kind switch
    {
        // 汉字本身笔画就占满字面，留边小一点看着才不空
        StampKind.Excellent or StampKind.Good or StampKind.Reviewed or StampKind.Correct => 4,
        StampKind.Exclamation => 14,   // 太瘦，收一点免得顶到天地
        _ => 8
    };

    private static Geometry BuildRaw(StampKind kind) => kind switch
    {
        StampKind.Check => Widen(Polyline(new Point(10, 54), new Point(38, 80), new Point(90, 16)), 15),
        StampKind.Cross => Widen(
            Group(Line(20, 20, 80, 80), Line(80, 20, 20, 80)), 15),
        StampKind.Circle => Widen(new EllipseGeometry(new Point(50, 50), 42, 42), 10),
        StampKind.Triangle => Widen(ClosedPolygon(new Point(50, 12), new Point(88, 84), new Point(12, 84)), 11),
        StampKind.Star => StarGeometry(),
        StampKind.Exclamation => Group(
            Widen(Line(50, 10, 50, 62), 14),
            new EllipseGeometry(new Point(50, 84), 8.5, 8.5)),
        StampKind.Question => TextGeometry("?"),
        StampKind.Excellent => TextGeometry("优"),
        StampKind.Good => TextGeometry("良"),
        StampKind.Reviewed => TextGeometry("阅"),
        StampKind.Correct => TextGeometry("订正"),
        _ => Widen(Polyline(new Point(10, 54), new Point(38, 80), new Point(90, 16)), 15)
    };

    private static Geometry Line(double x1, double y1, double x2, double y2)
        => new LineGeometry(new Point(x1, y1), new Point(x2, y2));

    private static Geometry Group(params Geometry[] parts)
    {
        var g = new GeometryGroup { FillRule = FillRule.Nonzero };
        foreach (var p in parts) g.Children.Add(p);
        return g;
    }

    private static Geometry Polyline(params Point[] points) => BuildFigure(points, closed: false, filled: false);

    private static Geometry ClosedPolygon(params Point[] points) => BuildFigure(points, closed: true, filled: false);

    private static Geometry FilledPolygon(params Point[] points) => BuildFigure(points, closed: true, filled: true);

    private static Geometry BuildFigure(Point[] points, bool closed, bool filled)
    {
        var figure = new PathFigure { StartPoint = points[0], IsClosed = closed, IsFilled = filled };
        for (var i = 1; i < points.Length; i++)
            figure.Segments.Add(new LineSegment(points[i], isStroked: true));

        var geo = new PathGeometry();
        geo.Figures.Add(figure);
        return geo;
    }

    /// <summary>把「中心线 + 线宽」变成实心轮廓，这样三条渲染路径都只需要 Fill，不用管描边。</summary>
    private static Geometry Widen(Geometry centerline, double thickness)
    {
        var pen = new Pen(Brushes.Black, thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        pen.Freeze();
        return centerline.GetWidenedPathGeometry(pen);
    }

    private static Geometry StarGeometry()
    {
        var pts = new Point[10];
        for (var i = 0; i < 10; i++)
        {
            // 从正上方开始，外顶点与内顶点交替
            var angle = -Math.PI / 2 + i * Math.PI / 5;
            var r = i % 2 == 0 ? 46.0 : 19.0;
            pts[i] = new Point(50 + r * Math.Cos(angle), 50 + r * Math.Sin(angle));
        }
        return FilledPolygon(pts);
    }

    /// <summary>汉字 / 符号图章：转成路径，摆脱对目标环境字体的依赖。</summary>
    private static Geometry TextGeometry(string text)
    {
        var typeface = new Typeface(
            new FontFamily("Microsoft YaHei, SimHei, Segoe UI, Arial"),
            FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);

        var formatted = new FormattedText(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            typeface,
            100,
            Brushes.Black,
            1.0);

        return formatted.BuildGeometry(new Point(0, 0));
    }

    /// <summary>等比缩放 + 居中到 100×100 盒内，并冻结。</summary>
    private static Geometry Normalize(Geometry geometry, double pad)
    {
        var bounds = geometry.Bounds;
        if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0)
        {
            geometry.Freeze();
            return geometry;
        }

        var inner = Box - pad * 2;
        var scale = Math.Min(inner / bounds.Width, inner / bounds.Height);

        var group = new TransformGroup();
        // 先把几何中心挪到原点，再缩放，最后挪到盒子中心 —— 顺序反了就会跑偏
        group.Children.Add(new TranslateTransform(-(bounds.X + bounds.Width / 2), -(bounds.Y + bounds.Height / 2)));
        group.Children.Add(new ScaleTransform(scale, scale));
        group.Children.Add(new TranslateTransform(Box / 2, Box / 2));

        var result = geometry.Clone();
        result.Transform = Compose(result.Transform, group);
        result.Freeze();
        return result;
    }
}
