using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using PromptDrawer.Models;

namespace PromptDrawer.Services;

public sealed class PromptStore : IDisposable
{
    public string BaseDir { get; }
    public string DataDir { get; }
    public string PromptsPath { get; }
    public string SettingsPath { get; }
    public string ScriptsDir { get; }

    private readonly object _sync = new();
    private readonly object _timerLock = new();
    private readonly Mutex _crossProcessMutex;
    private readonly FileSystemWatcher _watcher;
    private string _lastSelfWriteHash = string.Empty;
    private Timer? _debounceTimer;
    private bool _disposed;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true
    };

    public event Action? ExternalDataChanged;
    public event Action<string>? StoreWarning;

    public PromptStore(string baseDir)
    {
        BaseDir = baseDir;
        DataDir = Path.Combine(baseDir, "data");
        ScriptsDir = Path.Combine(baseDir, "scripts");
        PromptsPath = Path.Combine(DataDir, "prompts.json");
        SettingsPath = Path.Combine(DataDir, "settings.json");

        Directory.CreateDirectory(DataDir);
        _crossProcessMutex = new Mutex(false, "Local\\HajimiPromptDrawerStoreLock");

        _watcher = new FileSystemWatcher(DataDir, "prompts.json")
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
            EnableRaisingEvents = true
        };
        _watcher.Changed += OnWatcherEvent;
        _watcher.Created += OnWatcherEvent;
        _watcher.Renamed += OnWatcherEvent;
        _watcher.Error += (_, _) => ScheduleExternalCheck();
    }

    private void OnWatcherEvent(object sender, FileSystemEventArgs e) => ScheduleExternalCheck();

    private void ScheduleExternalCheck()
    {
        lock (_timerLock)
        {
            if (_disposed) return;
            _debounceTimer?.Dispose();
            _debounceTimer = new Timer(_ =>
            {
                if (Volatile.Read(ref _disposed)) return;
                try
                {
                    if (!File.Exists(PromptsPath)) return;
                    var currentHash = ComputeFileHash(PromptsPath);
                    if (!string.IsNullOrEmpty(currentHash) && currentHash == _lastSelfWriteHash) return;
                    ExternalDataChanged?.Invoke();
                }
                catch { /* ignore transient lock */ }
            }, null, 300, Timeout.Infinite);
        }
    }

    public List<PromptItem> LoadPrompts()
    {
        var (ok, items) = TryWithStoreLock(LoadPromptsUnlocked);
        return ok && items is not null ? items : new List<PromptItem>();
    }

    public bool SavePrompts(IEnumerable<PromptItem> prompts)
    {
        var (ok, saved) = TryWithStoreLock(() => SavePromptsUnlocked(prompts));
        return ok && saved;
    }

    /// <summary>
    /// Atomic single-lock read-modify-write transaction to eliminate cross-process TOCTOU races.
    /// Returns true if lock succeeded and (no change needed OR save succeeded).
    /// </summary>
    public bool UpdatePrompts(Func<List<PromptItem>, bool> mutator)
    {
        var (ok, updated) = TryWithStoreLock(() =>
        {
            var items = LoadPromptsUnlocked();
            bool changed = mutator(items);
            return !changed || SavePromptsUnlocked(items);
        });
        return ok && updated;
    }

    private List<PromptItem> LoadPromptsUnlocked()
    {
        if (!File.Exists(PromptsPath)) return new List<PromptItem>();
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                var raw = ReadAllTextShared(PromptsPath);
                if (string.IsNullOrWhiteSpace(raw))
                    throw new JsonException("prompts.json 为空文件");
                var payload = JsonSerializer.Deserialize<PromptStorePayload>(raw, JsonOpts)
                              ?? throw new JsonException("prompts.json 解析结果为 null");
                _lastSelfWriteHash = ComputeStringHash(raw);
                return payload.Prompts ?? new List<PromptItem>();
            }
            catch (IOException)
            {
                Thread.Sleep(60);
            }
            catch (JsonException ex)
            {
                var quarantine = Path.Combine(DataDir, $"prompts.corrupted.{DateTime.Now:yyyyMMdd_HHmmss}.json");
                bool quarantined = false;
                try { File.Copy(PromptsPath, quarantine, overwrite: true); quarantined = true; } catch { }

                var bak = PromptsPath + ".bak";
                if (quarantined && File.Exists(bak))
                {
                    try
                    {
                        var bakRaw = ReadAllTextShared(bak);
                        var payload = JsonSerializer.Deserialize<PromptStorePayload>(bakRaw, JsonOpts);
                        if (payload?.Prompts is not null)
                        {
                            // Immediately restore verified backup atomically to main file so next save never backs up corrupted bytes
                            AtomicWriteUtf8(PromptsPath, bakRaw, createBackup: false, trackSelfHash: true);
                            StoreWarning?.Invoke($"主库 JSON 异常（{ex.Message}），已隔离损坏副本并自动从 .bak 恢复主库。");
                            return payload.Prompts;
                        }
                    }
                    catch { }
                }
                StoreWarning?.Invoke($"主库 JSON 损坏且未能恢复（隔离={(quarantined ? Path.GetFileName(quarantine) : "失败")}），请先检查 data 目录。");
                return new List<PromptItem>();
            }
        }
        return new List<PromptItem>();
    }

    private bool SavePromptsUnlocked(IEnumerable<PromptItem> prompts)
    {
        try
        {
            var payload = new PromptStorePayload
            {
                SchemaVersion = 1,
                UpdatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                Prompts = prompts.ToList()
            };
            var json = JsonSerializer.Serialize(payload, JsonOpts);
            AtomicWriteUtf8(PromptsPath, json, createBackup: true, trackSelfHash: true);
            return true;
        }
        catch (Exception ex)
        {
            StoreWarning?.Invoke($"保存 prompts.json 失败：{ex.Message}");
            return false;
        }
    }

    public AppSettings LoadSettings()
    {
        var (ok, st) = TryWithStoreLock(() =>
        {
            if (!File.Exists(SettingsPath)) return new AppSettings();
            try
            {
                var raw = ReadAllTextShared(SettingsPath);
                return JsonSerializer.Deserialize<AppSettings>(raw, JsonOpts) ?? new AppSettings();
            }
            catch { return new AppSettings(); }
        });
        return ok && st is not null ? st : new AppSettings();
    }

    public void SaveSettings(AppSettings settings)
    {
        TryWithStoreLock(() =>
        {
            var json = JsonSerializer.Serialize(settings, JsonOpts);
            AtomicWriteUtf8(SettingsPath, json, createBackup: false, trackSelfHash: false);
            return true;
        });
    }

    public string ExportMarkdown(IEnumerable<PromptItem> prompts)
    {
        var list = prompts.ToList();
        var exportPath = Path.Combine(BaseDir, $"提示词库导出_{DateTime.Now:yyyy-MM-dd_HHmm}.md");
        var sb = new StringBuilder();
        sb.AppendLine("# 哈吉米提示词库导出");
        sb.AppendLine();
        sb.AppendLine($"> 导出时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}｜总计：{list.Count} 条");
        sb.AppendLine();

        foreach (var group in list.GroupBy(p => p.Category))
        {
            sb.AppendLine($"## {group.Key}");
            sb.AppendLine();
            foreach (var p in group)
            {
                sb.AppendLine($"### {(p.Pinned ? "★ " : "")}{p.Title}");
                sb.AppendLine($"- **来源**：{p.Source}{(string.IsNullOrWhiteSpace(p.SourceUrl) ? "" : $"（{p.SourceUrl}）")}");
                sb.AppendLine($"- **适用模型**：{p.ModelHint}｜**使用次数**：{p.UseCount}");
                if (!string.IsNullOrWhiteSpace(p.Summary)) sb.AppendLine($"- **用途**：{p.Summary}");
                if (!string.IsNullOrWhiteSpace(p.TechniqueNote)) sb.AppendLine($"- **原理与技巧**：{p.TechniqueNote}");
                sb.AppendLine();
                sb.AppendLine("```markdown");
                sb.AppendLine(p.Content);
                sb.AppendLine("```");
                sb.AppendLine();
            }
        }

        File.WriteAllText(exportPath, sb.ToString(), new UTF8Encoding(false));
        return exportPath;
    }

    private void AtomicWriteUtf8(string targetPath, string content, bool createBackup, bool trackSelfHash)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        var tmp = targetPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tmp, content, new UTF8Encoding(false));

            if (createBackup && File.Exists(targetPath))
            {
                try { File.Copy(targetPath, targetPath + ".bak", overwrite: true); }
                catch (Exception ex) { StoreWarning?.Invoke($"更新 .bak 备份失败：{ex.Message}"); }
            }
            File.Move(tmp, targetPath, overwrite: true);
            if (trackSelfHash) _lastSelfWriteHash = ComputeStringHash(content);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    private (bool Acquired, T? Value) TryWithStoreLock<T>(Func<T> action)
    {
        lock (_sync)
        {
            bool acquired = false;
            try
            {
                try { acquired = _crossProcessMutex.WaitOne(3000); }
                catch (AbandonedMutexException) { acquired = true; }
                if (!acquired)
                {
                    StoreWarning?.Invoke("数据文件正被其他进程占用（等待锁超时），已取消本次写入以防覆盖。");
                    return (false, default);
                }
                return (true, action());
            }
            finally
            {
                if (acquired) { try { _crossProcessMutex.ReleaseMutex(); } catch { } }
            }
        }
    }

    private static string ReadAllTextShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var sr = new StreamReader(fs, Encoding.UTF8);
        return sr.ReadToEnd().TrimStart('\uFEFF');
    }

    private static string ComputeStringHash(string text)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static string ComputeFileHash(string path)
    {
        try { return ComputeStringHash(ReadAllTextShared(path)); }
        catch { return string.Empty; }
    }

    public static string ResolveProjectBaseDir()
    {
        var dir = AppContext.BaseDirectory;
        for (int i = 0; i < 6; i++)
        {
            if (Directory.Exists(Path.Combine(dir, "data")) || Directory.Exists(Path.Combine(dir, "scripts")))
                return dir;
            var parent = Directory.GetParent(dir);
            if (parent is null) break;
            dir = parent.FullName;
        }
        return AppContext.BaseDirectory;
    }

    public void Dispose()
    {
        lock (_timerLock)
        {
            _disposed = true;
            _debounceTimer?.Dispose();
            _debounceTimer = null;
        }
        _watcher.Dispose();
        _crossProcessMutex.Dispose();
    }
}
