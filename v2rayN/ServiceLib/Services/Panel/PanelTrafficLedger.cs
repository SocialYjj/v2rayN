namespace ServiceLib.Services.Panel;

public readonly record struct PanelTrafficTotals(long TodayUpload, long TodayDownload, long TotalUpload, long TotalDownload);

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
    private readonly Dictionary<string, PanelTrafficItem> _entries = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pendingKeys = new(StringComparer.Ordinal);
    private volatile bool _initialized;

    public bool IsInitialized => _initialized;

    public async Task InitializeAsync()
    {
        var storedEntries = await loadEntries().ConfigureAwait(false);
        lock (_entriesLock)
        {
            foreach (var entry in storedEntries)
            {
                _entries.Add(entry.TargetKey, entry);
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
            if (!_entries.TryGetValue(targetKey, out var entry))
            {
                entry = new PanelTrafficItem { TargetKey = targetKey };
                _entries.Add(targetKey, entry);
            }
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
            _pendingKeys.Add(targetKey);
        }
    }

    public Dictionary<string, PanelTrafficTotals> ReadCurrentFor(IEnumerable<string> targetKeys)
    {
        var day = clock.GetLocalNow().Date.Ticks;
        var totals = new Dictionary<string, PanelTrafficTotals>(StringComparer.Ordinal);
        lock (_entriesLock)
        {
            foreach (var key in targetKeys)
            {
                if (_entries.TryGetValue(key, out var entry))
                {
                    totals[key] = new PanelTrafficTotals(
                        entry.Day == day ? entry.TodayUpload : 0,
                        entry.Day == day ? entry.TodayDownload : 0,
                        entry.TotalUpload, entry.TotalDownload);
                }
            }
        }
        return totals;
    }

    public async Task SaveAsync()
    {
        await _saveLock.WaitAsync().ConfigureAwait(false);
        try
        {
            PanelTrafficItem[] pending;
            lock (_entriesLock)
            {
                pending = _pendingKeys.Select(key => _entries[key]).Select(entry => new PanelTrafficItem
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
