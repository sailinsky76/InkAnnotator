using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using InkAnnotator.Core.Conversion;

namespace InkAnnotator.App;

public partial class AboutWindow : Window
{
    private const string CopyButtonCaption = "复制版本信息";

    private DispatcherTimer? _captionTimer;

    public AboutWindow()
    {
        InitializeComponent();

        VersionText.Text = "版本 " + VersionString();
        RuntimeText.Text = $"{RuntimeInformation.FrameworkDescription}  ·  " +
                           $"{Environment.OSVersion.VersionString}  ·  " +
                           $"{RuntimeInformation.ProcessArchitecture}";

        OptionalText.Text = DescribeOptionalComponents();
    }

    /// <summary>
    /// Office 格式转换是可选增强：装了 LibreOffice 或 Office 才有。
    /// 这里如实报出探测结果，别让用户对着一个打不开的 docx 猜原因。
    /// </summary>
    private static string DescribeOptionalComponents()
    {
        try
        {
            var conversion = new DocumentConversionService();
            return conversion.OfficeSupportAvailable
                ? $"Word / Excel / PowerPoint 转换：已就绪（{conversion.OfficeSupportProvider}）"
                : "Word / Excel / PowerPoint 转换：未安装。\n" +
                  "装上 LibreOffice（免费，libreoffice.org）或 Microsoft Office 后重启程序即可启用。\n" +
                  "PDF、图片、文本文件不依赖任何附加组件。";
        }
        catch
        {
            return "可选组件探测失败。";
        }
    }

    /// <summary>
    /// 优先取 InformationalVersion（csproj 里的 &lt;Version&gt;），
    /// 它带得动 "1.0.0-beta" 这种后缀；SourceRevisionId 会在后面拼一段 "+提交号"，去掉。
    /// </summary>
    private static string VersionString()
    {
        var info = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        if (!string.IsNullOrWhiteSpace(info))
        {
            var plus = info.IndexOf('+');
            return plus > 0 ? info[..plus] : info;
        }

        return Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        // 换行用 CRLF，粘到记事本这类只认 CRLF 的地方才不会连成一行
        var text = $"InkAnnotator {VersionString()}{Environment.NewLine}{RuntimeText.Text}";

        CopyButton.Content = TrySetClipboardText(text) ? "已复制" : "复制失败";
        RestoreCaptionLater();
    }

    /// <summary>
    /// 往剪贴板写文本。返回值表示"用户现在能不能粘出来"，而不是"API 有没有抛异常"。
    ///
    /// Clipboard.SetText 内部是 OleSetClipboard 加 OleFlushClipboard 两步。输入法、
    /// 剪贴板管理器、远程桌面这类程序会短暂占住剪贴板，导致第二步报
    /// CLIPBRD_E_CANT_OPEN / CLIPBRD_E_CANT_CLOSE。此时数据其实已经写进去了，
    /// 只是所有权还留在本进程手里（本程序运行期间照样能粘贴），
    /// 光看异常就报"复制失败"会冤枉自己 —— 所以最后回读一次做判断。
    /// </summary>
    private static bool TrySetClipboardText(string text)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                Clipboard.SetDataObject(text, true);
                return true;
            }
            catch
            {
                // 别的进程正占着，等一下再试
                Thread.Sleep(60);
            }
        }

        try { return Clipboard.ContainsText() && Clipboard.GetText() == text; }
        catch { return false; }
    }

    /// <summary>1.5 秒后把按钮文字复原，否则"已复制"会一直挂着，看不出第二次点有没有生效。</summary>
    private void RestoreCaptionLater()
    {
        _captionTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _captionTimer.Stop();
        _captionTimer.Tick -= OnCaptionTimerTick;
        _captionTimer.Tick += OnCaptionTimerTick;
        _captionTimer.Start();
    }

    private void OnCaptionTimerTick(object? sender, EventArgs e)
    {
        _captionTimer?.Stop();
        CopyButton.Content = CopyButtonCaption;
    }
}
