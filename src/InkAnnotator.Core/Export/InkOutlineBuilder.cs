using System.Windows;
using System.Windows.Ink;

namespace InkAnnotator.Core.Export;

/// <summary>一条笔迹展开后的实心轮廓：一个变宽多边形 + 若干圆（笔尖端点与急转弯处的补角）。</summary>
public sealed class InkOutline
{
    public List<Point[]> Polygons { get; } = new();
    public List<(Point Center, double Radius)> Dots { get; } = new();

    public bool IsEmpty => Polygons.Count == 0 && Dots.Count == 0;
}

/// <summary>
/// 把 WPF 笔迹按压感展开成变宽轮廓。
///
/// 原来的导出用固定线宽画折线，笔锋（起笔轻、行笔重、收笔提）全丢了。
/// 这里改成：对相邻采样点分别算半宽，沿法线方向左右各偏移一次，
/// 左侧正向走一遍、右侧反向走一遍，闭合成一个变宽多边形。
///
/// 几个坑：
///  1. 数位板采样点很密且抖，直接用原始压力会出现锯齿状的宽度突变 —— 先做移动平均；
///  2. 拐角处如果只用相邻段法线会出现豁口 —— 顶点法线取相邻两段法线的角平分线，
///     并按夹角做斜接补偿（miter），补偿量封顶避免尖角飞出去；
///  3. FitToCurve 开着时屏幕上看到的是拟合曲线，原始折线会显得更"硬"——
///     用 Chaikin 切角做两轮平滑贴近显示效果；
///  4. 急转弯（夹角大于约 60°）单靠多边形仍会露缝，在该顶点补一个圆。
///
/// 输出坐标仍在墨迹逻辑坐标系（1/96 英寸），由调用方负责换算到 PDF 点并处理页面旋转。
/// </summary>
public static class InkOutlineBuilder
{
    /// <summary>压力 0 时的宽度系数。太小会导致起笔断线。</summary>
    public static double MinPressureFactor { get; set; } = 0.42;

    /// <summary>压力 1 时的宽度系数。</summary>
    public static double MaxPressureFactor { get; set; } = 1.38;

    /// <summary>相邻采样点小于这个间距就丢弃（逻辑单位），控制导出体积。</summary>
    public static double MinSpacing { get; set; } = 0.45;

    /// <summary>FitToCurve 时的 Chaikin 平滑轮数。</summary>
    public static int SmoothIterations { get; set; } = 2;

    public static InkOutline Build(Stroke stroke)
    {
        var result = new InkOutline();

        var da = stroke.DrawingAttributes;
        var baseWidth = Math.Max(0.2, da.Width);
        var usePressure = !da.IgnorePressure && !da.IsHighlighter;

        if (!TryExtract(stroke, usePressure, out var pts, out var pres) || pts.Count == 0)
            return result;

        if (pts.Count == 1)
        {
            result.Dots.Add((pts[0], HalfWidth(baseWidth, pres[0], usePressure)));
            return result;
        }

        SmoothPressure(pres);

        if (da.FitToCurve && SmoothIterations > 0)
        {
            for (var i = 0; i < SmoothIterations; i++)
                Chaikin(ref pts, ref pres);
        }

        var half = new double[pts.Count];
        for (var i = 0; i < pts.Count; i++)
            half[i] = HalfWidth(baseWidth, pres[i], usePressure);

        // --- 分段法线 ---
        var segCount = pts.Count - 1;
        var segNormal = new Vector[segCount];
        for (var i = 0; i < segCount; i++)
        {
            var d = pts[i + 1] - pts[i];
            var len = d.Length;
            if (len < 1e-9)
            {
                segNormal[i] = i > 0 ? segNormal[i - 1] : new Vector(0, 1);
                continue;
            }
            d /= len;
            segNormal[i] = new Vector(-d.Y, d.X);   // 左法线
        }

        // --- 顶点法线（角平分线）+ 斜接补偿 ---
        var left = new Point[pts.Count];
        var right = new Point[pts.Count];

        for (var i = 0; i < pts.Count; i++)
        {
            Vector n;
            var miter = 1.0;

            if (i == 0) n = segNormal[0];
            else if (i == pts.Count - 1) n = segNormal[segCount - 1];
            else
            {
                var a = segNormal[i - 1];
                var b = segNormal[i];
                var sum = a + b;
                if (sum.Length < 1e-6)
                {
                    n = b;      // 近乎 180° 折返，角平分线退化
                }
                else
                {
                    sum.Normalize();
                    n = sum;
                    // 夹角越大补偿越多，封顶 2.2 倍，避免尖角处飞出一根刺
                    var cos = Vector.Multiply(n, b);
                    miter = Math.Min(2.2, 1.0 / Math.Max(0.35, Math.Abs(cos)));
                }
            }

            var offset = n * (half[i] * miter);
            left[i] = pts[i] + offset;
            right[i] = pts[i] - offset;
        }

        // --- 左侧正向 + 右侧反向 = 闭合多边形 ---
        var polygon = new Point[pts.Count * 2];
        for (var i = 0; i < pts.Count; i++) polygon[i] = left[i];
        for (var i = 0; i < pts.Count; i++) polygon[pts.Count + i] = right[pts.Count - 1 - i];
        result.Polygons.Add(polygon);

        // --- 端点圆头 ---
        result.Dots.Add((pts[0], half[0]));
        result.Dots.Add((pts[^1], half[^1]));

        // --- 急转弯补圆 ---
        for (var i = 1; i < pts.Count - 1; i++)
        {
            var cos = Vector.Multiply(segNormal[i - 1], segNormal[i]);
            if (cos < 0.5) result.Dots.Add((pts[i], half[i]));
        }

        return result;
    }

    private static double HalfWidth(double baseWidth, double pressure, bool usePressure)
    {
        var factor = usePressure
            ? MinPressureFactor + (MaxPressureFactor - MinPressureFactor) * Math.Clamp(pressure, 0, 1)
            : 1.0;
        return Math.Max(0.12, baseWidth * factor * 0.5);
    }

    private static bool TryExtract(Stroke stroke, bool usePressure, out List<Point> pts, out List<double> pres)
    {
        pts = new List<Point>();
        pres = new List<double>();

        var sp = stroke.StylusPoints;
        if (sp.Count == 0) return false;

        var minSq = MinSpacing * MinSpacing;

        for (var i = 0; i < sp.Count; i++)
        {
            var p = sp[i].ToPoint();
            var pressure = usePressure ? sp[i].PressureFactor : 0.5;

            if (pts.Count > 0)
            {
                var d = p - pts[^1];
                // 最后一个点无论多近都要保留，否则收笔位置会短一截
                if (d.LengthSquared < minSq && i != sp.Count - 1) continue;
                if (d.LengthSquared < 1e-12) continue;
            }

            pts.Add(p);
            pres.Add(pressure);
        }

        return pts.Count > 0;
    }

    /// <summary>5 点移动平均，压掉采样抖动导致的宽度锯齿。</summary>
    private static void SmoothPressure(List<double> pres)
    {
        if (pres.Count < 3) return;

        var src = pres.ToArray();
        const int radius = 2;

        for (var i = 0; i < pres.Count; i++)
        {
            double sum = 0;
            var n = 0;
            for (var k = -radius; k <= radius; k++)
            {
                var j = i + k;
                if (j < 0 || j >= src.Length) continue;
                sum += src[j];
                n++;
            }
            pres[i] = sum / n;
        }
    }

    /// <summary>保端点的 Chaikin 切角平滑，点与压力同步插值。</summary>
    private static void Chaikin(ref List<Point> pts, ref List<double> pres)
    {
        if (pts.Count < 3) return;

        var np = new List<Point>(pts.Count * 2) { pts[0] };
        var nr = new List<double>(pts.Count * 2) { pres[0] };

        for (var i = 0; i < pts.Count - 1; i++)
        {
            var a = pts[i];
            var b = pts[i + 1];
            np.Add(new Point(a.X * 0.75 + b.X * 0.25, a.Y * 0.75 + b.Y * 0.25));
            np.Add(new Point(a.X * 0.25 + b.X * 0.75, a.Y * 0.25 + b.Y * 0.75));
            nr.Add(pres[i] * 0.75 + pres[i + 1] * 0.25);
            nr.Add(pres[i] * 0.25 + pres[i + 1] * 0.75);
        }

        np.Add(pts[^1]);
        nr.Add(pres[^1]);

        pts = np;
        pres = nr;
    }
}
