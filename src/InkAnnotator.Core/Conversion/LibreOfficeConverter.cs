using System.Diagnostics;
using Microsoft.Win32;

namespace InkAnnotator.Core.Conversion;

/// <summary>
/// 调用 LibreOffice 的 soffice.exe --headless --convert-to pdf。
/// 覆盖 Office 全家桶 + ODF + RTF + HTML 等绝大多数格式，是主力转换通道。
/// </summary>
public sealed class LibreOfficeConverter : IDocumentConverter
{
    private static readonly Lazy<string?> SofficePath = new(FindSoffice, true);

    public string Name => "LibreOffice";
    public int Priority => 10;

    public IReadOnlyCollection<string> SupportedExtensions { get; } = new[]
    {
        ".doc", ".docx", ".docm", ".dot", ".dotx", ".rtf", ".odt", ".wps",
        ".xls", ".xlsx", ".xlsm", ".ods", ".csv",
        ".ppt", ".pptx", ".pps", ".ppsx", ".odp",
        ".html", ".htm", ".xml", ".epub"
    };

    public bool IsAvailable => SofficePath.Value is not null;

    public bool RequiresExternalSoftware => true;

    public static string? ExecutablePath => SofficePath.Value;

    public async Task<string> ConvertAsync(string inputPath, string outputDirectory, IProgress<string>? progress, CancellationToken ct)
    {
        var exe = SofficePath.Value
                  ?? throw new DocumentConversionException("未检测到 LibreOffice，请安装后重试（https://www.libreoffice.org/）。");

        Directory.CreateDirectory(outputDirectory);

        // 独立的用户配置目录，避免与用户已打开的 LibreOffice 实例抢占单实例锁
        var profileDir = Path.Combine(Path.GetTempPath(), "InkAnnotator", "loprofile");
        Directory.CreateDirectory(profileDir);
        var profileUri = new Uri(profileDir).AbsoluteUri;

        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = outputDirectory
        };
        psi.ArgumentList.Add($"-env:UserInstallation={profileUri}");
        psi.ArgumentList.Add("--headless");
        psi.ArgumentList.Add("--norestore");
        psi.ArgumentList.Add("--invisible");
        psi.ArgumentList.Add("--nolockcheck");
        psi.ArgumentList.Add("--nodefault");
        psi.ArgumentList.Add("--nofirststartwizard");
        psi.ArgumentList.Add("--convert-to");
        psi.ArgumentList.Add("pdf");
        psi.ArgumentList.Add("--outdir");
        psi.ArgumentList.Add(outputDirectory);
        psi.ArgumentList.Add(inputPath);

        progress?.Report($"正在通过 LibreOffice 转换 {Path.GetFileName(inputPath)} ...");

        using var proc = new Process { StartInfo = psi };
        if (!proc.Start())
            throw new DocumentConversionException("无法启动 LibreOffice 进程。");

        var stdErrTask = proc.StandardError.ReadToEndAsync(ct);
        var stdOutTask = proc.StandardOutput.ReadToEndAsync(ct);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));

        try
        {
            await proc.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TryKill(proc);
            throw new DocumentConversionException("LibreOffice 转换超时（3 分钟）。");
        }
        catch (OperationCanceledException)
        {
            TryKill(proc);
            throw;
        }

        var stderr = await stdErrTask.ConfigureAwait(false);
        _ = await stdOutTask.ConfigureAwait(false);

        var expected = Path.Combine(outputDirectory, Path.GetFileNameWithoutExtension(inputPath) + ".pdf");
        if (!File.Exists(expected))
        {
            throw new DocumentConversionException(
                $"LibreOffice 未生成 PDF（退出码 {proc.ExitCode}）。{(string.IsNullOrWhiteSpace(stderr) ? "" : "\n" + stderr.Trim())}");
        }

        return expected;
    }

    private static void TryKill(Process p)
    {
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { /* ignore */ }
    }

    private static string? FindSoffice()
    {
        // 1. 注册表
        foreach (var key in new[]
                 {
                     @"SOFTWARE\LibreOffice\UNO\InstallPath",
                     @"SOFTWARE\WOW6432Node\LibreOffice\UNO\InstallPath"
                 })
        {
            try
            {
                using var reg = Registry.LocalMachine.OpenSubKey(key);
                if (reg?.GetValue(null) is string dir && dir.Length > 0)
                {
                    var candidate = Path.Combine(dir, "soffice.exe");
                    if (File.Exists(candidate)) return candidate;
                }
            }
            catch { /* ignore */ }
        }

        // 2. 常见安装路径
        foreach (var p in new[]
                 {
                     @"C:\Program Files\LibreOffice\program\soffice.exe",
                     @"C:\Program Files (x86)\LibreOffice\program\soffice.exe"
                 })
        {
            if (File.Exists(p)) return p;
        }

        // 3. PATH
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), "soffice.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch { /* ignore */ }
        }

        return null;
    }
}
