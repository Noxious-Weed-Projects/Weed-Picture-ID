using KansasWeedId.Core.Settings;
using KansasWeedId.Core.Storage;

namespace KansasWeedId.App.Services;

/// <summary>weeds.json as bundled in the app package.</summary>
public sealed class PackageWeedDataSource : IWeedDataSource
{
    public Task<Stream> OpenAsync() => FileSystem.OpenAppPackageFileAsync("weeds.json");
}

/// <summary>Ordinary preferences, kept by the platform.</summary>
public sealed class MauiSettingsStore : ISettingsStore
{
    public string? Get(string key) => Preferences.Default.ContainsKey(key) ? Preferences.Default.Get<string?>(key, null) : null;

    public void Set(string key, string? value)
    {
        if (value is null) Preferences.Default.Remove(key);
        else Preferences.Default.Set(key, value);
    }
}

/// <summary>
/// Secrets (the Pl@ntNet API key) in the platform's secure storage: the Android Keystore on a
/// phone, the Windows data-protection API on a PC. Never the database, never source control.
/// </summary>
public sealed class MauiSecretStore : ISecretStore
{
    public async Task<string?> GetAsync(string key)
    {
        try
        {
            return await SecureStorage.Default.GetAsync(key);
        }
        catch (Exception)
        {
            // The stored value could not be read (for example it can no longer be decrypted after
            // a device restore). Report it as missing; the stored entry is left alone, and saving
            // a key again replaces it.
            return null;
        }
    }

    public Task SetAsync(string key, string value) => SecureStorage.Default.SetAsync(key, value);

    public Task RemoveAsync(string key)
    {
        SecureStorage.Default.Remove(key);
        return Task.CompletedTask;
    }
}
