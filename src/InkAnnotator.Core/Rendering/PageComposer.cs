using System.Globalization;
using System.Windows;
using System.Windows.Ink;
using System.Windows.Media;
using InkAnnotator.Core.Documents;

namespace InkAnnotator.Core.Rendering;

/// <summary>
/// 把「一页」完整地画到任意 <see cref="DrawingContext"/> 上：底图 → 墨迹 → 图章 → 文字批注。
///
/// 打印走的就是这里。之所以不复用屏幕上的可视树截图，是因为屏幕上的页面是按当前缩放
/// 光栅化的，直接拿去打印会糊；这里重新按打印分辨率渲染底图，墨迹和批注则是矢量绘制，
/// 打印机有多少 DPI 就能吃到多少 DPI。
///
/// 墨迹用 <see cref="StrokeCollection.Draw(DrawingContext)"/>，也就是 WPF 自己的墨迹渲染器，
/// 压感笔锋天然保留，不需要像 PDF 导出那样自己展开轮廓。
/// </summary>
public static class PageComposer
{
    public static void Draw(
        DrawingContext dc,
        ImageSource? pageImage,
        Size logicalSize,
        Rect target,
        StrokeCollection? strokes,
        IEnumerable<TextNote>? notes,
        IEnumerable<StampNote>? stamps)
    {
        if (logicalSize.Width <= 0 || logicalSize.Height <= 0) return;

        var scale = Math.Min(target.Width / logicalSize.Width, target.Height / logicalSize.Height);
        if (scale <= 0 || double.IsNaN(scale) || double.IsInfinity(scale)) return;

        var pageRect = new Rect(0, 0, logicalSize.Width, logicalSize.Height);

        dc.PushTransform(new TranslateTransform(target.X, target.Y));
        dc.PushTransform(new ScaleTransform(scale, scale));
        dc.PushClip(new RectangleGeometry(pageRect));

        try
        {
            // 白底：底图渲染失败时至少不是一片透明
            dc.DrawRectangle(Brushes.White, null, pageRect);

            if (pageImage is not null)
                dc.DrawImage(pageImage, pageRect);

            strokes?.Draw(dc);

            if (stamps is not null)
                foreach (var stamp in stamps) DrawStamp(dc, stamp);

            if (notes is not null)
                foreach (var note in notes) DrawNote(dc, note);
        }
        finally
        {
            dc.Pop();   // clip
            dc.Pop();   // scale
            dc.Pop();   // translate
        }
    }

    public static void DrawStamp(DrawingContext dc, StampNote stamp)
    {
        if (stamp.Size <= 0) return;

        var brush = new SolidColorBrush(stamp.Color);
        brush.Freeze();
        dc.DrawGeometry(brush, null, StampLibrary.CreatePlacedGeometry(stamp));
    }

    public static void DrawNote(DrawingContext dc, TextNote note)
    {
        if (note.Width <= 0 || note.Height <= 0) return;

        var box = new Rect(note.X, note.Y, note.Width, note.Height);

        var background = new SolidColorBrush(note.Background);
        background.Freeze();
        var border = new Pen(new SolidColorBrush(note.BorderColor), 1);
        border.Freeze();

        dc.DrawRoundedRectangle(background, border, box, 3, 3);

        // 顶部色条：屏幕上是拖动条，打印出来当作标题色带，视觉上和界面对得上
        var header = new Rect(note.X, note.Y, note.Width, Math.Min(TextNote.HeaderHeight, note.Height));
        var headerBrush = new SolidColorBrush(Shade(note.Background, 0.90));
        headerBrush.Freeze();
        dc.PushClip(new RectangleGeometry(box, 3, 3));
        dc.DrawRectangle(headerBrush, null, header);
        dc.Pop();

        if (string.IsNullOrEmpty(note.Text)) return;

        var textWidth = note.Width - TextNote.Padding * 2;
        var textHeight = note.Height - TextNote.HeaderHeight - TextNote.Padding;
        if (textWidth <= 1 || textHeight <= 1) return;

        var foreground = new SolidColorBrush(note.Foreground);
        foreground.Freeze();

        var formatted = new FormattedText(
            note.Text,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            new Typeface(new FontFamily(note.FontFamily + ", Microsoft YaHei, SimSun, Segoe UI"),
                FontStyles.Normal,
                note.Bold ? FontWeights.Bold : FontWeights.Normal,
                FontStretches.Normal),
            note.FontSize,
            foreground,
            1.0)
        {
            MaxTextWidth = textWidth,
            MaxTextHeight = textHeight,
            Trimming = TextTrimming.None
        };

        dc.PushClip(new RectangleGeometry(box, 3, 3));
        dc.DrawText(formatted, new Point(note.X + TextNote.Padding, note.Y + TextNote.HeaderHeight));
        dc.Pop();
    }

    private static Color Shade(Color color, double factor)
        => Color.FromArgb(
            color.A,
            (byte)Math.Clamp(color.R * factor, 0, 255),
            (byte)Math.Clamp(color.G * factor, 0, 255),
            (byte)Math.Clamp(color.B * factor, 0, 255));
}
