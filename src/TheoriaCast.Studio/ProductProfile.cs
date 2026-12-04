using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TheoriaCast.Studio;

/// <summary>Role IDs, wardrobe choices and observation labels for one Studio product profile.</summary>
public sealed class ProductProfile
{
    private sealed record Entry(string Id, string[]? Aliases, float PositionX = 0, string? Task = null,
        string? Label = null);
    private sealed record Document(Entry[] Roles, Entry[] Variants, Entry[] Items, string DefaultVariant,
        Entry[] Assignments, Dictionary<string, string>? PresentationFields);

    private sealed class Index
    {
        private readonly (string Id, Regex Pattern)[] matchers;
        private readonly Dictionary<string, string> exact = new(StringComparer.OrdinalIgnoreCase);
        internal readonly IReadOnlyDictionary<string, Entry> Entries;
        internal readonly ReadOnlyCollection<string> Ids;

        internal Index(Entry[] entries)
        {
            ArgumentNullException.ThrowIfNull(entries);
            if (entries.Any(entry => entry is null || string.IsNullOrWhiteSpace(entry.Id) ||
                entry.Id != entry.Id.Trim() || !float.IsFinite(entry.PositionX)))
                throw new InvalidDataException("Every entry needs a nonempty ID and a finite position.");
            Entries = entries.ToDictionary(entry => entry.Id, StringComparer.OrdinalIgnoreCase);
            Ids = Array.AsReadOnly(entries.Select(entry => entry.Id).ToArray());
            matchers = entries.Select(entry =>
            {
                var aliases = (entry.Aliases ?? []).Append(entry.Id).Distinct(StringComparer.OrdinalIgnoreCase);
                var alternatives = aliases.Select(alias =>
                {
                    if (string.IsNullOrWhiteSpace(alias)) throw new InvalidDataException("Empty profile alias.");
                    // Interchangeable filename separators preserve older export naming conventions.
                    var words = Regex.Split(alias.Trim(), @"[ _-]+");
                    if (words.All(string.IsNullOrEmpty))
                        throw new InvalidDataException("A profile alias needs a name between separators.");
                    return string.Join(@"[ _-]*", words.Select(Regex.Escape));
                });
                var pattern = @"(?<![\p{L}\p{Nd}])(?:" + string.Join("|", alternatives) + @")(?![\p{L}\p{Nd}])";
                return (entry.Id, new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                    TimeSpan.FromMilliseconds(100)));
            }).ToArray();
            foreach (var entry in entries)
                foreach (var alias in (entry.Aliases ?? []).Append(entry.Id))
                    exact[alias] = Match(alias);
        }

        internal string Resolve(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";
            if (exact.TryGetValue(text, out var id)) return id;
            int separator = Math.Max(text.LastIndexOf('/'), text.LastIndexOf('\\'));
            return Match(separator < 0 ? text : text[(separator + 1)..]);
        }

        private string Match(string filename)
        {
            string found = "";
            foreach (var matcher in matchers)
            {
                if (!matcher.Pattern.IsMatch(filename)) continue;
                if (found.Length > 0) throw new InvalidDataException("Multiple profile entries match. Select a unique role or asset.");
                found = matcher.Id;
            }
            return found;
        }
    }

    private readonly Index roles, variants, items, assignments;
    private readonly IReadOnlyDictionary<string, string> presentationFields;
    public IReadOnlyList<string> Roles => roles.Ids;
    public IReadOnlyList<string> Variants => variants.Ids;
    public IReadOnlyList<string> Items => items.Ids;
    public string DefaultVariant { get; }

    private ProductProfile(Document data)
    {
        roles = new Index(data.Roles);
        variants = new Index(data.Variants);
        items = new Index(data.Items);
        assignments = new Index(data.Assignments);
        DefaultVariant = data.DefaultVariant ?? "";
        if (variants.Ids.Count == 0 ? DefaultVariant != "" : !variants.Ids.Contains(DefaultVariant, StringComparer.Ordinal))
            throw new InvalidDataException("The default variant must identify a configured variant.");
        presentationFields = data.PresentationFields ?? new();
        foreach (var (oldName, newName) in presentationFields)
        {
            if (string.IsNullOrWhiteSpace(oldName) || newName is not ("firstModelId" or "secondModelId"))
                throw new InvalidDataException("Unknown presentation field mapping.");
            if (oldName != newName && (oldName.Equals("firstModelId", StringComparison.OrdinalIgnoreCase) ||
                oldName.Equals("secondModelId", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("A canonical presentation field cannot be a legacy alias.");
        }
    }

    public static ProductProfile FromJson(string json) =>
        new(JsonSerializer.Deserialize<Document>(json, JsonSerializerOptions.Web)
            ?? throw new InvalidDataException("Missing product profile."));

    public string RoleOf(string? name) => roles.Resolve(name);
    public string VariantOf(string? name) => variants.Resolve(name);
    public string ItemOf(string? name) => items.Resolve(name);
    public string TaskOf(string? name)
    {
        var id = assignments.Resolve(name);
        return assignments.Entries.TryGetValue(id, out var entry) ? entry.Task ?? "general" : "general";
    }
    private Entry RequireRole(string roleId) =>
        !string.IsNullOrWhiteSpace(roleId) && roles.Entries.TryGetValue(roleId, out var role)
            ? role : throw new InvalidDataException("Choose a configured role ID.");

    public float PositionOf(string roleId) => RequireRole(roleId).PositionX;
    public string RoleLabel(string roleId)
    {
        var role = RequireRole(roleId);
        return role.Label ?? role.Id;
    }

    /// <summary>Import only the presentation object. Preserve model IDs, unrelated fields and the caller's input.</summary>
    public JsonObject ImportPresentation(JsonObject original)
    {
        var result = (JsonObject)original.DeepClone();
        foreach (var (oldName, newName) in presentationFields)
        {
            if (oldName == newName || !result.TryGetPropertyValue(oldName, out var value)) continue;
            if (result.TryGetPropertyValue(newName, out var existing) && !JsonNode.DeepEquals(existing, value))
                throw new InvalidDataException("Conflicting model assignments in the saved presentation.");
            result[newName] = value?.DeepClone();
            result.Remove(oldName);
        }
        return result;
    }
}
