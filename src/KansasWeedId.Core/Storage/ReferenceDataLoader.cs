namespace KansasWeedId.Core.Storage;

/// <summary>
/// Loads the bundled weeds.json into the database once per app run. Every screen awaits the same
/// load, so nothing reads the reference tables before they are filled. A failed load can be retried.
/// </summary>
public sealed class ReferenceDataLoader(AppDatabase database, IWeedDataSource source)
{
    private readonly object _lock = new();
    private Task<ReferenceLoadResult>? _load;

    public Task<ReferenceLoadResult> EnsureLoadedAsync()
    {
        lock (_lock)
        {
            if (_load is null || _load.IsFaulted || _load.IsCanceled)
                _load = Task.Run(() => database.EnsureReferenceDataAsync(source));
            return _load;
        }
    }
}
