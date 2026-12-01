using KansasWeedId.Core.Sightings;

namespace KansasWeedId.App.Services;

/// <summary>The device's position through MAUI. The position is read only when a sighting asks for it and is never sent anywhere.</summary>
public sealed class MauiLocationProvider : ILocationProvider
{
    /// <summary>"Restricted" is how an approximate-only grant is reported; an approximate position is still a position, shown with its accuracy.</summary>
    private static bool Allowed(PermissionStatus status) => status is PermissionStatus.Granted or PermissionStatus.Restricted;

    public async Task<bool> IsAllowedAsync()
    {
        try
        {
            return Allowed(await Permissions.CheckStatusAsync<Permissions.LocationWhenInUse>());
        }
        catch (Exception)
        {
            return false;
        }
    }

    public async Task<LocationResult> GetAsync(bool askPermission, CancellationToken cancellationToken = default)
    {
        try
        {
            var status = await Permissions.CheckStatusAsync<Permissions.LocationWhenInUse>();
            if (!Allowed(status) && askPermission)
                status = await MainThread.InvokeOnMainThreadAsync(Permissions.RequestAsync<Permissions.LocationWhenInUse>);
            if (!Allowed(status)) return new LocationResult(LocationStatus.Denied, null);

            var request = new GeolocationRequest(GeolocationAccuracy.Best, TimeSpan.FromSeconds(20));
            var location = await Geolocation.Default.GetLocationAsync(request, cancellationToken);
            if (location is null) return new LocationResult(LocationStatus.Unavailable, null);
            return new LocationResult(LocationStatus.Ok, new LocationFix(location.Latitude, location.Longitude, location.Accuracy));
        }
        catch (FeatureNotEnabledException)
        {
            return new LocationResult(LocationStatus.Off, null);
        }
        catch (PermissionException)
        {
            return new LocationResult(LocationStatus.Denied, null);
        }
        catch (Exception)
        {
            // No location hardware, a timeout, or the request was cancelled.
            return new LocationResult(LocationStatus.Unavailable, null);
        }
    }
}

/// <summary>Hands an exported file to the user: the share sheet on a phone, a Save dialog on a PC. The user always chooses where it goes.</summary>
public interface IFileExporter
{
    /// <summary>
    /// Opens the destination, lets <paramref name="write"/> fill it, and returns a sentence saying
    /// where the file went. Writing straight to the destination keeps a large export out of memory.
    /// </summary>
    Task<string> ExportAsync(string fileName, Func<Stream, Task> write, string title);
}

public sealed class MauiFileExporter : IFileExporter
{
    public const string Cancelled = "Export cancelled. Nothing was written.";

    public async Task<string> ExportAsync(string fileName, Func<Stream, Task> write, string title)
    {
        fileName = Path.GetFileName(fileName);
#if WINDOWS
        // On a PC the user chooses where the file goes. Nothing is written to a default folder,
        // because Documents is often synchronised to a cloud service and the file holds GPS points.
        var extension = Path.GetExtension(fileName);
        var picker = new Windows.Storage.Pickers.FileSavePicker
        {
            SuggestedFileName = Path.GetFileNameWithoutExtension(fileName),
            SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary,
        };
        picker.FileTypeChoices.Add(extension.Equals(".zip", StringComparison.OrdinalIgnoreCase) ? "Zip archive" : "CSV file", new List<string> { extension });
        if (Application.Current?.Windows.FirstOrDefault()?.Handler?.PlatformView is not MauiWinUIWindow window)
            throw new InvalidOperationException("The app window is not available for the Save dialog.");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, window.WindowHandle);
        var file = await picker.PickSaveFileAsync();
        if (file is null) return Cancelled;
        var path = file.Path;
        await WriteAsync(path, write);
        return $"Saved to {path}";
#else
        // Written to the app's cache and passed to the system share sheet; the user chooses where it goes.
        // Earlier exports left in the cache are removed first.
        var folder = Path.Combine(FileSystem.CacheDirectory, "exports");
        Directory.CreateDirectory(folder);
        foreach (var old in Directory.EnumerateFiles(folder))
        {
            try { File.Delete(old); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        var path = Path.Combine(folder, fileName);
        await WriteAsync(path, write);
        await MainThread.InvokeOnMainThreadAsync(() => Share.Default.RequestAsync(new ShareFileRequest(title, new ShareFile(path))));
        return $"{fileName} was handed to the share sheet. Choose where to save or send it.";
#endif
    }

    /// <summary>Fills the file; a file left half written by a failure is removed.</summary>
    private static async Task WriteAsync(string path, Func<Stream, Task> write)
    {
        try
        {
            await using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            await write(stream);
        }
        catch
        {
            try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }
}
