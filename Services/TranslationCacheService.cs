using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QuickTranslate.Models;

namespace QuickTranslate.Services;

public sealed class TranslationCacheService
{
    private const int MaximumEntries = 250;
    private static readonly TimeSpan MaximumAge = TimeSpan.FromDays(30);
    private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };
    private readonly string _cachePath;
    private readonly object _gate = new();
    private Dictionary<string, CacheEntry>? _entries;
    private bool _dirty;

    public TranslationCacheService(string? cachePath = null)
    {
        _cachePath = cachePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "QuickTranslate",
            "translation-cache.json");
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                PruneExpired();
                return _entries?.Count ?? 0;
            }
        }
    }

    public bool TryGet(AppSettings settings, string sourceText, out string result) =>
        TryGet(BuildKey(settings, sourceText), out result);

    internal bool TryGet(string? key, out string result)
    {
        result = string.Empty;
        if (key is null)
        {
            return false;
        }

        lock (_gate)
        {
            // A lookup needs only its own expiry check. Count and Store prune the whole cache.
            EnsureLoaded();
            if (!_entries!.TryGetValue(key, out var entry))
            {
                return false;
            }

            var now = DateTimeOffset.UtcNow;
            if (entry is null || now - entry.LastUsedAt > MaximumAge || string.IsNullOrWhiteSpace(entry.Result))
            {
                _entries.Remove(key);
                return false;
            }

            _dirty = true;
            entry.LastUsedAt = now;
            result = entry.Result;
            return true;
        }
    }

    public void Store(AppSettings settings, string sourceText, string result) =>
        Store(BuildKey(settings, sourceText), result);

    internal void Store(string? key, string result)
    {
        if (key is null || string.IsNullOrWhiteSpace(result))
        {
            return;
        }

        lock (_gate)
        {
            PruneExpired();
            var now = DateTimeOffset.UtcNow;
            _entries![key] = new CacheEntry
            {
                Result = result,
                CreatedAt = now,
                LastUsedAt = now
            };

            while (_entries.Count > MaximumEntries)
            {
                var oldest = _entries.MinBy(pair => pair.Value.LastUsedAt);
                if (oldest.Key is null)
                {
                    break;
                }
                _entries.Remove(oldest.Key);
            }

            TrySave();
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            AtomicFile.WriteAllText(_cachePath, "{}");
            _entries = new Dictionary<string, CacheEntry>(StringComparer.Ordinal);
            _dirty = false;
        }
    }

    internal void ReleaseMemory()
    {
        lock (_gate)
        {
            // Keep the in-memory copy if the latest changes could not be persisted.
            if (_dirty)
            {
                TrySave();
            }
            if (!_dirty)
            {
                _entries = null;
            }
        }
    }

    private void EnsureLoaded()
    {
        if (_entries is not null)
        {
            return;
        }

        try
        {
            if (File.Exists(_cachePath))
            {
                using var stream = File.OpenRead(_cachePath);
                _entries = JsonSerializer.Deserialize<Dictionary<string, CacheEntry>>(stream, ReadOptions);
            }
        }
        catch (JsonException)
        {
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        _entries ??= new Dictionary<string, CacheEntry>(StringComparer.Ordinal);
    }

    private void PruneExpired()
    {
        EnsureLoaded();
        var cutoff = DateTimeOffset.UtcNow - MaximumAge;
        var entries = _entries!;
        foreach (var (key, entry) in entries)
        {
            if (entry is null || entry.LastUsedAt < cutoff)
            {
                entries.Remove(key);
            }
        }
    }

    private void TrySave()
    {
        try
        {
            _dirty = true;
            AtomicFile.WriteJson(_cachePath, _entries);
            _dirty = false;
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    internal static string? BuildKey(AppSettings settings, string sourceText)
    {
        if (!settings.EnableTranslationCache || string.IsNullOrWhiteSpace(sourceText))
        {
            return null;
        }

        var modelId = settings.ModelId.Trim();
        var reasoning = settings.ReasoningEffortByModel is { } efforts &&
            efforts.TryGetValue(modelId, out var effort)
                ? effort
                : string.Empty;
        var raw = string.Join('\u001F',
            settings.MagpieBaseUrl.Trim().TrimEnd('/'),
            modelId,
            settings.TargetLanguage.Trim(),
            TaskPrompts.Normalize(settings.TaskPrompt),
            reasoning,
            sourceText.Trim());
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
    }

    internal sealed class CacheEntry
    {
        public string Result { get; set; } = string.Empty;
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset LastUsedAt { get; set; }
    }
}
