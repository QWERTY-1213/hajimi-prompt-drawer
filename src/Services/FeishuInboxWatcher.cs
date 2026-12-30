using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PromptDrawer.Services;

public sealed record FeishuPromptEvent(string MessageId, string Title, string Content, string Source);

/// <summary>
/// Non-reentrant, newline-aligned incremental byte-offset read-only watcher for an external
/// Feishu bot bridge inbox.jsonl. Never advances past the last complete '\n' byte, guaranteeing
/// UTF-8 multi-byte safety, zero partial-line restart loss, and zero corruption on retry.
/// </summary>
public sealed class FeishuInboxWatcher : IDisposable
{
    private const int MaxSeenCap = 500;

    private readonly string _inboxPath;
    private readonly string _seenStatePath;
    private readonly Queue<string> _seenOrder = new();
    private readonly HashSet<string> _seenIds = new(StringComparer.Ordinal);
    private readonly Timer _pollTimer;
    private int _isPolling;
    private long _lastByteOffset;
    private long _lastCreationTicks;
    private bool _enabled;
    private bool _initialized;

    private static readonly Regex TriggerRegex = new(
        @"^(?:#提示词|#存词|#prompt|/prompt|/p)\s*(.*)$",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    public Func<FeishuPromptEvent, Task<bool>>? OnPromptCapturedAsync { get; set; }

    public FeishuInboxWatcher(string inboxPath, string dataDir, bool enabled)
    {
        _inboxPath = inboxPath;
        _seenStatePath = Path.Combine(dataDir, "feishu-seen.json");
        _enabled = enabled;
        LoadState();
        _pollTimer = new Timer(_ => _ = PollSafeAsync(), null, 1500, 4000);
    }

    public void SetEnabled(bool enabled) => _enabled = enabled;

    private sealed record SeenState(long LastByteOffset, long CreationTicks, List<string> SeenIds);

    private void LoadState()
    {
        try
        {
            if (!File.Exists(_seenStatePath)) return;
            var raw = File.ReadAllText(_seenStatePath, Encoding.UTF8);
            var st = JsonSerializer.Deserialize<SeenState>(raw);
            if (st is not null)
            {
                _lastByteOffset = Math.Max(0, st.LastByteOffset);
                _lastCreationTicks = st.CreationTicks;
                foreach (var id in st.SeenIds ?? Enumerable.Empty<string>()) AddSeenOrdered(id);
                _initialized = true;
            }
        }
        catch { /* start fresh safely */ }
    }

    private void SaveState()
    {
        try
        {
            var st = new SeenState(_lastByteOffset, _lastCreationTicks, _seenOrder.ToList());
            var tmp = _seenStatePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(st), new UTF8Encoding(false));
            File.Move(tmp, _seenStatePath, overwrite: true);
        }
        catch { /* non-fatal */ }
    }

    private void AddSeenOrdered(string id)
    {
        if (!_seenIds.Add(id)) return;
        _seenOrder.Enqueue(id);
        while (_seenOrder.Count > MaxSeenCap)
        {
            var old = _seenOrder.Dequeue();
            _seenIds.Remove(old);
        }
    }

    private async Task PollSafeAsync()
    {
        if (!_enabled || string.IsNullOrWhiteSpace(_inboxPath) || !File.Exists(_inboxPath)) return;
        if (OnPromptCapturedAsync is null) return; // Never advance offset while handler is unattached
        if (Interlocked.CompareExchange(ref _isPolling, 1, 0) != 0) return;

        try
        {
            var fi = new FileInfo(_inboxPath);
            long creationTicks = fi.CreationTimeUtc.Ticks;

            if (!_initialized)
            {
                _lastByteOffset = fi.Length;
                _lastCreationTicks = creationTicks;
                _initialized = true;
                SaveState();
                return;
            }

            // Detect log rotation, file replacement, or truncation
            if (fi.Length < _lastByteOffset || (_lastCreationTicks != 0 && creationTicks != _lastCreationTicks))
            {
                _lastByteOffset = 0;
                _lastCreationTicks = creationTicks;
            }
            if (fi.Length == _lastByteOffset) return;

            byte[] buf;
            int read;
            using (var fs = new FileStream(_inboxPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                fs.Seek(_lastByteOffset, SeekOrigin.Begin);
                int toRead = (int)Math.Min(fi.Length - _lastByteOffset, 256 * 1024);
                buf = new byte[toRead];
                read = fs.Read(buf, 0, toRead);
            }
            if (read <= 0) return;

            // Only process complete newline-terminated lines so UTF-8 chars & partial mid-write lines are never corrupted
            int lastNl = Array.LastIndexOf(buf, (byte)'\n', read - 1);
            if (lastNl < 0) return;

            int completeBytes = lastNl + 1;
            long newOffset = _lastByteOffset + completeBytes;
            string chunk = Encoding.UTF8.GetString(buf, 0, completeBytes);
            var lines = chunk.Split('\n');

            bool allCommitted = true;
            foreach (var rawLine in lines)
            {
                var line = rawLine.Trim();
                if (string.IsNullOrEmpty(line)) continue;

                string? msgId = null;
                string text = string.Empty;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    msgId = root.TryGetProperty("messageId", out var idEl) ? idEl.GetString() : null;
                    text = root.TryGetProperty("text", out var tEl) ? (tEl.GetString() ?? "").Trim() : "";
                }
                catch
                {
                    continue;
                }

                if (string.IsNullOrEmpty(msgId) || _seenIds.Contains(msgId)) continue;
                var m = TriggerRegex.Match(text);
                if (!m.Success)
                {
                    AddSeenOrdered(msgId);
                    continue;
                }

                var body = m.Groups[1].Value.Trim();
                if (string.IsNullOrWhiteSpace(body))
                {
                    AddSeenOrdered(msgId);
                    continue;
                }

                string title, content;
                var nl = body.IndexOf('\n');
                if (nl > 0 && nl <= 40)
                {
                    title = body[..nl].Trim();
                    content = body[(nl + 1)..].Trim();
                    if (string.IsNullOrWhiteSpace(content)) content = body;
                }
                else
                {
                    content = body;
                    title = body.Length > 26 ? body[..26] + "…" : body;
                }

                bool saved = await OnPromptCapturedAsync(new FeishuPromptEvent(msgId, title, content, "飞书远程传词"));
                if (saved) AddSeenOrdered(msgId);
                else { allCommitted = false; break; }
            }

            if (allCommitted)
            {
                _lastByteOffset = newOffset;
                _lastCreationTicks = creationTicks;
                SaveState();
            }
        }
        catch { /* non-fatal background watcher */ }
        finally
        {
            Volatile.Write(ref _isPolling, 0);
        }
    }

    public void Dispose() => _pollTimer.Dispose();
}
