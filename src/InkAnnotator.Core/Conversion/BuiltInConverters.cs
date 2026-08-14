using System.Text;
using System.Windows.Media.Imaging;
using InkAnnotator.Core.Fonts;
using PdfSharp.Drawing;
using PdfSharp.Pdf;

namespace InkAnnotator.Core.Conversion;

/// <summary>已经是 PDF：直接复制到工作目录。</summary>
public sealed class PdfPassthroughConverter : IDocumentConverter
{
    public string Name => "PDF 直通";
    public int Priority => 0;
    public bool IsAvailable => true;
    public IReadOnlyCollection<string> SupportedExtensions { get; } = new[] { ".pdf" };

    public Task<string> ConvertAsync(string inputPath, string outputDirectory, IProgress<string>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(outputDirectory);
        var target = Path.Combine(outputDirectory, "document.pdf");
        File.Copy(inputPath, target, overwrite: true);
        return Task.FromResult(target);
    }
}

/// <summary>位图 → PDF：每张图一页，按 A4 等比适配。</summary>
public sealed class ImageToPdfConverter : IDocumentConverter
{
    public string Name => "图片";
    public int Priority => 0;
    public bool IsAvailable => true;

    public IReadOnlyCollection<string> SupportedExtensions { get; } = new[]
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff", ".webp"
    };

    public Task<string> ConvertAsync(string inputPath, string outputDirectory, IProgress<string>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(outputDirectory);
        var output = Path.Combine(outputDirectory, Path.GetFileNameWithoutExtension(inputPath) + ".pdf");

        return Task.Run(() =>
        {
            progress?.Report("正在把图片封装成 PDF ...");

            // 统一用 WPF 解码，再转成 PdfSharp 能直接吃的 PNG
            var frames = DecodeFrames(inputPath);
            var doc = new PdfDocument();
            var tempFiles = new List<string>();

            try
            {
                foreach (var frame in frames)
                {
                    ct.ThrowIfCancellationRequested();

                    var tmp = Path.Combine(outputDirectory, $"__img_{Guid.NewGuid():N}.png");
                    tempFiles.Add(tmp);
                    using (var fs = File.Create(tmp))
                    {
                        var encoder = new PngBitmapEncoder();
                        encoder.Frames.Add(BitmapFrame.Create(frame));
                        encoder.Save(fs);
                    }

                    using var image = XImage.FromFile(tmp);

                    // 以 96 DPI 折算成点，超过 A4 时等比缩小
                    double wPt = image.PixelWidth * 72.0 / 96.0;
                    double hPt = image.PixelHeight * 72.0 / 96.0;
                    const double maxW = 595.0, maxH = 842.0;
                    double scale = Math.Min(1.0, Math.Min(maxW / wPt, maxH / hPt));
                    wPt *= scale; hPt *= scale;

                    var page = doc.AddPage();
                    page.Width = XUnit.FromPoint(wPt);
                    page.Height = XUnit.FromPoint(hPt);

                    using var gfx = XGraphics.FromPdfPage(page);
                    gfx.DrawImage(image, 0, 0, wPt, hPt);
                }

                if (doc.PageCount == 0)
                    throw new DocumentConversionException("图片解码失败，未生成任何页面。");

                doc.Save(output);
            }
            finally
            {
                doc.Dispose();
                foreach (var f in tempFiles)
                {
                    try { File.Delete(f); } catch { /* ignore */ }
                }
            }

            return output;
        }, ct);
    }

    private static List<BitmapSource> DecodeFrames(string path)
    {
        using var stream = File.OpenRead(path);
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var list = new List<BitmapSource>();
        foreach (BitmapFrame f in decoder.Frames)
        {
            if (f.CanFreeze && !f.IsFrozen) f.Freeze();
            list.Add(f);
        }
        return list;
    }
}

/// <summary>纯文本 / Markdown / 代码 → PDF（等宽排版，自动换行，支持中文）。</summary>
public sealed class PlainTextToPdfConverter : IDocumentConverter
{
    public string Name => "纯文本";
    public int Priority => 0;
    public bool IsAvailable => true;

    public IReadOnlyCollection<string> SupportedExtensions { get; } = new[]
    {
        ".txt", ".md", ".markdown", ".log", ".json", ".cs", ".py", ".c", ".cpp", ".h", ".js", ".ts", ".ini", ".yaml", ".yml"
    };

    public Task<string> ConvertAsync(string inputPath, string outputDirectory, IProgress<string>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(outputDirectory);
        var output = Path.Combine(outputDirectory, Path.GetFileNameWithoutExtension(inputPath) + ".pdf");

        return Task.Run(() =>
        {
            progress?.Report("正在排版文本 ...");
            WindowsFontResolver.EnsureInstalled();

            var text = ReadAllTextDetectEncoding(inputPath);
            var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

            const double pageW = 595.0, pageH = 842.0;
            const double margin = 48.0;
            const double fontSize = 10.5;
            double lineHeight = fontSize * 1.55;
            double usableWidth = pageW - margin * 2;

            using var doc = new PdfDocument();
            var font = new XFont(WindowsFontResolver.DefaultFace, fontSize, XFontStyleEx.Regular);

            PdfPage? page = null;
            XGraphics? gfx = null;
            double y = 0;

            void NewPage()
            {
                gfx?.Dispose();
                page = doc.AddPage();
                page.Width = XUnit.FromPoint(pageW);
                page.Height = XUnit.FromPoint(pageH);
                gfx = XGraphics.FromPdfPage(page);
                y = margin;
            }

            NewPage();

            try
            {
                foreach (var rawLine in lines)
                {
                    ct.ThrowIfCancellationRequested();
                    var line = rawLine.Replace("\t", "    ");
                    foreach (var segment in WrapLine(gfx!, font, line, usableWidth))
                    {
                        if (y + lineHeight > pageH - margin) NewPage();
                        gfx!.DrawString(segment, font, XBrushes.Black, new XPoint(margin, y + fontSize));
                        y += lineHeight;
                    }
                }
            }
            finally
            {
                gfx?.Dispose();
            }

            doc.Save(output);
            return output;
        }, ct);
    }

    private static IEnumerable<string> WrapLine(XGraphics gfx, XFont font, string line, double maxWidth)
    {
        if (line.Length == 0) { yield return string.Empty; yield break; }

        var sb = new StringBuilder();
        foreach (var ch in line)
        {
            sb.Append(ch);
            if (gfx.MeasureString(sb.ToString(), font).Width > maxWidth && sb.Length > 1)
            {
                sb.Length -= 1;
                yield return sb.ToString();
                sb.Clear();
                sb.Append(ch);
            }
        }
        if (sb.Length > 0) yield return sb.ToString();
    }

    private static string ReadAllTextDetectEncoding(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);

        // 先按严格 UTF-8 试，失败则回落到系统 ANSI（中文环境即 GBK）
        try
        {
            var strict = new UTF8Encoding(false, throwOnInvalidBytes: true);
            return strict.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            try { return Encoding.GetEncoding(936).GetString(bytes); }
            catch { return Encoding.Default.GetString(bytes); }
        }
    }
}
