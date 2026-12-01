using System.Collections.Concurrent;
using System.Globalization;

namespace KansasWeedId.Core.Settings;

/// <summary>Ordinary preferences (not secret). The app backs this with platform preferences.</summary>
public interface ISettingsStore
{
    string? Get(string key);
    void Set(string key, string? value);
}

/// <summary>Secrets such as API keys. The app backs this with the platform's SecureStorage; nothing here is ever written to source control or to the database.</summary>
public interface ISecretStore
{
    Task<string?> GetAsync(string key);
    Task SetAsync(string key, string value);
    Task RemoveAsync(string key);
}

/// <summary>
/// The app's settings in one typed place. Version 1 has a single local user; a later version can
/// swap the two stores for ones tied to an account without changing callers.
/// </summary>
public sealed class AppSettings(ISettingsStore store, ISecretStore secrets, string? builtInPlantNetApiKey = null)
{
    private readonly string? _builtInKey = string.IsNullOrWhiteSpace(builtInPlantNetApiKey) ? null : builtInPlantNetApiKey.Trim();

    /// <summary>True when this copy of the app was built with a key of its own (a personal build).</summary>
    public bool HasBuiltInPlantNetApiKey => _builtInKey is not null;

    public const string PlantNetApiKeyName = "plantnet.apiKey";
    public const string DefaultPlantNetProject = "all";
    public const int DefaultFollowUpDays = 21;

    /// <summary>The Pl@ntNet API key typed into Settings. Null when none is stored there.</summary>
    public async Task<string?> GetStoredPlantNetApiKeyAsync()
    {
        var key = await secrets.GetAsync(PlantNetApiKeyName).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(key) ? null : key.Trim();
    }

    /// <summary>The key to use: the one typed into Settings, otherwise the one built into this copy of the app. Null when there is neither.</summary>
    public async Task<string?> GetPlantNetApiKeyAsync() =>
        await GetStoredPlantNetApiKeyAsync().ConfigureAwait(false) ?? _builtInKey;

    public Task SetPlantNetApiKeyAsync(string? key) =>
        string.IsNullOrWhiteSpace(key) ? secrets.RemoveAsync(PlantNetApiKeyName) : secrets.SetAsync(PlantNetApiKeyName, key.Trim());

    /// <summary>Which Pl@ntNet flora to identify against ("all" lets the service choose).</summary>
    public string PlantNetProject
    {
        get => store.Get("plantnet.project") is { Length: > 0 } p ? p : DefaultPlantNetProject;
        set => store.Set("plantnet.project", string.IsNullOrWhiteSpace(value) ? null : value.Trim());
    }

    /// <summary>Name of the identification service in use, so another can be swapped in later.</summary>
    public string IdentifierProvider
    {
        get => store.Get("identifier.provider") is { Length: > 0 } p ? p : "plantnet";
        set => store.Set("identifier.provider", value);
    }

    public bool RemindersEnabled
    {
        get => store.Get("reminders.enabled") == "true";
        set => store.Set("reminders.enabled", value ? "true" : "false");
    }

    /// <summary>Days after a treatment that the follow-up check is suggested for.</summary>
    public int FollowUpDays
    {
        get => int.TryParse(store.Get("reminders.followUpDays"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var days) && days is > 0 and <= 365 ? days : DefaultFollowUpDays;
        set => store.Set("reminders.followUpDays", Math.Clamp(value, 1, 365).ToString(CultureInfo.InvariantCulture));
    }
}

/// <summary>In-memory stores for tests and for design-time use.</summary>
public sealed class InMemorySettingsStore : ISettingsStore
{
    private readonly ConcurrentDictionary<string, string> _values = new();

    public string? Get(string key) => _values.TryGetValue(key, out var value) ? value : null;

    public void Set(string key, string? value)
    {
        if (value is null) _values.TryRemove(key, out _);
        else _values[key] = value;
    }
}

public sealed class InMemorySecretStore : ISecretStore
{
    private readonly ConcurrentDictionary<string, string> _values = new();

    public Task<string?> GetAsync(string key) => Task.FromResult(_values.TryGetValue(key, out var value) ? value : null);

    public Task SetAsync(string key, string value)
    {
        _values[key] = value;
        return Task.CompletedTask;
    }

    public Task RemoveAsync(string key)
    {
        _values.TryRemove(key, out _);
        return Task.CompletedTask;
    }
}
