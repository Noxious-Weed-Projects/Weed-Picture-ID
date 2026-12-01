using System.Globalization;
using KansasWeedId.Core.Storage;

namespace KansasWeedId.Core.Identification;

/// <summary>Photos kept as files in one folder on the device.</summary>
public sealed class FilePhotoStore(string directory) : IPhotoStore
{
    public async Task<string> SaveAsync(Stream photo)
    {
        Directory.CreateDirectory(directory);
        using var buffer = new MemoryStream();
        await photo.CopyToAsync(buffer).ConfigureAwait(false);
        var bytes = buffer.ToArray();

        // The identification service takes JPEG and PNG only, so the type is read from the file
        // itself, not from its name. Anything else (HEIC, WebP, a non-image) is refused here,
        // where the user can choose another photo, not after it has been sent.
        var extension = ImageKind(bytes) ?? throw new NotSupportedException("This photo is not a JPEG or PNG image. Choose another photo.");
        // Location, camera, date and comment blocks are removed here, whatever the photo picker did,
        // so no stored, uploaded or exported photo says where or when it was taken.
        bytes = PhotoMetadata.Strip(bytes);
        var name = $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..8]}{extension}";
        await File.WriteAllBytesAsync(Path.Combine(directory, name), bytes).ConfigureAwait(false);
        return name;
    }

    /// <summary>".jpg" or ".png" from the file's first bytes, or null when it is neither.</summary>
    public static string? ImageKind(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) return ".jpg";
        ReadOnlySpan<byte> png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        return bytes.Length >= 8 && bytes[..8].SequenceEqual(png) ? ".png" : null;
    }

    public Task<Stream> OpenAsync(string fileName) => Task.FromResult<Stream>(File.OpenRead(PathOf(fileName)));

    // Only the file name is used, so a stored name can never point outside the photo folder.
    public string PathOf(string fileName) => Path.Combine(directory, Path.GetFileName(fileName));

    public bool Exists(string fileName) => File.Exists(PathOf(fileName));

    public void Delete(string fileName)
    {
        try
        {
            var path = PathOf(fileName);
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException)
        {
            // The file is open somewhere (being shown or sent). It is swept up later.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public IReadOnlyList<string> List() =>
        Directory.Exists(directory) ? Directory.EnumerateFiles(directory).Select(Path.GetFileName).Where(n => n is not null).Select(n => n!).ToList() : [];
}

/// <summary>
/// The sentences the app writes about an identification result. They are the app's wording, and
/// none of them states an identification as certain.
/// </summary>
public static class IdentificationText
{
    public const string NeverCertain = "A photo match is never certain. Check the plant against the description before acting.";

    public const string FederalCaution = "A photo match is never certain. This plant is on the federal quarantine list, not the Kansas noxious weed list: the order prohibits moving it and gives no control methods.";

    /// <summary>Shown with "Not on the regulated lists": what that outcome does and does not mean.</summary>
    public const string NotListedCaution = "This does not prove the plant is not a regulated weed. A poor photo can mislead the service, and the lists are matched by scientific name, so a plant the service files under a name the app does not know can be missed. If in doubt, use Identify by description.";

    public const string Queued = "No signal. The photos are saved and will be sent when you tap Send waiting photos. Meanwhile you can use Identify by description.";

    /// <summary>The service's confidence as a percentage. Never "100%": no photo match is certain.</summary>
    public static string Percent(double score)
    {
        if (score >= 0.995) return "over 99%";
        if (score < 0.01) return score > 0 ? "under 1%" : "0%";
        return Math.Round(score * 100, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture) + "%";
    }

    /// <summary>The confidence as a whole number for a spreadsheet, by the same rule as <see cref="Percent"/>: never 100.</summary>
    public static int PercentNumber(double score) =>
        (int)Math.Min(99, Math.Round(Math.Clamp(score, 0, 1) * 100, MidpointRounding.AwayFromZero));

    /// <summary>"the county-option noxious weed list (Atchison County), not the statewide list", for a county-option weed.</summary>
    private static string CountyList(string county) =>
        $"the county-option noxious weed list{(county.Length > 0 ? $" ({county} County)" : "")}, not the statewide noxious weed list";

    private static string Choices(int count) => count == 1 ? "choice" : $"top {count} choices";

    /// <summary>Why the result has the outcome it has, in a sentence or two.</summary>
    /// <param name="countyOption">For a county-option weed, the county its document names ("" when it names none); null for any other plant.</param>
    public static string Explain(MatchResult result, string serviceName, Func<CandidateMatch, string?> regulatedName, Func<CandidateMatch, string?>? countyOption = null)
    {
        var first = result.Candidates.FirstOrDefault();
        if (first is null) return $"{serviceName} returned no candidates.";
        var lead = result.Lead ?? first;
        var leadName = (regulatedName(lead) ?? lead.Candidate.ScientificName).TrimEnd('.');
        var list = lead.IsFederalOnly ? "the federal quarantine list (not the Kansas noxious weed list)"
            : countyOption?.Invoke(lead) is { } county ? CountyList(county)
            : "the Kansas list";

        switch (result.Outcome)
        {
            case IdentificationOutcome.Regulated:
                return $"{serviceName}'s first choice is {first.Candidate.ScientificName} ({Percent(first.Candidate.Score)}), which is on {list}{(list.Contains(", not the statewide") ? "," : "")} as {leadName}.";

            case IdentificationOutcome.Possible:
                var place = result.Candidates.ToList().IndexOf(lead);
                string reason;
                if (lead.Uncertain) reason = "the name it gave does not point firmly at the regulated plant";
                else if (place > 0) reason = $"it is {serviceName}'s {(place == 1 ? "second" : "third")} choice ({Percent(lead.Candidate.Score)}), not its first";
                else reason = $"{serviceName} is not confident ({Percent(lead.Candidate.Score)})";
                return $"{leadName}, which is on {list}, is among {serviceName}'s {Choices(result.Candidates.Count)}, but {reason}.";

            default:
                var common = first.Candidate.CommonNames.Count > 0 ? $", {first.Candidate.CommonNames[0]}" : "";
                var listed = result.Candidates.Where(c => c.IsRegulated).ToList();
                var aside = listed.Count == 0 ? "" : $" A listed plant appears lower down at {Percent(listed[0].Candidate.Score)}, which is too low to count as a possible match.";
                return $"None of the names in {serviceName}'s {Choices(result.Candidates.Count)} was found on the Kansas or federal lists with any weight. Its first choice is {first.Candidate.ScientificName}{common} ({Percent(first.Candidate.Score)}).{aside}";
        }
    }

    /// <summary>What a candidate is, in terms of the lists.</summary>
    public static string StatusOf(CandidateMatch match, string? regulatedName, string? countyOption = null) => match.Kind switch
    {
        MatchKind.Weed when countyOption is not null =>
            $"County-option noxious weed{(countyOption.Length > 0 ? $" ({countyOption} County)" : "")}: {regulatedName ?? "regulated weed"}" + (match.Uncertain ? " (uncertain link)" : ""),
        MatchKind.Weed => $"On the Kansas list: {regulatedName ?? "regulated weed"}" + (match.Uncertain ? " (uncertain link)" : ""),
        MatchKind.Federal => "On the federal quarantine list" + (regulatedName is null ? "" : $": {regulatedName.TrimEnd('.')}") + (match.Uncertain ? " (uncertain link)" : ""),
        MatchKind.FederalGenus => $"Covered by the federal quarantine: {(regulatedName ?? "whole genus").TrimEnd('.')}" + (match.Uncertain ? " (genus only)" : ""),
        MatchKind.FederalException => "In a regulated genus, but not covered by the federal order",
        _ => "Name not found on the regulated lists",
    };
}
