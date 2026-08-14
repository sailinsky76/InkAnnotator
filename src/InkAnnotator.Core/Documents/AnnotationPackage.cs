using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Ink;

namespace InkAnnotator.Core.Documents;

public sealed class PackageManifest
{
    [JsonPropertyName("formatVersion")] public int FormatVersion { get; set; } = 2;
    [JsonPropertyName("sourceFileName")] public string SourceFileName { get; set; } = string.Empty;
    [JsonPropertyName("pageCount")] public int PageCount { get; set; }
    [JsonPropertyName("createdUtc")] public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    [JsonPropertyName("modifiedUtc")] public DateTime ModifiedUtc { get; set; } = DateTime.UtcNow;
    [JsonPropertyName("appVersion")] public string AppVersion { get; set; } = "1.0";
}

public sealed record LoadedPackage(
    PackageManifest Manifest,
    string PdfPath,
    IReadOnlyList<StrokeCollection> Strokes,
    IReadOnlyList<PageAnnotations> Annotations);

/// <summary>
/// .ianno = 一个 zip：
///   manifest.json
///   document.pdf          （转换后的统一 PDF）
///   ink/page_0001.isf ...  （每页墨迹，ISF 二进制格式，保留压感/笔宽/颜色）
///   notes/page_0001.json ...（每页的文字批注框与图章，纯文本便于排错与迁移）
///
/// formatVersion 1 只有 ink/，2 起增加 notes/。读旧包时 notes 缺失即视为空，向后兼容。
/// </summary>
public static class AnnotationPackage
{
    public const string Extension = ".ianno";
    private const string ManifestEntry = "manifest.json";
    private const string PdfEntry = "document.pdf";
    private const string InkPrefix = "ink/page_";
    private const string NotesPrefix = "notes/page_";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static void Save(string packagePath, string pdfPath, PackageManifest manifest,
        IReadOnlyList<StrokeCollection> strokesPerPage,
        IReadOnlyList<PageAnnotations>? annotationsPerPage = null)
    {
        manifest.PageCount = strokesPerPage.Count;
        manifest.ModifiedUtc = DateTime.UtcNow;

        var dir = Path.GetDirectoryName(packagePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        // 先写临时文件再原子替换，避免保存中途崩溃损坏原工程
        var temp = packagePath + ".tmp";
        if (File.Exists(temp)) File.Delete(temp);

        using (var fs = File.Create(temp))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            var manifestEntry = zip.CreateEntry(ManifestEntry, CompressionLevel.Optimal);
            using (var ms = manifestEntry.Open())
            {
                var json = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions);
                ms.Write(json, 0, json.Length);
            }

            var pdfEntry = zip.CreateEntry(PdfEntry, CompressionLevel.Fastest); // PDF 已经压过，别浪费时间
            using (var es = pdfEntry.Open())
            using (var src = File.OpenRead(pdfPath))
                src.CopyTo(es);

            for (var i = 0; i < strokesPerPage.Count; i++)
            {
                var strokes = strokesPerPage[i];
                if (strokes.Count == 0) continue;

                var entry = zip.CreateEntry($"{InkPrefix}{i + 1:D4}.isf", CompressionLevel.Optimal);
                using var es = entry.Open();
                using var buffer = new MemoryStream();
                strokes.Save(buffer);
                buffer.Position = 0;
                buffer.CopyTo(es);
            }

            if (annotationsPerPage is not null)
            {
                for (var i = 0; i < annotationsPerPage.Count; i++)
                {
                    var annotations = annotationsPerPage[i];
                    if (annotations is null || annotations.IsEmpty) continue;

                    var entry = zip.CreateEntry($"{NotesPrefix}{i + 1:D4}.json", CompressionLevel.Optimal);
                    using var es = entry.Open();
                    var json = JsonSerializer.SerializeToUtf8Bytes(annotations, JsonOptions);
                    es.Write(json, 0, json.Length);
                }
            }
        }

        // 原子替换：不存在"旧文件已删、新文件未就位"的窗口期。
        // 自动保存每分钟都会走这里，崩在窗口期就等于恢复数据丢失。
        File.Move(temp, packagePath, overwrite: true);
    }

    public static LoadedPackage Load(string packagePath, string workDirectory)
    {
        Directory.CreateDirectory(workDirectory);

        using var zip = ZipFile.OpenRead(packagePath);

        var manifestEntry = zip.GetEntry(ManifestEntry)
                            ?? throw new InvalidDataException("批注工程缺少 manifest.json。");
        PackageManifest manifest;
        using (var ms = manifestEntry.Open())
        using (var reader = new StreamReader(ms, Encoding.UTF8))
        {
            manifest = JsonSerializer.Deserialize<PackageManifest>(reader.ReadToEnd())
                       ?? throw new InvalidDataException("manifest.json 解析失败。");
        }

        var pdfEntry = zip.GetEntry(PdfEntry)
                       ?? throw new InvalidDataException("批注工程缺少 document.pdf。");
        var pdfPath = Path.Combine(workDirectory, "document.pdf");
        using (var es = pdfEntry.Open())
        using (var fs = File.Create(pdfPath))
            es.CopyTo(fs);

        var strokes = new List<StrokeCollection>();
        var annotations = new List<PageAnnotations>();
        for (var i = 0; i < manifest.PageCount; i++)
        {
            strokes.Add(new StrokeCollection());
            annotations.Add(new PageAnnotations());
        }

        foreach (var entry in zip.Entries)
        {
            if (!entry.FullName.StartsWith(InkPrefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (!entry.FullName.EndsWith(".isf", StringComparison.OrdinalIgnoreCase)) continue;

            var numberPart = Path.GetFileNameWithoutExtension(entry.FullName).Replace("page_", "");
            if (!int.TryParse(numberPart, out var pageNumber)) continue;

            var index = pageNumber - 1;
            while (strokes.Count <= index) strokes.Add(new StrokeCollection());

            using var es = entry.Open();
            using var buffer = new MemoryStream();
            es.CopyTo(buffer);
            buffer.Position = 0;
            try { strokes[index] = new StrokeCollection(buffer); }
            catch { strokes[index] = new StrokeCollection(); }
        }

        foreach (var entry in zip.Entries)
        {
            if (!entry.FullName.StartsWith(NotesPrefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (!entry.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;

            var numberPart = Path.GetFileNameWithoutExtension(entry.FullName).Replace("page_", "");
            if (!int.TryParse(numberPart, out var pageNumber)) continue;

            var index = pageNumber - 1;
            while (annotations.Count <= index) annotations.Add(new PageAnnotations());
            while (strokes.Count <= index) strokes.Add(new StrokeCollection());

            try
            {
                using var es = entry.Open();
                using var reader = new StreamReader(es, Encoding.UTF8);
                annotations[index] = JsonSerializer.Deserialize<PageAnnotations>(reader.ReadToEnd())
                                     ?? new PageAnnotations();
            }
            catch
            {
                // 单页批注解析失败不该拖垮整个工程，丢这一页就好
                annotations[index] = new PageAnnotations();
            }
        }

        while (annotations.Count < strokes.Count) annotations.Add(new PageAnnotations());

        return new LoadedPackage(manifest, pdfPath, strokes, annotations);
    }
}
