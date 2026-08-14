using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using InkAnnotator.App.Services;
using InkAnnotator.App.ViewModels;

namespace InkAnnotator.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm = new();
    private readonly DispatcherTimer _renderTimer;
    private bool _updatingScroll;

    /// <summary>视口外仍然保持渲染的余量（逻辑单位），让快速滚动时不至于一片空白。</summary>
    private const double PrefetchMargin = 600;

    /// <summary>PageHost 的外边距，LayoutTransform 不作用于 Margin，换算滚动偏移时要单独加上。</summary>
    private const double HostMargin = 24;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;

        // 滚动过程中不立即渲染，停下来 80ms 再渲染，避免疯狂重绘
        _renderTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(80)
        };
        _renderTimer.Tick += async (_, _) =>
        {
            _renderTimer.Stop();
            await UpdateVisiblePagesAsync();
        };

        _vm.DocumentChanged += OnDocumentChanged;
        _vm.ZoomChanged += OnZoomChanged;
        _vm.ScrollToPageRequested += OnScrollToPageRequested;
        _vm.FitWidthRequested += (_, _) => FitWidth();

        Loaded += OnLoaded;
        Closing += OnClosing;

        Drop += OnDrop;
        DragOver += OnDragOver;

        // 切到别的窗口时立刻存一次 —— 用户去查资料的空档往往就是崩溃的空档
        _vm.PropertyChanged += OnViewModelPropertyChanged;

        Deactivated += async (_, _) => await _vm.FlushAutoSaveAsync();
    }

    /// <summary>
    /// 正文滚动会带着缩略图的选中项一起变，这里负责把选中的缩略图滚进视野，
    /// 否则翻到第 80 页时缩略图栏还停在最上面。
    /// </summary>
    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainViewModel.SelectedPage)) return;
        if (_vm.SelectedPage is not { } page) return;

        try { ThumbList.ScrollIntoView(page); }
        catch { /* 筛选状态下该页可能不在视图里，忽略 */ }
    }

    /// <summary>
    /// 浮层里的命令按钮点完就收起浮层。
    /// ButtonBase 先抛 Click 再执行 Command，所以这里能保证浮层在弹对话框之前已经关掉。
    /// </summary>
    private void FlyoutCommand_Click(object sender, RoutedEventArgs e)
    {
        FileMenuPopup.IsOpen = false;
        SettingsPopup.IsOpen = false;
    }

    private void About_Click(object sender, RoutedEventArgs e)
    {
        // 先收浮层：Popup 是独立窗口，不关掉会浮在模态对话框上面
        FileMenuPopup.IsOpen = false;
        SettingsPopup.IsOpen = false;

        new AboutWindow { Owner = this }.ShowDialog();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        // 崩溃恢复优先于命令行文件：用户的未保存内容比"要打开哪个新文件"更要紧
        if (await TryRecoverAsync()) return;

        if (App.StartupFile is not null)
            await _vm.LoadFileAsync(App.StartupFile);
    }

    /// <summary>扫描崩溃残留并询问用户。返回 true 表示已经恢复了一份文档。</summary>
    private async Task<bool> TryRecoverAsync()
    {
        IReadOnlyList<AutoSaveRecord> records;
        try { records = AutoSaveService.FindRecoverable(); }
        catch { return false; }     // 扫描失败绝不能挡住启动

        if (records.Count == 0) return false;

        var newest = records[0];
        var extra = records.Count > 1
            ? $"\n\n另有 {records.Count - 1} 份更早的残留，可到这个目录手动打开：\n{AutoSaveService.RootDirectory}"
            : string.Empty;

        var answer = MessageBox.Show(
            $"检测到上次未正常关闭时留下的批注：\n\n{newest.Display}\n\n是否恢复？{extra}",
            "恢复未保存的批注",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes);

        if (answer != MessageBoxResult.Yes)
        {
            // 不删文件，只标记"别再问了"，7 天后自动清理 —— 误点了还能去目录里捞回来
            foreach (var r in records) AutoSaveService.Dismiss(r);
            return false;
        }

        await _vm.RecoverAsync(newest);
        foreach (var r in records.Skip(1)) AutoSaveService.Dismiss(r);
        return true;
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_vm.IsDirty && !_vm.ConfirmDiscard())
        {
            e.Cancel = true;
            return;
        }
        _vm.Dispose();
    }

    #region 拖放

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            await _vm.LoadFileAsync(files[0]);
    }

    #endregion

    #region 渲染调度

    private void OnDocumentChanged(object? sender, EventArgs e)
    {
        PageScroll.ScrollToTop();
        // 布局完成后再算可视区
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            FitWidth();
            _renderTimer.Stop();
            _renderTimer.Start();
        }));
    }

    private void OnZoomChanged(object? sender, EventArgs e)
    {
        ZoomTransform.ScaleX = _vm.Zoom;
        ZoomTransform.ScaleY = _vm.Zoom;
        _renderTimer.Stop();
        _renderTimer.Start();
    }

    private void PageScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_updatingScroll) return;
        UpdateCurrentPageIndicator();
        _renderTimer.Stop();
        _renderTimer.Start();
    }

    private void UpdateCurrentPageIndicator()
    {
        if (_vm.Pages.Count == 0) return;

        var zoom = _vm.Zoom;
        var centerLogical = (PageScroll.VerticalOffset - HostMargin + PageScroll.ViewportHeight * 0.35) / zoom;

        var index = 0;
        for (var i = 0; i < _vm.Pages.Count; i++)
        {
            var p = _vm.Pages[i];
            if (centerLogical >= p.LogicalTop) index = i;
            else break;
        }

        var number = index + 1;
        if (_vm.CurrentPageNumber != number)
        {
            _updatingScroll = true;
            try { _vm.CurrentPageNumber = number; }
            finally { _updatingScroll = false; }
        }
    }

    /// <summary>
    /// 只渲染当前视口（+预取余量）内的页面，其余释放位图。
    /// 这是能流畅打开几百页文档的关键。
    /// </summary>
    private async Task UpdateVisiblePagesAsync()
    {
        if (_vm.Pages.Count == 0) return;

        var zoom = _vm.Zoom;
        var dpiScale = VisualTreeHelper.GetDpi(this).DpiScaleX;

        // Docnet scale = 1.0 对应 72 DPI；要让 1 个位图像素对上 1 个屏幕物理像素：
        var renderScale = Math.Clamp(96.0 / 72.0 * zoom * dpiScale, 0.3, 4.0);

        var top = (PageScroll.VerticalOffset - HostMargin) / zoom - PrefetchMargin;
        var bottom = (PageScroll.VerticalOffset - HostMargin + PageScroll.ViewportHeight) / zoom + PrefetchMargin;

        // 先卸载不可见页，尽快释放内存
        foreach (var page in _vm.Pages)
        {
            var visible = page.LogicalTop + page.LogicalHeight >= top && page.LogicalTop <= bottom;
            if (!visible) page.ReleasePageImage();
        }

        // 再按"离视口中心由近及远"的顺序渲染
        var center = (top + bottom) / 2;
        var targets = _vm.Pages
            .Where(p => p.LogicalTop + p.LogicalHeight >= top && p.LogicalTop <= bottom)
            .OrderBy(p => Math.Abs(p.LogicalTop + p.LogicalHeight / 2 - center))
            .ToList();

        foreach (var page in targets)
        {
            try { await page.EnsurePageImageAsync(renderScale); }
            catch { /* 单页失败忽略 */ }
        }
    }

    private void OnScrollToPageRequested(object? sender, int pageIndex)
    {
        if (pageIndex < 0 || pageIndex >= _vm.Pages.Count) return;

        var page = _vm.Pages[pageIndex];
        var offset = page.LogicalTop * _vm.Zoom + HostMargin;

        // ScrollToVerticalOffset 不是同步生效的：真正的滚动和 ScrollChanged 要等下一轮布局。
        // 所以标志位必须留到那之后再清，否则页码指示器会拿中间态的偏移把当前页改回去。
        _updatingScroll = true;
        try
        {
            PageScroll.ScrollToVerticalOffset(offset);
            Dispatcher.BeginInvoke(DispatcherPriority.Background,
                new Action(() => _updatingScroll = false));
        }
        catch
        {
            _updatingScroll = false;
        }

        _renderTimer.Stop();
        _renderTimer.Start();
    }

    private void FitWidth()
    {
        if (_vm.Pages.Count == 0) return;
        var maxWidth = _vm.Pages.Max(p => p.LogicalWidth);
        if (maxWidth <= 0) return;

        var available = PageScroll.ViewportWidth - HostMargin * 2 - 24;   // 留出 Margin 与滚动条
        if (available <= 50) available = ActualWidth - 260;
        _vm.SetZoom(available / maxWidth);
    }

    #endregion

    #region 交互

    /// <summary>
    /// 截住正文区内部发出的"把我滚进视野"请求。
    ///
    /// FrameworkElement.OnGotFocus 里会调 BringIntoView，它抛出的 RequestBringIntoView
    /// 一路冒泡到 PageScroll，ScrollViewer 就照着办。笔尖落下的瞬间 InkCanvas 拿到焦点，
    /// 而一整页通常比视口高，于是正文被"对齐"一下 —— 表现就是刚跳到某页第一笔时画面滑一下，
    /// 正在采集的这一笔跟着被拉长。同一页第二笔起焦点已经在画布上，所以只有第一笔出问题。
    ///
    /// 本程序所有正文滚动都是显式的（OnScrollToPageRequested、滚轮、拖滚动条），
    /// 不依赖这套自动行为，直接标记已处理即可。拖图章手柄、点批注框同理不再跳。
    /// </summary>
    private void PageHost_RequestBringIntoView(object sender, RequestBringIntoViewEventArgs e)
    {
        e.Handled = true;
    }

    /// <summary>Ctrl + 滚轮 = 以鼠标为锚点缩放。</summary>
    private void PageScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control) return;

        e.Handled = true;

        var oldZoom = _vm.Zoom;
        var factor = e.Delta > 0 ? 1.15 : 1 / 1.15;
        var newZoom = Math.Clamp(oldZoom * factor, 0.15, 8.0);
        if (Math.Abs(newZoom - oldZoom) < 1e-6) return;

        var mouse = e.GetPosition(PageScroll);
        var contentX = (PageScroll.HorizontalOffset + mouse.X) / oldZoom;
        var contentY = (PageScroll.VerticalOffset + mouse.Y) / oldZoom;

        _vm.SetZoom(newZoom);

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            PageScroll.ScrollToHorizontalOffset(contentX * newZoom - mouse.X);
            PageScroll.ScrollToVerticalOffset(contentY * newZoom - mouse.Y);
        }));
    }

    /// <summary>缩略图进入可视区时才渲染。</summary>
    private async void Thumbnail_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: PageViewModel page })
            await page.EnsureThumbnailAsync();
    }

    #endregion
}
