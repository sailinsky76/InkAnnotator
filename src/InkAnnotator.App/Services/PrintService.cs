using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using InkAnnotator.App.ViewModels;
using InkAnnotator.Core.Rendering;

namespace InkAnnotator.App.Services;

/// <summary>
/// 打印分页器。
///
/// 没有复用屏幕上那棵可视树：屏幕上的页面是按当前缩放光栅化的，
/// 直接送打印会糊成一团。这里每页重新按打印分辨率请求一次 pdfium 位图，
/// 墨迹 / 图章 / 文字批注则全部矢量绘制，打印机有多少 DPI 就吃多少 DPI。
///
/// GetPage 是同步接口，所以底图渲染走 <see cref="PdfRenderService.RenderPage"/> 同步版，
/// 整个打印过程都占着 UI 线程 —— 这是 WPF 打印栈的固有行为，改不了。
/// 能做的是把进度报出来并允许中途取消：<see cref="PageRendered"/> 每渲染完一页回调一次，
/// <see cref="CancellationToken"/> 一旦触发就快速排空剩余页面（见 GetPage 开头）。
/// </summary>
public sealed class AnnotatedDocumentPaginator : DocumentPaginator
{
    private readonly IReadOnlyList<PageViewModel> _pages;
    private readonly PdfRenderService _renderer;
    private readonly bool _includeAnnotations;
    private readonly double _margin;
    private Size _pageSize;

    /// <summary>页面朝向和纸张朝向相反时自动转 90°，避免横向 PPT 打出来只占半张纸。</summary>
    public bool AutoRotate { get; set; } = true;

    /// <summary>底图目标分辨率（DPI）。再高收益有限，内存却是平方级上涨。</summary>
    public double TargetDpi { get; set; } = 190;

    /// <summary>
    /// 每渲染完一页回调一次，参数为 (第几页, 总页数)。
    /// 在 UI 线程上同步触发，实现方需要自己排消息队列才能真的画出来。
    /// </summary>
    public Action<int, int>? PageRendered { get; init; }

    /// <summary>触发后剩余页面直接产出空白页，让打印任务尽快收尾。</summary>
    public CancellationToken CancellationToken { get; init; }

    /// <summary>实际渲染出内容的页数（不含取消后排空的空白页）。</summary>
    public int RenderedCount { get; private set; }

    public AnnotatedDocumentPaginator(
        PdfRenderService renderer,
        IReadOnlyList<PageViewModel> pages,
        Size pageSize,
        double margin,
        bool includeAnnotations)
    {
        _renderer = renderer;
        _pages = pages;
        _pageSize = pageSize;
        _margin = margin;
        _includeAnnotations = includeAnnotations;
    }

    public override int PageCount => _pages.Count;
    public override bool IsPageCountValid => true;
    public override IDocumentPaginatorSource Source => null!;

    public override Size PageSize
    {
        get => _pageSize;
        set => _pageSize = value;
    }

    public override DocumentPage GetPage(int pageNumber)
    {
        if (pageNumber < 0 || pageNumber >= _pages.Count) return DocumentPage.Missing;

        // 取消之后不能直接抛异常：那会让 XpsDocumentWriter 在半个页面上断掉，
        // 有些打印驱动会留下卡住的作业。改成快速吐空白页把任务排空。
        if (CancellationToken.IsCancellationRequested) return BlankPage();

        var page = _pages[pageNumber];
        var logical = new Size(page.LogicalWidth, page.LogicalHeight);
        if (logical.Width <= 0 || logical.Height <= 0) return DocumentPage.Missing;

        var availW = Math.Max(1, _pageSize.Width - _margin * 2);
        var availH = Math.Max(1, _pageSize.Height - _margin * 2);

        var rotate = AutoRotate
                     && (logical.Width > logical.Height) != (availW > availH)
                     && Math.Abs(logical.Width - logical.Height) > 1;

        var boxW = rotate ? availH : availW;
        var boxH = rotate ? availW : availH;

        var scale = Math.Min(boxW / logical.Width, boxH / logical.Height);
        var drawW = logical.Width * scale;
        var drawH = logical.Height * scale;

        BitmapSource? image = null;
        try
        {
            // Docnet 的 scale = 1.0 对应 72 DPI；scale 又叠加了"逻辑单位→纸面"的缩放
            var renderScale = Math.Clamp(scale * TargetDpi / 72.0, 0.4, 2.8);
            image = _renderer.RenderPage(page.PageIndex, renderScale);
        }
        catch
        {
            // 单页底图渲染失败也要把批注打出来，总比整个任务失败强
        }

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var strokes = _includeAnnotations ? page.Strokes : null;
            var notes = _includeAnnotations ? page.Notes : null;
            var stamps = _includeAnnotations ? page.Stamps : null;

            if (rotate)
            {
                var cx = _margin + availW / 2;
                var cy = _margin + availH / 2;

                dc.PushTransform(new TranslateTransform(cx, cy));
                dc.PushTransform(new RotateTransform(90));
                dc.PushTransform(new TranslateTransform(-drawW / 2, -drawH / 2));
                PageComposer.Draw(dc, image, logical, new Rect(0, 0, drawW, drawH), strokes, notes, stamps);
                dc.Pop();
                dc.Pop();
                dc.Pop();
            }
            else
            {
                var target = new Rect(
                    _margin + (availW - drawW) / 2,
                    _margin + (availH - drawH) / 2,
                    drawW, drawH);
                PageComposer.Draw(dc, image, logical, target, strokes, notes, stamps);
            }
        }

        RenderedCount++;
        PageRendered?.Invoke(pageNumber + 1, _pages.Count);

        return new DocumentPage(visual, _pageSize, new Rect(_pageSize), new Rect(_pageSize));
    }

    private DocumentPage BlankPage()
        => new(new DrawingVisual(), _pageSize, new Rect(_pageSize), new Rect(_pageSize));
}

/// <summary>一次打印的结果。</summary>
public readonly record struct PrintResult(int Submitted, int Rendered, bool Cancelled)
{
    /// <summary>用户在打印对话框里就取消了，什么都没发生。</summary>
    public static readonly PrintResult None = new(0, 0, false);

    public bool Started => Submitted > 0;
}

public static class PrintService
{
    /// <summary>页面四周留白（逻辑单位，1/96 英寸）。约 5 mm，够躲开大多数打印机的不可打印区。</summary>
    public const double Margin = 18;

    /// <summary>
    /// 弹出系统打印对话框并打印，期间显示进度窗口并允许取消。
    /// </summary>
    /// <param name="owner">进度窗口的宿主；打印期间会被禁用，避免命令重入。</param>
    public static PrintResult Print(
        PdfRenderService renderer,
        IReadOnlyList<PageViewModel> allPages,
        int currentPageNumber,
        string documentTitle,
        bool includeAnnotations,
        Window? owner = null)
    {
        if (allPages.Count == 0) return PrintResult.None;

        var dlg = new PrintDialog
        {
            UserPageRangeEnabled = true,
            CurrentPageEnabled = true,
            MinPage = 1,
            MaxPage = (uint)allPages.Count,
            PageRangeSelection = PageRangeSelection.AllPages
        };

        if (dlg.ShowDialog() != true) return PrintResult.None;

        var subset = SelectPages(dlg, allPages, currentPageNumber);
        if (subset.Count == 0) return PrintResult.None;

        var pageSize = new Size(dlg.PrintableAreaWidth, dlg.PrintableAreaHeight);
        if (pageSize.Width <= 1 || pageSize.Height <= 1)
            pageSize = new Size(793.7, 1122.5);   // 兜底：A4 @96dpi

        var progress = new PrintProgressWindow(subset.Count, includeAnnotations);
        if (owner is not null && owner.IsLoaded) progress.Owner = owner;
        // 没有宿主时 CenterOwner 会退化成 Manual，窗口贴到屏幕左上角。
        else progress.WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var paginator = new AnnotatedDocumentPaginator(renderer, subset, pageSize, Margin, includeAnnotations)
        {
            PageRendered = progress.Report,
            CancellationToken = progress.Token
        };

        // 打印全程占着 UI 线程，进度窗口靠 Report 里的手动排队才能刷新；
        // 排队期间主窗口必须禁用，否则用户能点到别的命令上去。
        var ownerWasEnabled = owner?.IsEnabled ?? true;
        var cancelled = false;
        try
        {
            if (owner is not null) owner.IsEnabled = false;
            progress.ShowAndPaint();

            dlg.PrintDocument(paginator, documentTitle);
            cancelled = progress.IsCancelRequested;
        }
        finally
        {
            if (owner is not null) owner.IsEnabled = ownerWasEnabled;
            progress.AllowCloseAndClose();
        }

        return new PrintResult(subset.Count, paginator.RenderedCount, cancelled);
    }

    private static IReadOnlyList<PageViewModel> SelectPages(
        PrintDialog dlg, IReadOnlyList<PageViewModel> allPages, int currentPageNumber)
    {
        switch (dlg.PageRangeSelection)
        {
            case PageRangeSelection.CurrentPage:
                var index = Math.Clamp(currentPageNumber - 1, 0, allPages.Count - 1);
                return new[] { allPages[index] };

            case PageRangeSelection.UserPages:
                var from = Math.Min(dlg.PageRange.PageFrom, dlg.PageRange.PageTo);
                var to = Math.Max(dlg.PageRange.PageFrom, dlg.PageRange.PageTo);
                return allPages.Where(p => p.PageNumber >= from && p.PageNumber <= to).ToList();

            default:
                return allPages;
        }
    }
}
