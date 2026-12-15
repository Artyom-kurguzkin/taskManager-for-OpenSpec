using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OpenSpecStore;
using WorkItems.BusinessRules;
using WorkItems.Infrastructure;
using WorkItems.PublicDTOs;

namespace WorkItems.Projection;

/// <summary>What one replay (or seed) did, filled in as it goes.</summary>
internal sealed class Outcome
{
    internal List<string> Written { get; } = [];
    internal List<string> Adopted { get; } = [];
    internal List<string> Retry { get; } = [];
    internal int Skipped { get; set; }
    internal int Unknown { get; set; }
    internal int Unreadable { get; set; }
    internal StorageProposalSeen? Proposal { get; set; }

    internal BoardReplayResult Result() => new(Written, Adopted, Retry, Skipped, Unknown, Unreadable, Proposal);
}

/// <summary>
/// The replay of the plan's section 4 (board-from-event-log): after a sync pass each open work item's log is folded (<see cref="Fold.Item"/>), the projection is compared with the files field by field, and
/// <list type="bullet">
/// <item>a field the files already hold is left alone (nothing is written when everything matches);</item>
/// <item>a field whose projection changed since the last replay (another computer's event, a later clock) is written into the files through the app's own writers with every log muted, so no event echoes;</item>
/// <item>a field whose projection did not change while the file did (an edit in an editor, a git pull without events) is adopted as events of this computer, marked <c>src: file</c> (<see cref="Adopt"/>).</item>
/// </list>
/// A file that does not parse is never adopted and never written over: the item waits (<see cref="Outcome.Retry"/>). A write that fails leaves the field as it was in the memory, so the next replay tries again.
/// The project's own log is replayed the same way for the features, the lanes and the plans and attachments folders; statuses stay with #244's replay; a proposed storage address is only reported.
/// </summary>
internal static class Replay
{
    internal static readonly string[] Scalars = ["title", "status", "priority", "label", "started", "due", "plan", "agentBy", "agentAt", "reviewedAt", "milestone"];   // milestone: "true" or none (#wi274)   // the stamps (agent-stamped, reviewed) too: the sync no longer carries the yaml's (C8)
    internal static readonly string[] Lists = ["features", "unlinked"];
    internal static readonly string[] Sets = ["contributors", "dependsOn", "commits", "docs", "tests"];
    internal static readonly string[] Folders = ["plansDir", "attachmentsDir"];

    /// <summary><paramref name="fromLog"/> false: only the adoption (before a pass, so an edit made in an editor goes up with it as events); what the log changed is left for the replay after the pass.
    /// <paramref name="folders"/>: only the items in these change folders (full paths), and not the project (#wi254 2.12: an adoption a reconcile asked for); null: everything.</summary>
    internal static BoardReplayResult Run(BoardReplayMemory memory, ReplayHooks hooks, bool fromLog = true, IReadOnlyCollection<string>? folders = null)
    {
        Outcome o = new();
        if (OpenSpecStoreApi.OpenSpecRoot is null) return o.Result();
        if (!memory.Seeded) return o.Result();   // the seed comes first: before it the logs do not describe the board, and adopting would be a burst of fake edits
        // No Refresh any more (#wi254 2.12): since C6 the sync's apply, downloads included, is a command of the board writer whose writes are the app's own (their stamps taken in), so nothing
        // wrote behind the store's back; the files are taken as the walk and the app's writes left them, its stamps stay current and an unchanged folder is not listed. An edit the walk has
        // not seen yet is adopted when the reconcile finds it.
        HashSet<string>? only = folders is null ? null : new(folders.Select(f => Path.GetFullPath(f).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)), StringComparer.OrdinalIgnoreCase);
        if (only is null) Project(memory, hooks, o, fromLog);
        foreach (WorkItem item in Queries.GetAll(includeHidden: true).Where(i => !i.Archived && (only is null || only.Contains(Path.GetFullPath(i.Path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)))).ToList())
        {
            try { Item(item, memory, hooks, o, fromLog); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { o.Retry.Add($"wi:{item.Id}"); }   // a locked file: tried again next pass
        }
        return o.Result();
    }

    // ---------------------------------------------------------------- the item

    internal static void Item(WorkItem item, BoardReplayMemory memory, ReplayHooks hooks, Outcome o, bool fromLog = true)
    {
        WorkItemsModule.ReplayVisits++;
        string target = $"wi:{item.Id}", folder = Path.GetFileName(item.Path) + "/";
        List<string> arrived = [.. memory.Arrived.Where(p => p.StartsWith(folder, StringComparison.Ordinal)).Select(p => p[folder.Length..])];
        if (memory.Stamps.TryGetValue(target, out string? stamp) && stamp == Stamp(item.Path))   // nothing in the folder moved since the last replay
        {
            memory.Arrived.RemoveAll(p => p.StartsWith(folder, StringComparison.Ordinal));
            return;
        }
        WorkItemsModule.ReplayFolderReads++;
        if (ReadMeta(item.Path) is not Rtm meta) { o.Retry.Add(target); return; }

        BoardEventRead read = EventLog.ReadEvents(item.Path);
        o.Unknown += read.Unknown.Count;
        o.Unreadable += read.Unreadable;
        ItemState state = Fold.Item(read.Events, item.Id.ToString(CultureInfo.InvariantCulture));
        o.Skipped += state.Skipped.Count(s => s.Reason != "not-folded");
        Dictionary<string, JsonNode?> proj = FromState(state);
        FileView file = FromFiles(item, meta, hooks);
        Dictionary<string, string> snap = memory.Snapshots.GetValueOrDefault(target) ?? [];
        Dictionary<string, string> next = new(snap, StringComparer.Ordinal);
        List<string> write = [], adopt = [];
        Decide(proj, file.View, snap, next, write, adopt, key => file.Marked.Contains(key) || (key.StartsWith("note:", StringComparison.Ordinal) && file.UnreadableNotes.Contains(key[5..])));
        NotFromAnotherComputer(proj, file.View, arrived, next, write, adopt);

        int retries = o.Retry.Count;
        if (!fromLog && write.Count > 0) o.Retry.Add($"{target} (after the pass)");   // the log changed these: the replay after the pass writes them
        else using (EventLog.Mute())
            foreach ((string key, bool ok) in WriteItem(item, state, proj, write, hooks))
            {
                if (ok) { next[key] = Rules.Canon(proj.GetValueOrDefault(key)); o.Written.Add($"{target} {key}"); }
                else o.Retry.Add($"{target} {key}");
            }
        foreach (string key in Adopt.Item(item, state, proj, file, adopt, o)) next[key] = Rules.Canon(file.View.GetValueOrDefault(key));

        memory.Snapshots[target] = next;
        if (o.Retry.Count == retries)
        {
            memory.Stamps[target] = Stamp(item.Path);
            memory.Arrived.RemoveAll(p => p.StartsWith(folder, StringComparison.Ordinal));   // the log is written over them now: from here on a difference in these files is an edit made here
        }
        else memory.Stamps.Remove(target);
    }

    /// <summary>
    /// THE ADOPTION INVARIANT (#wi246): a difference between a file and the log is adopted as this computer's event only when the user (an editor) or git made it in the file. Never when it exists
    /// because an event from the log has not been written to the file yet (<see cref="Decide"/>: the log moved since the last replay, so the field is written, and before a pass it waits for the
    /// replay after it), and never because another computer's copy of the file arrived. The sync never writes a replaying computer's copy over a file this computer has (SyncPlanner, the projected
    /// rule); one it brings for a file this computer lacked is named in <paramref name="arrived"/> (SyncReport.ArrivedProjected, kept in <see cref="BoardReplayMemory.Arrived"/> until a replay
    /// succeeds), and the fields that file holds are written from the log here instead of adopted. A field no event sets is only remembered, so a later pass does not adopt it either.
    /// An older version's copy (no mark) is not named: owner's decision 3 adopts it, since that computer wrote no events.
    /// </summary>
    internal static void NotFromAnotherComputer(Dictionary<string, JsonNode?> proj, Dictionary<string, JsonNode?> file, IReadOnlyList<string> arrived, Dictionary<string, string> next, List<string> write, List<string> adopt)
    {
        if (arrived.Count == 0) return;
        foreach (string key in adopt.Where(k => arrived.Any(f => Holds(f, k))).ToList())
        {
            adopt.Remove(key);
            if (proj.ContainsKey(key)) write.Add(key);
            else next[key] = Rules.Canon(file.GetValueOrDefault(key));
        }
    }

    /// <summary>Whether the item file <paramref name="file"/> (relative to its change folder) holds the field <paramref name="key"/>.</summary>
    internal static bool Holds(string file, string key) => file switch
    {
        ".openspec.yaml" => Scalars.Contains(key) || Lists.Contains(key) || Sets.Contains(key) || key == "hidden" || key.StartsWith("lane:", StringComparison.Ordinal),
        "proposal.md" => key == "description",
        "tasks.md" => key == "subtasks",
        _ when file.StartsWith("notes/n", StringComparison.Ordinal) && file.EndsWith(".md", StringComparison.Ordinal) => key == "note:" + file[7..^3],
        _ when file.StartsWith("specs/", StringComparison.Ordinal) && file.EndsWith("/spec.md", StringComparison.Ordinal) => key == "spec:" + file[6..^8],
        _ => false,
    };

    /// <summary>
    /// The three-way rule per field: projection (the log), file, and the projection the last replay saw. Equal: remembered. The log changed it (or nothing is remembered): written.
    /// The log did not change it but the file did: adopted. A field only the file has: adopted. A removed note is final: the file goes.
    /// </summary>
    internal static void Decide(Dictionary<string, JsonNode?> proj, Dictionary<string, JsonNode?> file, Dictionary<string, string> snap, Dictionary<string, string> next, List<string> write, List<string> adopt, Func<string, bool> leaveAlone)
    {
        foreach (string key in proj.Keys.Union(file.Keys).Order(StringComparer.Ordinal))
        {
            if (leaveAlone(key)) continue;
            bool known = proj.TryGetValue(key, out JsonNode? p);
            string pc = Rules.Canon(p), fc = Rules.Canon(file.GetValueOrDefault(key));
            if (known && pc == fc) { next[key] = pc; continue; }
            if (!known)   // no event ever set it: an empty value is no edit (a new item's created leaves out what it does not have)
            {
                if (fc is "null" or "false" or "[]" or "\"\"" or "{}") next[key] = fc;
                else if (!(snap.TryGetValue(key, out string? seen) && seen == fc)) adopt.Add(key);   // the same value seen before (it arrived with another computer's copy): no edit
                else next[key] = fc;
                continue;
            }
            bool tombstone = p is null && key.StartsWith("note:", StringComparison.Ordinal);
            if (!tombstone && snap.TryGetValue(key, out string? sc) && sc == pc) adopt.Add(key);
            else write.Add(key);
        }
    }

    /// <summary>
    /// The look of a change folder: every file with its size and last write. Unchanged means nothing to replay or adopt there. Taken from the store's walk (#wi254 2.12: no listing while its stamps
    /// are current, so a pass over an unchanged board lists no folder; else that folder is listed, counted as a read).
    /// </summary>
    internal static string Stamp(string dir)
    {
        try
        {
            int listed = OpenSpecStoreApi.FolderListings + OpenSpecStoreApi.Listings;
            string full = Path.GetFullPath(dir);
            int cut = OpenSpecStoreApi.StampKey(full).Length + 1;   // the stamps are by the path inside the repository (#wi254 2.18): the part inside the folder follows its own
            string stamp = string.Join('\n', OpenSpecStoreApi.Stamps(full).Where(p => p.Value.Length >= 0 && p.Key.Length > cut).OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => $"{p.Key[cut..]}|{p.Value.Length}|{p.Value.Ticks}"));
            if (OpenSpecStoreApi.FolderListings + OpenSpecStoreApi.Listings != listed) WorkItemsModule.ReplayFolderReads++;
            return stamp;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }

    internal static Rtm? ReadMeta(string dir)
    {
        try { return Metadata.Read<Rtm>(Queries.Yaml(dir)); }
        catch (MetadataException) { return null; }
    }

    // ---- the two views, in the same shape

    /// <summary>The fields of an item as its log says them, only those some event set: scalars by name, hidden, the feature lists, the sets (sorted), the lanes per column, the description, the subtasks (text and done, in order), the specs and the notes.</summary>
    internal static Dictionary<string, JsonNode?> FromState(ItemState s)
    {
        Dictionary<string, JsonNode?> v = new(StringComparer.Ordinal);
        foreach (string k in Scalars) if (s.Fields.ContainsKey(k)) v[k] = Str(s.Text(k));
        if (s.Fields.ContainsKey("hidden")) v["hidden"] = JsonValue.Create(s.Hidden);
        foreach (string k in Lists) if (s.Fields.ContainsKey(k)) v[k] = StringList(Rules.Strings(s.Field(k)));
        foreach (string k in Sets) if (SetOf(s, k) is { Known: true } set) v[k] = Sorted(set.Values);
        foreach (KeyValuePair<string, Stamped> f in s.Fields.Where(f => f.Key.StartsWith("lane:", StringComparison.Ordinal))) v[f.Key] = Str(f.Value.Value is JsonValue l && l.TryGetValue(out string? lane) ? lane : null);
        if (s.Fields.ContainsKey("description")) v["description"] = Text(s.Description);
        if (s.SubtaskById.Values.Any(t => t.Added)) v["subtasks"] = SubtaskList(s.Subtasks.Select(t => (t.Text, t.Done)));
        foreach (KeyValuePair<string, Stamped> e in s.SpecEntries) v["spec:" + e.Key] = e.Value.Value is JsonValue t && t.TryGetValue(out string? text) ? Text(text) : null;
        foreach (NoteState n in s.NoteById.Values.Where(n => n.Created || n.Deleted)) v["note:" + n.Nid] = n.Deleted ? null : NoteView(NoteFull(n));
        return v;
    }

    /// <summary><see cref="Marked"/>: the fields whose file holds merge conflict markers: never adopted and never written over (the marker repair or the user deals with them first).</summary>
    internal sealed record FileView(Rtm Meta, Dictionary<string, JsonNode?> View, IReadOnlyList<Subtask> Subtasks, HashSet<string> UnreadableNotes, Dictionary<string, JsonObject> Notes, HashSet<string> Marked);

    private static bool HasMarkers(string? text) => text is not null && (text.StartsWith("<<<<<<< ", StringComparison.Ordinal) || text.Contains("\n<<<<<<< ", StringComparison.Ordinal));

    /// <summary>The same fields as the files hold them now.</summary>
    internal static FileView FromFiles(WorkItem item, Rtm m, ReplayHooks hooks)
    {
        Dictionary<string, JsonNode?> v = new(StringComparer.Ordinal)
        {
            ["title"] = Str(m.Title), ["status"] = Str(m.Status), ["priority"] = Str(m.Priority), ["label"] = Str(m.Label),
            ["started"] = Str(m.Started), ["due"] = Str(m.Due), ["plan"] = Str(m.Plan), ["hidden"] = JsonValue.Create(m.Hidden == true),
            ["agentBy"] = Str(m.AgentBy), ["agentAt"] = Str(m.AgentAt), ["reviewedAt"] = Str(m.ReviewedAt), ["milestone"] = Str(m.Milestone == true ? "true" : null),
            ["features"] = StringList(m.Features ?? []), ["unlinked"] = StringList(m.UnlinkedFeatures ?? []),
            ["contributors"] = Sorted((m.Contributors ?? []).Select(c => (JsonNode)JsonValue.Create(c))),
            ["dependsOn"] = Sorted((m.DependsOn ?? []).Select(d => (JsonNode)JsonValue.Create(d))),
            ["commits"] = Sorted((m.Commits ?? []).Select(c => (JsonNode)JsonValue.Create(c))),
            ["docs"] = Sorted((m.Docs ?? []).Select(d => (JsonNode)JsonValue.Create(d))),
            ["tests"] = Sorted((m.Tests ?? []).Select(t => (JsonNode)JsonValue.Create(TestName(t)))),
        };
        foreach (KeyValuePair<string, string> lane in m.Lanes ?? []) v["lane:" + lane.Key] = Str(lane.Value);
        HashSet<string> marked = [];
        string proposal = OpenSpecStoreApi.ReadText(Path.Combine(item.Path, "proposal.md")), tasks = OpenSpecStoreApi.ReadText(Path.Combine(item.Path, "tasks.md"));
        v["description"] = Text(proposal);
        if (HasMarkers(proposal.Replace("\r\n", "\n"))) marked.Add("description");
        if (HasMarkers(tasks.Replace("\r\n", "\n"))) marked.Add("subtasks");
        IReadOnlyList<Subtask> subtasks = TasksFile.Parse(tasks);
        v["subtasks"] = SubtaskList(subtasks.Select(t => (t.Text, t.Done)));
        foreach (string cap in Queries.DeltaCapabilities(item.Path))
        {
            v["spec:" + cap] = Text(OpenSpecStoreApi.ReadText(SpecFile(item.Path, cap)));
            if (HasMarkers(Rules.Str(new JsonObject { ["t"] = v["spec:" + cap]!.DeepClone() }, "t"))) marked.Add("spec:" + cap);
        }
        HashSet<string> unreadable = [];
        Dictionary<string, JsonObject> notes = new(StringComparer.Ordinal);
        if (hooks.ReadNotes is not null)
            foreach ((int nid, JsonObject? note) in hooks.ReadNotes(item.Id))
            {
                string key = nid.ToString(CultureInfo.InvariantCulture);
                if (note is null) { unreadable.Add(key); continue; }
                notes[key] = note;
                v["note:" + key] = NoteView(note);
                if (HasMarkers(Rules.Str(note, "body"))) marked.Add("note:" + key);
            }
        return new FileView(m, v, subtasks, unreadable, notes, marked);
    }

    internal static string SpecFile(string dir, string cap) => Path.Combine(dir, "specs", cap.Replace('/', Path.DirectorySeparatorChar), "spec.md");

    internal static string TestName(RtmTest t) => $"{t.Suite} / {t.Test}";

    internal static SetState SetOf(ItemState s, string key) => key switch
    {
        "contributors" => s.Contributors,
        "dependsOn" => s.Dependencies,
        "commits" => s.Commits,
        "docs" => s.Docs,
        _ => s.Tests,
    };

    /// <summary>Everything the log says of a note: its fields and its attachments as a list of paths.</summary>
    internal static JsonObject NoteFull(NoteState n)
    {
        JsonObject o = [];
        foreach (KeyValuePair<string, Stamped> f in n.Fields) o[f.Key] = f.Value.Value?.DeepClone();
        o["attachments"] = StringList(n.Attachments.Values.Select(a => a is JsonObject x ? Rules.Str(x, "path") : a is JsonValue s && s.TryGetValue(out string? p) ? p : null).OfType<string>().Order(StringComparer.Ordinal));
        return o;
    }

    /// <summary>The part of a note that is compared: kind, title, text, links, commits, attachments, resolvedAt and the agent and review stamps (the author and the creation time travel with the file).</summary>
    internal static JsonObject NoteView(JsonObject n) => new()
    {
        ["kind"] = Rules.Str(n, "kind") ?? "note",
        ["title"] = Rules.Str(n, "title") ?? "",
        ["body"] = Text(Rules.Str(n, "body")),
        ["links"] = StringList(Rules.Strings(n["links"])),
        ["commits"] = StringList(Rules.Strings(n["commits"])),
        ["attachments"] = StringList(Rules.Strings(n["attachments"]).Order(StringComparer.Ordinal)),
        ["resolvedAt"] = Str(Rules.Str(n, "resolvedAt")),
        ["agentBy"] = Str(Rules.Str(n, "agentBy")),
        ["agentAt"] = Str(Rules.Str(n, "agentAt")),
        ["reviewedAt"] = Str(Rules.Str(n, "reviewedAt")),
    };

    internal static JsonNode? Str(string? s) => s is null ? null : JsonValue.Create(s);
    internal static JsonNode Text(string? t) => JsonValue.Create((t ?? "").Replace("\r\n", "\n"));
    internal static JsonArray StringList(IEnumerable<string> items) => [.. items.Select(i => (JsonNode?)JsonValue.Create(i))];
    internal static JsonArray Sorted(IEnumerable<JsonNode> items) => [.. items.Select(i => i.DeepClone()).OrderBy(Rules.Canon, StringComparer.Ordinal).Distinct(new CanonEq())];
    internal static JsonArray SubtaskList(IEnumerable<(string Text, bool Done)> items) => [.. items.Select(i => (JsonNode?)new JsonObject { ["text"] = i.Text, ["done"] = i.Done })];

    private sealed class CanonEq : IEqualityComparer<JsonNode>
    {
        public bool Equals(JsonNode? x, JsonNode? y) => Rules.Canon(x) == Rules.Canon(y);
        public int GetHashCode(JsonNode obj) => Rules.Canon(obj).GetHashCode(StringComparison.Ordinal);
    }

    // ---- writing an item's files (always under EventLog.Mute)

    private static IEnumerable<(string Key, bool Ok)> WriteItem(WorkItem item, ItemState state, Dictionary<string, JsonNode?> proj, List<string> keys, ReplayHooks hooks)
    {
        List<(string, bool)> done = [];
        List<string> header = [.. keys.Where(k => Scalars.Contains(k) || Lists.Contains(k) || Sets.Contains(k) || k == "hidden" || k.StartsWith("lane:", StringComparison.Ordinal))];
        if (header.Count > 0)
        {
            (bool ok, string _) = Commands.Update(item.Id, m => { foreach (string k in header) SetHeader(m, k, proj.GetValueOrDefault(k), state); }, syncSkipSpecs: false);
            done.AddRange(header.Select(k => (k, ok)));
        }
        if (keys.Contains("description"))
            done.Add(("description", OpenSpecStoreApi.WriteText(Path.Combine(item.Path, "proposal.md"), state.Description ?? "").Success));
        if (keys.Contains("subtasks"))
            done.Add(("subtasks", WriteTasks(item.Path, state.Subtasks)));
        bool specs = false;
        foreach (string k in keys.Where(k => k.StartsWith("spec:", StringComparison.Ordinal)))
        {
            string cap = k[5..];
            bool ok = proj.GetValueOrDefault(k) is JsonValue t && t.TryGetValue(out string? text)
                ? OpenSpecStoreApi.WriteText(SpecFile(item.Path, cap), text).Success
                : !Directory.Exists(Path.GetDirectoryName(SpecFile(item.Path, cap))) || OpenSpecStoreApi.DeleteFolder(Path.GetDirectoryName(SpecFile(item.Path, cap))!).Warned($"Replaying #wi{item.Id}: specs/{cap} was not deleted").Success;
            done.Add((k, ok));
            specs = true;
        }
        if (specs) Commands.SyncSkipSpecs(item.Path);
        foreach (string k in keys.Where(k => k.StartsWith("note:", StringComparison.Ordinal)))
        {
            int nid = int.Parse(k[5..], CultureInfo.InvariantCulture);
            bool ok = proj.GetValueOrDefault(k) is null
                ? hooks.DeleteNote?.Invoke(item.Id, nid) ?? false
                : hooks.WriteNote?.Invoke(item.Id, nid, NoteFull(state.NoteById[k[5..]])) ?? false;
            done.Add((k, ok));
        }
        return done;
    }

    private static void SetHeader(Rtm m, string key, JsonNode? value, ItemState state)
    {
        string? text = value is JsonValue v && v.TryGetValue(out string? s) ? s : null;
        List<string> strings = [.. Rules.Strings(value)];
        switch (key)
        {
            case "title": m.Title = text; break;
            case "status":
                m.Status = text;
                if (state.Text("moved") is string moved) m.Moved = moved;
                break;
            case "priority": m.Priority = text; break;
            case "label": m.Label = text; break;
            case "started": m.Started = text; break;
            case "due": m.Due = text; break;
            case "plan": m.Plan = text; break;
            case "agentBy": m.AgentBy = text; break;
            case "agentAt": m.AgentAt = text; break;
            case "reviewedAt": m.ReviewedAt = text; break;
            case "milestone": m.Milestone = text == "true" ? true : null; break;
            case "hidden": m.Hidden = value is JsonValue h && h.TryGetValue(out bool hidden) && hidden ? true : null; break;
            case "features": m.Features = strings.Count == 0 && m.Features is null ? null : strings; break;
            case "unlinked": m.UnlinkedFeatures = strings.Count == 0 && m.UnlinkedFeatures is null ? null : strings; break;
            case "contributors": m.Contributors = [.. state.Contributors.Strings]; break;
            case "dependsOn": m.DependsOn = [.. state.Dependencies.Values.Select(d => d is JsonValue dv && dv.TryGetValue(out int n) ? n : int.TryParse(d.ToString().TrimStart('#', 'w', 'i'), out int p) ? p : -1).Where(n => n >= 0)]; break;
            case "commits": m.Commits = [.. state.Commits.Strings]; break;
            case "docs": m.Docs = [.. state.Docs.Strings]; break;
            case "tests":
                List<RtmTest> had = m.Tests ?? [];
                m.Tests = [.. state.Tests.Strings.Select(name => had.FirstOrDefault(t => TestName(t) == name) ?? ParseTest(name))];
                break;
            default:   // lane:<column>
                string column = key[5..];
                if (text is null) m.Lanes?.Remove(column);
                else (m.Lanes ??= [])[column] = text;
                if (m.Lanes is { Count: 0 }) m.Lanes = null;
                break;
        }
    }

    private static RtmTest ParseTest(string name)
    {
        int at = name.IndexOf(" / ", StringComparison.Ordinal);
        return at < 0 ? new RtmTest { Test = name } : new RtmTest { Suite = name[..at], Test = name[(at + 3)..] };
    }

    /// <summary>tasks.md as the log has it: only the boxes when the same subtasks are there in the same order, else the file again, one group per run of subtasks of the same group.</summary>
    private static bool WriteTasks(string dir, IReadOnlyList<SubtaskState> want)
    {
        string path = Path.Combine(dir, "tasks.md");
        string text = OpenSpecStoreApi.ReadText(path);
        IReadOnlyList<Subtask> have = TasksFile.Parse(text);
        if (have.Count == want.Count && have.Zip(want).All(x => x.First.Text == x.Second.Text) && have.All(s => !s.Number.StartsWith('#')))
        {
            for (int i = 0; i < have.Count; i++)
                if (have[i].Done != want[i].Done) text = TasksFile.SetDone(text, have[i].Number, want[i].Done);
        }
        else
        {
            List<(string Heading, List<Subtask> Subtasks)> groups = [];
            foreach (SubtaskState s in want)
            {
                string group = s.Fields.TryGetValue("group", out Stamped g) && g.Value is JsonValue gv && gv.TryGetValue(out string? gs) && gs.Length > 0 ? gs
                    : have.FirstOrDefault(h => h.Text == s.Text)?.Group ?? "Tasks";
                string heading = Regex.Replace(group, @"^\d+\.\s*", "").Trim() is { Length: > 0 } h ? h : "Tasks";
                if (groups.Count == 0 || groups[^1].Heading != heading) groups.Add((heading, []));
                groups[^1].Subtasks.Add(new Subtask("", s.Text, s.Done, group));
            }
            text = TasksFile.CreateGrouped(groups.Select(g => (g.Heading, (IReadOnlyList<Subtask>)g.Subtasks)));
        }
        return OpenSpecStoreApi.WriteText(path, text).Success;
    }

    // ---------------------------------------------------------------- the project

    internal static void Project(BoardReplayMemory memory, ReplayHooks hooks, Outcome o, bool fromLog = true)
    {
        if (ProjectLog.Folder() is not string folder) return;
        const string target = "proj";
        BoardEventRead read = EventLog.ReadEvents(folder);
        o.Unknown += read.Unknown.Count;
        o.Unreadable += read.Unreadable;
        ProjectState p = Fold.Project(read.Events);
        Dictionary<string, JsonNode?> proj = ProjectFromState(p, hooks), file = ProjectFromFiles(hooks);
        Dictionary<string, string> snap = memory.Snapshots.GetValueOrDefault(target) ?? [];
        Dictionary<string, string> next = new(snap, StringComparer.Ordinal);
        List<string> write = [], adopt = [];
        Decide(proj, file, snap, next, write, adopt, _ => false);

        using (EventLog.Mute())
            foreach (string key in fromLog ? write : [])
            {
                bool ok = key switch
                {
                    "features" => WriteFeatures(p),
                    "lanes" => WriteLanes(p),
                    "sprints" => WriteSprints(proj.GetValueOrDefault("sprints")),
                    _ => proj.GetValueOrDefault(key) is JsonValue v && v.TryGetValue(out string? dir) && (hooks.WriteFolder?.Invoke(key, dir) ?? false),
                };
                if (ok) { next[key] = Rules.Canon(ProjectFromFiles(hooks).GetValueOrDefault(key)); o.Written.Add($"{target} {key}"); }
                else o.Retry.Add($"{target} {key}");
            }
        foreach (string key in Adopt.Project(proj, file, adopt, o)) next[key] = Rules.Canon(file.GetValueOrDefault(key));
        memory.Snapshots[target] = next;

        if (p.StorageProposal is { Value: JsonObject address } sp && sp.Clock.Origin != StatusLog.Origin() && !memory.Proposals.Contains(sp.Clock.ToString()))
        {
            o.Proposal = new StorageProposalSeen(sp.Clock.ToString(), address.Where(a => a.Key != "src").ToDictionary(a => a.Key, a => a.Value?.ToString() ?? ""));
            memory.Proposals.Add(sp.Clock.ToString());
        }
    }

    internal static Dictionary<string, JsonNode?> ProjectFromState(ProjectState p, ReplayHooks hooks)
    {
        Dictionary<string, JsonNode?> v = new(StringComparer.Ordinal);
        if (p.FeatureSet.Known) v["features"] = Sorted(p.Features.Select(f => (JsonNode)JsonValue.Create(f)));
        if (p.LaneSet.Known) v["lanes"] = LanesView(p.Lanes);
        if (p.Sprints is not null) v["sprints"] = p.Sprints.Value.Value?.DeepClone();   // null where they were taken away
        if (hooks.ReadFolder is not null)
        {
            if (p.PlansDir is not null) v["plansDir"] = Str(p.PlansDirValue);
            if (p.AttachmentsDir is not null) v["attachmentsDir"] = Str(p.AttachmentsDirValue);
        }
        return v;
    }

    internal static Dictionary<string, JsonNode?> ProjectFromFiles(ReplayHooks hooks)
    {
        Dictionary<string, JsonNode?> v = new(StringComparer.Ordinal)
        {
            ["features"] = Sorted(Features.FeaturesApi.GetAll().Select(f => (JsonNode)JsonValue.Create(f.Path))),
            ["lanes"] = LanesView(Queries.GetLanes().SelectMany(c => c.Value.Select(l => (c.Key, l)))),
            ["sprints"] = SprintsView(Queries.GetSprints()),
        };
        if (hooks.ReadFolder is not null)
            foreach (string k in Folders) v[k] = Str(hooks.ReadFolder(k));
        return v;
    }

    /// <summary>The lanes as {column: [lanes, sorted]}, columns sorted: the order of the lanes is the config's, the set is what is compared.</summary>
    internal static JsonObject LanesView(IEnumerable<(string Column, string Lane)> lanes)
    {
        JsonObject o = [];
        foreach (IGrouping<string, string> c in lanes.GroupBy(l => l.Column, l => l.Lane).OrderBy(g => g.Key, StringComparer.Ordinal))
            o[c.Key] = StringList(c.Distinct().Order(StringComparer.Ordinal));
        return o;
    }

    /// <summary>The sprints in the shape the log's fold gives them (<see cref="Rules.Sprints"/>), null for none.</summary>
    internal static JsonNode? SprintsView(SprintSetting? s) =>
        s is null ? null : Rules.Sprints(new JsonObject { ["length"] = s.Length, ["start"] = s.Start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) });

    /// <summary>Writes the sprints the log says into config.yaml (no sprints removes the line); the log is muted by the caller.</summary>
    private static bool WriteSprints(JsonNode? view) =>
        view is JsonObject o
            ? Commands.SetSprints(Rules.Str(o, "length"), Rules.Str(o, "start") is { } start ? DateOnly.ParseExact(start, "yyyy-MM-dd", CultureInfo.InvariantCulture) : null).Success
            : Commands.SetSprints(null, null).Success;

    private static bool WriteFeatures(ProjectState p)
    {
        bool ok = true;
        HashSet<string> have() => [.. Features.FeaturesApi.GetAll().Select(f => f.Path)];
        foreach ((string from, string to, Hlc _) in p.FeatureRenames)   // a rename moves the spec folder and the items' links: done as a rename, not as a removal and an addition
            if (have().Contains(from) && !have().Contains(to) && p.FeatureSet.Contains(to) && !p.FeatureSet.Contains(from))
                ok &= Commands.RenameFeature(from, to.Split('/')[^1]).Success;
        HashSet<string> now = have(), want = [.. p.Features];
        foreach (string add in want.Except(now)) ok &= Features.FeaturesApi.DeclareFeature(add).Success;
        foreach (string gone in now.Except(want)) ok &= Commands.DeleteFeature(gone).Success;
        return ok;
    }

    private static bool WriteLanes(ProjectState p)
    {
        bool ok = true;
        IReadOnlyDictionary<string, IReadOnlyList<string>> have = Queries.GetLanes();
        ILookup<string, string> want = p.Lanes.ToLookup(l => l.Column, l => l.Lane);
        foreach (string column in have.Keys.Union(want.Select(g => g.Key)).ToList())
        {
            List<string> target = [.. want[column]];
            IReadOnlyList<string> current = have.GetValueOrDefault(column) ?? [];
            if (current.ToHashSet().SetEquals(target)) continue;
            ok &= Commands.EditLanes(column, l => { l.RemoveAll(x => !target.Contains(x)); foreach (string t in target) if (!l.Contains(t)) l.Add(t); }).Success;
        }
        return ok;
    }
}
