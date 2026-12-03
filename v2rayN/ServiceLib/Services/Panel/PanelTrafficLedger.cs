namespace ServiceLib.Services.Panel;

public readonly record struct PanelTrafficTotals(long TodayUpload, long TodayDownload, long TotalUpload, long TotalDownload);
public readonly record struct PanelTrafficReadVersion(long Revision, long LocalDay);

public sealed class PanelTrafficLedger(
    TimeProvider clock,
    Func<Task<List<PanelTrafficItem>>> loadEntries,
    Func<IReadOnlyList<PanelTrafficItem>, Task> saveEntries)
{
    public static PanelTrafficLedger Instance { get; } = new(TimeProvider.System,
        () => SQLiteHelper.Instance.TableAsync<PanelTrafficItem>().ToListAsync(),
        entries => SQLiteHelper.Instance.ReplaceAllAsync(entries));

    private readonly Lock _entriesLock = new();
    private readonly SemaphoreSlim _saveLock = new(1);
    private readonly Dictionary<string, (PanelTrafficItem Counters, long Revision)> _entries = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pendingKeys = new(StringComparer.Ordinal);
    private long _revision;
    private volatile bool _initialized;

    public bool IsInitialized => _initialized;

    public async Task InitializeAsync()
    {
        var storedEntries = await loadEntries().ConfigureAwait(false);
        lock (_entriesLock)
        {
            var revision = ++_revision;
            foreach (var entry in storedEntries)
            {
                _entries.Add(entry.TargetKey, (entry, revision));
            }
            _initialized = true;
        }
    }

    public void Record(string targetKey, long uploaded, long downloaded)
    {
        if (uploaded == 0 && downloaded == 0)
        {
            return;
        }
        var day = clock.GetLocalNow().Date.Ticks;
        lock (_entriesLock)
        {
            var entry = _entries.TryGetValue(targetKey, out var stored)
                ? stored.Counters
                : new PanelTrafficItem { TargetKey = targetKey };
            if (entry.Day != day)
            {
                entry.Day = day;
                entry.TodayUpload = 0;
                entry.TodayDownload = 0;
            }
            entry.TodayUpload += uploaded;
            entry.TodayDownload += downloaded;
            entry.TotalUpload += uploaded;
            entry.TotalDownload += downloaded;
            _entries[targetKey] = (entry, ++_revision);
            _pendingKeys.Add(targetKey);
        }
    }

    public Dictionary<string, PanelTrafficTotals> ReadCurrentFor(IEnumerable<string> targetKeys) =>
        ReadChangesFor(targetKeys, null).Changes ?? new Dictionary<string, PanelTrafficTotals>(StringComparer.Ordinal);

    // A version applies only to the same set of target keys; readers do not consume each other's changes.
    public (PanelTrafficReadVersion Version, Dictionary<string, PanelTrafficTotals>? Changes) ReadChangesFor(
        IEnumerable<string> targetKeys, PanelTrafficReadVersion? previousVersion)
    {
        var day = clock.GetLocalNow().Date.Ticks;
        lock (_entriesLock)
        {
            var version = new PanelTrafficReadVersion(_revision, day);
            if (previousVersion == version)
            {
                return (version, null);
            }
            var cutoff = previousVersion is { } previous && previous.LocalDay == day ? previous.Revision : -1;
            Dictionary<string, PanelTrafficTotals>? changes = null;
            foreach (var key in targetKeys)
            {
                if (_entries.TryGetValue(key, out var entry) && entry.Revision > cutoff)
                {
                    var counters = entry.Counters;
                    (changes ??= new(StringComparer.Ordinal))[key] = new PanelTrafficTotals(
                        counters.Day == day ? counters.TodayUpload : 0,
                        counters.Day == day ? counters.TodayDownload : 0,
                        counters.TotalUpload, counters.TotalDownload);
                }
            }
            return (version, changes);
        }
    }

    public async Task SaveAsync()
    {
        await _saveLock.WaitAsync().ConfigureAwait(false);
        try
        {
            PanelTrafficItem[] pending;
            lock (_entriesLock)
            {
                pending = _pendingKeys.Select(key => _entries[key].Counters).Select(entry => new PanelTrafficItem
                {
                    TargetKey = entry.TargetKey,
                    Day = entry.Day,
                    TodayUpload = entry.TodayUpload,
                    TodayDownload = entry.TodayDownload,
                    TotalUpload = entry.TotalUpload,
                    TotalDownload = entry.TotalDownload,
                }).ToArray();
                _pendingKeys.Clear();
            }
            if (pending.Length > 0)
            {
                try
                {
                    await saveEntries(pending).ConfigureAwait(false);
                }
                catch
                {
                    lock (_entriesLock)
                    {
                        _pendingKeys.UnionWith(pending.Select(entry => entry.TargetKey));
                    }
                    throw;
                }
            }
        }
        finally
        {
            _saveLock.Release();
        }
    }

    public async Task SavePeriodicallyAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    await SaveAsync().ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    Logging.SaveLog(nameof(PanelTrafficLedger), error);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }
}
