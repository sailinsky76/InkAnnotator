using System.Windows.Media;
using System.Windows.Media.Imaging;
using Docnet.Core;
using Docnet.Core.Converters;
using Docnet.Core.Models;
using Docnet.Core.Readers;

namespace InkAnnotator.Core.Rendering;

public sealed record PdfPageInfo(int Index, double PointWidth, double PointHeight);

/// <summary>
/// 基于 pdfium（Docnet.Core）的页面光栅化服务。
/// pdfium 非线程安全，所有调用用信号量串行化；同时缓存"当前缩放级别"的 DocReader 以免重复解析。
/// </summary>
public sealed class PdfRenderService : IDisposable
{
    /// <summary>
    /// 量页面尺寸时用的缩放系数。
    ///
    /// Docnet 的 <c>GetPageWidth/Height</c> 返回 int，实现是
    /// <c>(int)(FPDF_GetPageWidth(page) * scaling)</c> —— 截断，不是四舍五入。
    /// 所以 scale = 1.0 时 A4 的 595.276 × 841.890 pt 会被报成 595 × 841，
    /// InkCanvas 的逻辑尺寸随之比真实页面小 0.3‰。批注坐标以页面左上角为原点，
    /// 误差在页面下缘累积到将近 1pt（约 0.3mm）—— 和 PdfInkExporter 里刚补好的
    /// 页面框原点偏移是同一条坐标链上的问题，只是量级小。
    ///
    /// 放大 100 倍再除回来，截断误差压到 0.01pt 以内。代价为零：
    /// Docnet 的 PageReader 构造函数只做 FPDF_LoadPage，位图是 GetImage 时才分配的，
    /// 这里只读尺寸，缩放系数多大都不占内存。
    /// （渲染路径不受影响，仍按各自需要的 scale 走 <see cref="RenderPageAsync"/>。）
    /// </summary>
    private const double MeasureScale = 100.0;

    private readonly byte[] _pdfBytes;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private IDocReader? _cachedReader;
    private double _cachedScale = -1;
    private bool _disposed;

    public string PdfPath { get; }
    public IReadOnlyList<PdfPageInfo> Pages { get; }
    public int PageCount => Pages.Count;

    public PdfRenderService(string pdfPath)
    {
        PdfPath = pdfPath;
        _pdfBytes = File.ReadAllBytes(pdfPath);

        var pages = new List<PdfPageInfo>();
        using (var reader = DocLib.Instance.GetDocReader(_pdfBytes, new PageDimensions(MeasureScale)))
        {
            var count = reader.GetPageCount();
            for (var i = 0; i < count; i++)
            {
                using var page = reader.GetPageReader(i);
                pages.Add(new PdfPageInfo(i,
                    page.GetPageWidth() / MeasureScale,
                    page.GetPageHeight() / MeasureScale));
            }
        }

        if (pages.Count == 0)
            throw new InvalidOperationException("PDF 中没有任何页面。");

        Pages = pages;
    }

    /// <summary>
    /// 渲染指定页。<paramref name="scale"/> = 1.0 对应 72 DPI。
    /// 返回已 Freeze 的 BitmapSource，可跨线程使用。
    /// </summary>
    public async Task<BitmapSource> RenderPageAsync(int pageIndex, double scale, CancellationToken ct = default)
    {
        if (pageIndex < 0 || pageIndex >= Pages.Count)
            throw new ArgumentOutOfRangeException(nameof(pageIndex));

        scale = Math.Clamp(scale, 0.05, 8.0);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            return await Task.Run(() => RenderCore(pageIndex, scale), ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 同步渲染。DocumentPaginator.GetPage 是同步接口，没法 await，
    /// 所以打印路径单独走这里；其余场景一律用异步版本，别在 UI 线程调用它。
    /// </summary>
    public BitmapSource RenderPage(int pageIndex, double scale)
    {
        if (pageIndex < 0 || pageIndex >= Pages.Count)
            throw new ArgumentOutOfRangeException(nameof(pageIndex));

        scale = Math.Clamp(scale, 0.05, 8.0);

        _gate.Wait();
        try { return RenderCore(pageIndex, scale); }
        finally { _gate.Release(); }
    }

    private BitmapSource RenderCore(int pageIndex, double scale)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // 缩放级别变了就重建 DocReader
        if (_cachedReader is null || Math.Abs(_cachedScale - scale) > 1e-6)
        {
            _cachedReader?.Dispose();
            _cachedReader = DocLib.Instance.GetDocReader(_pdfBytes, new PageDimensions(scale));
            _cachedScale = scale;
        }

        using var pageReader = _cachedReader.GetPageReader(pageIndex);
        var width = pageReader.GetPageWidth();
        var height = pageReader.GetPageHeight();

        // pdfium 输出的透明背景压到白底上
        var raw = pageReader.GetImage(new NaiveTransparencyRemover(255, 255, 255));

        var bmp = BitmapSource.Create(
            width, height,
            96, 96,
            PixelFormats.Bgra32,
            null,
            raw,
            width * 4);
        bmp.Freeze();
        return bmp;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cachedReader?.Dispose(); } catch { /* ignore */ }
        _cachedReader = null;
        _gate.Dispose();
    }
}
