using System.Text.Json.Nodes;
using WorkItems.Infrastructure;

namespace WorkItems.Projection;

/// <summary>
/// The state of the project folded from the project log (<see cref="Fold.Project"/>): the status list and its merges (#244's events, ordered by clock), the features, the lanes, the plans and attachments folders,
/// the test-result globs, the storage address proposal and the saved arrangements. <see cref="Fields"/> holds what an <c>imported</c> event carried that has no field of its own.
/// </summary>
internal sealed class ProjectState
{
    internal List<string> Statuses { get; set; } = [];
    /// <summary>Each rename in the order it was made: the replay moves the work items of the old name (their own status events say it too).</summary>
    internal List<(string From, string To, Hlc Clock)> StatusRenames { get; } = [];
    internal List<(string Name, IReadOnlyList<string> Statuses)> Merges { get; } = [];

    internal SetState FeatureSet { get; } = new();
    internal IReadOnlyList<string> Features => FeatureSet.Strings;
    /// <summary>Each feature rename in the order it was made: the replay renames a feature it still has under the old path (its spec folder moves with it).</summary>
    internal List<(string From, string To, Hlc Clock)> FeatureRenames { get; } = [];

    internal SetState LaneSet { get; } = new();
    /// <summary>The lanes (column, lane) in the order they were added.</summary>
    internal IReadOnlyList<(string Column, string Lane)> Lanes =>
        [.. LaneSet.Values.OfType<JsonObject>().Select(o => (Rules.Str(o, "column") ?? "", Rules.Str(o, "lane") ?? ""))];

    internal Stamped? PlansDir { get; set; }
    internal Stamped? AttachmentsDir { get; set; }
    internal Stamped? TestGlobs { get; set; }
    /// <summary>The project's sprints (#wi274), last write wins: <c>{length, start}</c> as the latest <c>sprints-set</c> says, or <c>{length: none}</c> where they were taken away.</summary>
    internal Stamped? Sprints { get; set; }
    /// <summary>The latest storage address proposed (provider, endpoint, bucket, path): never applied without this computer's approval.</summary>
    internal Stamped? StorageProposal { get; set; }

    /// <summary>The saved arrangements by name: the options, or null where an <c>arrangement-deleted</c> is the latest word.</summary>
    internal Dictionary<string, Stamped> ArrangementEntries { get; } = new(StringComparer.Ordinal);
    internal IReadOnlyDictionary<string, JsonNode> Arrangements => ArrangementEntries.Where(p => p.Value.Value is not null).ToDictionary(p => p.Key, p => p.Value.Value!);

    internal Dictionary<string, Stamped> Fields { get; } = new(StringComparer.Ordinal);
    internal List<SkippedEvent> Skipped { get; } = [];

    internal string? PlansDirValue => PlansDir?.Value is JsonValue v && v.TryGetValue(out string? s) ? s : null;
    internal string? AttachmentsDirValue => AttachmentsDir?.Value is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    /// <summary>A canonical JSON of the whole state, clocks included: two states are equal when their texts are.</summary>
    internal JsonObject Describe()
    {
        JsonObject o = new()
        {
            ["statuses"] = new JsonArray([.. Statuses.Select(s => (JsonNode?)JsonValue.Create(s))]),
            ["merges"] = new JsonArray([.. Merges.Select(m => (JsonNode?)new JsonObject { ["name"] = m.Name, ["statuses"] = new JsonArray([.. m.Statuses.Select(s => (JsonNode?)JsonValue.Create(s))]) })]),
            ["features"] = FeatureSet.ToJson(),
            ["lanes"] = LaneSet.ToJson(),
            ["plansDir"] = PlansDir?.Value?.DeepClone(),
            ["attachmentsDir"] = AttachmentsDir?.Value?.DeepClone(),
            ["testGlobs"] = TestGlobs?.Value?.DeepClone(),
            ["sprints"] = Sprints?.Value?.DeepClone(),
            ["storageProposal"] = StorageProposal?.Value?.DeepClone(),
            ["fields"] = Rules.Describe(Fields),
        };
        JsonObject arrangements = [];
        foreach (KeyValuePair<string, JsonNode> p in Arrangements.OrderBy(p => p.Key, StringComparer.Ordinal)) arrangements[p.Key] = p.Value.DeepClone();
        o["arrangements"] = arrangements;
        return o;
    }
}
