using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows.Ink;
using System.Windows.Media;
using InkAnnotator.Core.Documents;
using InkAnnotator.Core.Rendering;

namespace InkAnnotator.App.ViewModels;

/// <summary>
/// 一页 = 一张底图 + 一份墨迹 + 若干文字批注框 / 图章。
/// 三类批注全部保存在"页面逻辑坐标系"（1/96 英寸），与缩放级别、渲染分辨率完全解耦，
/// 因此缩放不会影响已有批注的位置和大小。
/// </summary>
public sealed class PageViewModel : ViewModelBase
{
    private readonly PdfRenderService _renderer;

    private ImageSource? _pageImage;
    private ImageSource? _thumbnail;
    private bool _isRendering;
    private bool _thumbnailRequested;
    private double _renderedScale = -1;

    public PageViewModel(PdfRenderService renderer, PdfPageInfo info)
    {
        _renderer = renderer;
        PageIndex = info.Index;
        PointWidth = info.PointWidth;
        PointHeight = info.PointHeight;

        Strokes = new StrokeCollection();
        Strokes.StrokesChanged += OnStrokesChangedForward;

        Notes.CollectionChanged += OnAnnotationCollectionChanged;
        Stamps.CollectionChanged += OnAnnotationCollectionChanged;
    }

    /// <summary>墨迹发生增删时抛出，供撤销栈记录。</summary>
    public event EventHandler<StrokeCollectionChangedEventArgs>? StrokesEdited;

    /// <summary>文字批注 / 图章发生任何变化（增删、移动、改字）时抛出。</summary>
    public event EventHandler? AnnotationsChanged;

    public int PageIndex { get; }
    public int PageNumber => PageIndex + 1;

    /// <summary>PDF 原始点尺寸（1/72 英寸）。</summary>
    public double PointWidth { get; }
    public double PointHeight { get; }

    /// <summary>WPF 逻辑尺寸（1/96 英寸），也就是 InkCanvas 的画布尺寸。</summary>
    public double LogicalWidth => PointWidth * 96.0 / 72.0;
    public double LogicalHeight => PointHeight * 96.0 / 72.0;

    /// <summary>本页顶部在整个文档流中的逻辑纵坐标（不含缩放）。</summary>
    public double LogicalTop { get; set; }

    public StrokeCollection Strokes { get; private set; }

    public ObservableCollection<TextNote> Notes { get; } = new();
    public ObservableCollection<StampNote> Stamps { get; } = new();

    public ImageSource? PageImage
    {
        get => _pageImage;
        private set => Set(ref _pageImage, value);
    }

    public ImageSource? Thumbnail
    {
        get => _thumbnail;
        private set => Set(ref _thumbnail, value);
    }

    public bool HasInk => Strokes.Count > 0;

    /// <summary>缩略图上"这页有批注"的判据。</summary>
    public bool HasAnnotations => Strokes.Count > 0 || Notes.Count > 0 || Stamps.Count > 0;

    /// <summary>缩略图徽标上显示的数量：笔画数 + 批注框数 + 图章数。</summary>
    public int AnnotationCount => Strokes.Count + Notes.Count + Stamps.Count;

    public void ReplaceStrokes(StrokeCollection strokes)
    {
        Strokes.StrokesChanged -= OnStrokesChangedForward;
        Strokes = strokes;
        Strokes.StrokesChanged += OnStrokesChangedForward;
        OnPropertyChanged(nameof(Strokes));
        RaiseInkStateChanged();
    }

    /// <summary>从工程包恢复文字批注与图章。</summary>
    public void LoadAnnotations(PageAnnotations? annotations)
    {
        DetachAll(Notes);
        DetachAll(Stamps);
        Notes.Clear();
        Stamps.Clear();

        if (annotations is not null)
        {
            foreach (var note in annotations.Notes) Notes.Add(note);
            foreach (var stamp in annotations.Stamps) Stamps.Add(stamp);
        }

        RaiseInkStateChanged();
    }

    /// <summary>取一份可以安全交给后台线程序列化的深拷贝。</summary>
    public PageAnnotations SnapshotAnnotations() => new()
    {
        Notes = Notes.Select(n => n.Clone()).ToList(),
        Stamps = Stamps.Select(s => s.Clone()).ToList()
    };

    private void OnStrokesChangedForward(object? sender, StrokeCollectionChangedEventArgs e)
        => StrokesEdited?.Invoke(this, e);

    private void OnAnnotationCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // 逐项挂 / 摘 PropertyChanged：移动、改字、调大小也要算"文档已修改"
        if (e.OldItems is not null)
            foreach (var item in e.OldItems)
                if (item is INotifyPropertyChanged pc) pc.PropertyChanged -= OnAnnotationItemChanged;

        // 先摘后挂：撤销把清掉的批注加回来时不会重复订阅
        if (e.NewItems is not null)
            foreach (var item in e.NewItems)
                if (item is INotifyPropertyChanged pc)
                {
                    pc.PropertyChanged -= OnAnnotationItemChanged;
                    pc.PropertyChanged += OnAnnotationItemChanged;
                }

        RaiseInkStateChanged();
        AnnotationsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnAnnotationItemChanged(object? sender, PropertyChangedEventArgs e)
        => AnnotationsChanged?.Invoke(this, EventArgs.Empty);

    private void DetachAll<T>(IEnumerable<T> items) where T : INotifyPropertyChanged
    {
        foreach (var item in items) item.PropertyChanged -= OnAnnotationItemChanged;
    }

    /// <summary>按需渲染底图。<paramref name="scale"/> 为 Docnet 缩放系数（1.0 = 72 DPI）。</summary>
    public async Task EnsurePageImageAsync(double scale, CancellationToken ct = default)
    {
        if (_isRendering) return;

        // 分辨率差距不大就不重画，避免滚动时反复重渲
        if (PageImage is not null && Math.Abs(_renderedScale - scale) / Math.Max(scale, 0.0001) < 0.2)
            return;

        _isRendering = true;
        try
        {
            var bitmap = await _renderer.RenderPageAsync(PageIndex, scale, ct).ConfigureAwait(true);
            PageImage = bitmap;
            _renderedScale = scale;
        }
        catch (OperationCanceledException) { /* 正常 */ }
        catch (Exception)
        {
            // 单页渲染失败不应该炸整个应用，留空白页
        }
        finally
        {
            _isRendering = false;
        }
    }

    public void ReleasePageImage()
    {
        if (PageImage is null) return;
        PageImage = null;
        _renderedScale = -1;
    }

    public async Task EnsureThumbnailAsync(CancellationToken ct = default)
    {
        if (Thumbnail is not null || _thumbnailRequested) return;
        _thumbnailRequested = true;
        try
        {
            // 缩略图宽度约 140 px
            var scale = Math.Clamp(140.0 / Math.Max(PointWidth, 1.0), 0.05, 0.6);
            Thumbnail = await _renderer.RenderPageAsync(PageIndex, scale, ct).ConfigureAwait(true);
        }
        catch
        {
            _thumbnailRequested = false;
        }
    }

    /// <summary>批注数量可能变了，刷新缩略图徽标相关的绑定。</summary>
    public void RaiseInkStateChanged()
    {
        OnPropertyChanged(nameof(HasInk));
        OnPropertyChanged(nameof(HasAnnotations));
        OnPropertyChanged(nameof(AnnotationCount));
    }
}
