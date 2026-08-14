using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using InkAnnotator.Core.Documents;

namespace InkAnnotator.App.Converters;

/// <summary>枚举 == 参数 → true，用于工具栏单选按钮。</summary>
public sealed class EnumToBooleanConverter : IValueConverter
{
    /// <summary>
    /// 参数支持逗号分隔的多个枚举名，命中任意一个即为 true。
    /// 「橡皮」在界面上是一个按钮，底下对应 EraseByStroke / EraseByPoint 两个值，靠的就是这个。
    /// </summary>
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is null || parameter is null) return false;

        var current = value.ToString();
        foreach (var name in parameter.ToString()!.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (string.Equals(current, name.Trim(), StringComparison.Ordinal)) return true;
        }
        return false;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not true || parameter is null) return Binding.DoNothing;

        // 多值时回写第一个：点「橡皮」默认进整笔擦，具体模式由上下文栏再选
        var first = parameter.ToString()!.Split(',', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
        if (string.IsNullOrEmpty(first)) return Binding.DoNothing;

        try { return Enum.Parse(targetType, first); }
        catch { return Binding.DoNothing; }
    }
}

public sealed class ColorToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is Color c ? new SolidColorBrush(c) : Brushes.Transparent;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is SolidColorBrush b ? b.Color : Colors.Black;
}

public sealed class NullToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var isNull = value is null;
        if (Invert) isNull = !isNull;
        return isNull ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

/// <summary>ConverterParameter 传 "Invert" 即可反转。</summary>
public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var flag = value is true;
        if (string.Equals(parameter as string, "Invert", StringComparison.OrdinalIgnoreCase))
            flag = !flag;
        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is Visibility.Visible;
}

public sealed class ZoomPercentConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is double d ? $"{d * 100:0}%" : "100%";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

/// <summary>
/// 枚举值属于 ConverterParameter 列出的若干项之一 → Visible。
/// 参数用逗号分隔，例如 "Pen,Highlighter"。工具栏的上下文选项区靠它切换。
/// </summary>
public sealed class EnumToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is null || parameter is null) return Visibility.Collapsed;

        var current = value.ToString();
        foreach (var name in parameter.ToString()!.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (string.Equals(current, name.Trim(), StringComparison.Ordinal))
                return Visibility.Visible;
        }
        return Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

/// <summary>StampKind → 归一化矢量几何（已 Freeze，可安全共享）。</summary>
public sealed class StampGeometryConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is StampKind kind ? StampLibrary.GetGeometry(kind) : null;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

/// <summary>
/// value / parameter。图章几何统一画在 100×100 盒里，绘制时按 Size/100 缩放，
/// 屏幕、打印、PDF 三处用的是同一条规则。
/// </summary>
public sealed class DivideConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not double v) return 1.0;
        var divisor = 1.0;
        if (parameter is not null) double.TryParse(parameter.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out divisor);
        return Math.Abs(divisor) < 1e-9 ? 1.0 : v / divisor;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

/// <summary>Bold 标记 → FontWeight。</summary>
public sealed class BoolToFontWeightConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is true ? FontWeights.Bold : FontWeights.Normal;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is FontWeight w && w == FontWeights.Bold;
}

/// <summary>批注计数 → 徽标文字。超过 99 就不再精确显示，省得把缩略图撑变形。</summary>
public sealed class AnnotationBadgeConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is int n ? (n > 99 ? "99+" : n.ToString(CultureInfo.InvariantCulture)) : string.Empty;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

/// <summary>
/// bool → GridLength，用于折叠缩略图栏。ConverterParameter 是展开时的宽度。
/// </summary>
public sealed class BoolToGridLengthConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not true) return new GridLength(0);

        var width = 184.0;
        if (parameter is not null)
            double.TryParse(parameter.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out width);

        return new GridLength(width);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}
