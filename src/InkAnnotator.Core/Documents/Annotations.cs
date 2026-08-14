using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Media;

namespace InkAnnotator.Core.Documents;

/// <summary>
/// 图章种类。全部以矢量几何绘制（汉字也转成路径），因此屏幕 / 打印 / PDF 三处
/// 用同一份几何数据，不依赖目标环境是否装了对应字体。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum StampKind
{
    Check,        // ✓ 对
    Cross,        // ✗ 错
    Question,     // ？ 存疑
    Circle,       // ○ 圈出
    Star,         // ★ 加星
    Triangle,     // △ 半对
    Exclamation,  // ！ 注意
    Excellent,    // 优
    Good,         // 良
    Reviewed,     // 阅
    Correct       // 订正
}

/// <summary>Color ⇄ "#AARRGGBB"。直接序列化 Color 结构体会展开成一堆 byte，可读性差且体积大。</summary>
public sealed class ColorHexJsonConverter : JsonConverter<Color>
{
    public override Color Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var s = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
        if (string.IsNullOrWhiteSpace(s)) return Colors.Black;
        try { return (Color)ColorConverter.ConvertFromString(s)!; }
        catch { return Colors.Black; }
    }

    public override void Write(Utf8JsonWriter writer, Color value, JsonSerializerOptions options)
        => writer.WriteStringValue($"#{value.A:X2}{value.R:X2}{value.G:X2}{value.B:X2}");
}

/// <summary>
/// 批注对象基类。坐标单位与 InkCanvas 一致（1/96 英寸，页面左上角为原点），
/// 与缩放级别无关 —— 和墨迹共用同一套坐标系是后续导出 / 打印能对齐的前提。
/// </summary>
public abstract class AnnotationBase : INotifyPropertyChanged
{
    private double _x;
    private double _y;

    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    protected bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    [JsonPropertyName("x")] public double X { get => _x; set => SetField(ref _x, value); }
    [JsonPropertyName("y")] public double Y { get => _y; set => SetField(ref _y, value); }
}

/// <summary>打字批注框。X/Y 为左上角。</summary>
public sealed class TextNote : AnnotationBase
{
    private double _width = 240;
    private double _height = 96;
    private string _text = string.Empty;
    private double _fontSize = 14;
    private string _fontFamily = "Microsoft YaHei";
    private bool _bold;
    private Color _foreground = Color.FromRgb(0x20, 0x24, 0x28);
    private Color _background = Color.FromArgb(0xF0, 0xFF, 0xF7, 0xC8);
    private Color _borderColor = Color.FromArgb(0xFF, 0xE0, 0xB0, 0x3C);

    [JsonPropertyName("w")] public double Width { get => _width; set => SetField(ref _width, value); }
    [JsonPropertyName("h")] public double Height { get => _height; set => SetField(ref _height, value); }
    [JsonPropertyName("text")] public string Text { get => _text; set => SetField(ref _text, value ?? string.Empty); }
    [JsonPropertyName("fontSize")] public double FontSize { get => _fontSize; set => SetField(ref _fontSize, value); }
    [JsonPropertyName("fontFamily")] public string FontFamily { get => _fontFamily; set => SetField(ref _fontFamily, string.IsNullOrWhiteSpace(value) ? "Microsoft YaHei" : value); }
    [JsonPropertyName("bold")] public bool Bold { get => _bold; set => SetField(ref _bold, value); }

    [JsonPropertyName("fg")]
    [JsonConverter(typeof(ColorHexJsonConverter))]
    public Color Foreground { get => _foreground; set => SetField(ref _foreground, value); }

    [JsonPropertyName("bg")]
    [JsonConverter(typeof(ColorHexJsonConverter))]
    public Color Background { get => _background; set => SetField(ref _background, value); }

    [JsonPropertyName("border")]
    [JsonConverter(typeof(ColorHexJsonConverter))]
    public Color BorderColor { get => _borderColor; set => SetField(ref _borderColor, value); }

    /// <summary>文字与边框之间的内边距（逻辑单位），渲染 / 导出 / 打印共用。</summary>
    [JsonIgnore] public const double Padding = 7;

    /// <summary>顶部拖动条高度，正文文字要从这里往下排。</summary>
    [JsonIgnore] public const double HeaderHeight = 18;

    public TextNote Clone() => new()
    {
        X = X, Y = Y, Width = Width, Height = Height,
        Text = Text, FontSize = FontSize, FontFamily = FontFamily, Bold = Bold,
        Foreground = Foreground, Background = Background, BorderColor = BorderColor
    };
}

/// <summary>图章。X/Y 为外接正方形左上角，Size 为边长。</summary>
public sealed class StampNote : AnnotationBase
{
    private StampKind _kind = StampKind.Check;
    private double _size = 42;
    private Color _color = Color.FromRgb(0xD3, 0x2F, 0x2F);

    [JsonPropertyName("kind")] public StampKind Kind { get => _kind; set => SetField(ref _kind, value); }
    [JsonPropertyName("size")] public double Size { get => _size; set => SetField(ref _size, value); }

    [JsonPropertyName("color")]
    [JsonConverter(typeof(ColorHexJsonConverter))]
    public Color Color { get => _color; set => SetField(ref _color, value); }

    public StampNote Clone() => new() { X = X, Y = Y, Kind = Kind, Size = Size, Color = Color };
}

/// <summary>一页上的非墨迹批注，对应 .ianno 包里的 notes/page_NNNN.json。</summary>
public sealed class PageAnnotations
{
    [JsonPropertyName("notes")] public List<TextNote> Notes { get; set; } = new();
    [JsonPropertyName("stamps")] public List<StampNote> Stamps { get; set; } = new();

    [JsonIgnore] public bool IsEmpty => Notes.Count == 0 && Stamps.Count == 0;

    public PageAnnotations Clone() => new()
    {
        Notes = Notes.Select(n => n.Clone()).ToList(),
        Stamps = Stamps.Select(s => s.Clone()).ToList()
    };
}
