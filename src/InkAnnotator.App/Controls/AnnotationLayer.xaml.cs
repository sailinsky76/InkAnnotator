using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using InkAnnotator.App.ViewModels;
using InkAnnotator.Core.Documents;

namespace InkAnnotator.App.Controls;

/// <summary>
/// 叠在 InkCanvas 之上的批注层：文字批注框 + 图章。
///
/// 命中策略是这里最要紧的一件事：
///  · 笔 / 荧光笔 / 橡皮工具下整层 IsHitTestVisible=false，鼠标笔全部落到底下的 InkCanvas，
///    手写体验和加这一层之前完全一样；
///  · 文字 / 图章工具下整层可命中且背景为 Transparent，空白处点击即放置新批注；
///  · 选择工具下整层可命中但背景为 null，点到批注就能拖，点到空白仍然穿透给 InkCanvas 做套索选择。
///
/// 所有几何变更都在 DragCompleted 时才记一次撤销，拖动过程中不记，
/// 否则一次拖拽会往撤销栈里塞几百条。
/// </summary>
public partial class AnnotationLayer : UserControl
{
    public static readonly DependencyProperty PageProperty =
        DependencyProperty.Register(nameof(Page), typeof(PageViewModel), typeof(AnnotationLayer),
            new PropertyMetadata(null));

    public static readonly DependencyProperty HostProperty =
        DependencyProperty.Register(nameof(Host), typeof(MainViewModel), typeof(AnnotationLayer),
            new PropertyMetadata(null));

    // 拖动 / 缩放的起始状态，用于在结束时生成一条撤销记录
    private object? _dragItem;
    private string? _dragKind;
    private Rect _dragStartRect;

    // 文字编辑的起始内容，用于在失焦时生成一条撤销记录
    private TextNote? _editingNote;
    private string _editingOriginalText = string.Empty;

    public AnnotationLayer()
    {
        InitializeComponent();

        AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler(OnDragStarted));
        AddHandler(Thumb.DragDeltaEvent, new DragDeltaEventHandler(OnDragDelta));
        AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(OnDragCompleted));
        AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(OnButtonClick));
        AddHandler(GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(OnEditorGotFocus), true);
        AddHandler(LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(OnEditorLostFocus), true);
        AddHandler(KeyDownEvent, new KeyEventHandler(OnEditorKeyDown), true);
    }

    public PageViewModel? Page
    {
        get => (PageViewModel?)GetValue(PageProperty);
        set => SetValue(PageProperty, value);
    }

    public MainViewModel? Host
    {
        get => (MainViewModel?)GetValue(HostProperty);
        set => SetValue(HostProperty, value);
    }

    // ---------------------------------------------------------------- 放置

    private void Root_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (Host is null || Page is null) return;

        // 只有点在空白背景上才算"放置"；点在已有批注上要交给它自己处理
        if (!ReferenceEquals(e.OriginalSource, Root)) return;

        var point = e.GetPosition(Root);

        switch (Host.CurrentTool)
        {
            case InkTool.Text:
                var note = Host.AddNote(Page, point);
                FocusNoteEditor(note);
                e.Handled = true;
                break;

            case InkTool.Stamp:
                Host.AddStamp(Page, point);
                e.Handled = true;
                break;
        }
    }

    /// <summary>新建后直接进编辑态 —— 打字批注的价值就在于"点一下就能开始打"。</summary>
    private void FocusNoteEditor(TextNote note, int attempt = 0)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            var container = NoteHost.ItemContainerGenerator.ContainerFromItem(note);
            if (container is null)
            {
                if (attempt < 3) FocusNoteEditor(note, attempt + 1);
                return;
            }

            if (FindDescendant<TextBox>(container) is not { } box) return;
            box.Focus();
            Keyboard.Focus(box);
            box.CaretIndex = box.Text.Length;
        }));
    }

    // ---------------------------------------------------------------- 拖动 / 缩放

    private void OnDragStarted(object sender, DragStartedEventArgs e)
    {
        if (e.OriginalSource is not Thumb thumb || thumb.Tag is not string kind) return;

        _dragKind = kind;
        _dragItem = thumb.DataContext;

        _dragStartRect = _dragItem switch
        {
            TextNote n => new Rect(n.X, n.Y, n.Width, n.Height),
            StampNote s => new Rect(s.X, s.Y, s.Size, s.Size),
            _ => Rect.Empty
        };
    }

    private void OnDragDelta(object sender, DragDeltaEventArgs e)
    {
        if (_dragKind is null || Page is null) return;

        // Thumb 在 ScaleTransform 之下，报回来的增量已经是页面逻辑单位，不需要再除以缩放
        switch (_dragKind)
        {
            case "noteMove" when _dragItem is TextNote note:
                note.X = ClampX(note.X + e.HorizontalChange, note.Width);
                note.Y = ClampY(note.Y + e.VerticalChange, note.Height);
                break;

            case "noteResize" when _dragItem is TextNote resizing:
                resizing.Width = Math.Clamp(resizing.Width + e.HorizontalChange, 80, Math.Max(80, Page.LogicalWidth));
                resizing.Height = Math.Clamp(resizing.Height + e.VerticalChange, 42, Math.Max(42, Page.LogicalHeight));
                break;

            case "stampMove" when _dragItem is StampNote stamp:
                stamp.X = ClampX(stamp.X + e.HorizontalChange, stamp.Size);
                stamp.Y = ClampY(stamp.Y + e.VerticalChange, stamp.Size);
                break;
        }

        e.Handled = true;
    }

    private void OnDragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (_dragKind is not null && Host is not null && Page is not null && !_dragStartRect.IsEmpty)
        {
            switch (_dragItem)
            {
                case TextNote note:
                    var after = new Rect(note.X, note.Y, note.Width, note.Height);
                    if (after != _dragStartRect)
                        Host.RecordNoteGeometryChange(Page, note, _dragStartRect, after);
                    break;

                case StampNote stamp:
                    var moved = new Rect(stamp.X, stamp.Y, stamp.Size, stamp.Size);
                    if (moved != _dragStartRect)
                        Host.RecordStampGeometryChange(Page, stamp, _dragStartRect, moved);
                    break;
            }
        }

        _dragKind = null;
        _dragItem = null;
        _dragStartRect = Rect.Empty;
    }

    /// <summary>不许整个拖出页面：至少留 24 个单位在页内，否则就再也点不回来了。</summary>
    private double ClampX(double x, double width)
        => Page is null ? x : Math.Clamp(x, -Math.Max(0, width - 24), Math.Max(0, Page.LogicalWidth - 24));

    private double ClampY(double y, double height)
        => Page is null ? y : Math.Clamp(y, -Math.Max(0, height - 24), Math.Max(0, Page.LogicalHeight - 24));

    // ---------------------------------------------------------------- 删除

    private void OnButtonClick(object sender, RoutedEventArgs e)
    {
        if (Host is null || Page is null) return;

        var button = e.OriginalSource as Button ?? e.Source as Button;
        if (button?.Tag is not string tag) return;

        switch (tag)
        {
            case "noteDelete" when button.DataContext is TextNote note:
                Host.RemoveNote(Page, note);
                e.Handled = true;
                break;

            case "stampDelete" when button.DataContext is StampNote stamp:
                Host.RemoveStamp(Page, stamp);
                e.Handled = true;
                break;
        }
    }

    // ---------------------------------------------------------------- 文字编辑

    private void OnEditorGotFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (e.NewFocus is not TextBox { Tag: "noteEditor" } box) return;
        if (box.DataContext is not TextNote note) return;

        _editingNote = note;
        _editingOriginalText = note.Text;
    }

    private void OnEditorLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (e.OldFocus is not TextBox { Tag: "noteEditor" }) return;
        if (_editingNote is null || Host is null || Page is null) return;

        // 整段编辑记成一步撤销：逐字符记的话按一次 Ctrl+Z 只退一个字，很难用
        if (!string.Equals(_editingNote.Text, _editingOriginalText, StringComparison.Ordinal))
            Host.RecordNoteTextChange(Page, _editingNote, _editingOriginalText, _editingNote.Text);

        _editingNote = null;
        _editingOriginalText = string.Empty;
    }

    private void OnEditorKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        if (e.OriginalSource is not TextBox { Tag: "noteEditor" }) return;

        // Esc 退出编辑（会触发 LostKeyboardFocus，撤销记录在那边落）
        Keyboard.ClearFocus();
        Root.Focus();
        e.Handled = true;
    }

    // ---------------------------------------------------------------- 工具

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (FindDescendant<T>(child) is { } nested) return nested;
        }
        return null;
    }
}
