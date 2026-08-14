using PdfSharp.Fonts;

namespace InkAnnotator.Core.Fonts;

/// <summary>
/// PdfSharp 6.x 在非 GDI 环境下不会自动查找系统字体，需要自行提供字体字节流。
/// 这里从 C:\Windows\Fonts 中挑一个支持中文的 TTF（.ttc 集合文件 PdfSharp 支持不佳，故排除）。
/// </summary>
public sealed class WindowsFontResolver : IFontResolver
{
    public const string DefaultFace = "InkAnnotator#Default";

    private static readonly string[] Candidates =
    {
        "simhei.ttf",   // 黑体，覆盖中日韩
        "simkai.ttf",   // 楷体
        "simfang.ttf",  // 仿宋
        "msyh.ttf",     // 部分系统上存在的微软雅黑 TTF
        "arial.ttf",
        "segoeui.ttf"
    };

    private static readonly object Gate = new();
    private static byte[]? _cached;

    private static bool _installed;

    /// <summary>进程内只需注册一次。</summary>
    public static void EnsureInstalled()
    {
        lock (Gate)
        {
            if (_installed) return;
            GlobalFontSettings.FontResolver = new WindowsFontResolver();
            _installed = true;
        }
    }

    public FontResolverInfo? ResolveTypeface(string familyName, bool isBold, bool isItalic)
        => new FontResolverInfo(DefaultFace);

    public byte[]? GetFont(string faceName)
    {
        lock (Gate)
        {
            if (_cached is not null) return _cached;

            var fontDir = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
            foreach (var name in Candidates)
            {
                var path = Path.Combine(fontDir, name);
                if (File.Exists(path))
                {
                    _cached = File.ReadAllBytes(path);
                    return _cached;
                }
            }

            // 兜底：目录内任意一个 ttf
            if (Directory.Exists(fontDir))
            {
                var any = Directory.EnumerateFiles(fontDir, "*.ttf").FirstOrDefault();
                if (any is not null)
                {
                    _cached = File.ReadAllBytes(any);
                    return _cached;
                }
            }

            throw new FileNotFoundException("未能在系统字体目录中找到可用的 TTF 字体。");
        }
    }
}
