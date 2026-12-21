using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeskBox.Services;

/// <summary>
/// One immutable usage record for a launcher application, keyed by the canonical
/// recommendation identity (target executable / packaged AUMID / shortcut fallback).
/// </summary>
public sealed record SearchAppUsageRecord(
    string Key,
    string Title,
    int LaunchCount,
    long FirstUsedUtcTicks,
    long LastUsedUtcTicks,
    long FirstSeenUtcTicks);

/// <summary>
/// Immutable point-in-time view of the launch statistics. Pure reads so callers can
/// rank a whole catalog without holding the service lock.
/// </summary>
public sealed class SearchAppUsageSnapshot
{
    private readonly Dictionary<string, SearchAppUsageRecord> _records;

    internal SearchAppUsageSnapshot(IEnumerable<SearchAppUsageRecord> records, long baselineUtcTicks)
    {
        _records = new Dictionary<string, SearchAppUsageRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (SearchAppUsageRecord record in records)
        {
            _records[record.Key] = record;
        }

        BaselineUtcTicks = baselineUtcTicks;
    }

    public long BaselineUtcTicks { get; }

    public int Count => _records.Count;

    public bool TryGet(string? key, out SearchAppUsageRecord record)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            record = null!;
            return false;
        }

        return _records.TryGetValue(key, out record!);
    }

    public int GetLaunchCount(string? key) => TryGet(key, out SearchAppUsageRecord record) ? record.LaunchCount : 0;

    public long GetLastUsedUtcTicks(string? key) => TryGet(key, out SearchAppUsageRecord record) ? record.LastUsedUtcTicks : 0;

    public long GetFirstSeenUtcTicks(string? key) => TryGet(key, out SearchAppUsageRecord record) ? record.FirstSeenUtcTicks : 0;

    /// <summary>
    /// Frecency score: launch count decayed with a 14-day half-life since the last launch.
    /// A frequently used app stays near the top; an app that was only launched long ago
    /// fades below more recently used ones.
    /// </summary>
    public double GetScore(string? key, DateTimeOffset now)
    {
        if (!TryGet(key, out SearchAppUsageRecord record) || record.LaunchCount <= 0 ||
            record.LastUsedUtcTicks <= 0)
        {
            return 0;
        }

        double ageDays = Math.Max(0, (now.UtcTicks - record.LastUsedUtcTicks) / (double)TimeSpan.TicksPerDay);
        return record.LaunchCount * Math.Pow(0.5, ageDays / SearchAppUsageService.RecencyHalfLifeDays);
    }

    /// <summary>
    /// True when the app appeared in the catalog after the usage baseline was captured,
    /// is still inside the new-app window, and has never been launched from DeskBox.
    /// Baseline apps are never "new", so the first run does not badge the whole grid.
    /// </summary>
    public bool IsNew(string? key, DateTimeOffset now)
    {
        if (BaselineUtcTicks <= 0 || !TryGet(key, out SearchAppUsageRecord record))
        {
            return false;
        }

        if (record.LaunchCount > 0 || record.FirstUsedUtcTicks > 0)
        {
            return false;
        }

        if (record.FirstSeenUtcTicks <= BaselineUtcTicks)
        {
            return false;
        }

        double ageDays = (now.UtcTicks - record.FirstSeenUtcTicks) / (double)TimeSpan.TicksPerDay;
        return ageDays >= 0 && ageDays <= SearchAppUsageService.NewAppWindowDays;
    }
}

/// <summary>
/// Local, privacy-friendly launch statistics for the applications shown in the empty-state
/// search grid. Only launches performed through DeskBox are counted; the store lives at
/// %LocalAppData%\DeskBox\data\search-app-usage.json. First-seen timestamps are taken from
/// the installed-application catalog, so a newly installed app can be surfaced even before
/// it has ever been launched.
/// </summary>
public sealed partial class SearchAppUsageService
{
    /// <summary>Days after which a launch's weight drops by half.</summary>
    public const double RecencyHalfLifeDays = 14.0;

    /// <summary>How long an unlaunched, newly appeared app keeps its "new" badge and priority.</summary>
    public const double NewAppWindowDays = 14.0;

    /// <summary>
    /// Minimum frecency score for an app to keep its recently-used priority. A single launch
    /// stays above the bar for about 60 days; a heavily used app stays prioritized much longer.
    /// Below the bar the app silently returns to its stable catalog position.
    /// </summary>
    public const double MinPriorityScore = 0.05;

    public const string StoreFileName = "search-app-usage.json";

    private const int MaxStoredApps = 4096;

    private static readonly Lazy<SearchAppUsageService> s_shared = new(() => new SearchAppUsageService());

    /// <summary>Process-wide instance bound to the active DeskBox data directory.</summary>
    public static SearchAppUsageService Shared => s_shared.Value;

    private readonly string _storePath;
    private readonly bool _seedFromUserAssist;
    private readonly object _gate = new();
    private readonly object _writeGate = new();
    private UsageData _data = new();
    private int _version;

    public SearchAppUsageService()
        : this(Path.Combine(
            DeskBoxDataPathService.Current.DataDirectory,
            StoreFileName), seedFromUserAssist: true)
    {
    }

    internal SearchAppUsageService(string storePath, bool seedFromUserAssist = false)
    {
        _storePath = storePath;
        _seedFromUserAssist = seedFromUserAssist;
        Load();
    }

    /// <summary>Records one launch of an application (called only after DeskBox dispatched it).</summary>
    public void RecordLaunch(string? key, string? title, DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        long ticks = (now ?? DateTimeOffset.UtcNow).UtcTicks;
        bool changed = false;
        lock (_gate)
        {
            AppUsageEntry? entry = _data.Apps.Find(existing =>
                string.Equals(existing.Key, key, StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                entry = new AppUsageEntry
                {
                    Key = key,
                    Title = title ?? string.Empty,
                    FirstSeenUtcTicks = ticks
                };
                _data.Apps.Add(entry);
            }

            entry.LaunchCount = Math.Min(100_000, entry.LaunchCount + 1);
            if (entry.FirstUsedUtcTicks <= 0)
            {
                entry.FirstUsedUtcTicks = ticks;
            }

            if (ticks > entry.LastUsedUtcTicks)
            {
                entry.LastUsedUtcTicks = ticks;
            }

            if (!string.IsNullOrWhiteSpace(title))
            {
                entry.Title = title;
            }

            TrimUnderLock();
            changed = true;
            _version++;
        }

        if (changed)
        {
            Save();
        }
    }

    /// <summary>
    /// Registers every application currently present in the catalog. The first call captures
    /// the baseline (existing apps are never reported as new); later calls stamp apps that
    /// were not present before with their first-seen time.
    /// </summary>
    public void ObserveCatalog(IEnumerable<(string Key, string Title)> apps, DateTimeOffset? now = null)
    {
        long ticks = (now ?? DateTimeOffset.UtcNow).UtcTicks;
        bool changed = false;
        lock (_gate)
        {
            Dictionary<string, SearchAppUsageSeed>? seeds = null;
            if (_data.BaselineUtcTicks <= 0)
            {
                _data.BaselineUtcTicks = ticks;
                changed = true;
                // One-time cold start: borrow Windows' own launch history so the very first
                // smart ordering already reflects long-standing habits instead of starting empty.
                if (_seedFromUserAssist)
                {
                    seeds = SearchUserAssistSeedReader.ReadByCanonicalKey();
                }
            }

            foreach ((string key, string title) in apps)
            {
                if (string.IsNullOrWhiteSpace(key))
                {
                    continue;
                }

                AppUsageEntry? entry = _data.Apps.Find(existing =>
                    string.Equals(existing.Key, key, StringComparison.OrdinalIgnoreCase));
                if (entry is null)
                {
                    entry = new AppUsageEntry
                    {
                        Key = key,
                        Title = title ?? string.Empty,
                        FirstSeenUtcTicks = ticks
                    };
                    if (seeds is not null && seeds.TryGetValue(key, out SearchAppUsageSeed seed) &&
                        seed.LaunchCount > 0 && seed.LastUsedUtcTicks > 0)
                    {
                        entry.LaunchCount = Math.Clamp(seed.LaunchCount, 0, 100_000);
                        entry.FirstUsedUtcTicks = seed.LastUsedUtcTicks;
                        entry.LastUsedUtcTicks = seed.LastUsedUtcTicks;
                    }

                    _data.Apps.Add(entry);
                    changed = true;
                }
                else if (entry.FirstSeenUtcTicks <= 0)
                {
                    entry.FirstSeenUtcTicks = ticks;
                    changed = true;
                }
            }

            if (changed)
            {
                TrimUnderLock();
                _version++;
            }
        }

        if (changed)
        {
            Save();
        }
    }

    /// <summary>Captures an immutable snapshot for ranking and badge decisions.</summary>
    public SearchAppUsageSnapshot Capture()
    {
        lock (_gate)
        {
            var records = new List<SearchAppUsageRecord>(_data.Apps.Count);
            foreach (AppUsageEntry entry in _data.Apps)
            {
                if (string.IsNullOrWhiteSpace(entry.Key))
                {
                    continue;
                }

                records.Add(new SearchAppUsageRecord(
                    entry.Key,
                    entry.Title,
                    Math.Max(0, entry.LaunchCount),
                    entry.FirstUsedUtcTicks,
                    entry.LastUsedUtcTicks,
                    entry.FirstSeenUtcTicks));
            }

            return new SearchAppUsageSnapshot(records, _data.BaselineUtcTicks);
        }
    }

    private void TrimUnderLock()
    {
        int overflow = _data.Apps.Count - MaxStoredApps;
        if (overflow <= 0)
        {
            return;
        }

        // Drop never-launched entries first (oldest first), then the least recently used.
        foreach (AppUsageEntry entry in _data.Apps
                     .Where(entry => Math.Max(0, entry.LaunchCount) == 0)
                     .OrderBy(entry => entry.FirstSeenUtcTicks)
                     .Take(overflow)
                     .ToList())
        {
            _data.Apps.Remove(entry);
        }

        overflow = _data.Apps.Count - MaxStoredApps;
        if (overflow > 0)
        {
            foreach (AppUsageEntry entry in _data.Apps
                         .OrderBy(entry => entry.LastUsedUtcTicks)
                         .Take(overflow)
                         .ToList())
            {
                _data.Apps.Remove(entry);
            }
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_storePath))
            {
                return;
            }

            using var stream = new FileStream(
                _storePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            UsageData? data = JsonSerializer.Deserialize(
                stream,
                SearchAppUsageJsonContext.Default.UsageData);
            if (data is null)
            {
                return;
            }

            data.Apps ??= [];
            data.Apps.RemoveAll(static entry => entry is null || string.IsNullOrWhiteSpace(entry.Key));
            foreach (AppUsageEntry entry in data.Apps)
            {
                entry.Title ??= string.Empty;
                entry.LaunchCount = Math.Clamp(entry.LaunchCount, 0, 100_000);
            }

            _data = data;
        }
        catch (Exception ex)
        {
            App.Log($"[SearchAppUsage] Failed to load usage data: {ex.Message}");
        }
    }

    private void Save()
    {
        UsageData snapshot;
        int version;
        lock (_gate)
        {
            version = _version;
            snapshot = new UsageData
            {
                Version = 1,
                BaselineUtcTicks = _data.BaselineUtcTicks,
                Apps = [.. _data.Apps.Select(static entry => new AppUsageEntry
                {
                    Key = entry.Key,
                    Title = entry.Title,
                    LaunchCount = entry.LaunchCount,
                    FirstUsedUtcTicks = entry.FirstUsedUtcTicks,
                    LastUsedUtcTicks = entry.LastUsedUtcTicks,
                    FirstSeenUtcTicks = entry.FirstSeenUtcTicks
                })]
            };
        }

        lock (_writeGate)
        {
            try
            {
                string? directory = Path.GetDirectoryName(_storePath);
                if (!string.IsNullOrWhiteSpace(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                string tempPath = $"{_storePath}.{Guid.NewGuid():N}.tmp";
                try
                {
                    using (var stream = new FileStream(
                               tempPath,
                               FileMode.Create,
                               FileAccess.Write,
                               FileShare.None,
                               bufferSize: 4096,
                               FileOptions.SequentialScan))
                    {
                        JsonSerializer.Serialize(
                            stream,
                            snapshot,
                            SearchAppUsageJsonContext.Default.UsageData);
                    }

                    File.Move(tempPath, _storePath, overwrite: true);
                }
                finally
                {
                    try
                    {
                        if (File.Exists(tempPath))
                        {
                            File.Delete(tempPath);
                        }
                    }
                    catch
                    {
                    }
                }
            }
            catch (Exception ex)
            {
                App.Log($"[SearchAppUsage] Failed to save usage data (v{version}): {ex.Message}");
            }
        }
    }

    private sealed class UsageData
    {
        public int Version { get; set; } = 1;
        public long BaselineUtcTicks { get; set; }
        public List<AppUsageEntry> Apps { get; set; } = [];
    }

    private sealed class AppUsageEntry
    {
        public string Key { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public int LaunchCount { get; set; }
        public long FirstUsedUtcTicks { get; set; }
        public long LastUsedUtcTicks { get; set; }
        public long FirstSeenUtcTicks { get; set; }
    }

    [JsonSourceGenerationOptions(
        GenerationMode = JsonSourceGenerationMode.Metadata,
        PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
        WriteIndented = true)]
    [JsonSerializable(typeof(UsageData), TypeInfoPropertyName = "UsageData")]
    private sealed partial class SearchAppUsageJsonContext : JsonSerializerContext
    {
    }
}
