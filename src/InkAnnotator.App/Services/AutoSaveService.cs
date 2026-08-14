using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Ink;
using System.Windows.Threading;
using InkAnnotator.Core.Documents;

namespace InkAnnotator.App.Services;

/// <summary>一次自动保存需要的全部数据，由 UI 线程组装后交给后台线程落盘。</summary>
public sealed record AutoSaveSnapshot(
    string WorkingPdfPath,
    IReadOnlyList<StrokeCollection> Strokes,
    IReadOnlyList<PageAnnotations> Annotations,
    string SourceFileName,
    string? OriginalPackagePath);

/// <summary>崩溃恢复记录，对应 autosave 目录里的一个 .json。</summary>
public sealed class AutoSaveRecord
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("sourceFileName")] public string SourceFileName { get; set; } = string.Empty;
    [JsonPropertyName("originalPackagePath")] public string? OriginalPackagePath { get; set; }
    [JsonPropertyName("savedUtc")] public DateTime SavedUtc { get; set; }
    [JsonPropertyName("pageCount")] public int PageCount { get; set; }
    [JsonPropertyName("inkStrokeCount")] public int InkStrokeCount { get; set; }
    [JsonPropertyName("annotationCount")] public int AnnotationCount { get; set; }
    /// <summary>用户已经明确选择"不恢复"，下次不再打扰。</summary>
    [JsonPropertyName("dismissed")] public bool Dismissed { get; set; }

    [JsonIgnore] public string PackagePath => AutoSaveService.PackagePathFor(Id);
    [JsonIgnore] public string RecordPath => AutoSaveService.RecordPathFor(Id);
    [JsonIgnore] public string LockPath => AutoSaveService.LockPathFor(Id);

    [JsonIgnore] public DateTime SavedLocal => SavedUtc.ToLocalTime();

    [JsonIgnore]
    public string Display =>
        $"{(string.IsNullOrEmpty(SourceFileName) ? "(未命名文档)" : SourceFileName)}" +
        $"  —  {SavedLocal:yyyy-MM-dd HH:mm:ss}，{PageCount} 页 / {InkStrokeCount} 笔" +
        (AnnotationCount > 0 ? $" / {AnnotationCount} 条文字批注" : string.Empty);
}

/// <summary>
/// 自动保存 + 崩溃恢复。
///
/// 工作方式：
///  1. 进程启动时在 autosave 目录创建 {id}.lock 并以独占方式一直持有；
///  2. 定时器每 <see cref="Interval"/> 触发一次，只在文档"脏"的时候写 {id}.ianno + {id}.json；
///  3. 正常关闭 / 手动保存成功后，删除本会话的三个文件；
///  4. 下次启动扫描目录：能独占打开 .lock 的说明宿主进程已死 —— 那就是一次崩溃残留，可恢复。
///
/// 用锁文件而不是记 PID，是为了正确处理"同时开了多个实例"的情况：
/// 活着的实例攥着自己的锁，别的实例扫描时打不开，自然就不会去抢它的数据。
/// </summary>
public sealed class AutoSaveService : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly DispatcherTimer _timer;
    private readonly string _sessionId;
    private FileStream? _lockStream;
    private Func<AutoSaveSnapshot?>? _provider;
    private bool _saving;
    private bool _disposed;

    public AutoSaveService(TimeSpan? interval = null)
    {
        Interval = interval ?? TimeSpan.FromSeconds(60);
        _sessionId = DateTime.UtcNow.ToString("yyyyMMddHHmmss") + "_" + Guid.NewGuid().ToString("N")[..8];

        Directory.CreateDirectory(RootDirectory);
        AcquireLock();

        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = Interval };
        _timer.Tick += OnTick;
    }

    public TimeSpan Interval { get; }

    /// <summary>每次成功落盘后触发（UI 线程）。</summary>
    public event EventHandler<DateTime>? Saved;

    /// <summary>落盘失败时触发，参数是错误信息（UI 线程）。</summary>
    public event EventHandler<string>? Failed;

    public static string RootDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "InkAnnotator", "autosave");

    internal static string PackagePathFor(string id) => Path.Combine(RootDirectory, id + ".ianno");
    internal static string RecordPathFor(string id) => Path.Combine(RootDirectory, id + ".json");
    internal static string LockPathFor(string id) => Path.Combine(RootDirectory, id + ".lock");

    #region 生命周期

    private void AcquireLock()
    {
        try
        {
            // FileShare.None：只要本进程活着，别的实例就打不开这个文件
            _lockStream = new FileStream(LockPathFor(_sessionId), FileMode.Create,
                FileAccess.ReadWrite, FileShare.None, 64, FileOptions.WriteThrough);
            var stamp = System.Text.Encoding.UTF8.GetBytes(
                $"{Environment.ProcessId} {DateTime.UtcNow:O}");
            _lockStream.Write(stamp, 0, stamp.Length);
            _lockStream.Flush(true);
        }
        catch
        {
            // 拿不到锁不影响主流程，只是这次会话没有崩溃保护
            _lockStream = null;
        }
    }

    /// <summary><paramref name="provider"/> 会在 UI 线程被调用；没有需要保存的东西就返回 null。</summary>
    public void Start(Func<AutoSaveSnapshot?> provider)
    {
        _provider = provider;
        _timer.Start();
    }

    public void Stop() => _timer.Stop();

    private async void OnTick(object? sender, EventArgs e) => await FlushAsync();

    /// <summary>立即执行一次自动保存（若无需保存则直接返回 false）。</summary>
    public async Task<bool> FlushAsync()
    {
        if (_disposed || _saving || _provider is null) return false;

        AutoSaveSnapshot? snapshot;
        try
        {
            // 在 UI 线程上取快照：墨迹必须在这里 Clone，之后才能安全交给后台线程
            snapshot = _provider();
        }
        catch (Exception ex)
        {
            Failed?.Invoke(this, ex.Message);
            return false;
        }

        if (snapshot is null) return false;

        _saving = true;
        try
        {
            var id = _sessionId;
            await Task.Run(() => WriteSnapshot(id, snapshot));
            Saved?.Invoke(this, DateTime.Now);
            return true;
        }
        catch (Exception ex)
        {
            // 自动保存失败绝不能打断用户书写，只上报不抛
            Failed?.Invoke(this, ex.Message);
            return false;
        }
        finally
        {
            _saving = false;
        }
    }

    private static void WriteSnapshot(string id, AutoSaveSnapshot snapshot)
    {
        Directory.CreateDirectory(RootDirectory);

        var manifest = new PackageManifest
        {
            SourceFileName = snapshot.SourceFileName,
            PageCount = snapshot.Strokes.Count
        };

        AnnotationPackage.Save(PackagePathFor(id), snapshot.WorkingPdfPath, manifest,
            snapshot.Strokes, snapshot.Annotations);

        var record = new AutoSaveRecord
        {
            Id = id,
            SourceFileName = snapshot.SourceFileName,
            OriginalPackagePath = snapshot.OriginalPackagePath,
            SavedUtc = DateTime.UtcNow,
            PageCount = snapshot.Strokes.Count,
            InkStrokeCount = snapshot.Strokes.Sum(s => s.Count),
            AnnotationCount = snapshot.Annotations.Sum(a => a.Notes.Count + a.Stamps.Count)
        };

        // 记录文件也走 tmp + 原子替换，避免崩在写一半的时候留下坏 json
        var tmp = RecordPathFor(id) + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(record, JsonOptions));
        File.Move(tmp, RecordPathFor(id), overwrite: true);
    }

    /// <summary>文档已被用户正式保存或关闭，本会话的自动保存数据不再需要。</summary>
    public void ClearCurrentSession()
    {
        TryDelete(PackagePathFor(_sessionId));
        TryDelete(RecordPathFor(_sessionId));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _timer.Stop();
        _timer.Tick -= OnTick;

        ClearCurrentSession();

        try { _lockStream?.Dispose(); } catch { /* ignore */ }
        _lockStream = null;
        TryDelete(LockPathFor(_sessionId));
    }

    #endregion

    #region 恢复扫描

    /// <summary>
    /// 找出所有"宿主进程已经不在了"的自动保存记录，按时间新到旧排列。
    /// </summary>
    public static IReadOnlyList<AutoSaveRecord> FindRecoverable()
    {
        var result = new List<AutoSaveRecord>();
        if (!Directory.Exists(RootDirectory)) return result;

        foreach (var jsonPath in SafeEnumerate(RootDirectory, "*.json"))
        {
            AutoSaveRecord? record;
            try
            {
                record = JsonSerializer.Deserialize<AutoSaveRecord>(File.ReadAllText(jsonPath));
            }
            catch
            {
                continue;   // 坏掉的记录直接跳过，让保留期去清理
            }

            if (record is null || string.IsNullOrEmpty(record.Id)) continue;
            if (record.Dismissed) continue;

            // 包体不在了就没恢复价值，顺手清掉记录
            if (!File.Exists(record.PackagePath))
            {
                TryDelete(jsonPath);
                TryDelete(record.LockPath);
                continue;
            }

            if (IsSessionAlive(record.LockPath)) continue;   // 有实例正开着，不碰

            result.Add(record);
        }

        return result.OrderByDescending(r => r.SavedUtc).ToList();
    }

    /// <summary>能独占打开锁文件 = 宿主进程已经退出。</summary>
    private static bool IsSessionAlive(string lockPath)
    {
        if (!File.Exists(lockPath)) return false;   // 没锁文件，视为已死
        try
        {
            using var _ = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException)
        {
            return true;    // 打不开 = 被别的活进程占着
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>用户选择了"不恢复"：留着文件但不再提示，等保留期到了自动清。</summary>
    public static void Dismiss(AutoSaveRecord record)
    {
        try
        {
            record.Dismissed = true;
            File.WriteAllText(record.RecordPath, JsonSerializer.Serialize(record, JsonOptions));
        }
        catch { /* ignore */ }
    }

    public static void Discard(AutoSaveRecord record)
    {
        TryDelete(record.PackagePath);
        TryDelete(record.RecordPath);
        TryDelete(record.LockPath);
    }

    /// <summary>清理超过保留期的残留（默认 7 天）。活着的会话不会被误删。</summary>
    public static void PurgeExpired(TimeSpan? retention = null)
    {
        var keep = retention ?? TimeSpan.FromDays(7);
        if (!Directory.Exists(RootDirectory)) return;

        foreach (var jsonPath in SafeEnumerate(RootDirectory, "*.json"))
        {
            try
            {
                var record = JsonSerializer.Deserialize<AutoSaveRecord>(File.ReadAllText(jsonPath));
                if (record is null) { TryDelete(jsonPath); continue; }
                if (DateTime.UtcNow - record.SavedUtc <= keep) continue;
                if (IsSessionAlive(record.LockPath)) continue;
                Discard(record);
            }
            catch { /* ignore */ }
        }

        // 孤儿锁文件：没有对应 json，且能独占打开
        foreach (var lockPath in SafeEnumerate(RootDirectory, "*.lock"))
        {
            var id = Path.GetFileNameWithoutExtension(lockPath);
            if (File.Exists(RecordPathFor(id))) continue;
            if (IsSessionAlive(lockPath)) continue;
            TryDelete(lockPath);
            TryDelete(PackagePathFor(id));
        }
    }

    #endregion

    private static IEnumerable<string> SafeEnumerate(string dir, string pattern)
    {
        try { return Directory.EnumerateFiles(dir, pattern).ToList(); }
        catch { return Array.Empty<string>(); }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* 被占用就留着，下次再清 */ }
    }
}
