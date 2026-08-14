namespace InkAnnotator.Core.Conversion;

/// <summary>
/// 统一入口：根据扩展名挑选可用的转换器，按优先级依次尝试，全部失败才抛错。
///
/// 转换器分两类：
///
/// * <b>内建</b>（PDF 直通 / 图片 / 纯文本）—— 纯托管实现，永远可用，构成程序的核心能力。
/// * <b>可选</b>（LibreOffice / Microsoft Office）—— 依赖本机另外安装的软件，
///   探测到就自动启用，探测不到就当这些格式不支持。
///
/// 后者刻意做成"可选增强"而不是硬依赖：没装 LibreOffice 的机器上，程序依然能
/// 完整地打开 PDF、图片、文本并批注导出，不会退化成一个打不开任何东西的空壳。
/// 文件对话框的筛选器、错误提示全部按 <see cref="OfficeSupportAvailable"/> 动态生成，
/// 不再无条件宣传自己能打开 docx。
/// </summary>
public sealed class DocumentConversionService
{
    /// <summary>批注工程扩展名。写在这里是为了让筛选器生成不必反向依赖 Documents 命名空间。</summary>
    private const string AnnotationExtension = ".ianno";

    private readonly List<IDocumentConverter> _converters;

    public DocumentConversionService(IEnumerable<IDocumentConverter>? converters = null)
    {
        _converters = (converters ?? new IDocumentConverter[]
        {
            new PdfPassthroughConverter(),
            new ImageToPdfConverter(),
            new PlainTextToPdfConverter(),
            new LibreOfficeConverter(),
            new OfficeInteropConverter()
        }).ToList();
    }

    public IReadOnlyList<IDocumentConverter> Converters => _converters;

    /// <summary>当前环境下真正能打开的扩展名集合。</summary>
    public IReadOnlyCollection<string> SupportedExtensions =>
        Collect(_converters.Where(c => c.IsAvailable));

    /// <summary>不依赖任何外部软件、永远能打开的扩展名。</summary>
    public IReadOnlyCollection<string> BuiltInExtensions =>
        Collect(_converters.Where(c => !c.RequiresExternalSoftware && c.IsAvailable));

    /// <summary>需要外部软件、当前这台机器上恰好可用的扩展名。</summary>
    public IReadOnlyCollection<string> OptionalExtensions =>
        Collect(_converters.Where(c => c.RequiresExternalSoftware && c.IsAvailable));

    /// <summary>Office 文档（docx / xlsx / pptx 等）当前是否可以打开。</summary>
    public bool OfficeSupportAvailable =>
        _converters.Any(c => c.RequiresExternalSoftware && c.IsAvailable);

    /// <summary>提供 Office 转换的组件名，用于"关于"窗口和状态提示。</summary>
    public string OfficeSupportProvider
    {
        get
        {
            var names = _converters
                .Where(c => c.RequiresExternalSoftware && c.IsAvailable)
                .OrderBy(c => c.Priority)
                .Select(c => c.Name)
                .ToArray();
            return names.Length == 0 ? "未安装" : string.Join(" / ", names);
        }
    }

    /// <summary>没有 Office 支持时给用户看的说明，措辞按"可选增强"来。</summary>
    public const string OfficeSupportHint =
        "打开 Word / Excel / PowerPoint 需要本机装有 LibreOffice 或 Microsoft Office。\n" +
        "程序会自动探测，装好后重新启动即可使用。\n\n" +
        "PDF、图片、文本文件不需要任何附加组件，始终可用。\n\n" +
        "LibreOffice 免费下载：https://www.libreoffice.org/";

    private static IReadOnlyCollection<string> Collect(IEnumerable<IDocumentConverter> converters) =>
        converters.SelectMany(c => c.SupportedExtensions)
                  .Distinct(StringComparer.OrdinalIgnoreCase)
                  .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                  .ToArray();

    /// <summary>
    /// 生成 OpenFileDialog 用的 Filter 字符串。
    /// 只列当前真能打开的类型 —— 让用户挑一个注定报错的 docx 是最差的第一印象。
    /// </summary>
    public string BuildOpenFileFilter()
    {
        var available = new HashSet<string>(SupportedExtensions, StringComparer.OrdinalIgnoreCase);

        var groups = new (string Label, string[] Extensions)[]
        {
            ("PDF 文档",   new[] { ".pdf" }),
            ("图片",       new[] { ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff", ".gif", ".webp" }),
            ("文本",       new[] { ".txt", ".md", ".log", ".csv" }),
            ("Word 文档",  new[] { ".doc", ".docx", ".docm", ".rtf", ".odt", ".wps" }),
            ("Excel 表格", new[] { ".xls", ".xlsx", ".xlsm", ".ods" }),
            ("PowerPoint", new[] { ".ppt", ".pptx", ".ppsx", ".odp" })
        };

        var parts = new List<string>();
        var everything = new List<string> { "*" + AnnotationExtension };

        foreach (var (label, extensions) in groups)
        {
            var usable = extensions.Where(available.Contains).Select(e => "*" + e).ToArray();
            if (usable.Length == 0) continue;

            var pattern = string.Join(";", usable);
            parts.Add($"{label} ({pattern})|{pattern}");
            everything.AddRange(usable);
        }

        parts.Insert(0, $"所有支持的文档|{string.Join(";", everything.Distinct(StringComparer.OrdinalIgnoreCase))}");
        parts.Insert(1, $"批注工程 (*{AnnotationExtension})|*{AnnotationExtension}");
        parts.Add("所有文件 (*.*)|*.*");

        return string.Join("|", parts);
    }

    public bool IsSupported(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return _converters.Any(c => c.IsAvailable && c.SupportedExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 这个扩展名本身认得，只是缺外部软件？
    /// 用来区分"格式不支持"和"格式支持但缺可选组件"两种失败 —— 提示文案完全不同。
    /// </summary>
    public bool NeedsOptionalSoftware(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        var candidates = _converters
            .Where(c => c.SupportedExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
            .ToList();

        return candidates.Count > 0 && candidates.All(c => c.RequiresExternalSoftware && !c.IsAvailable);
    }

    public async Task<string> ConvertToPdfAsync(string inputPath, string outputDirectory,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (!File.Exists(inputPath))
            throw new FileNotFoundException("找不到文件", inputPath);

        var ext = Path.GetExtension(inputPath).ToLowerInvariant();
        var candidates = _converters
            .Where(c => c.SupportedExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
            .OrderBy(c => c.Priority)
            .ToList();

        if (candidates.Count == 0)
            throw new DocumentConversionException($"暂不支持的文件类型：{ext}");

        var available = candidates.Where(c => c.IsAvailable).ToList();
        if (available.Count == 0)
            throw new MissingConverterException(ext);

        var errors = new List<string>();
        foreach (var converter in available)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var pdf = await converter.ConvertAsync(inputPath, outputDirectory, progress, ct).ConfigureAwait(false);
                if (File.Exists(pdf)) return pdf;
                errors.Add($"[{converter.Name}] 未产出文件");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                errors.Add($"[{converter.Name}] {ex.Message}");
            }
        }

        throw new DocumentConversionException("文档转换失败：\n" + string.Join("\n", errors));
    }
}
