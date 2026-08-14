using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using InkAnnotator.App.Services;
using InkAnnotator.Core.Conversion;
using InkAnnotator.Core.Documents;
using InkAnnotator.Core.Export;
using InkAnnotator.Core.Rendering;
using Microsoft.Win32;

namespace InkAnnotator.App.ViewModels;

public enum InkTool
{
    Pen,
    Highlighter,
    Text,
    Stamp,
    EraseByStroke,
    EraseByPoint,
    Select,
    Pan
}

public sealed class MainViewModel : ViewModelBase, IDisposable
{
    private readonly DocumentConversionService _conversion = new();
    private readonly UndoRedoManager _undo = new();
    private readonly AutoSaveService _autoSave = new(TimeSpan.FromSeconds(60));
    private readonly string _workRoot;
    private readonly ListCollectionView _pagesView;

    private PdfRenderService? _renderer;
    private string? _workingPdfPath;
    private string? _sessionDirectory;
    private CancellationTokenSource? _busyCts;

    private string _documentTitle = "未打开文档";
    private string _statusText = "就绪";
    private bool _isBusy;
    private double _zoom = 1.0;
    private int _currentPageNumber = 1;
    private bool _isDirty;
    private string? _packagePath;
    private string _sourceFileName = string.Empty;
    private InkTool _currentTool = InkTool.Pen;
    private Color _penColor = Colors.Red;
    private double _penWidth = 2.4;
    private double _highlighterWidth = 16;
    private Color _highlighterColor = Colors.Yellow;
    private bool _ignoreTouchInput = true;
    private PageViewModel? _selectedPage;

    // 文字批注框默认样式
    private double _noteFontSize = 14;
    private Color _noteForeground = Colors.Black;
    private Color _noteBackground = Color.FromArgb(0xF0, 0xFF, 0xF7, 0xC8);
    private bool _noteBold;

    // 图章
    private StampKind _stampKind = StampKind.Check;
    private double _stampSize = 42;
    private Color _stampColor = StampLibrary.DefaultColorOf(StampKind.Check);
    private bool _stampFollowsPreset = true;

    // 缩略图筛选 / 打印
    private bool _showOnlyAnnotatedPages;
    private bool _printAnnotations = true;

    public MainViewModel()
    {
        _workRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "InkAnnotator", "work");
        Directory.CreateDirectory(_workRoot);
        CleanupStaleSessions();
        AutoSaveService.PurgeExpired();

        // 缩略图栏用独立视图，这样"只看有批注的页"不会连带把正文视图也筛掉
        _pagesView = new ListCollectionView(Pages) { Filter = PageFilter };

        _autoSave.Saved += (_, time) => StatusText = $"已自动保存 {time:HH:mm:ss}";
        _autoSave.Failed += (_, msg) => StatusText = $"自动保存失败：{msg}";
        _autoSave.Start(CreateAutoSaveSnapshot);

        DrawingAttributes = new DrawingAttributes
        {
            Color = _penColor,
            Width = _penWidth,
            Height = _penWidth,
            FitToCurve = true,
            IgnorePressure = false,
            StylusTip = StylusTip.Ellipse
        };

        _undo.StateChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(CanUndo));
            OnPropertyChanged(nameof(CanRedo));
            CommandManager.InvalidateRequerySuggested();
        };

        OpenCommand = new AsyncRelayCommand(OpenAsync, () => !IsBusy);
        SaveCommand = new AsyncRelayCommand(() => SaveAsync(false), () => HasDocument && !IsBusy);
        SaveAsCommand = new AsyncRelayCommand(() => SaveAsync(true), () => HasDocument && !IsBusy);
        ExportPdfCommand = new AsyncRelayCommand(ExportPdfAsync, () => HasDocument && !IsBusy);
        PrintCommand = new RelayCommand(PrintDocument, () => HasDocument && !IsBusy);
        UndoCommand = new RelayCommand(() => ApplyHistory(true), () => CanUndo);
        RedoCommand = new RelayCommand(() => ApplyHistory(false), () => CanRedo);
        ClearPageCommand = new RelayCommand(ClearCurrentPage, () => HasDocument);
        ZoomInCommand = new RelayCommand(() => SetZoom(Zoom * 1.25));
        ZoomOutCommand = new RelayCommand(() => SetZoom(Zoom / 1.25));
        ZoomResetCommand = new RelayCommand(() => SetZoom(1.0));
        FitWidthCommand = new RelayCommand(() => FitWidthRequested?.Invoke(this, EventArgs.Empty));
        PrevPageCommand = new RelayCommand(() => GoToPage(CurrentPageNumber - 1), () => CurrentPageNumber > 1);
        NextPageCommand = new RelayCommand(() => GoToPage(CurrentPageNumber + 1), () => CurrentPageNumber < PageCount);
        PrevAnnotatedPageCommand = new RelayCommand(() => GoToAnnotatedPage(-1), () => HasAnyAnnotation);
        NextAnnotatedPageCommand = new RelayCommand(() => GoToAnnotatedPage(1), () => HasAnyAnnotation);
    }

    #region 事件（由 View 处理）

    /// <summary>请求把视图滚动到指定页（0 基）。</summary>
    public event EventHandler<int>? ScrollToPageRequested;
    public event EventHandler? FitWidthRequested;
    public event EventHandler? DocumentChanged;
    public event EventHandler? ZoomChanged;

    #endregion

    #region 属性

    public ObservableCollection<PageViewModel> Pages { get; } = new();

    /// <summary>缩略图栏绑定的视图（可按"是否有批注"筛选）。</summary>
    public ICollectionView PagesView => _pagesView;

    public DrawingAttributes DrawingAttributes { get; }

    public bool HasDocument => _renderer is not null;
    public int PageCount => Pages.Count;
    public bool HasAnyAnnotation => Pages.Any(p => p.HasAnnotations);

    public string DocumentTitle { get => _documentTitle; private set => Set(ref _documentTitle, value); }
    public string StatusText { get => _statusText; set => Set(ref _statusText, value); }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (Set(ref _isBusy, value)) CommandManager.InvalidateRequerySuggested();
        }
    }

    public bool IsDirty
    {
        get => _isDirty;
        private set
        {
            if (Set(ref _isDirty, value)) OnPropertyChanged(nameof(WindowTitle));
        }
    }

    public string WindowTitle => $"{(IsDirty ? "* " : "")}{DocumentTitle} - 手写批注";

    /// <summary>
    /// 显示比例。setter 自带钳制，状态栏的滑块可以直接双向绑定过来。
    /// </summary>
    public double Zoom
    {
        get => _zoom;
        set
        {
            var clamped = Math.Clamp(value, 0.15, 8.0);
            if (Set(ref _zoom, clamped))
            {
                OnPropertyChanged(nameof(ZoomText));
                ZoomChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public string ZoomText => $"{Zoom * 100:0}%";

    public int CurrentPageNumber
    {
        get => _currentPageNumber;
        set
        {
            if (Set(ref _currentPageNumber, value))
            {
                OnPropertyChanged(nameof(PageIndicator));
                CommandManager.InvalidateRequerySuggested();
                if (value >= 1 && value <= Pages.Count)
                    SelectedPage = Pages[value - 1];
            }
        }
    }

    public string PageIndicator => PageCount == 0 ? "-/-" : $"{CurrentPageNumber}/{PageCount}";

    /// <summary>缩略图列表的选中项。</summary>
    public PageViewModel? SelectedPage
    {
        get => _selectedPage;
        set
        {
            if (Set(ref _selectedPage, value) && value is not null && value.PageNumber != CurrentPageNumber)
                GoToPage(value.PageNumber);
        }
    }

    public InkTool CurrentTool
    {
        get => _currentTool;
        set
        {
            if (Set(ref _currentTool, value))
            {
                ApplyToolSettings();
                OnPropertyChanged(nameof(EditingMode));
                OnPropertyChanged(nameof(IsAnnotationLayerActive));
                OnPropertyChanged(nameof(AnnotationHitBrush));
            }
        }
    }

    public InkCanvasEditingMode EditingMode => CurrentTool switch
    {
        InkTool.Pen => InkCanvasEditingMode.Ink,
        InkTool.Highlighter => InkCanvasEditingMode.Ink,
        InkTool.EraseByStroke => InkCanvasEditingMode.EraseByStroke,
        InkTool.EraseByPoint => InkCanvasEditingMode.EraseByPoint,
        InkTool.Select => InkCanvasEditingMode.Select,
        _ => InkCanvasEditingMode.None
    };

    /// <summary>批注层是否接收鼠标 —— 手写工具下必须关掉，否则批注框会挡住落笔。</summary>
    public bool IsAnnotationLayerActive => CurrentTool is InkTool.Text or InkTool.Stamp or InkTool.Select;

    /// <summary>
    /// 文字 / 图章工具下给批注层铺一层透明背景，空白处点击才能接住用于放置新批注；
    /// 选择工具下为 null，点空白处直接穿透给 InkCanvas 做套索选择。
    /// </summary>
    public Brush? AnnotationHitBrush =>
        CurrentTool is InkTool.Text or InkTool.Stamp ? Brushes.Transparent : null;

    public Color PenColor
    {
        get => _penColor;
        set { if (Set(ref _penColor, value)) ApplyToolSettings(); }
    }

    public double PenWidth
    {
        get => _penWidth;
        set { if (Set(ref _penWidth, value)) ApplyToolSettings(); }
    }

    public Color HighlighterColor
    {
        get => _highlighterColor;
        set { if (Set(ref _highlighterColor, value)) ApplyToolSettings(); }
    }

    public double HighlighterWidth
    {
        get => _highlighterWidth;
        set { if (Set(ref _highlighterWidth, value)) ApplyToolSettings(); }
    }

    public bool IgnoreTouchInput
    {
        get => _ignoreTouchInput;
        set => Set(ref _ignoreTouchInput, value);
    }

    // ---- 文字批注框默认样式 ----

    public double NoteFontSize { get => _noteFontSize; set => Set(ref _noteFontSize, Math.Clamp(value, 8, 48)); }
    public Color NoteForeground { get => _noteForeground; set => Set(ref _noteForeground, value); }
    public Color NoteBackground { get => _noteBackground; set => Set(ref _noteBackground, value); }
    public bool NoteBold { get => _noteBold; set => Set(ref _noteBold, value); }

    public double NoteDefaultWidth { get; set; } = 240;
    public double NoteDefaultHeight { get; set; } = 96;

    public IReadOnlyList<Color> NoteBackgroundPalette { get; } = new[]
    {
        Color.FromArgb(0xF0, 0xFF, 0xF7, 0xC8),   // 便签黄
        Color.FromArgb(0xF0, 0xFF, 0xDF, 0xDF),   // 淡红
        Color.FromArgb(0xF0, 0xDE, 0xEE, 0xFF),   // 淡蓝
        Color.FromArgb(0xF0, 0xDD, 0xF5, 0xDD),   // 淡绿
        Color.FromArgb(0xF5, 0xFF, 0xFF, 0xFF)    // 白
    };

    // ---- 图章 ----

    public IReadOnlyList<StampLibrary.StampInfo> StampChoices => StampLibrary.All;

    /// <summary>必须覆盖 StampLibrary 里所有预设色，否则 ComboBox 选不中会把 null 写回来。</summary>
    public IReadOnlyList<Color> StampPalette { get; } = new[]
    {
        Color.FromRgb(0xD3, 0x2F, 0x2F),   // 红
        Color.FromRgb(0x2E, 0x7D, 0x32),   // 绿
        Color.FromRgb(0xE6, 0x7E, 0x22),   // 橙
        Color.FromRgb(0x19, 0x76, 0xD2),   // 蓝
        Color.FromRgb(0x6A, 0x1B, 0x9A),   // 紫
        Colors.Black
    };

    public StampKind SelectedStampKind
    {
        get => _stampKind;
        set
        {
            if (!Set(ref _stampKind, value)) return;
            // 换图章时跟随预设色，除非用户自己改过颜色
            if (_stampFollowsPreset) StampColorInternal = StampLibrary.DefaultColorOf(value);
        }
    }

    public double StampSize { get => _stampSize; set => Set(ref _stampSize, Math.Clamp(value, 12, 200)); }

    public Color StampColor
    {
        get => _stampColor;
        set
        {
            _stampFollowsPreset = false;   // 用户显式选过色，以后换图章就不再覆盖
            Set(ref _stampColor, value);
        }
    }

    private Color StampColorInternal
    {
        set => Set(ref _stampColor, value, nameof(StampColor));
    }

    // ---- 缩略图筛选 / 打印 ----

    /// <summary>只在缩略图栏显示带批注的页 —— 几百页文档里找自己写过的地方全靠它。</summary>
    public bool ShowOnlyAnnotatedPages
    {
        get => _showOnlyAnnotatedPages;
        set
        {
            if (!Set(ref _showOnlyAnnotatedPages, value)) return;
            RefreshPagesView();
        }
    }

    public bool PrintAnnotations { get => _printAnnotations; set => Set(ref _printAnnotations, value); }

    public bool CanUndo => _undo.CanUndo;
    public bool CanRedo => _undo.CanRedo;

    public IReadOnlyList<Color> Palette { get; } = new[]
    {
        Colors.Red, Colors.Black, Colors.RoyalBlue, Colors.SeaGreen,
        Colors.DarkOrange, Colors.MediumPurple, Colors.DeepPink, Colors.SaddleBrown
    };

    public IReadOnlyList<Color> HighlighterPalette { get; } = new[]
    {
        Colors.Yellow, Colors.Lime, Colors.Cyan, Colors.Magenta, Colors.Orange
    };

    #endregion

    #region 命令

    public ICommand OpenCommand { get; }
    public ICommand SaveCommand { get; }
    public ICommand SaveAsCommand { get; }
    public ICommand ExportPdfCommand { get; }
    public ICommand PrintCommand { get; }
    public ICommand UndoCommand { get; }
    public ICommand RedoCommand { get; }
    public ICommand ClearPageCommand { get; }
    public ICommand ZoomInCommand { get; }
    public ICommand ZoomOutCommand { get; }
    public ICommand ZoomResetCommand { get; }
    public ICommand FitWidthCommand { get; }
    public ICommand PrevPageCommand { get; }
    public ICommand NextPageCommand { get; }
    public ICommand PrevAnnotatedPageCommand { get; }
    public ICommand NextAnnotatedPageCommand { get; }

    #endregion

    #region 工具设置

    private void ApplyToolSettings()
    {
        if (CurrentTool == InkTool.Highlighter)
        {
            DrawingAttributes.IsHighlighter = true;
            DrawingAttributes.StylusTip = StylusTip.Rectangle;
            DrawingAttributes.IgnorePressure = true;
            DrawingAttributes.FitToCurve = false;
            DrawingAttributes.Color = HighlighterColor;
            DrawingAttributes.Width = HighlighterWidth;
            DrawingAttributes.Height = HighlighterWidth * 0.6;
        }
        else
        {
            DrawingAttributes.IsHighlighter = false;
            DrawingAttributes.StylusTip = StylusTip.Ellipse;
            DrawingAttributes.IgnorePressure = false;
            DrawingAttributes.FitToCurve = true;
            DrawingAttributes.Color = PenColor;
            DrawingAttributes.Width = PenWidth;
            DrawingAttributes.Height = PenWidth;
        }
    }

    #endregion

    #region 文字批注框 / 图章

    public TextNote AddNote(PageViewModel page, Point at)
    {
        var note = new TextNote
        {
            Width = NoteDefaultWidth,
            Height = NoteDefaultHeight,
            FontSize = NoteFontSize,
            Foreground = NoteForeground,
            Background = NoteBackground,
            BorderColor = Darken(NoteBackground, 0.62),
            Bold = NoteBold
        };

        // 新框整体落在页内，免得一半在纸外
        note.X = Math.Clamp(at.X, 0, Math.Max(0, page.LogicalWidth - note.Width));
        note.Y = Math.Clamp(at.Y, 0, Math.Max(0, page.LogicalHeight - note.Height));

        page.Notes.Add(note);
        _undo.Record(new ActionEdit(page,
            () => page.Notes.Remove(note),
            () => page.Notes.Add(note),
            "添加批注框"));

        IsDirty = true;
        StatusText = "已添加文字批注框，直接打字即可；Esc 结束编辑";
        return note;
    }

    public void RemoveNote(PageViewModel page, TextNote note)
    {
        var index = page.Notes.IndexOf(note);
        if (index < 0) return;

        page.Notes.RemoveAt(index);
        _undo.Record(new ActionEdit(page,
            () => page.Notes.Insert(Math.Clamp(index, 0, page.Notes.Count), note),
            () => page.Notes.Remove(note),
            "删除批注框"));

        IsDirty = true;
    }

    public StampNote AddStamp(PageViewModel page, Point at)
    {
        var stamp = new StampNote
        {
            Kind = SelectedStampKind,
            Size = StampSize,
            Color = StampColor
        };

        // 点哪盖哪：以点击点为图章中心
        stamp.X = Math.Clamp(at.X - stamp.Size / 2, -stamp.Size / 2, Math.Max(0, page.LogicalWidth - stamp.Size / 2));
        stamp.Y = Math.Clamp(at.Y - stamp.Size / 2, -stamp.Size / 2, Math.Max(0, page.LogicalHeight - stamp.Size / 2));

        page.Stamps.Add(stamp);
        _undo.Record(new ActionEdit(page,
            () => page.Stamps.Remove(stamp),
            () => page.Stamps.Add(stamp),
            "盖图章"));

        IsDirty = true;
        return stamp;
    }

    public void RemoveStamp(PageViewModel page, StampNote stamp)
    {
        var index = page.Stamps.IndexOf(stamp);
        if (index < 0) return;

        page.Stamps.RemoveAt(index);
        _undo.Record(new ActionEdit(page,
            () => page.Stamps.Insert(Math.Clamp(index, 0, page.Stamps.Count), stamp),
            () => page.Stamps.Remove(stamp),
            "删除图章"));

        IsDirty = true;
    }

    public void RecordNoteGeometryChange(PageViewModel page, TextNote note, Rect before, Rect after)
    {
        _undo.Record(new ActionEdit(page,
            () => ApplyRect(note, before),
            () => ApplyRect(note, after),
            "调整批注框"));
        IsDirty = true;
    }

    public void RecordStampGeometryChange(PageViewModel page, StampNote stamp, Rect before, Rect after)
    {
        _undo.Record(new ActionEdit(page,
            () => ApplyRect(stamp, before),
            () => ApplyRect(stamp, after),
            "移动图章"));
        IsDirty = true;
    }

    public void RecordNoteTextChange(PageViewModel page, TextNote note, string before, string after)
    {
        _undo.Record(new ActionEdit(page,
            () => note.Text = before,
            () => note.Text = after,
            "编辑批注文字"));
        IsDirty = true;
    }

    private static void ApplyRect(TextNote note, Rect rect)
    {
        note.X = rect.X;
        note.Y = rect.Y;
        note.Width = rect.Width;
        note.Height = rect.Height;
    }

    private static void ApplyRect(StampNote stamp, Rect rect)
    {
        stamp.X = rect.X;
        stamp.Y = rect.Y;
        stamp.Size = rect.Width;
    }

    private static Color Darken(Color color, double factor) => Color.FromArgb(
        0xFF,
        (byte)Math.Clamp(color.R * factor, 0, 255),
        (byte)Math.Clamp(color.G * factor, 0, 255),
        (byte)Math.Clamp(color.B * factor, 0, 255));

    #endregion

    #region 打开 / 转换

    private async Task OpenAsync()
    {
        var dlg = new OpenFileDialog
        {
            Title = "打开文档",
            Filter = _conversion.BuildOpenFileFilter(),
            CheckFileExists = true
        };
        if (dlg.ShowDialog() != true) return;
        await LoadFileAsync(dlg.FileName);
    }

    public async Task LoadFileAsync(string path)
    {
        if (IsDirty && !ConfirmDiscard()) return;

        IsBusy = true;
        _busyCts?.Cancel();
        _busyCts = new CancellationTokenSource();
        var ct = _busyCts.Token;

        try
        {
            CloseDocumentInternal();

            _sessionDirectory = Path.Combine(_workRoot, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_sessionDirectory);

            var ext = Path.GetExtension(path).ToLowerInvariant();
            List<StrokeCollection>? restoredInk = null;
            List<PageAnnotations>? restoredAnnotations = null;

            if (ext == AnnotationPackage.Extension)
            {
                StatusText = "正在打开批注工程 ...";
                var loaded = await Task.Run(() => AnnotationPackage.Load(path, _sessionDirectory), ct);
                _workingPdfPath = loaded.PdfPath;
                _packagePath = path;
                _sourceFileName = loaded.Manifest.SourceFileName;
                restoredInk = loaded.Strokes.ToList();
                restoredAnnotations = loaded.Annotations.ToList();
            }
            else
            {
                var progress = new Progress<string>(s => StatusText = s);
                StatusText = "正在转换为 PDF ...";
                _workingPdfPath = await _conversion.ConvertToPdfAsync(path, _sessionDirectory, progress, ct);
                _packagePath = null;
                _sourceFileName = Path.GetFileName(path);
            }

            StatusText = "正在解析 PDF ...";
            var renderer = await Task.Run(() => new PdfRenderService(_workingPdfPath!), ct);
            _renderer = renderer;

            double top = 0;
            const double gap = 16;
            for (var i = 0; i < renderer.PageCount; i++)
            {
                var vm = new PageViewModel(renderer, renderer.Pages[i]) { LogicalTop = top };
                top += vm.LogicalHeight + gap;

                if (restoredInk is not null && i < restoredInk.Count)
                    vm.ReplaceStrokes(restoredInk[i]);

                if (restoredAnnotations is not null && i < restoredAnnotations.Count)
                    vm.LoadAnnotations(restoredAnnotations[i]);

                vm.StrokesEdited += OnPageStrokesEdited;
                vm.AnnotationsChanged += OnPageAnnotationsChanged;
                Pages.Add(vm);
            }

            DocumentTitle = string.IsNullOrEmpty(_sourceFileName) ? Path.GetFileName(path) : _sourceFileName;
            CurrentPageNumber = 1;
            _selectedPage = Pages.FirstOrDefault();
            OnPropertyChanged(nameof(SelectedPage));
            IsDirty = false;
            _undo.Clear();

            RefreshPagesView();

            OnPropertyChanged(nameof(HasDocument));
            OnPropertyChanged(nameof(PageCount));
            OnPropertyChanged(nameof(PageIndicator));
            OnPropertyChanged(nameof(HasAnyAnnotation));
            OnPropertyChanged(nameof(WindowTitle));

            DocumentChanged?.Invoke(this, EventArgs.Empty);
            StatusText = $"已载入 {Pages.Count} 页";
        }
        catch (OperationCanceledException)
        {
            StatusText = "已取消";
        }
        catch (MissingConverterException ex)
        {
            // 缺可选组件不是错误，是"这台机器暂时没这个能力"。
            // 单独给一条安装指引，别甩一个红叹号了事。
            StatusText = $"{ex.Extension} 需要额外的转换组件";
            MessageBox.Show(
                ex.Message + "\n\n" + DocumentConversionService.OfficeSupportHint,
                "需要 Office 转换组件",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            StatusText = "打开失败";
            MessageBox.Show(ex.Message, "打开失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            IsBusy = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private void OnPageStrokesEdited(object? sender, StrokeCollectionChangedEventArgs e)
    {
        if (sender is not PageViewModel page) return;
        if (_undo.IsRestoring) return;

        var added = new StrokeCollection(e.Added);
        var removed = new StrokeCollection(e.Removed);
        _undo.Record(new InkEdit(page, added, removed));

        page.RaiseInkStateChanged();
        IsDirty = true;
        NotifyAnnotationPresenceChanged();
    }

    private void OnPageAnnotationsChanged(object? sender, EventArgs e)
    {
        IsDirty = true;
        NotifyAnnotationPresenceChanged();
    }

    /// <summary>批注有无发生了变化：刷新导航命令可用性，必要时重算缩略图筛选。</summary>
    private void NotifyAnnotationPresenceChanged()
    {
        OnPropertyChanged(nameof(HasAnyAnnotation));
        if (ShowOnlyAnnotatedPages) RefreshPagesView();
    }

    private bool PageFilter(object item)
        => !ShowOnlyAnnotatedPages || (item is PageViewModel page && page.HasAnnotations);

    private void RefreshPagesView()
    {
        try { _pagesView.Refresh(); }
        catch (InvalidOperationException) { /* 正在编辑中，跳过这次刷新 */ }
    }

    private void ApplyHistory(bool undo)
    {
        var page = undo ? _undo.Undo() : _undo.Redo();
        if (page is null) return;
        IsDirty = true;
        NotifyAnnotationPresenceChanged();
        if (page.PageNumber != CurrentPageNumber)
            GoToPage(page.PageNumber);
    }

    #endregion

    #region 保存 / 导出 / 打印

    private async Task SaveAsync(bool forceDialog)
    {
        if (_renderer is null || _workingPdfPath is null) return;

        var target = _packagePath;
        if (forceDialog || string.IsNullOrEmpty(target))
        {
            var dlg = new SaveFileDialog
            {
                Title = "保存批注工程",
                Filter = "批注工程 (*.ianno)|*.ianno",
                FileName = Path.GetFileNameWithoutExtension(_sourceFileName) + AnnotationPackage.Extension
            };
            if (dlg.ShowDialog() != true) return;
            target = dlg.FileName;
        }

        IsBusy = true;
        try
        {
            StatusText = "正在保存 ...";
            var manifest = new PackageManifest
            {
                SourceFileName = _sourceFileName,
                PageCount = Pages.Count
            };
            var strokes = Pages.Select(p => p.Strokes.Clone()).ToList();
            var annotations = Pages.Select(p => p.SnapshotAnnotations()).ToList();
            var pdf = _workingPdfPath;

            await Task.Run(() => AnnotationPackage.Save(target!, pdf, manifest, strokes, annotations));

            _packagePath = target;
            IsDirty = false;
            _autoSave.ClearCurrentSession();   // 已经正式落盘，残留数据没用了
            StatusText = $"已保存到 {target}";
        }
        catch (Exception ex)
        {
            StatusText = "保存失败";
            MessageBox.Show(ex.Message, "保存失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { IsBusy = false; }
    }

    private async Task ExportPdfAsync()
    {
        if (_workingPdfPath is null) return;

        var dlg = new SaveFileDialog
        {
            Title = "导出带批注的 PDF",
            Filter = "PDF 文档 (*.pdf)|*.pdf",
            FileName = Path.GetFileNameWithoutExtension(_sourceFileName) + "_批注.pdf"
        };
        if (dlg.ShowDialog() != true) return;

        IsBusy = true;
        try
        {
            StatusText = "正在导出 PDF ...";

            // 快照必须在 UI 线程取完，之后才能安全交给后台线程
            var contents = Pages.Select(p =>
            {
                var annotations = p.SnapshotAnnotations();
                return new PageExportContent(p.Strokes.Clone(), annotations.Notes, annotations.Stamps);
            }).ToList();

            var src = _workingPdfPath;
            var dst = dlg.FileName;

            await Task.Run(() => PdfInkExporter.Export(src, dst, contents));

            StatusText = $"已导出到 {dst}";
            if (MessageBox.Show("导出完成，是否立即打开？", "导出成功",
                    MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dst) { UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            StatusText = "导出失败";
            MessageBox.Show(ex.Message, "导出失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { IsBusy = false; }
    }

    private void PrintDocument()
    {
        if (_renderer is null || Pages.Count == 0) return;

        IsBusy = true;
        try
        {
            StatusText = "正在准备打印 ...";
            var suffix = PrintAnnotations ? "（含批注）" : "（不含批注）";

            var result = PrintService.Print(
                _renderer,
                Pages.ToList(),
                CurrentPageNumber,
                string.IsNullOrEmpty(DocumentTitle) ? "InkAnnotator" : DocumentTitle,
                PrintAnnotations,
                Application.Current?.MainWindow);

            if (!result.Started)
                StatusText = "已取消打印";
            else if (result.Cancelled)
                StatusText = $"打印已取消，前 {result.Rendered} 页可能已进入打印队列";
            else
                StatusText = $"已发送 {result.Submitted} 页到打印机{suffix}";
        }
        catch (Exception ex)
        {
            StatusText = "打印失败";
            MessageBox.Show(ex.Message, "打印失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { IsBusy = false; }
    }

    /// <summary>
    /// 供 AutoSaveService 调用，在 UI 线程上取快照。
    /// 墨迹与批注必须在这里 Clone —— 克隆完的对象才能安全交给后台线程序列化。
    /// </summary>
    private AutoSaveSnapshot? CreateAutoSaveSnapshot()
    {
        if (!IsDirty || IsBusy) return null;
        if (_renderer is null || _workingPdfPath is null) return null;
        if (!File.Exists(_workingPdfPath)) return null;

        var strokes = Pages.Select(p => p.Strokes.Clone()).ToList();
        var annotations = Pages.Select(p => p.SnapshotAnnotations()).ToList();
        return new AutoSaveSnapshot(_workingPdfPath, strokes, annotations, _sourceFileName, _packagePath);
    }

    /// <summary>立即落盘一次（窗口失焦时调用）。</summary>
    public Task FlushAutoSaveAsync() => _autoSave.FlushAsync();

    /// <summary>
    /// 从崩溃残留恢复。内容取自 autosave 包，但恢复后要表现得像"上次那份没存完的文档"，
    /// 而不是"打开了一个临时文件"，否则用户 Ctrl+S 会存回 autosave 目录。
    /// </summary>
    public async Task RecoverAsync(AutoSaveRecord record)
    {
        await LoadFileAsync(record.PackagePath);
        if (_renderer is null) return;

        _packagePath = record.OriginalPackagePath;     // 原来存到哪就还存到哪；原本没存过就是 null
        if (!string.IsNullOrEmpty(record.SourceFileName))
            _sourceFileName = record.SourceFileName;
        DocumentTitle = _sourceFileName;

        IsDirty = true;          // 关键：标脏，逼用户正式保存一次，别再默默丢掉
        OnPropertyChanged(nameof(WindowTitle));

        AutoSaveService.Discard(record);
        StatusText = $"已恢复 {record.SavedLocal:HH:mm:ss} 的自动保存内容，请及时保存";
    }

    #endregion

    #region 视图操作

    public void SetZoom(double value) => Zoom = value;   // 钳制在 setter 里

    public void GoToPage(int pageNumber)
    {
        if (Pages.Count == 0) return;
        pageNumber = Math.Clamp(pageNumber, 1, Pages.Count);
        CurrentPageNumber = pageNumber;
        ScrollToPageRequested?.Invoke(this, pageNumber - 1);
    }

    /// <summary>跳到上一处 / 下一处带批注的页。不环绕，到头就提示。</summary>
    private void GoToAnnotatedPage(int direction)
    {
        if (Pages.Count == 0) return;

        var start = Math.Clamp(CurrentPageNumber - 1, 0, Pages.Count - 1);
        for (var step = 1; step <= Pages.Count; step++)
        {
            var index = start + direction * step;
            if (index < 0 || index >= Pages.Count) break;
            if (!Pages[index].HasAnnotations) continue;

            GoToPage(index + 1);
            StatusText = $"第 {index + 1} 页：{Pages[index].AnnotationCount} 处批注";
            return;
        }

        StatusText = direction > 0 ? "后面没有带批注的页了" : "前面没有带批注的页了";
    }

    private void ClearCurrentPage()
    {
        if (Pages.Count == 0) return;
        var page = Pages[Math.Clamp(CurrentPageNumber - 1, 0, Pages.Count - 1)];
        if (!page.HasAnnotations) return;

        if (MessageBox.Show($"确定清除第 {page.PageNumber} 页的全部批注（墨迹、文字框、图章）？", "清除批注",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;

        page.Strokes.Clear();   // 会走 StrokesChanged -> 自动进撤销栈

        var notes = page.Notes.ToList();
        var stamps = page.Stamps.ToList();
        if (notes.Count == 0 && stamps.Count == 0) return;

        page.Notes.Clear();
        page.Stamps.Clear();

        _undo.Record(new ActionEdit(page,
            () =>
            {
                foreach (var n in notes) page.Notes.Add(n);
                foreach (var s in stamps) page.Stamps.Add(s);
            },
            () =>
            {
                page.Notes.Clear();
                page.Stamps.Clear();
            },
            "清除本页批注"));

        IsDirty = true;
        NotifyAnnotationPresenceChanged();
    }

    public bool ConfirmDiscard()
    {
        var r = MessageBox.Show("当前批注尚未保存，是否放弃修改？", "未保存的修改",
            MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        return r == MessageBoxResult.OK;
    }

    #endregion

    #region 清理

    private void CloseDocumentInternal()
    {
        _autoSave.ClearCurrentSession();
        foreach (var p in Pages)
        {
            p.StrokesEdited -= OnPageStrokesEdited;
            p.AnnotationsChanged -= OnPageAnnotationsChanged;
        }
        Pages.Clear();

        _renderer?.Dispose();
        _renderer = null;
        _workingPdfPath = null;
        _packagePath = null;
        _undo.Clear();
        IsDirty = false;

        if (_sessionDirectory is not null)
        {
            TryDeleteDirectory(_sessionDirectory);
            _sessionDirectory = null;
        }

        OnPropertyChanged(nameof(HasDocument));
        OnPropertyChanged(nameof(PageCount));
        OnPropertyChanged(nameof(HasAnyAnnotation));
    }

    private void CleanupStaleSessions()
    {
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(_workRoot))
            {
                var info = new DirectoryInfo(dir);
                if (DateTime.UtcNow - info.LastWriteTimeUtc > TimeSpan.FromDays(1))
                    TryDeleteDirectory(dir);
            }
        }
        catch { /* ignore */ }
    }

    private static void TryDeleteDirectory(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { /* 文件可能被占用，下次启动再清 */ }
    }

    public void Dispose()
    {
        _autoSave.Dispose();      // 停定时器、清残留、释放会话锁
        CloseDocumentInternal();
    }

    #endregion
}
