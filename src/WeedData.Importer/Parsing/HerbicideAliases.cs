using System.Text.Json;

namespace WeedData.Importer.Parsing;

/// <summary>
/// Maps the different spellings the documents use for one active ingredient to a single key
/// (for example "metsulfuron methyl", "metsulfuron-methyl" and "metsulfuron"). The key is only
/// used to recognise the same active ingredient in rotation logic; printed names are never changed.
/// Loaded from source-docs/herbicide-aliases.json so it can be extended without code changes.
/// </summary>
public sealed class HerbicideAliases
{
    private readonly Dictionary<string, string> _map;

    public HerbicideAliases(Dictionary<string, string>? map = null) =>
        _map = new Dictionary<string, string>(map ?? [], StringComparer.OrdinalIgnoreCase);

    public static HerbicideAliases Load(string path)
    {
        if (!File.Exists(path)) return new HerbicideAliases();
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (doc.RootElement.TryGetProperty("aliases", out var aliases))
            foreach (var p in aliases.EnumerateObject()) map[p.Name] = p.Value.GetString() ?? p.Name;
        return new HerbicideAliases(map);
    }

    public string KeyFor(string printedName)
    {
        var name = TextUtil.Collapse(printedName).ToLowerInvariant();
        return _map.TryGetValue(name, out var key) ? key.ToLowerInvariant() : name;
    }
}
