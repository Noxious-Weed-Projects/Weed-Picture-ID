namespace KansasWeedId.Core.Identification;

/// <summary>
/// Removes everything from a photo file that says where, when or with what it was taken, before
/// the app keeps it. The picture itself is not re-encoded: only the descriptive blocks are left
/// out. The one thing kept from them is which way up the picture is.
///
/// This is done here, in the app, so it does not depend on what the system photo picker does.
/// A file whose structure cannot be followed is refused, never stored unchanged.
/// </summary>
public static class PhotoMetadata
{
    private const string Unreadable = "This photo's file could not be read safely. Choose another photo.";

    /// <summary>The same picture with no location, camera, date, comment or thumbnail blocks. Throws <see cref="NotSupportedException"/> for a file that is not a well-formed JPEG or PNG.</summary>
    public static byte[] Strip(byte[] bytes) => FilePhotoStore.ImageKind(bytes) switch
    {
        ".jpg" => StripJpeg(bytes),
        ".png" => StripPng(bytes),
        _ => throw new NotSupportedException("This photo is not a JPEG or PNG image. Choose another photo."),
    };

    // ---------- JPEG ----------
    // A JPEG is a list of segments, each starting 0xFF <marker>. Most carry a two-byte length.
    // Picture data follows a "start of scan" segment and runs to the next real marker.

    private static byte[] StripJpeg(byte[] b)
    {
        var kept = new List<(int Start, int Length)>();
        int? orientation = null;
        var leading = 0;          // how many kept segments are the JFIF header(s) that must stay first
        var seenOther = false;
        var i = 2;                // after the start-of-image marker
        var ended = false;

        while (i < b.Length && !ended)
        {
            if (b[i] != 0xFF) throw new NotSupportedException(Unreadable);
            if (i + 1 >= b.Length) throw new NotSupportedException(Unreadable);
            var marker = b[i + 1];
            if (marker == 0xFF) { i++; continue; } // fill byte

            if (marker == 0xD9) // end of image: anything after it (a second picture, a maker's trailer) is dropped
            {
                kept.Add((i, 2));
                ended = true;
                break;
            }
            if (marker is 0x01 or (>= 0xD0 and <= 0xD7)) // markers with no length
            {
                kept.Add((i, 2));
                i += 2;
                continue;
            }
            if (marker is 0x00 or 0xD8 || i + 3 >= b.Length) throw new NotSupportedException(Unreadable);

            var length = (b[i + 2] << 8) | b[i + 3];
            if (length < 2 || i + 2 + length > b.Length) throw new NotSupportedException(Unreadable);
            var dataStart = i + 4;
            var dataLength = length - 2;
            var segmentLength = 2 + length;

            var keep = true;
            if (marker == 0xFE) keep = false; // comment
            else if (marker is >= 0xE0 and <= 0xEF)
            {
                keep = marker switch
                {
                    0xE0 => StartsWith(b, dataStart, dataLength, "JFIF\0") || StartsWith(b, dataStart, dataLength, "JFXX\0"),
                    0xE2 => StartsWith(b, dataStart, dataLength, "ICC_PROFILE\0"),   // colour profile: needed to show the colours right
                    0xEE => StartsWith(b, dataStart, dataLength, "Adobe"),            // colour transform flag: needed to decode
                    _ => false,                                                       // EXIF, XMP, IPTC, maker notes, thumbnails
                };
                if (marker == 0xE1 && StartsWith(b, dataStart, dataLength, "Exif\0\0")) orientation ??= ReadOrientation(b, dataStart + 6, dataLength - 6);
                if (marker == 0xE0 && keep && StartsWith(b, dataStart, dataLength, "JFXX\0")) keep = false; // JFXX is a thumbnail
            }

            if (keep)
            {
                kept.Add((i, segmentLength));
                if (marker == 0xE0 && !seenOther) leading = kept.Count; else seenOther = true;
            }
            i += segmentLength;

            if (marker == 0xDA)
            {
                // Picture data: runs until 0xFF followed by something that is not a stuffed zero,
                // a restart marker or a fill byte.
                var start = i;
                while (i < b.Length)
                {
                    if (b[i] != 0xFF) { i++; continue; }
                    if (i + 1 >= b.Length) throw new NotSupportedException(Unreadable);
                    var next = b[i + 1];
                    if (next == 0x00 || next is >= 0xD0 and <= 0xD7) { i += 2; continue; }
                    if (next == 0xFF) { i++; continue; }
                    break;
                }
                if (i >= b.Length) throw new NotSupportedException(Unreadable); // no end-of-image marker
                kept.Add((start, i - start));
            }
        }
        if (!ended) throw new NotSupportedException(Unreadable);

        using var output = new MemoryStream(b.Length);
        output.Write(b, 0, 2);
        for (var k = 0; k < kept.Count; k++)
        {
            if (k == leading && orientation is >= 2 and <= 8) output.Write(OrientationSegment((byte)orientation.Value));
            output.Write(b, kept[k].Start, kept[k].Length);
        }
        return output.ToArray();
    }

    private static bool StartsWith(byte[] b, int start, int length, string text)
    {
        if (length < text.Length) return false;
        for (var k = 0; k < text.Length; k++) if (b[start + k] != (byte)text[k]) return false;
        return true;
    }

    /// <summary>The orientation value (1 to 8) from an EXIF block, or null when it has none or cannot be followed.</summary>
    private static int? ReadOrientation(byte[] b, int tiff, int length)
    {
        if (length < 14) return null;
        var end = tiff + length;
        bool little;
        if (b[tiff] == 0x49 && b[tiff + 1] == 0x49) little = true;
        else if (b[tiff] == 0x4D && b[tiff + 1] == 0x4D) little = false;
        else return null;
        int U16(int at) => little ? b[at] | (b[at + 1] << 8) : (b[at] << 8) | b[at + 1];
        long U32(int at) => little
            ? b[at] | ((long)b[at + 1] << 8) | ((long)b[at + 2] << 16) | ((long)b[at + 3] << 24)
            : ((long)b[at] << 24) | ((long)b[at + 1] << 16) | ((long)b[at + 2] << 8) | b[at + 3];
        if (U16(tiff + 2) != 42) return null;
        var offset = U32(tiff + 4);
        if (offset < 8 || tiff + offset + 2 > end) return null;
        var directory = tiff + (int)offset;
        var count = U16(directory);
        for (var k = 0; k < count; k++)
        {
            var entry = directory + 2 + k * 12;
            if (entry + 12 > end) return null;
            if (U16(entry) != 0x0112) continue;
            var value = U16(entry + 8);
            return value is >= 1 and <= 8 ? value : null;
        }
        return null;
    }

    /// <summary>A minimal EXIF block that carries only the picture's orientation.</summary>
    private static byte[] OrientationSegment(byte orientation) =>
    [
        0xFF, 0xE1, 0x00, 0x22,                               // APP1, length 34
        0x45, 0x78, 0x69, 0x66, 0x00, 0x00,                   // "Exif\0\0"
        0x49, 0x49, 0x2A, 0x00, 0x08, 0x00, 0x00, 0x00,       // little-endian TIFF header, directory at 8
        0x01, 0x00,                                           // one entry
        0x12, 0x01, 0x03, 0x00, 0x01, 0x00, 0x00, 0x00, orientation, 0x00, 0x00, 0x00, // Orientation, SHORT, count 1
        0x00, 0x00, 0x00, 0x00,                               // no further directory
    ];

    // ---------- PNG ----------
    // A PNG is a signature followed by chunks: length, four-letter type, data, checksum.

    private static readonly HashSet<string> DroppedPngChunks = new(StringComparer.Ordinal) { "tEXt", "zTXt", "iTXt", "eXIf", "tIME", "dSIG" };

    private static byte[] StripPng(byte[] b)
    {
        using var output = new MemoryStream(b.Length);
        output.Write(b, 0, 8);
        var i = 8;
        while (true)
        {
            if (i + 12 > b.Length) throw new NotSupportedException(Unreadable);
            var length = ((long)b[i] << 24) | ((long)b[i + 1] << 16) | ((long)b[i + 2] << 8) | b[i + 3];
            var total = 12 + length;
            if (length > int.MaxValue || i + total > b.Length) throw new NotSupportedException(Unreadable);
            var type = System.Text.Encoding.ASCII.GetString(b, i + 4, 4);
            if (!DroppedPngChunks.Contains(type)) output.Write(b, i, (int)total);
            i += (int)total;
            if (type == "IEND") break; // anything after the end chunk is dropped
        }
        return output.ToArray();
    }
}
