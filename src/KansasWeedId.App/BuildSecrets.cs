namespace KansasWeedId.App;

/// <summary>
/// Secrets compiled into a personal build of the app, so it works without typing them in.
///
/// The values live in BuildSecrets.Local.cs, which is listed in .gitignore and is never
/// committed. On a machine without that file the app simply has no built-in key and asks for one
/// in Settings. To add a key, create BuildSecrets.Local.cs next to this file containing:
///
///     namespace KansasWeedId.App;
///     public static partial class BuildSecrets
///     {
///         static partial void SetPlantNetApiKey(ref string? key) => key = "your key";
///     }
/// </summary>
public static partial class BuildSecrets
{
    public static string? PlantNetApiKey
    {
        get
        {
            string? key = null;
            SetPlantNetApiKey(ref key);
            return string.IsNullOrWhiteSpace(key) ? null : key;
        }
    }

    static partial void SetPlantNetApiKey(ref string? key);
}
