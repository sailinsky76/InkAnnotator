using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace InkAnnotator.App.Controls;

/// <summary>
/// 扩展的 InkCanvas：
///  1) 可选"仅手写笔书写"——手指触摸交给外层 ScrollViewer 做平移/捏合，避免手掌误画；
///  2) 关闭长按右键、轻扫手势等会打断书写的 Windows Ink 默认行为；
///  3) 笔尾（倒置）自动切换为擦除。
/// 注意：不同数位板/触屏驱动的事件提升行为略有差异，
/// 若某台设备上手指仍然会画线，可把 IgnoreTouchInput 关掉再按需调整。
/// </summary>
public class PenInkCanvas : InkCanvas
{
    public static readonly DependencyProperty IgnoreTouchInputProperty =
        DependencyProperty.Register(nameof(IgnoreTouchInput), typeof(bool), typeof(PenInkCanvas),
            new PropertyMetadata(true));

    public bool IgnoreTouchInput
    {
        get => (bool)GetValue(IgnoreTouchInputProperty);
        set => SetValue(IgnoreTouchInputProperty, value);
    }

    public PenInkCanvas()
    {
        Background = System.Windows.Media.Brushes.Transparent;
        EditingModeInverted = InkCanvasEditingMode.EraseByStroke;

        Stylus.SetIsPressAndHoldEnabled(this, false);
        Stylus.SetIsFlicksEnabled(this, false);
        Stylus.SetIsTapFeedbackEnabled(this, false);
        Stylus.SetIsTouchFeedbackEnabled(this, false);
    }

    private static bool IsTouch(StylusDevice? device)
        => device?.TabletDevice?.Type == TabletDeviceType.Touch;

    protected override void OnPreviewStylusDown(StylusDownEventArgs e)
    {
        if (IgnoreTouchInput && IsTouch(e.StylusDevice))
        {
            // 标记已处理 -> InkCanvas 不再采集，触摸事件继续冒泡给 ScrollViewer 平移
            e.Handled = true;
            return;
        }
        base.OnPreviewStylusDown(e);
    }

    protected override void OnPreviewStylusMove(StylusEventArgs e)
    {
        if (IgnoreTouchInput && IsTouch(e.StylusDevice))
        {
            e.Handled = true;
            return;
        }
        base.OnPreviewStylusMove(e);
    }

    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        // 触摸提升出来的鼠标事件同样拦掉
        if (IgnoreTouchInput && e.StylusDevice is not null && IsTouch(e.StylusDevice))
        {
            e.Handled = true;
            return;
        }
        base.OnPreviewMouseDown(e);
    }
}
