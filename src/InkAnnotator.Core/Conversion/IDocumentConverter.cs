namespace InkAnnotator.Core.Conversion;

public interface IDocumentConverter
{
    /// <summary>该转换器支持的扩展名（含点，小写）。</summary>
    IReadOnlyCollection<string> SupportedExtensions { get; }

    /// <summary>转换器可用性（例如 LibreOffice 是否已安装）。</summary>
    bool IsAvailable { get; }

    /// <summary>
    /// 是否依赖本机另外安装的软件。
    /// true 的转换器提供的是"可选增强"：装了才有，没装不影响程序的核心功能，
    /// 也不会出现在文件对话框的筛选器里。上架商店时这类依赖必须在描述开头披露。
    /// </summary>
    bool RequiresExternalSoftware => false;

    /// <summary>越小优先级越高。</summary>
    int Priority { get; }

    string Name { get; }

    /// <summary>把 <paramref name="inputPath"/> 转成 PDF，返回生成的 PDF 完整路径。</summary>
    Task<string> ConvertAsync(string inputPath, string outputDirectory, IProgress<string>? progress, CancellationToken ct);
}

public class DocumentConversionException : Exception
{
    public DocumentConversionException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// 格式本身认得，但提供该格式转换的可选组件没装。
/// 单独一个类型，是为了让 UI 能把它和"真的转换失败"区分开：
/// 前者要给一条安装指引，后者要报错误详情。
/// </summary>
public sealed class MissingConverterException : DocumentConversionException
{
    public MissingConverterException(string extension)
        : base($"打开 {extension} 文件需要 LibreOffice 或 Microsoft Office 支持，当前均未检测到。")
    {
        Extension = extension;
    }

    public string Extension { get; }
}
