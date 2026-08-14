using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace InkAnnotator.App;

/// <summary>
/// 打印进度窗。
///
/// 为什么需要它：<see cref="System.Windows.Documents.DocumentPaginator.GetPage"/> 是同步接口，
/// WPF 打印栈从头到尾占着 UI 线程，而每页都要按打印分辨率重新调 pdfium 光栅化。
/// 几十页无感，上百页时主窗口会僵住好几十秒 —— 用户只会以为程序崩了。
///
/// 这里做两件事：把进度显示出来，并给一个取消按钮。代价是必须手动排消息队列
/// （<see cref="Pump"/>），因为我们本身就跑在被占满的那个 UI 线程上。
///
/// 故意用纯代码而不是 XAML：这个窗口要在打印路径上被同步创建和销毁，
/// 少一个 BAML 资源加载环节，出问题的面就小一点。
/// </summary>
internal sealed class PrintProgressWindow : Window
{
    // 取自 Themes/Styles.xaml 的色板，保持和主界面一致。
    // Freeze 之后没有线程亲和性，静态字段拿着也不怕。
    private static readonly Brush Surface = Frozen(0xFF, 0xFF, 0xFF);
    private static readonly Brush TextMain = Frozen(0x1F, 0x23, 0x28);
    private static readonly Brush TextMuted = Frozen(0x9B, 0xA2, 0xAC);
    private static readonly Brush Accent = Frozen(0x2F, 0x6F, 0xEB);
    private static readonly Brush Track = Frozen(0xDD, 0xE1, 0xE6);

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private readonly ProgressBar _bar;
    private readonly TextBlock _counter;
    private readonly TextBlock _hint;
    private readonly Button _cancelButton;
    private readonly CancellationTokenSource _cts = new();

    private bool _closingAllowed;

    public PrintProgressWindow(int totalPages, bool includeAnnotations)
    {
        Title = "正在打印";
        Width = 400;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = Surface;
        Foreground = TextMain;
        FontSize = 13;
        UseLayoutRounding = true;

        var root = new StackPanel { Margin = new Thickness(22, 20, 22, 18) };

        root.Children.Add(new TextBlock
        {
            Text = includeAnnotations ? "正在打印（含批注）" : "正在打印（不含批注）",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextMain
        });

        _counter = new TextBlock
        {
            Text = $"准备第 1 页，共 {totalPages} 页",
            Margin = new Thickness(0, 12, 0, 6),
            Foreground = TextMain
        };
        root.Children.Add(_counter);

        _bar = new ProgressBar
        {
            Height = 6,
            Minimum = 0,
            Maximum = Math.Max(1, totalPages),
            Value = 0,
            BorderThickness = new Thickness(0),
            Background = Track,
            Foreground = Accent
        };
        root.Children.Add(_bar);

        _hint = new TextBlock
        {
            Text = "每页都会按打印机分辨率重新渲染，页数多时请稍候。",
            Margin = new Thickness(0, 10, 0, 0),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = TextMuted
        };
        root.Children.Add(_hint);

        _cancelButton = new Button
        {
            Content = "取消",
            Width = 84,
            Height = 28,
            Margin = new Thickness(0, 16, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            IsCancel = true
        };
        _cancelButton.Click += (_, _) => RequestCancel();
        root.Children.Add(_cancelButton);

        Content = root;

        // 打印期间关不掉：XpsDocumentWriter 还在往这个窗口的回调里写进度，
        // 提前销毁会留下悬空引用。点 X 一律当成"取消"。
        Closing += (_, e) =>
        {
            if (_closingAllowed) return;
            e.Cancel = true;
            RequestCancel();
        };
    }

    public CancellationToken Token => _cts.Token;

    public bool IsCancelRequested => _cts.IsCancellationRequested;

    /// <summary>页面渲染完成的回调，直接挂到分页器上。</summary>
    public void Report(int done, int total)
    {
        // 分页器目前只在 UI 线程上跑，所以正常路径直接往下走。
        // 但这个方法是交给外部的委托，一旦将来把分页器搬到独立 STA 线程
        // （见 README 第六节第 6 条），跨线程碰 _bar 会抛 InvalidOperationException，
        // 而这个异常是在 GetPage 里抛的 —— 会顺着 XpsDocumentWriter 把整个打印作业带下去。
        // 进度显示失败绝不能是打印失败的原因，这里挡一道。
        if (!CheckAccess())
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => Report(done, total)));
            return;
        }

        if (_cts.IsCancellationRequested) return;

        _bar.Maximum = Math.Max(1, total);
        _bar.Value = Math.Clamp(done, 0, total);
        _counter.Text = $"第 {Math.Clamp(done, 1, Math.Max(1, total))} 页，共 {total} 页";
        Pump();
    }

    private void RequestCancel()
    {
        if (_cts.IsCancellationRequested) return;

        _cts.Cancel();
        _cancelButton.IsEnabled = false;
        _counter.Text = "正在取消 ...";
        _hint.Text = "已经送进打印队列的页面无法收回，可在系统打印队列里删除。";
        _bar.IsIndeterminate = true;
        Pump();
    }

    /// <summary>显示并立刻画出来 —— 紧接着 UI 线程就会被打印栈占住。</summary>
    public void ShowAndPaint()
    {
        Show();
        Pump();
    }

    /// <summary>允许真正关闭，只由 PrintService 在打印结束后调用。</summary>
    public void AllowCloseAndClose()
    {
        _closingAllowed = true;
        Close();
        _cts.Dispose();
    }

    /// <summary>
    /// 手动排一次消息队列。我们正跑在被打印栈占满的 UI 线程上，不排的话
    /// 进度条和取消按钮根本画不出来，也收不到点击。
    ///
    /// 只排到 Background 优先级，且调用期间主窗口已被 PrintService 置为
    /// IsEnabled = false，所以不存在命令重入的风险。
    ///
    /// 用本窗口自己的 Dispatcher，不用 <c>Dispatcher.CurrentDispatcher</c>：
    /// 后者在非 UI 线程上会凭空建一个新 Dispatcher，然后 PushFrame 去排一个
    /// 永远没人投递消息的空队列 —— 直接挂死。
    /// （<c>PushFrame</c> 是静态方法，必须写全名：类内的简单名 <c>Dispatcher</c>
    /// 会先解析到 <see cref="DispatcherObject.Dispatcher"/> 属性，
    /// 用实例引用调静态方法编译不过。）
    /// </summary>
    private void Pump()
    {
        if (!CheckAccess()) return;

        var frame = new DispatcherFrame();
        Dispatcher.BeginInvoke(
            DispatcherPriority.Background,
            new Action(() => frame.Continue = false));
        System.Windows.Threading.Dispatcher.PushFrame(frame);
    }
}
