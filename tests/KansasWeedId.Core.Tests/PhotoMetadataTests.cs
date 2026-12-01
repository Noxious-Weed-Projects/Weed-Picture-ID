using System.Text;
using KansasWeedId.Core.Identification;

namespace KansasWeedId.Core.Tests;

/// <summary>Small, well-formed image files for the tests, built by hand so their contents are known exactly.</summary>
public static class TestImages
{
    private static byte[] Segment(byte marker, params byte[][] parts)
    {
        var data = parts.SelectMany(p => p).ToArray();
        var length = data.Length + 2;
        return [0xFF, marker, (byte)(length >> 8), (byte)length, .. data];
    }

    private static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);

    /// <summary>An EXIF block (little-endian) with an orientation, a camera make and a pointer to a GPS directory.</summary>
    public static byte[] Exif(byte orientation)
    {
        var make = Ascii("TestCam\0");
        // Directory at 8: 3 entries (2 + 36 + 4 = 42 bytes), then the make string at 50.
        byte[] tiff =
        [
            0x49, 0x49, 0x2A, 0x00, 0x08, 0x00, 0x00, 0x00,
            0x03, 0x00,
            0x0F, 0x01, 0x02, 0x00, (byte)make.Length, 0x00, 0x00, 0x00, 50, 0x00, 0x00, 0x00,   // Make -> offset 50
            0x12, 0x01, 0x03, 0x00, 0x01, 0x00, 0x00, 0x00, orientation, 0x00, 0x00, 0x00,       // Orientation
            0x25, 0x88, 0x04, 0x00, 0x01, 0x00, 0x00, 0x00, 58, 0x00, 0x00, 0x00,                // GPS directory -> offset 58
            0x00, 0x00, 0x00, 0x00,
            .. make,
            .. Ascii("GPS-38.5231N-99.3091W"),
        ];
        return [.. Ascii("Exif\0\0"), .. tiff];
    }

    public static readonly byte[] Scan = [0x11, 0x22, 0xFF, 0x00, 0x33, 0xFF, 0xD0, 0x44]; // picture data with a stuffed 0xFF and a restart marker

    /// <summary>A JPEG with the given descriptive blocks. <paramref name="unique"/> makes each call's file different.</summary>
    public static byte[] Jpeg(byte? orientation = null, bool comment = false, bool xmp = false, bool trailer = false, bool unique = true)
    {
        var file = new List<byte> { 0xFF, 0xD8 };
        file.AddRange(Segment(0xE0, Ascii("JFIF\0"), [1, 1, 0, 0, 1, 0, 1, 0, 0]));
        if (orientation is { } o) file.AddRange(Segment(0xE1, Exif(o)));
        if (xmp) file.AddRange(Segment(0xE1, Ascii("http://ns.adobe.com/xap/1.0/\0<x:xmpmeta>Rush County, parcel 12</x:xmpmeta>")));
        if (comment) file.AddRange(Segment(0xFE, Ascii("taken at the Smith place")));
        file.AddRange(Segment(0xED, Ascii("Photoshop 3.0\0caption: owner J. Smith")));
        file.AddRange(Segment(0xE2, Ascii("ICC_PROFILE\0"), [1, 1, 9, 9]));
        file.AddRange(Segment(0xDB, unique ? Guid.NewGuid().ToByteArray() : [7, 7, 7]));
        file.AddRange(Segment(0xC0, [8, 0, 1, 0, 1, 1, 1, 0x11, 0]));
        file.AddRange(Segment(0xDA, [1, 1, 0, 0, 0x3F, 0]));
        file.AddRange(Scan);
        file.AddRange([0xFF, 0xD9]);
        if (trailer) file.AddRange(Ascii("TRAILER second picture and maker data"));
        return [.. file];
    }

    private static byte[] Chunk(string type, byte[] data)
    {
        var length = data.Length;
        return [(byte)(length >> 24), (byte)(length >> 16), (byte)(length >> 8), (byte)length, .. Ascii(type), .. data, 0, 0, 0, 0];
    }

    public static byte[] Png(bool text = false, bool trailer = false) =>
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        .. Chunk("IHDR", [0, 0, 0, 1, 0, 0, 0, 1, 8, 2, 0, 0, 0]),
        .. text ? Chunk("tEXt", Ascii("Comment\0at the Smith place")) : [],
        .. text ? Chunk("eXIf", Ascii("GPS-38.5231N")) : [],
        .. text ? Chunk("tIME", [7, 234, 5, 14, 9, 30, 0]) : [],
        .. Chunk("IDAT", Guid.NewGuid().ToByteArray()),
        .. Chunk("IEND", []),
        .. trailer ? Ascii("TRAILER") : [],
    ];
}

public sealed class PhotoMetadataTests
{
    private static bool Contains(byte[] haystack, string text)
    {
        var needle = Encoding.ASCII.GetBytes(text);
        for (var i = 0; i + needle.Length <= haystack.Length; i++)
            if (haystack.AsSpan(i, needle.Length).SequenceEqual(needle)) return true;
        return false;
    }

    [Fact]
    public void Location_camera_comment_and_trailer_are_removed_from_a_jpeg_and_the_picture_data_is_untouched()
    {
        var original = TestImages.Jpeg(orientation: 6, comment: true, xmp: true, trailer: true);
        Assert.True(Contains(original, "GPS-38.5231N"));

        var stripped = PhotoMetadata.Strip(original);

        foreach (var gone in new[] { "GPS-38.5231N", "TestCam", "Smith", "parcel 12", "xmpmeta", "Photoshop", "TRAILER" })
            Assert.False(Contains(stripped, gone), gone);
        Assert.True(Contains(stripped, "JFIF"));
        Assert.True(Contains(stripped, "ICC_PROFILE")); // colours still render correctly
        Assert.Equal([0xFF, 0xD8], stripped.Take(2));
        Assert.Equal([0xFF, 0xD9], stripped.TakeLast(2));
        // The picture data, between the scan header and the end marker, is byte for byte the same.
        var scan = stripped.AsSpan(stripped.Length - 2 - TestImages.Scan.Length, TestImages.Scan.Length);
        Assert.True(scan.SequenceEqual(TestImages.Scan));
        Assert.Equal(".jpg", FilePhotoStore.ImageKind(stripped));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(3, true)]
    [InlineData(6, true)]
    [InlineData(8, true)]
    public void Which_way_up_the_picture_is_survives_and_nothing_else_from_the_exif_block_does(byte orientation, bool kept)
    {
        var stripped = PhotoMetadata.Strip(TestImages.Jpeg(orientation: orientation));

        Assert.Equal(kept, Contains(stripped, "Exif"));
        Assert.False(Contains(stripped, "TestCam"));
        Assert.False(Contains(stripped, "GPS"));
        if (!kept) return;
        // The only EXIF content is one entry: tag 0x0112 (orientation) with the same value, placed after the JFIF header.
        var at = Enumerable.Range(0, stripped.Length - 4).First(i => stripped[i] == 0xFF && stripped[i + 1] == 0xE1);
        Assert.Equal(34, (stripped[at + 2] << 8) | stripped[at + 3]);
        Assert.Equal(orientation, stripped[at + 4 + 6 + 8 + 2 + 8]);
        Assert.True(at > Enumerable.Range(0, stripped.Length - 4).First(i => stripped[i] == 0xFF && stripped[i + 1] == 0xE0));
        // Stripping what is already stripped changes nothing.
        Assert.Equal(stripped, PhotoMetadata.Strip(stripped));
    }

    [Fact]
    public void Text_time_and_exif_chunks_and_any_trailer_are_removed_from_a_png()
    {
        var original = TestImages.Png(text: true, trailer: true);
        var stripped = PhotoMetadata.Strip(original);

        foreach (var gone in new[] { "tEXt", "eXIf", "tIME", "Smith", "GPS", "TRAILER" }) Assert.False(Contains(stripped, gone), gone);
        foreach (var kept in new[] { "IHDR", "IDAT", "IEND" }) Assert.True(Contains(stripped, kept), kept);
        Assert.Equal(".png", FilePhotoStore.ImageKind(stripped));
        Assert.Equal(stripped, PhotoMetadata.Strip(stripped));
    }

    [Fact]
    public void A_file_whose_structure_cannot_be_followed_is_refused_rather_than_kept_unchanged()
    {
        var good = TestImages.Jpeg(orientation: 6);
        Assert.Throws<NotSupportedException>(() => PhotoMetadata.Strip(good[..^2]));                 // no end marker
        Assert.Throws<NotSupportedException>(() => PhotoMetadata.Strip([0xFF, 0xD8, 0xFF, 0xE1, 9, 9])); // segment longer than the file
        Assert.Throws<NotSupportedException>(() => PhotoMetadata.Strip([0xFF, 0xD8, 0xFF]));
        Assert.Throws<NotSupportedException>(() => PhotoMetadata.Strip([0xFF, 0xD8, 0xFF, 0xE0, 0, 2, 0x12, 0x34]));
        Assert.Throws<NotSupportedException>(() => PhotoMetadata.Strip(TestImages.Png()[..20]));
        Assert.Throws<NotSupportedException>(() => PhotoMetadata.Strip("not an image"u8.ToArray()));
    }

    [Fact]
    public async Task What_the_photo_store_keeps_has_no_location_whatever_the_picker_handed_over()
    {
        var dir = Path.Combine(Path.GetTempPath(), "weedid-photos-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new FilePhotoStore(dir);
            var name = await store.SaveAsync(new MemoryStream(TestImages.Jpeg(orientation: 6, comment: true, xmp: true, trailer: true)));
            var stored = await File.ReadAllBytesAsync(store.PathOf(name));
            foreach (var gone in new[] { "GPS", "TestCam", "Smith", "parcel", "TRAILER" }) Assert.False(Contains(stored, gone), gone);

            // A damaged file is refused and nothing is written.
            await Assert.ThrowsAsync<NotSupportedException>(() => store.SaveAsync(new MemoryStream([0xFF, 0xD8, 0xFF, 0xE1, 9, 9])));
            Assert.Single(store.List());
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}
