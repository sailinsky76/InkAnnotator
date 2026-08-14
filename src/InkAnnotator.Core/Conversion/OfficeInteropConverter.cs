using System.Runtime.InteropServices;

namespace InkAnnotator.Core.Conversion;

/// <summary>
/// 后备通道：本机装了 Microsoft Office 时通过 COM 后期绑定导出 PDF。
/// 用 dynamic 调用，避免引入 Interop 程序集依赖。
/// </summary>
public sealed class OfficeInteropConverter : IDocumentConverter
{
    public string Name => "Microsoft Office";
    public int Priority => 20;   // 优先级低于 LibreOffice

    public IReadOnlyCollection<string> SupportedExtensions { get; } = new[]
    {
        ".doc", ".docx", ".docm", ".rtf",
        ".xls", ".xlsx", ".xlsm", ".csv",
        ".ppt", ".pptx"
    };

    public bool IsAvailable =>
        HasProgId("Word.Application") || HasProgId("Excel.Application") || HasProgId("PowerPoint.Application");

    public bool RequiresExternalSoftware => true;

    private static bool HasProgId(string progId)
    {
        try { return Type.GetTypeFromProgID(progId) is not null; }
        catch { return false; }
    }

    public Task<string> ConvertAsync(string inputPath, string outputDirectory, IProgress<string>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(outputDirectory);
        var output = Path.Combine(outputDirectory, Path.GetFileNameWithoutExtension(inputPath) + ".pdf");
        var ext = Path.GetExtension(inputPath).ToLowerInvariant();

        // COM 必须在 STA 线程上调用
        return RunStaAsync(() =>
        {
            progress?.Report($"正在通过 Microsoft Office 转换 {Path.GetFileName(inputPath)} ...");
            switch (ext)
            {
                case ".doc":
                case ".docx":
                case ".docm":
                case ".rtf":
                    ConvertWithWord(inputPath, output);
                    break;
                case ".xls":
                case ".xlsx":
                case ".xlsm":
                case ".csv":
                    ConvertWithExcel(inputPath, output);
                    break;
                case ".ppt":
                case ".pptx":
                    ConvertWithPowerPoint(inputPath, output);
                    break;
                default:
                    throw new DocumentConversionException($"Office 通道不支持扩展名 {ext}");
            }

            if (!File.Exists(output))
                throw new DocumentConversionException("Microsoft Office 未生成 PDF 文件。");

            return output;
        }, ct);
    }

    private static Task<string> RunStaAsync(Func<string> work, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                tcs.TrySetResult(work());
            }
            catch (OperationCanceledException) { tcs.TrySetCanceled(ct); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return tcs.Task;
    }

    private static void ConvertWithWord(string input, string output)
    {
        dynamic? app = null, docs = null, doc = null;
        try
        {
            app = CreateComObject("Word.Application");
            app.Visible = false;
            app.DisplayAlerts = 0;
            docs = app.Documents;
            doc = docs.Open(FileName: input, ReadOnly: true, AddToRecentFiles: false, Visible: false);
            doc.ExportAsFixedFormat(OutputFileName: output, ExportFormat: 17); // wdExportFormatPDF
        }
        finally
        {
            TryInvoke(() => { if (doc is not null) doc.Close(0); });
            TryInvoke(() => { if (app is not null) app.Quit(0); });
            Release(doc); Release(docs); Release(app);
        }
    }

    private static void ConvertWithExcel(string input, string output)
    {
        dynamic? app = null, books = null, book = null;
        try
        {
            app = CreateComObject("Excel.Application");
            app.Visible = false;
            app.DisplayAlerts = false;
            books = app.Workbooks;
            book = books.Open(input, ReadOnly: true);
            book.ExportAsFixedFormat(0, output); // xlTypePDF
        }
        finally
        {
            TryInvoke(() => { if (book is not null) book.Close(false); });
            TryInvoke(() => { if (app is not null) app.Quit(); });
            Release(book); Release(books); Release(app);
        }
    }

    private static void ConvertWithPowerPoint(string input, string output)
    {
        dynamic? app = null, presentations = null, pres = null;
        try
        {
            app = CreateComObject("PowerPoint.Application");
            presentations = app.Presentations;
            // PowerPoint 不允许 Visible=false 打开，这里用 WithWindow:=false
            pres = presentations.Open(input, ReadOnly: -1, Untitled: 0, WithWindow: 0);
            pres.SaveAs(output, 32); // ppSaveAsPDF
        }
        finally
        {
            TryInvoke(() => { if (pres is not null) pres.Close(); });
            TryInvoke(() => { if (app is not null) app.Quit(); });
            Release(pres); Release(presentations); Release(app);
        }
    }

    private static dynamic CreateComObject(string progId)
    {
        var type = Type.GetTypeFromProgID(progId)
                   ?? throw new DocumentConversionException($"本机未安装 {progId}。");
        return Activator.CreateInstance(type)
               ?? throw new DocumentConversionException($"无法创建 {progId} 实例。");
    }

    private static void TryInvoke(Action action)
    {
        try { action(); } catch { /* ignore */ }
    }

    private static void Release(object? comObject)
    {
        try
        {
            if (comObject is not null && Marshal.IsComObject(comObject))
                Marshal.FinalReleaseComObject(comObject);
        }
        catch { /* ignore */ }
    }
}
