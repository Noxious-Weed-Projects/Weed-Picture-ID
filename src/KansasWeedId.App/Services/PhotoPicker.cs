namespace KansasWeedId.App.Services;

/// <summary>A photo the user took or chose, not yet copied into the app's folder.</summary>
public sealed record PickedPhoto(Func<Task<Stream>> Open);

/// <summary>Camera and gallery, behind an interface so the screens can be tested without a device.</summary>
public interface IPhotoPicker
{
    bool CanCapture { get; }

    /// <summary>Opens the camera. Returns nothing if the user backs out.</summary>
    Task<IReadOnlyList<PickedPhoto>> CaptureAsync();

    /// <summary>Opens the gallery for up to <paramref name="max"/> photos. Returns nothing if the user backs out.</summary>
    Task<IReadOnlyList<PickedPhoto>> PickAsync(int max);
}

public sealed class MauiPhotoPicker : IPhotoPicker
{
    private static MediaPickerOptions Options(string title, int limit = 1) => new()
    {
        Title = title,
        SelectionLimit = limit,
        // Scaled down before upload: the service resizes to 1280 px anyway, and a smaller file
        // matters on a weak rural signal.
        MaximumWidth = 1600,
        MaximumHeight = 1600,
        CompressionQuality = 85,
        // The copy that is uploaded carries no location, camera or date information: where a
        // plant was found stays on this device. Rotation is baked into the pixels instead.
        PreserveMetaData = false,
        RotateImage = true,
    };

    public bool CanCapture => MediaPicker.Default.IsCaptureSupported;

    public async Task<IReadOnlyList<PickedPhoto>> CaptureAsync()
    {
        if (!CanCapture) throw new InvalidOperationException("This device has no camera the app can use. Choose a photo instead.");
        var photo = await MediaPicker.Default.CapturePhotoAsync(Options("Photograph the plant"));
        return photo is null ? Array.Empty<PickedPhoto>() : new[] { new PickedPhoto(photo.OpenReadAsync) };
    }

    public async Task<IReadOnlyList<PickedPhoto>> PickAsync(int max)
    {
        var photos = await MediaPicker.Default.PickPhotosAsync(Options("Choose photos of the plant", Math.Max(1, max)));
        return photos is null ? Array.Empty<PickedPhoto>() : photos.Take(Math.Max(1, max)).Select(p => new PickedPhoto(p.OpenReadAsync)).ToList();
    }
}
