using System.Text.Json.Nodes;
using WorkItems.Infrastructure;

namespace WorkItems.Projection;

/// <summary>
/// The pure fold of the plan (board-from-event-log, sections 4 and 5): events in, state out, whatever order they come in. No file, no command, no clock of the machine.
/// Events are sorted by clock (ties by id) and each id counts once; then every event is applied in that order under the rules:
/// scalar fields and long text: the highest clock wins and nothing else is kept (two concurrent edits are two events, the later shows); sets: per element the latest add or remove wins;
/// subtasks are ordered by their anchor chain (<c>after</c>), siblings of one anchor newest first, so a subtask inserted after X shows right after X;
/// a removal (an item merged away, a subtask, a note) is a tombstone: every event after it is skipped and reported; unknown kinds and unknown fields change nothing; an <c>imported</c> seed is an ordinary event whose clock is low, so any later event wins.
/// </summary>
internal static class Fold
{
    private static readonly string[] SetPrefixes = ["contributor", "dependency", "doc", "test", "commit"];

    // ---------------------------------------------------------------- the item

    /// <summary>
    /// The state of one work item from its log: events of targets <c>wi:</c>, <c>st:</c> and <c>n:</c> (others are the project's). With <paramref name="id"/>, the <c>wi:</c> events of the items merged into it are left out:
    /// a merged item's log also holds its sources' history (and the <c>removed</c> of each source), which is theirs, not its own. Any other number counts as the item's own (one it had before a renumber,
    /// or a provisional number that moved because another item took one).
    /// </summary>
    internal static ItemState Item(IEnumerable<BoardEvent> events, string? id = null)
    {
        ItemState s = new();
        IReadOnlyList<BoardEvent> ordered = Rules.Ordered(events);
        HashSet<string>? foreign = id is null ? null : Sources(ordered, id);
        foreach (BoardEvent e in ordered)
        {
            (string prefix, string rest) = Rules.Split(e.Target);
            if (prefix is not ("wi" or "st" or "n")) continue;
            if (prefix == "wi" && foreign is not null && foreign.Contains(rest)) continue;
            if (prefix == "wi" && rest.Length > 0) s.Id = rest;
            if (s.Removed) { Skip(s.Skipped, e, "after-removal"); continue; }
            Apply(s, e, prefix, rest);
        }
        s.AllSubtasks = Order(s.SubtaskById.Values);
        return s;
    }

    /// <summary>The numbers of the items merged into this one: the targets of the <c>removed</c> events and the <c>from</c> of the <c>merged-from</c> events its log holds, never its own number.</summary>
    private static HashSet<string> Sources(IReadOnlyList<BoardEvent> ordered, string id)
    {
        HashSet<string> sources = [];
        foreach (BoardEvent e in ordered)
        {
            if (e.Kind == "removed" && Rules.Split(e.Target) is ("wi", { Length: > 0 } gone)) sources.Add(gone);
            if (e.Kind == "merged-from" && Rules.Get(e.Fields, "from")?.ToString() is { Length: > 0 } from) sources.Add(from);
        }
        sources.Remove(id);
        return sources;
    }

    private static void Skip(List<SkippedEvent> to, BoardEvent e, string why) => to.Add(new SkippedEvent(e.Id ?? "", e.Kind, e.Target ?? "", why));

    private static void Apply(ItemState s, BoardEvent e, string prefix, string rest)
    {
        JsonObject f = e.Fields;
        Hlc c = e.Clock;
        switch (e.Kind)
        {
            case "created":
                if (s.CreateSeen) { Skip(s.Skipped, e, "second-create"); break; }
                s.CreateSeen = true;
                s.CreatedAt ??= c;
                Carry(s, f, c);
                break;
            case "imported":
                if (prefix == "st")
                {
                    SubtaskState st = Subtask(s, Rules.Str(f, "sid") ?? rest);
                    if (st.Removed || st.MovedTo is not null) { Skip(s.Skipped, e, "after-removal"); break; }
                    st.Added = true;
                    st.Place(Rules.Str(f, "after"), c);
                    SubtaskFields(st, f, c);
                }
                else if (prefix == "n")
                {
                    NoteState n = Note(s, rest);
                    if (n.Deleted) { Skip(s.Skipped, e, "after-removal"); break; }
                    n.Created = true;
                    NoteFields(n, f, c);
                }
                else { s.CreatedAt ??= c; Carry(s, f, c); }
                break;
            case "title" or "priority" or "label" or "dates" or "feature" or "milestone":
                foreach (KeyValuePair<string, JsonNode?> p in f) Rules.Put(s.Fields, p.Key, p.Value, c);
                break;
            case "archived":
                s.ArchivedAt = c;
                Rules.Put(s.Fields, "folder", Rules.Get(f, "folder"), c);   // "from" says where it was: not a field of the item
                break;
            case "status":
                if (s.ArchivedAt is not null) { Skip(s.Skipped, e, "after-archive"); break; }
                foreach (KeyValuePair<string, JsonNode?> p in f) Rules.Put(s.Fields, p.Key, p.Value, c);
                break;
            case "description-edited":
                Rules.Put(s.Fields, "description", Rules.Get(f, "text", "description"), c);
                break;
            case "resolution":
                Rules.Put(s.Fields, "resolution", Rules.Get(f, "resolution"), c);
                Rules.Put(s.Fields, "resolutionReason", Rules.Get(f, "reason"), c);
                break;
            case "hidden":
                Rules.Put(s.Fields, "hidden", JsonValue.Create(true), c);
                Rules.Put(s.Fields, "hiddenReason", Rules.Get(f, "reason"), c);
                break;
            case "shown":
                Rules.Put(s.Fields, "hidden", JsonValue.Create(false), c);
                Rules.Put(s.Fields, "hiddenReason", null, c);
                break;
            case "plan-linked":
                Rules.Put(s.Fields, "plan", Rules.Get(f, "path", "plan"), c);
                break;
            case "plan-unlinked":   // the plan it names is taken off; a plan linked meanwhile (the link after an unlink, or on another computer) stays
                if (Rules.Str(f, "path", "plan") is not string unlinked || s.Text("plan") is not string had || had == unlinked) Rules.Put(s.Fields, "plan", null, c);
                break;
            case "plan-moved":
                Rules.Put(s.Fields, "plan", Rules.Get(f, "to", "path"), c);
                break;
            case "lane-set" when prefix == "wi":
                if (Rules.Str(f, "column") is string column) Rules.Put(s.Fields, "lane:" + column, Rules.Get(f, "lane"), c);
                break;
            case "reviewed" when prefix == "st":
                SubtaskFields(Subtask(s, Rules.Str(f, "sid") ?? rest), Stamp(f, "reviewedAt", "reviewedBy", "at", "by"), c);
                break;
            case "reviewed" when prefix == "n":
                NoteFields(Note(s, Rules.Str(f, "nid") ?? rest), Stamp(f, "reviewedAt", "reviewedBy", "at", "by"), c);
                break;
            case "reviewed":
                foreach (KeyValuePair<string, JsonNode?> p in Stamp(f, "reviewedAt", "reviewedBy", "at", "by")) Rules.Put(s.Fields, p.Key, p.Value, c);
                break;
            case "agent-stamped" when prefix == "st":
                SubtaskFields(Subtask(s, Rules.Str(f, "sid") ?? rest), Stamp(f, "agentAt", "agentBy", "at", "by"), c);
                break;
            case "agent-stamped" when prefix == "n":
                NoteFields(Note(s, Rules.Str(f, "nid") ?? rest), Stamp(f, "agentAt", "agentBy", "at", "by"), c);
                break;
            case "agent-stamped":
                foreach (KeyValuePair<string, JsonNode?> p in Stamp(f, "agentAt", "agentBy", "at", "by")) Rules.Put(s.Fields, p.Key, p.Value, c);
                break;
            case "removed":
                s.Removed = true;
                s.RemovedInto = Rules.Get(f, "into")?.ToString();
                break;
            case "renumbered":
                s.Renumbered.Add((Rules.Get(f, "from")?.ToString() ?? "", Rules.Get(f, "to")?.ToString() ?? ""));
                if (Rules.Get(f, "to")?.ToString() is { Length: > 0 } to) s.Id = to;
                s.Marks[e.Kind] = (JsonObject)f.DeepClone();
                break;
            case "merged-from" or "made-from-subtask":
                s.Marks[e.Kind] = (JsonObject)f.DeepClone();
                break;
            case "converted" when prefix == "st":
                Subtask(s, Rules.Str(f, "sid") ?? rest).Removed = true;
                break;
            case "converted" when prefix == "n":   // the notes write it (C4): from and to are kinds ("note", "decision", "bug") or "subtask"
                NoteState converted = Note(s, rest);
                if (converted.Deleted) { Skip(s.Skipped, e, "after-removal"); break; }
                string? toKind = Rules.Str(f, "to"), fromKind = Rules.Str(f, "from");
                if (toKind == "subtask") { converted.Deleted = true; converted.ConvertedTo = toKind; }   // the note became a subtask (its subtask-added says so): the note is gone
                else if (fromKind != "subtask" && toKind is not null) Rules.Put(converted.Fields, "kind", JsonValue.Create(toKind), c);   // another kind; from a subtask, the note-added before it made the note
                break;
            case "converted":
                s.Marks[e.Kind] = (JsonObject)f.DeepClone();
                break;
            case "spec-edited":
                if (Rules.Str(f, "cap") is string cap) Spec(s, cap, Rules.Get(f, "text"), c);
                break;
            case "spec-removed":
                if (Rules.Str(f, "cap") is string gone) Spec(s, gone, null, c);
                break;
            case "spec-moved":
                if (Rules.Str(f, "cap") is string from && Rules.Str(f, "to") is string target)
                {
                    JsonNode? text = s.SpecEntries.TryGetValue(from, out Stamped old) ? old.Value : null;
                    Spec(s, from, null, c);
                    if (text is not null) Spec(s, target, text, c);
                }
                break;
            case "subtask-added" or "subtask-edited" or "subtask-done" or "subtask-reopened" or "subtask-removed" or "subtask-moved":
                ApplySubtask(s, e, Rules.Str(f, "sid") ?? (prefix == "st" ? rest : e.Kind == "subtask-added" ? e.Id : null));   // an added subtask is known by the id of the event that added it
                break;
            case "note-added" or "note-edited" or "note-deleted" or "bug-resolved" or "bug-reopened" or "attachment-added" or "attachment-removed":
                ApplyNote(s, e, prefix == "n" ? rest : Rules.Get(f, "nid")?.ToString());   // the target names the note; nid is a number in the fields
                break;
            default:
                if (e.Kind.Split('-') is [string set, string verb] && verb is "added" or "removed" or "linked" or "unlinked" && SetPrefixes.Contains(set))
                    SetOf(s, set).Apply(Rules.Element(f), verb is "added" or "linked", c);
                else
                    Skip(s.Skipped, e, "not-folded");   // known, but the project's (status-*, feature-added...) or not an item's
                break;
        }
    }

    private static SetState SetOf(ItemState s, string prefix) => prefix switch
    {
        "contributor" => s.Contributors,
        "dependency" => s.Dependencies,
        "doc" => s.Docs,
        "test" => s.Tests,
        _ => s.Commits,
    };

    /// <summary>The fields a <c>created</c> or <c>imported</c> event carries: scalars by name, the sets by their element lists, the subtasks as a chain in the order given.</summary>
    private static void Carry(ItemState s, JsonObject f, Hlc c)
    {
        foreach (KeyValuePair<string, JsonNode?> p in f)
        {
            switch (p.Key)
            {
                case "subtasks" when p.Value is JsonArray list:
                    string? previous = null;
                    foreach (JsonObject o in list.OfType<JsonObject>())
                    {
                        if (Rules.Str(o, "sid") is not string sid) continue;
                        SubtaskState st = Subtask(s, sid);
                        if (st.Removed) { previous = sid; continue; }
                        st.Added = true;
                        st.Place(previous, c);
                        SubtaskFields(st, o, c);
                        previous = sid;
                    }
                    break;
                case "contributors" or "dependsOn" or "dependencies" or "docs" or "tests" or "commits" when p.Value is JsonArray items:
                    SetState set = p.Key switch { "contributors" => s.Contributors, "docs" => s.Docs, "tests" => s.Tests, "commits" => s.Commits, _ => s.Dependencies };
                    set.Touch();
                    foreach (JsonNode? item in items) set.Apply(p.Key == "tests" ? TestElement(item) : item, true, c);
                    break;
                case "lanes" when p.Value is JsonObject byColumn:   // a created item's lanes are the lane-set of each column
                    foreach (KeyValuePair<string, JsonNode?> lane in byColumn) Rules.Put(s.Fields, "lane:" + lane.Key, lane.Value, c);
                    break;
                case "specs" when p.Value is JsonObject byCapability:
                    foreach (KeyValuePair<string, JsonNode?> spec in byCapability) Spec(s, spec.Key, spec.Value, c);
                    break;
                default:
                    Rules.Put(s.Fields, p.Key, p.Value, c);
                    break;
            }
        }
    }

    /// <summary>A linked test as the test events name it: "Suite / Test" (a created item lists them as objects).</summary>
    private static JsonNode? TestElement(JsonNode? item) =>
        item is JsonObject o ? JsonValue.Create($"{Rules.Str(o, "suite")} / {Rules.Str(o, "test")}") : item?.DeepClone();

    private static JsonObject Stamp(JsonObject f, string atName, string byName, string atKey, string byKey) =>
        new() { [atName] = Rules.Get(f, atKey)?.DeepClone(), [byName] = Rules.Get(f, byKey)?.DeepClone() };   // a missing or null "by" clears the stamp

    private static void Spec(ItemState s, string cap, JsonNode? text, Hlc c)
    {
        if (s.SpecEntries.TryGetValue(cap, out Stamped old) && old.Clock.CompareTo(c) > 0) return;
        s.SpecEntries[cap] = new Stamped(text?.DeepClone(), c);   // a path can be written again after it was removed: the latest word wins
    }

    // ---------------------------------------------------------------- subtasks

    private static SubtaskState Subtask(ItemState s, string sid)
    {
        if (!s.SubtaskById.TryGetValue(sid, out SubtaskState? st)) s.SubtaskById[sid] = st = new SubtaskState(sid);
        return st;
    }

    private static void SubtaskFields(SubtaskState st, JsonObject f, Hlc c)
    {
        foreach (KeyValuePair<string, JsonNode?> p in f)
            if (p.Key is not ("sid" or "after" or "number" or "from" or "to")) Rules.Put(st.Fields, p.Key, p.Value, c);   // the number is the file's, from says what the text was
    }

    private static void ApplySubtask(ItemState s, BoardEvent e, string? sid)
    {
        if (sid is null) { Skip(s.Skipped, e, "not-folded"); return; }
        SubtaskState st = Subtask(s, sid);
        if (st.Removed || st.MovedTo is not null) { Skip(s.Skipped, e, "after-removal"); return; }
        JsonObject f = e.Fields;
        Hlc c = e.Clock;
        switch (e.Kind)
        {
            case "subtask-added":
                st.Added = true;
                st.Place(Rules.Str(f, "after"), c);
                SubtaskFields(st, f, c);
                break;
            case "subtask-edited":
                if (Rules.Has(f, "after")) st.Place(Rules.Str(f, "after"), c);
                SubtaskFields(st, f, c);
                break;
            case "subtask-done":
                Rules.Put(st.Fields, "done", JsonValue.Create(Rules.Bool(f, "done") ?? true), c);
                break;
            case "subtask-reopened":
                Rules.Put(st.Fields, "done", JsonValue.Create(false), c);
                break;
            case "subtask-removed":
                st.Removed = true;
                break;
            case "subtask-moved":
                if (Rules.Get(f, "to")?.ToString() is { Length: > 0 } to) st.MovedTo = to;
                else st.Place(Rules.Str(f, "after"), c);
                break;
        }
    }

    /// <summary>
    /// The order of the subtasks: a subtask follows its anchor, and the subtasks that follow the same anchor are newest first, so one inserted after X shows right after X
    /// (the order of an insertion-ordered sequence). Removed subtasks still anchor the ones that follow them. An anchor that is not known puts the subtask first; a cycle (two moves at once) is broken by clock.
    /// </summary>
    private static IReadOnlyList<SubtaskState> Order(IEnumerable<SubtaskState> all)
    {
        List<SubtaskState> nodes = [.. all.Where(n => n.Added)];
        HashSet<string> known = [.. nodes.Select(n => n.Sid)];
        Dictionary<string, List<SubtaskState>> children = nodes
            .GroupBy(n => n.After is not null && n.After != n.Sid && known.Contains(n.After) ? n.After : "", StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(n => n.PlaceClock).ThenBy(n => n.Sid, StringComparer.Ordinal).ToList(), StringComparer.Ordinal);
        List<SubtaskState> result = [];
        HashSet<string> seen = [];

        void Walk(IEnumerable<SubtaskState> start)
        {
            Stack<SubtaskState> stack = new(start.Reverse());
            while (stack.Count > 0)
            {
                SubtaskState n = stack.Pop();
                if (!seen.Add(n.Sid)) continue;
                result.Add(n);
                if (children.TryGetValue(n.Sid, out List<SubtaskState>? kids))
                    foreach (SubtaskState k in Enumerable.Reverse(kids)) stack.Push(k);
            }
        }

        if (children.TryGetValue("", out List<SubtaskState>? roots)) Walk(roots);
        foreach (SubtaskState n in nodes.Where(n => !seen.Contains(n.Sid)).OrderBy(n => n.PlaceClock).ThenBy(n => n.Sid, StringComparer.Ordinal).ToList())
            Walk([n]);
        return result;
    }

    // ---------------------------------------------------------------- notes

    private static NoteState Note(ItemState s, string nid)
    {
        if (!s.NoteById.TryGetValue(nid, out NoteState? n)) s.NoteById[nid] = n = new NoteState(nid);
        return n;
    }

    private static void NoteFields(NoteState n, JsonObject f, Hlc c)
    {
        foreach (KeyValuePair<string, JsonNode?> p in f)
        {
            if (p.Key is "nid") continue;
            if (p.Key is "attachments")   // a note made with its attachments: each is an element of the set, as attachment-added makes them
            {
                n.Attachments.Touch();
                foreach (string path in Rules.Strings(p.Value)) n.Attachments.Apply(new JsonObject { ["path"] = path }, true, c, path);
                continue;
            }
            Rules.Put(n.Fields, p.Key, p.Value, c);
        }
    }

    private static void ApplyNote(ItemState s, BoardEvent e, string? nid)
    {
        if (nid is null) { Skip(s.Skipped, e, "not-folded"); return; }
        NoteState n = Note(s, nid);
        if (n.Deleted) { Skip(s.Skipped, e, "after-removal"); return; }
        JsonObject f = e.Fields;
        Hlc c = e.Clock;
        switch (e.Kind)
        {
            case "note-added":
                n.Created = true;   // created once: a second add of the same id only fills fields a newer clock has not set
                NoteFields(n, f, c);
                break;
            case "note-edited":
                NoteFields(n, f, c);
                break;
            case "note-deleted":
                n.Deleted = true;
                break;
            case "bug-resolved":
                Rules.Put(n.Fields, "resolvedAt", Rules.Get(f, "at", "resolvedAt"), c);
                break;
            case "bug-reopened":
                Rules.Put(n.Fields, "resolvedAt", null, c);
                break;
            case "attachment-added" or "attachment-removed":
                if (Rules.Str(f, "path") is string path)
                {
                    JsonObject v = (JsonObject)f.DeepClone();
                    v.Remove("nid");
                    n.Attachments.Apply(v, e.Kind == "attachment-added", c, path);
                }
                break;
        }
    }

    // ---------------------------------------------------------------- the project

    /// <summary>
    /// The state of the project from its log. <paramref name="baseStatuses"/> is the list the events are applied to (the built-in list; an <c>imported</c> seed replaces it); <paramref name="fixedStatuses"/> are the ones a removal cannot take.
    /// </summary>
    internal static ProjectState Project(IEnumerable<BoardEvent> events, IEnumerable<string>? baseStatuses = null, IReadOnlySet<string>? fixedStatuses = null)
    {
        ProjectState p = new() { Statuses = [.. baseStatuses ?? []] };
        foreach (BoardEvent e in Rules.Ordered(events))
        {
            (string prefix, string rest) = Rules.Split(e.Target);
            if (prefix is not ("proj" or "feat" or "lane" or "arr")) continue;
            ApplyProject(p, e, rest, fixedStatuses ?? new HashSet<string>());
        }
        return p;
    }

    private static void ApplyProject(ProjectState p, BoardEvent e, string rest, IReadOnlySet<string> fixedStatuses)
    {
        JsonObject f = e.Fields;
        Hlc c = e.Clock;
        string? name = Rules.Str(f, "name");
        switch (e.Kind)
        {
            case "status-added" when name is not null:
                if (p.Statuses.Contains(name)) break;
                string? after = Rules.Str(f, "after");
                int at = after is null ? -1 : p.Statuses.IndexOf(after);
                if (at >= 0) p.Statuses.Insert(at + 1, name);
                else if (p.Statuses.IndexOf("Completed") is int completed and >= 0) p.Statuses.Insert(completed, name);   // a new status goes before Completed
                else p.Statuses.Add(name);
                break;
            case "status-renamed" when name is not null && Rules.Str(f, "to") is string to:
                if (!p.Statuses.Contains(name)) break;
                p.StatusRenames.Add((name, to, c));
                if (p.Statuses.Contains(to)) p.Statuses.Remove(name);   // renamed onto a status that is there: they become one
                else p.Statuses[p.Statuses.IndexOf(name)] = to;
                for (int i = 0; i < p.Merges.Count; i++)
                    if (p.Merges[i].Statuses.Contains(name)) p.Merges[i] = (p.Merges[i].Name, [.. p.Merges[i].Statuses.Select(x => x == name ? to : x)]);
                break;
            case "status-removed" when name is not null:
                if (!fixedStatuses.Contains(name)) p.Statuses.Remove(name);
                break;
            case "status-moved" when name is not null:
                string? follows = Rules.Str(f, "after");
                if (!p.Statuses.Contains(name) || (follows is not null && !p.Statuses.Contains(follows))) break;   // the status it followed is gone: it stays
                p.Statuses.Remove(name);
                p.Statuses.Insert(follows is null ? 0 : p.Statuses.IndexOf(follows) + 1, name);
                break;
            case "status-merged" when name is not null:
                IReadOnlyList<string> columns = [.. Rules.Strings(Rules.Get(f, "columns"))];
                p.Merges.RemoveAll(m => columns.Contains(m.Name) || m.Name == name);
                p.Merges.Add((name, [.. Rules.Strings(Rules.Get(f, "statuses"))]));
                break;
            case "status-unmerged" when name is not null:
                p.Merges.RemoveAll(m => m.Name == name);
                break;
            case "feature-added" or "feature-removed":
                if ((Rules.Str(f, "path", "name") ?? (rest.Length > 0 ? rest : null)) is string feature) p.FeatureSet.Apply(JsonValue.Create(feature), e.Kind == "feature-added", c);
                break;
            case "feature-renamed":
                if ((Rules.Str(f, "path", "name") ?? (rest.Length > 0 ? rest : null)) is string old && Rules.Str(f, "to") is string renamed && p.FeatureSet.Contains(old))
                {
                    p.FeatureRenames.Add((old, renamed, c));
                    p.FeatureSet.Apply(JsonValue.Create(old), false, c);
                    p.FeatureSet.Apply(JsonValue.Create(renamed), true, c);
                }
                break;
            case "lane-added" or "lane-removed":
                string[] parts = rest.Split('/', 2);
                string? column = Rules.Str(f, "column") ?? (parts.Length == 2 ? parts[0] : null);
                string? lane = Rules.Str(f, "lane") ?? (parts.Length == 2 ? parts[1] : null);
                if (column is not null && lane is not null) p.LaneSet.Apply(new JsonObject { ["column"] = column, ["lane"] = lane }, e.Kind == "lane-added", c);
                break;
            case "plans-dir-set":
                p.PlansDir = Newer(p.PlansDir, Rules.Get(f, "to", "path"), c);
                break;
            case "attachments-dir-set":
                p.AttachmentsDir = Newer(p.AttachmentsDir, Rules.Get(f, "to", "path"), c);
                break;
            case "sprints-set":
                p.Sprints = Newer(p.Sprints, Rules.Sprints(f), c);
                break;
            case "test-globs-set":
                p.TestGlobs = Newer(p.TestGlobs, Rules.Get(f, "globs"), c);
                break;
            case "storage-address-proposed":
                p.StorageProposal = Newer(p.StorageProposal, f, c);
                break;
            case "arrangement-saved" or "arrangement-deleted":
                if ((Rules.Str(f, "name") ?? (rest.Length > 0 ? rest : null)) is string arrangement && Newer(p.ArrangementEntries.TryGetValue(arrangement, out Stamped had) ? had : null, e.Kind == "arrangement-saved" ? Rules.Get(f, "options") ?? new JsonObject() : null, c) is Stamped latest)
                    p.ArrangementEntries[arrangement] = latest;
                break;
            case "imported":
                foreach (KeyValuePair<string, JsonNode?> field in f)
                    ImportedProjectField(p, field.Key, field.Value, c);
                break;
            default:
                Skip(p.Skipped, e, "not-folded");
                break;
        }
    }

    private static Stamped? Newer(Stamped? old, JsonNode? value, Hlc c) =>
        old is { } o && o.Clock.CompareTo(c) > 0 ? o : new Stamped(value?.DeepClone(), c);

    private static void ImportedProjectField(ProjectState p, string key, JsonNode? value, Hlc c)
    {
        switch (key)
        {
            case "statuses" when value is JsonArray list:
                p.Statuses = [.. Rules.Strings(list)];
                break;
            case "features" when value is JsonArray list:
                p.FeatureSet.Touch();
                foreach (string feature in Rules.Strings(list)) p.FeatureSet.Apply(JsonValue.Create(feature), true, c);
                break;
            case "lanes" when value is JsonObject byColumn:
                p.LaneSet.Touch();
                foreach (KeyValuePair<string, JsonNode?> column in byColumn)
                    foreach (string lane in Rules.Strings(column.Value)) p.LaneSet.Apply(new JsonObject { ["column"] = column.Key, ["lane"] = lane }, true, c);
                break;
            case "plansDir":
                p.PlansDir = Newer(p.PlansDir, value, c);
                break;
            case "attachmentsDir":
                p.AttachmentsDir = Newer(p.AttachmentsDir, value, c);
                break;
            case "sprints" when value is JsonObject:
                p.Sprints = Newer(p.Sprints, Rules.Sprints((JsonObject)value), c);
                break;
            case "testGlobs" or "globs":
                p.TestGlobs = Newer(p.TestGlobs, value, c);
                break;
            case "boardStorage" or "storageAddress":
                p.StorageProposal = Newer(p.StorageProposal, value, c);
                break;
            default:
                Rules.Put(p.Fields, key, value, c);
                break;
        }
    }
}
