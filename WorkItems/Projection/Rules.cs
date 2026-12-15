using System.Text.Json;
using System.Text.Json.Nodes;
using WorkItems.Infrastructure;

namespace WorkItems.Projection;

/// <summary>A value and the clock of the event that set it: the unit of "the highest clock wins" for every scalar field.</summary>
internal readonly record struct Stamped(JsonNode? Value, Hlc Clock);

/// <summary>
/// The conflict rules of the plan's section 5, as small pure helpers the fold uses. Nothing here reads a file or knows a command.
/// Scalars: the highest clock wins (<see cref="Put"/>). Sets: per element the latest add or remove wins (<see cref="SetState"/>). Tombstones are decided by the fold, which skips what comes after one.
/// </summary>
internal static class Rules
{
    /// <summary>Fields that describe an event, not the board (a hand edit adopted as an event says <c>src: file</c>): never part of a state.</summary>
    private static readonly HashSet<string> MetaFields = new(StringComparer.Ordinal) { "src" };

    private static readonly JsonSerializerOptions Compact = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The events the fold uses: replayable, of a kind and version this app knows, each id once (the same event in two logs counts once), in the order of their clocks (ties by id), whatever order they came in.</summary>
    internal static IReadOnlyList<BoardEvent> Ordered(IEnumerable<BoardEvent> events) =>
        [.. events.Where(e => e.Replayable && !e.Unknown && !string.IsNullOrEmpty(e.Id))
            .GroupBy(e => e.Id!, StringComparer.Ordinal)
            .Select(g => g.OrderBy(e => e.Clock).ThenBy(e => e.Line, StringComparer.Ordinal).First())
            .OrderBy(e => e.Clock).ThenBy(e => e.Id, StringComparer.Ordinal)];

    /// <summary>"wi:246" as ("wi", "246"); a target without a colon is its own prefix ("proj").</summary>
    internal static (string Prefix, string Id) Split(string? target)
    {
        if (string.IsNullOrEmpty(target)) return ("", "");
        int i = target.IndexOf(':');
        return i < 0 ? (target, "") : (target[..i], target[(i + 1)..]);
    }

    /// <summary>Sets <paramref name="name"/> unless a newer clock set it already: the highest clock wins, whatever order the events are applied in.</summary>
    internal static bool Put(Dictionary<string, Stamped> fields, string name, JsonNode? value, Hlc clock)
    {
        if (MetaFields.Contains(name)) return false;
        if (fields.TryGetValue(name, out Stamped old) && old.Clock.CompareTo(clock) > 0) return false;
        fields[name] = new Stamped(value?.DeepClone(), clock);
        return true;
    }

    internal static JsonNode? Get(JsonObject f, params string[] names)
    {
        foreach (string n in names)
            if (f.TryGetPropertyValue(n, out JsonNode? v)) return v;
        return null;
    }

    /// <summary>
    /// The sprints an event or a config says (#wi274), in the one shape the views compare: <c>{length, start}</c> for a weekly length, <c>{length}</c> for a month (its start is not used),
    /// null for none, an unknown length or a weekly one with no valid start.
    /// </summary>
    internal static JsonNode? Sprints(JsonObject f)
    {
        string? length = Str(f, "length");
        if (length is null || !WorkItems.PublicDTOs.SprintSetting.Lengths.Contains(length)) return null;
        if (length == "month") return new JsonObject { ["length"] = length };
        string? start = Str(f, "start");
        return start is not null && DateOnly.TryParseExact(start, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _)
            ? new JsonObject { ["length"] = length, ["start"] = start } : null;
    }

    internal static bool Has(JsonObject f, string name) => f.ContainsKey(name);

    internal static string? Str(JsonObject f, params string[] names) => Get(f, names) is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    internal static bool? Bool(JsonObject f, string name) => f[name] is JsonValue v && v.TryGetValue(out bool b) ? b : null;

    internal static IEnumerable<string> Strings(JsonNode? n) =>
        n is JsonArray a ? a.Select(x => x is JsonValue v && v.TryGetValue(out string? s) ? s : null).OfType<string>() : n is JsonValue one && one.TryGetValue(out string? t) ? [t] : [];

    /// <summary>The element a set event adds or removes: its <c>value</c>; or the only field it has; or all its fields (a test is <c>{suite, test}</c>).</summary>
    internal static JsonNode? Element(JsonObject f)
    {
        if (f["value"] is { } v) return v;
        List<KeyValuePair<string, JsonNode?>> own = [.. f.Where(p => !MetaFields.Contains(p.Key))];
        return own.Count == 1 ? own[0].Value : own.Count == 0 ? null : f;
    }

    /// <summary>The same JSON text for the same value whatever order an object's keys came in: the key of a set element.</summary>
    internal static string Canon(JsonNode? n) => Sorted(n)?.ToJsonString(Compact) ?? "null";

    private static JsonNode? Sorted(JsonNode? n) => n switch
    {
        JsonObject o => new JsonObject(o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, Sorted(p.Value)))),
        JsonArray a => new JsonArray(a.Select(Sorted).ToArray()),
        null => null,
        _ => n.DeepClone(),
    };

    internal static JsonObject Describe(IReadOnlyDictionary<string, Stamped> fields)
    {
        JsonObject o = [];
        foreach (KeyValuePair<string, Stamped> p in fields.OrderBy(p => p.Key, StringComparer.Ordinal))
            o[p.Key] = new JsonObject { ["v"] = p.Value.Value?.DeepClone(), ["c"] = p.Value.Clock.ToString() };
        return o;
    }
}

/// <summary>A set (contributors, dependencies, docs, tests, commits, attachments, lanes, features): per element the latest add or remove wins; an element is told apart by its canonical JSON.</summary>
internal sealed class SetState
{
    private readonly Dictionary<string, (JsonNode Value, bool Present, Hlc Clock)> elements = new(StringComparer.Ordinal);

    /// <summary>Some event said what the set holds (an element added or removed, or a whole list carried): the replay compares only sets it knows.</summary>
    internal bool Known { get; private set; }

    internal void Touch() => Known = true;

    /// <summary><paramref name="key"/>: what tells two elements apart when it is not their whole value (an attachment is told apart by its path, not its size).</summary>
    internal void Apply(JsonNode? value, bool present, Hlc clock, string? key = null)
    {
        Known = true;
        if (value is null) return;
        key ??= Rules.Canon(value);
        if (elements.TryGetValue(key, out var old) && old.Clock.CompareTo(clock) > 0) return;
        elements[key] = (value.DeepClone(), present, clock);
    }

    internal bool Contains(JsonNode value) => elements.TryGetValue(Rules.Canon(value), out var e) && e.Present;

    internal bool Contains(string value) => Contains(JsonValue.Create(value)!);

    /// <summary>The present elements, oldest add first (ties by the element's text), so the order is the same on every computer.</summary>
    internal IReadOnlyList<JsonNode> Values => [.. elements.Where(p => p.Value.Present).OrderBy(p => p.Value.Clock).ThenBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Value.Value)];

    internal IReadOnlyList<string> Strings => [.. Values.Select(v => v is JsonValue j && j.TryGetValue(out string? s) ? s : null).OfType<string>()];

    internal JsonArray ToJson() => new([.. Values.Select(v => v.DeepClone())]);
}
