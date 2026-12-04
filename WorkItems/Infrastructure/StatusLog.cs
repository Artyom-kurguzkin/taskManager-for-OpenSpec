using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using OpenSpecStore;
using WorkItems.PublicDTOs;

namespace WorkItems.Infrastructure;

/// <summary>
/// The project's status changes (add, rename, remove, move, merge, unmerge) as events in the events.log at the top of the changes folder, in the format of the work items' own logs (<see cref="EventLog"/>), kind <c>status-&lt;op&gt;</c>,
/// the text a small JSON object with the event's id. The board sync carries that file like every other events.log (a union of lines, each once). Lines of other kinds in it are left alone.
/// </summary>
internal static class StatusLog
{
    private const string KindPrefix = "status-";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private sealed record Body(string Id, string Name, string? To = null, string? After = null, IReadOnlyList<string>? Statuses = null, IReadOnlyList<string>? Columns = null);

    internal static string? Folder => OpenSpecStoreApi.OpenSpecRoot is string root ? Path.Combine(root, "changes") : null;

    /// <summary>Six hex digits naming this computer and this repository: the start of every event id this app writes here, so an event of this app is never taken for another computer's.</summary>
    internal static string Origin()
    {
        string key = Environment.MachineName + "|" + Path.GetFullPath(OpenSpecStoreApi.RepoRoot ?? "");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..6].ToLowerInvariant();
    }

    internal static string NewId() => Origin() + "-" + Guid.NewGuid().ToString("N")[..10];

    /// <summary>Appends the event (a log that cannot be written is no failure of what happened). <paramref name="id"/>: given when the same event goes in several projects' logs.</summary>
    internal static void Append(string by, string op, string name, string? to = null, string? after = null, IReadOnlyList<string>? statuses = null, IReadOnlyList<string>? columns = null, string? id = null)
    {
        if (Folder is not string folder || !Directory.Exists(folder)) return;
        string text = JsonSerializer.Serialize(new Body(id ?? NewId(), name, to, after, statuses, columns), Json);
        EventLog.Append(folder, by, [(KindPrefix + op, text)]);
    }

    /// <summary>
    /// Reading only: a status line of #244 (kind <c>status-&lt;op&gt;</c>, a JSON body with an id and a name but no clock) as an event of the board's log: its id, and every other key of the body as the fields it sets.
    /// The line stays as it is; the reader gives it the clock "line time / 0000 / origin" (see <see cref="EventLog.ReadEvents(string)"/>). Null when the line is not one of these.
    /// </summary>
    internal static (string Id, JsonObject Fields)? Upcast(string kind, JsonObject body)
    {
        if (!kind.StartsWith(KindPrefix, StringComparison.Ordinal)) return null;
        if (body["id"] is not JsonValue id || !id.TryGetValue(out string? idText) || idText.Length == 0) return null;
        if (body["name"] is not JsonValue name || !name.TryGetValue(out string? nameText) || nameText.Length == 0) return null;
        JsonObject fields = [];
        foreach (KeyValuePair<string, JsonNode?> p in body)
            if (p.Key != "id") fields[p.Key] = p.Value?.DeepClone();
        return (idText, fields);
    }

    /// <summary>What <see cref="Read"/> made of each log, by full path, with the stamp (size and modified time) the file had before it was read.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Stamp, IReadOnlyList<StatusEvent> Events)> Kept = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Every status event of the project, oldest first (lines with the same time keep the file's order). Read again only when the log's size or modified time moved (#wi247 1.43: the board read and parsed
    /// it on every draw); an unchanged log answers with the same list.
    /// </summary>
    internal static IReadOnlyList<StatusEvent> Read()
    {
        if (Folder is not string folder) return [];
        string path = Path.GetFullPath(EventLog.PathIn(folder));
        FileInfo info = new(path);
        if (!info.Exists) return [];
        string stamp = $"{info.Length}:{info.LastWriteTimeUtc.Ticks}";   // taken before the read: a write meanwhile moves it, and the next call reads again
        if (Kept.TryGetValue(path, out var kept) && kept.Stamp == stamp) return kept.Events;
        IReadOnlyList<StatusEvent> read = Parse(folder);
        Kept[path] = (stamp, read);
        return read;
    }

    private static IReadOnlyList<StatusEvent> Parse(string folder)
    {
        List<StatusEvent> events = [];
        foreach (WorkItemEvent e in EventLog.Read(folder))
        {
            if (!e.Kind.StartsWith(KindPrefix, StringComparison.Ordinal)) continue;
            try
            {
                if (JsonSerializer.Deserialize<Body>(e.Text, Json) is { Id.Length: > 0, Name.Length: > 0 } b) events.Add(new StatusEvent(b.Id, e.At, e.Kind[KindPrefix.Length..], b.Name, b.To, b.After, b.Statuses, b.Columns));
            }
            catch (JsonException) { }   // a line that is not one of ours is left alone
        }
        return [.. events.OrderBy(e => e.At)];   // stable
    }

    /// <summary>
    /// The merges the events leave, in the order they were made: a <c>merged</c> event takes the columns it names out of the merges and puts the new one; <c>unmerged</c> takes one apart; a status renamed in a merge is renamed there.
    /// An event seen twice (the same merge written in several projects) counts once.
    /// </summary>
    internal static IReadOnlyList<(string Name, IReadOnlyList<string> Statuses)> MergesOf(IEnumerable<StatusEvent> events)
    {
        List<(string Name, IReadOnlyList<string> Statuses)> merges = [];
        HashSet<string> seen = [];
        foreach (StatusEvent e in events.OrderBy(e => e.At))
        {
            if (!seen.Add(e.Id)) continue;
            switch (e.Op)
            {
                case "merged":
                    IReadOnlyList<string> columns = e.Columns ?? [];
                    merges.RemoveAll(m => columns.Contains(m.Name) || m.Name == e.Name);
                    merges.Add((e.Name, e.Statuses ?? []));
                    break;
                case "unmerged":
                    merges.RemoveAll(m => m.Name == e.Name);
                    break;
                case "renamed" when e.To is not null:
                    for (int i = 0; i < merges.Count; i++)
                        if (merges[i].Statuses.Contains(e.Name)) merges[i] = (merges[i].Name, [.. merges[i].Statuses.Select(s => s == e.Name ? e.To : s)]);
                    break;
            }
        }
        return merges;
    }
}
