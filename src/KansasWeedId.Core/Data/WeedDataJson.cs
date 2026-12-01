using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace KansasWeedId.Core.Data;

/// <summary>The one place that says how weeds.json is written and read.</summary>
public static class WeedDataJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>The same shape without indentation, for rows stored in the database.</summary>
    public static readonly JsonSerializerOptions Compact = new(Options) { WriteIndented = false };

    public static string Serialize(WeedDataFile file) => JsonSerializer.Serialize(file, Options);

    public static WeedDataFile Deserialize(string json) =>
        JsonSerializer.Deserialize<WeedDataFile>(json, Options) ?? throw new InvalidDataException("weeds.json is empty.");
}
