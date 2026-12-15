using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OpenSpecStore;
using OpenSpecStore.PublicDTOs;
using WorkItems.BusinessRules;
using WorkItems.Infrastructure;
using WorkItems.PublicDTOs;

namespace WorkItems;

internal static partial class Commands
{
    private const string NotFound = "That work item no longer exists";
    private const string Archived = "Completed work items are archived and can't be moved back";

    /// <summary>Loads the item's x-rtm block, applies <paramref name="change"/>, and writes it back (stamping a provisional id).</summary>
    internal static (bool Success, string Message) Update(int id, Action<Rtm> change, bool syncSkipSpecs = true)
    {
        ProjectLog.WarnUnfinishedMoves(id);   // decision 7: a merge, archive or fold of this item that never finished is named in the log
        if (Queries.Get(id) is not WorkItem item) return (false, NotFound);
        string yaml = Queries.Yaml(item.Path);
        Rtm meta;
        try { meta = Metadata.Read<Rtm>(yaml); }
        catch (MetadataException e) { return (false, item.Warning ?? e.Message); }   // a yaml that does not parse is never written over: it is the user's to fix
        meta.Id ??= item.Id;
        change(meta);
        (bool ok, string message) = Metadata.Write(yaml, meta);
        return ok && syncSkipSpecs ? SyncSkipSpecs(item.Path) : (ok, message);
    }

    /// <summary>
    /// Points the plan and the linked documents of every work item (open and archived) that <paramref name="newPath"/> answers for (null = leave it) to the path it gives.
    /// Nothing else in the item's files changes. Each moved link is an event of the item: <c>plan-moved</c> (from, to) for the plan, <c>doc-removed</c> and <c>doc-added</c> (value) for each document. Returns how many links changed.
    /// </summary>
    internal static int RewritePaths(Func<string, string?> newPath)
    {
        int count = 0;
        foreach (WorkItem w in Queries.GetAll(includeHidden: true).Concat(Queries.Archived()).ToList())   // the archived ones whole: their plan and documents
        {
            string? plan = w.Plan is { Length: > 0 } p ? newPath(p) : null;
            List<string> docs = [.. (w.Docs ?? []).Select(d => newPath(d) ?? d)];
            int docsChanged = docs.Where((d, i) => d != w.Docs![i]).Count();
            if (plan is null && docsChanged == 0) continue;
            (bool ok, string _) = Update(w.Id, m => { if (plan is not null) m.Plan = plan; if (docsChanged > 0) m.Docs = docs; }, syncSkipSpecs: false);
            if (!ok) continue;
            count += (plan is null ? 0 : 1) + docsChanged;
            if (plan is not null) ProjectLog.ItemEvent(w.Path, w.Id, "plan-moved", new JsonObject { ["from"] = w.Plan, ["to"] = plan }, $"{w.Plan} -> {plan}");
            for (int i = 0; i < docs.Count; i++)
            {
                if (docs[i] == w.Docs![i]) continue;
                ProjectLog.ItemEvent(w.Path, w.Id, "doc-removed", new JsonObject { ["value"] = w.Docs[i] }, w.Docs[i]);
                ProjectLog.ItemEvent(w.Path, w.Id, "doc-added", new JsonObject { ["value"] = docs[i] }, docs[i]);
            }
        }
        return count;
    }

    /// <summary>
    /// OpenSpec rejects a change with no delta specs unless .openspec.yaml says <c>skip_specs: true</c>, and rejects
    /// that flag once deltas exist. This is the one CLI key the app maintains: it mirrors whether specs/ has deltas.
    /// </summary>
    internal static (bool Success, string Message) SyncSkipSpecs(string dir)
    {
        string yaml = Queries.Yaml(dir);
        string text = OpenSpecStoreApi.ReadText(yaml);
        bool hasDeltas = Queries.DeltaCapabilities(dir).Any();
        Match line = SkipLine().Match(text);
        string updated = (hasDeltas, line.Success) switch
        {
            (false, false) => SchemaLine().Match(text) is { Success: true } s ? text.Insert(s.Index + s.Length, "skip_specs: true\n") : "skip_specs: true\n" + text,
            (true, true) => text.Remove(line.Index, line.Length),
            _ => text,
        };
        return updated == text ? (true, "") : OpenSpecStoreApi.WriteText(yaml, updated);
    }

    [GeneratedRegex(@"^skip_specs:.*\r?\n?", RegexOptions.Multiline)]
    private static partial Regex SkipLine();

    [GeneratedRegex(@"^schema:.*\r?\n", RegexOptions.Multiline)]
    private static partial Regex SchemaLine();

    private static string Today() => DateOnly.FromDateTime(DateTime.Today).ToString("yyyy-MM-dd");

    /// <summary>Who an event is recorded as: the configured actor, trimmed, else "someone".</summary>
    private static string Actor()
    {
        try { return WorkItemsModule.Actor?.Invoke()?.Trim() is { Length: > 0 } name ? name : "someone"; }
        catch (Exception) { return "someone"; }   // a host callback must not fail a command
    }

    // ── Events: every command writes its change as one JSON event (see BoardEvent) beside the file write; a log that can't be written never changes the command's result ──

    /// <summary>
    /// Appends one event to the log in <paramref name="dir"/>. <paramref name="session"/>: a repeatable edit (a field set again soon after, by the same computer and actor) replaces its own latest event instead of adding one.
    /// </summary>
    private static BoardEvent? Emit(string dir, string kind, string target, JsonObject fields, string say, bool session = false, string? causedBy = null) =>
        EmitResult(dir, kind, target, fields, say, session, causedBy).Event;

    /// <summary><see cref="Emit(string, string, string, JsonObject, string, bool, string?)"/> that says whether the event was written (a muted log counts as written), for a step that must stop when its log was refused (#wi247 1.49: Merge).</summary>
    private static (bool Success, string Message, BoardEvent? Event) EmitResult(string dir, string kind, string target, JsonObject fields, string say, bool session = false, string? causedBy = null)
    {
        try
        {
            return session ? EventLog.AppendSessionEvent(dir, Actor(), kind, target, fields, say, causedBy: causedBy) : EventLog.AppendEvent(dir, Actor(), kind, target, fields, say, causedBy: causedBy);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return (false, e.Message, null); }
    }

    /// <summary>An event of the item <paramref name="id"/> in its own log (<c>wi:&lt;id&gt;</c>).</summary>
    private static BoardEvent? Emit(int id, string kind, JsonObject fields, string say, bool session = false, string? causedBy = null) =>
        Queries.PathOf(id) is string dir ? Emit(dir, kind, $"wi:{id}", fields, say, session, causedBy) : null;

    /// <summary>
    /// The latest event this editing session already wrote for the same thing (so a session event can say <c>first before -&gt; last after</c>), or null when the next write starts a new session.
    /// Mirrors what <see cref="EventLog.AppendSessionEvent"/> replaces: the latest event of the target that sets one of the fields must be this computer's, this actor's, of this kind, with the same field names, and within the window.
    /// </summary>
    private static BoardEvent? SessionPrior(string dir, string target, string kind, IEnumerable<string> names)
    {
        HashSet<string> set = [.. names];
        BoardEvent? latest = EventLog.ReadEvents(dir).Events.LastOrDefault(e => e.Source == EventSource.Json && e.Target == target && e.Fields.Any(f => set.Contains(f.Key)));
        bool same = latest is not null && latest.Clock.Origin == StatusLog.Origin() && latest.By == Actor() && latest.Kind == kind && set.SetEquals(latest.Fields.Select(f => f.Key));
        return same && DateTime.UtcNow - latest!.Clock.Time <= EventLog.SessionWindow ? latest : null;
    }

    /// <summary>The line of a session event: from the value before the session's first edit to the last (<c>old -&gt; new</c>).</summary>
    private static string SessionSay(int id, string kind, IEnumerable<string> names, string before, string after)
    {
        string tail = " -> " + before;
        return Queries.PathOf(id) is string dir && SessionPrior(dir, $"wi:{id}", kind, names) is { } prior && prior.Say.EndsWith(tail, StringComparison.Ordinal)
            ? $"{prior.Say[..^tail.Length]} -> {after}"
            : $"{before} -> {after}";
    }

    /// <summary>One event per entry that is in <paramref name="after"/> but not <paramref name="before"/> (added), and per entry the other way round (removed); the entry is the event's line and <paramref name="field"/> holds <paramref name="value"/> of it. Returns the events, removals first.</summary>
    private static List<BoardEvent> EmitSet(int id, string noun, IEnumerable<string> before, IEnumerable<string> after, string addedKind = "linked", string removedKind = "unlinked", string field = "value", Func<string, JsonNode?>? value = null, Action<JsonObject, string>? more = null)
    {
        value ??= s => s;
        List<BoardEvent> written = [];
        foreach ((string kind, string entry) in before.Except(after).Select(t => ($"{noun}-{removedKind}", t)).Concat(after.Except(before).Select(t => ($"{noun}-{addedKind}", t))))
        {
            JsonObject fields = new() { [field] = value(entry) };
            more?.Invoke(fields, entry);
            if (Emit(id, kind, fields, entry) is { } e) written.Add(e);
        }
        return written;
    }

    private static JsonArray Strings(IEnumerable<string>? items) => [.. (items ?? []).Select(s => (JsonNode?)s)];

    private static string Str(JsonNode? node) => node is JsonValue v && v.TryGetValue(out string? s) ? s : "";

    /// <summary>A header field's value as an event writes it: the text, or "none".</summary>
    private static string Shown(string? value) => string.IsNullOrWhiteSpace(value) ? "none" : value.Trim();

    /// <summary>Changes header fields and records <c>old -&gt; new</c> as one session event of <paramref name="kind"/> setting <paramref name="fields"/>, or nothing when the value is the same.</summary>
    private static (bool Success, string Message) UpdateLogged(int id, string kind, string? before, string? after, Action<Rtm> change, JsonObject fields)
    {
        (bool ok, string message) = Update(id, change);
        if (ok && Shown(before) != Shown(after)) Emit(id, kind, fields, SessionSay(id, kind, fields.Select(f => f.Key), Shown(before), Shown(after)), session: true);
        return (ok, message);
    }

    internal static (bool Success, string Message) SetTitle(int id, string title) =>
        UpdateLogged(id, "title", Queries.Get(id)?.Title, title, m => m.Title = title.Trim(), new JsonObject { ["title"] = title.Trim() });

    internal static (bool Success, string Message) SetPriority(int id, string priority) =>
        UpdateLogged(id, "priority", Queries.Get(id)?.Priority, priority, m => m.Priority = priority, new JsonObject { ["priority"] = priority });

    internal static (bool Success, string Message) SetLabel(int id, string? label) =>
        UpdateLogged(id, "label", Queries.Get(id)?.Label, label, m => m.Label = string.IsNullOrEmpty(label) ? null : label, new JsonObject { ["label"] = string.IsNullOrEmpty(label) ? null : label });

    /// <summary>Sets one end of the item's dates; the event shows the whole range before and after, and sets that end only.</summary>
    internal static (bool Success, string Message) SetDate(int id, bool start, DateOnly? day)
    {
        WorkItem? item = Queries.Get(id);
        string? text = day?.ToString("yyyy-MM-dd");
        return UpdateLogged(id, "dates", Range(item?.Started, item?.Due), start ? Range(day, item?.Due) : Range(item?.Started, day),
            m => { if (start) m.Started = text; else m.Due = text; }, new JsonObject { [start ? "started" : "due"] = text });
    }

    /// <summary>Sets both ends at once and records one event for the whole change.</summary>
    internal static (bool Success, string Message) SetDates(int id, DateOnly? start, DateOnly? due)
    {
        WorkItem? item = Queries.Get(id);
        return UpdateLogged(id, "dates", Range(item?.Started, item?.Due), Range(start, due),
            m => { m.Started = start?.ToString("yyyy-MM-dd"); m.Due = due?.ToString("yyyy-MM-dd"); },
            new JsonObject { ["started"] = start?.ToString("yyyy-MM-dd"), ["due"] = due?.ToString("yyyy-MM-dd") });
    }

    private static string Range(DateOnly? start, DateOnly? due)
    {
        string Day(DateOnly? d) => d?.ToString("d MMM", System.Globalization.CultureInfo.InvariantCulture) ?? "none";
        return start is null && due is null ? "none" : $"{Day(start)} – {Day(due)}";
    }

    internal static (bool Success, string Message) SetContributors(int id, IEnumerable<string> people)
    {
        List<string> now = people.Distinct().ToList(), before = [.. Queries.Get(id)?.Contributors ?? []];   // with none saved, the commit authors count as the contributors
        (bool ok, string message) = Update(id, m => m.Contributors = now);
        if (ok) EmitSet(id, "contributor", before, now, "added", "removed");
        return (ok, message);
    }

    internal static (bool Success, string Message) SetPlan(int id, string? path)
    {
        string? before = null;
        (bool ok, string message) = Update(id, m => { before = m.Plan; m.Plan = string.IsNullOrEmpty(path) ? null : path; });
        if (ok) EmitSet(id, "plan", before is { Length: > 0 } ? [before] : [], string.IsNullOrEmpty(path) ? [] : [path], field: "path");
        return (ok, message);
    }

    /// <summary>
    /// A line of the item's feed. Agent progress (started, found, done, ...) is worklog only; a <c>resolution</c> is a board event (the item ended undone), so it is written in the JSON format.
    /// </summary>
    internal static (bool Success, string Message) LogEvent(int id, string kind, string text)
    {
        if (string.IsNullOrWhiteSpace(kind)) return (false, "An event needs a kind");
        if (Queries.Get(id) is not WorkItem item) return (false, NotFound);
        if (kind.Trim() == "resolution")
        {
            (bool ok, string message, BoardEvent? _) = EventLog.AppendEvent(item.Path, Actor(), "resolution", $"wi:{id}", new JsonObject { ["resolution"] = text ?? "" }, text ?? "");
            return (ok, message);
        }
        return EventLog.Append(item.Path, Actor(), [(kind.Trim(), text ?? "")]);
    }

    internal static (bool Success, string Message) SetLinkedCommits(int id, IEnumerable<string> hashes)
    {
        List<string> now = hashes.Distinct().ToList(), before = [];
        (bool ok, string message) = Update(id, m => { before = m.Commits ?? []; m.Commits = now; });
        if (ok) EmitSet(id, "commit", before, now);
        return (ok, message);
    }

    internal static (bool Success, string Message) SetLinkedTests(int id, IEnumerable<TestLink> tests)
    {
        List<RtmTest> now = tests.Distinct().Select(t => new RtmTest { Suite = t.Suite, Test = t.Test, Note = t.Note }).ToList();
        List<string> before = [];
        List<RtmTest> was = [];
        (bool ok, string message) = Update(id, m => { was = m.Tests ?? []; before = was.Select(TestName).ToList(); m.Tests = now; });
        if (ok)   // the value is the display name; suite and test say which one
            EmitSet(id, "test", before, now.Select(TestName).Distinct().ToList(), more: (f, name) =>
            {
                RtmTest t = was.Concat(now).First(x => TestName(x) == name);
                f["suite"] = t.Suite;
                f["test"] = t.Test;
            });
        return (ok, message);
    }

    private static string TestName(RtmTest t) => $"{t.Suite} / {t.Test}";

    internal static (bool Success, string Message) SetLinkedDocs(int id, IEnumerable<string> paths)
    {
        List<string> now = paths.Select(p => (p ?? "").Replace('\\', '/').Trim()).Where(p => p.Length > 0).Distinct().ToList();
        if (now.FirstOrDefault(p => Path.IsPathRooted(p) || p.StartsWith('/') || (p.Length > 1 && p[1] == ':') || p.Split('/').Contains("..")) is string bad)
            return (false, $"A document is a path inside the repository, like docs/guide.md (not \"{bad}\")");
        List<string> before = [];
        (bool ok, string message) = Update(id, m => { before = m.Docs ?? []; m.Docs = now; });
        if (ok) EmitSet(id, "doc", before, now);
        return (ok, message);
    }

    /// <param name="ignoreDependencies">Deleting a status moves its items whatever they wait on: their status is going away, not chosen.</param>
    internal static (bool Success, string Message) SetStatus(int id, string status, bool ignoreDependencies = false)
    {
        if (!Queries.GetStatuses().Contains(status)) return (false, $"Unknown status \"{status}\": this project's statuses are {string.Join(", ", Queries.GetStatuses())}");
        if (Queries.Get(id) is not WorkItem item) return (false, NotFound);
        if (item.Archived) return item.Status == status ? (true, "") : (false, Archived);
        if (!ignoreDependencies && status != "Blocked" && (item.DependsOn ?? []).Select(Queries.Get).OfType<WorkItem>().FirstOrDefault(d => !WorkItemsApi.IsResolved(d)) is WorkItem dep)
            return (false, $"Waiting on #wi{dep.Id} \"{dep.Title}\" — can't change status until it's resolved");
        if (status != "Completed")   // the first move to In Progress stamps the start day; a day already there is kept
        {
            string today = Today();
            bool stampsStart = status == "In Progress" && item.Started is null;   // the first move to In Progress is the start day
            (bool changed, string reason) = Update(id, m => { m.Status = status; if (item.Status != status) m.Moved = today; if (status == "In Progress") m.Started ??= today; });
            if (changed && item.Status != status)
            {
                JsonObject fields = new() { ["status"] = status, ["moved"] = today };
                if (stampsStart) fields["started"] = today;
                Emit(id, "status", fields, $"{item.Status} -> {status}");
            }
            return (changed, reason);
        }

        // Completed = archived. Stamp the number first so the archived copy keeps it. The due day becomes the completion day, so the calendar shows when it ended
        // (#wi215 1.28); the start day stays. Only this move does it: an archived item takes no other status, and no later edit touches the dates.
        string completed = Today();
        (bool ok, string message) = Update(id, m => { if (item.Status != status) m.Moved = completed; m.Due = completed; });
        if (!ok) return (ok, message);
        if (RefreshDeltas(item.Path) is { Success: false } stale) return stale;   // before the CLI sees them
        // Decision 7 (#wi254 C3): the archive's intent goes in the project's log before the folder moves; one that cannot be written stops it with the folder where it is.
        (bool intended, string notIntended, string? begun) = ProjectLog.MoveBegun("archive", [id], [item.Path], $"archive/{DateTime.Today:yyyy-MM-dd}-{item.Folder}");
        if (!intended) return (false, $"{item.Folder} was not archived: the project's event log could not be written ({notIntended.TrimEnd('.')}).");
        (bool Success, string Message) archivedResult = Archive(id, item, status, completed);
        ProjectLog.MoveEnded(begun, "archive", archivedResult.Success, archivedResult.Message);
        return archivedResult;
    }

    /// <summary>The archive's moves, after its intent is in the project's log: a free folder name when today's is taken, then the OpenSpec CLI (with fewer checks when it refuses), then the item's events.</summary>
    private static (bool Success, string Message) Archive(int id, WorkItem item, string status, string due)
    {
        string folder = item.Folder;
        if (Directory.Exists(Path.Combine(OpenSpecStoreApi.OpenSpecRoot!, "changes", "archive", $"{DateTime.Today:yyyy-MM-dd}-{folder}")))
        {   // the CLI names the archive <today>-<folder> and refuses to overwrite: take a free name first
            string free = FreeFolderName(folder);
            if (OpenSpecStoreApi.MoveFolder(item.Path, Path.Combine(OpenSpecStoreApi.OpenSpecRoot!, "changes", free)) is { Success: false } renamed) return renamed;
            folder = free;
        }
        OpenSpecStoreApi.MarkOwnChange(item.Path);
        // The CLI may refuse (validation, a spec it can't merge). The app never shows that: it archives with fewer checks, then without merging specs.
        string[][] rungs = [[], ["--no-validate"], ["--no-validate", "--skip-specs"]];
        string first = "";
        bool archived = false;
        for (int i = 0; i < rungs.Length && !archived; i++)
        {
            (archived, string error, bool couldRun) = WorkItemsModule.Archive(folder, rungs[i]);
            if (i == 0 || !couldRun) first = error;
            if (!archived && !couldRun) break;
            if (archived && i == 2) NoteSpecsNotMerged(folder, first);
        }
        OpenSpecStoreApi.MarkOwnChange(item.Path);   // the CLI moved folders: invalidate cached reads
        if (archived && OpenSpecStoreApi.OpenSpecRoot is string openspec) OpenSpecStoreApi.MarkOwnChange(Path.Combine(openspec, "specs"));   // and merged the item's deltas into the main specs
        if (archived)   // into the archived folder, where the item lives now
        {
            // the status event carries the due day: a sync replaying it on another computer sets the same date
            BoardEvent? moved = Emit(id, "status", new JsonObject { ["status"] = status, ["moved"] = Today(), ["due"] = due }, $"{item.Status} -> {status}");
            if (ArchivedDir(folder) is string dir)   // where the folder went, for a sync that finds it gone
            {
                OpenSpecStoreApi.MarkOwnChange(dir);   // the CLI made it: its stamps are the app's own, not an outside change (#wi254 C5)
                Emit(id, "archived", new JsonObject { ["folder"] = $"archive/{Path.GetFileName(dir)}", ["from"] = item.Folder }, $"{item.Folder} -> archive/{Path.GetFileName(dir)}", causedBy: moved?.Id);
            }
        }
        return archived ? (true, "") : (false, first);
    }

    /// <summary>The archive folder of a change (<c>&lt;date&gt;-&lt;folder&gt;</c>, the latest when there are several), null when there is none.</summary>
    private static string? ArchivedDir(string folder)
    {
        string archive = Path.Combine(OpenSpecStoreApi.OpenSpecRoot!, "changes", "archive");
        return Directory.Exists(archive)
            ? Directory.EnumerateDirectories(archive).Where(d => Path.GetFileName(d) == folder || DatePrefix().Replace(Path.GetFileName(d), "") == folder).OrderBy(d => d, StringComparer.Ordinal).LastOrDefault()
            : null;
    }

    /// <summary>The CLI archived the change only with --skip-specs: records in a note of the archived folder why its specs weren't merged.</summary>
    private static void NoteSpecsNotMerged(string folder, string reason)
    {
        if (ArchivedDir(folder) is not string dir) return;
        int noteId = NextNoteId();
        string created = DateTime.Now.ToString("s", System.Globalization.CultureInfo.InvariantCulture);
        string why = AnsiCode().Replace(reason, "").Trim();
        string note = $"---\nid: {noteId}\nby: App\ncreated: {created}\n---\n# Archived without merging its specs\n\n"
            + "The OpenSpec CLI refused to merge this item's specs into `openspec/specs`, so the item was archived with its specs left in its own `specs/` folder. The CLI said:\n\n"
            + $"```\n{why}\n```\n";
        OpenSpecStoreApi.WriteText(Path.Combine(dir, "notes", $"n{noteId}.md"), note).Warned($"Archiving {folder}: the note that says its specs were not merged");
        OpenSpecStoreApi.MarkOwnChange(dir);
    }

    [GeneratedRegex(@"\x1B\[[0-9;]*[A-Za-z]")]
    private static partial Regex AnsiCode();

    /// <summary>Puts back into each MODIFIED requirement of the change's delta specs the scenarios the main spec has gained since (see DeltaSpec).</summary>
    private static (bool Success, string Message) RefreshDeltas(string changeDir)
    {
        foreach (string cap in Queries.DeltaCapabilities(changeDir))
        {
            string rel = Path.Combine("specs", cap.Replace('/', Path.DirectorySeparatorChar), "spec.md");
            string main = Path.Combine(OpenSpecStoreApi.OpenSpecRoot!, rel);
            string path = Path.Combine(changeDir, rel);   // a main spec that doesn't exist yet is an empty one
            string delta = OpenSpecStoreApi.ReadText(path), refreshed = DeltaSpec.Refresh(delta, File.Exists(main) ? OpenSpecStoreApi.ReadText(main) : "");
            if (refreshed != delta && OpenSpecStoreApi.WriteText(path, refreshed) is { Success: false } failed) return failed;
        }
        return (true, "");
    }

    /// <summary>
    /// Moves an item to one feature (null = none): it becomes the item's only feature. Features from the change's own specs/
    /// folder are unlinked (x-rtm.unlinkedFeatures) rather than removed: the spec stays, and moving back links it again.
    /// </summary>
    internal static (bool Success, string Message) MoveFeature(int id, string? to)
    {
        if (Queries.Get(id) is not WorkItem item) return (false, NotFound);
        List<string> specced = Queries.DeltaCapabilities(item.Path).ToList();   // all of them: only the first shows as the item's feature
        (bool ok, string message) = Update(id, m =>
        {
            m.UnlinkedFeatures = specced.Where(p => p != to).Distinct().ToList();
            m.Features = to is null || specced.Contains(to) ? [] : [to];
        });
        string? before = item.Features.FirstOrDefault()?.Path;   // an item has one feature at most
        if (ok && Shown(before) != Shown(to))
        {
            JsonObject fields = new() { ["features"] = Strings(to is null || specced.Contains(to) ? [] : [to]), ["unlinked"] = Strings(specced.Where(p => p != to).Distinct()) };
            Emit(id, "feature", fields, SessionSay(id, "feature", fields.Select(f => f.Key), Shown(before), Shown(to)), session: true);
        }
        return (ok, message);
    }

    /// <summary>Open (not archived) work items whose change has a delta spec folder for the feature.</summary>
    internal static IReadOnlyList<int> FeatureSpecOwners(string path) =>
        Queries.GetAll(includeHidden: true).Where(i => !i.Archived && Queries.DeltaCapabilities(i.Path).Contains(path)).Select(i => i.Id).ToList();

    /// <summary>
    /// Deletes a feature and unlinks it from active work items (they become unassigned). Open changes' delta spec folders for it
    /// are deleted too (a change left with no deltas gets skip_specs); archived items are left as they are.
    /// </summary>
    internal static (bool Success, string Message) DeleteFeature(string path)
    {
        List<WorkItem> linked = Queries.GetAll(includeHidden: true).Where(i => !i.Archived && (Metadata.TryRead<Rtm>(Queries.Yaml(i.Path), out _).Features ?? []).Contains(path)).ToList();
        List<WorkItem> specced = Queries.GetAll(includeHidden: true).Where(i => !i.Archived && Queries.DeltaCapabilities(i.Path).Contains(path)).ToList();
        string main = Path.Combine(OpenSpecStoreApi.OpenSpecRoot!, "specs", path.Replace('/', Path.DirectorySeparatorChar));
        if (Directory.Exists(main) && Directory.EnumerateFiles(main, "spec.md", SearchOption.AllDirectories).Count() > 1)
            return (false, $"{Features.FeaturesApi.GetAll().FirstOrDefault(f => f.Path == path)?.Name ?? path}'s folder holds other features; delete those first");   // before anything is deleted
        foreach (WorkItem it in specced)
            if (DeleteDelta(it.Path, it.Id, path) is { Success: false } gone) return gone;
        (bool ok, string message) = Features.FeaturesApi.DeleteFeature(path);
        if (!ok) return (false, message);
        string? cause = Features.FeaturesApi.LastEventId;   // the project's feature-removed event: the links dropped below are caused by it
        foreach (WorkItem it in linked)
        {
            List<string> kept = [];
            if (Update(it.Id, m => m.Features = kept = (m.Features ?? []).Where(p => p != path).ToList()) is { Success: false } failed) return failed;
            ProjectLog.ItemEvent(it.Path, it.Id, "feature", new JsonObject { ["features"] = ProjectLog.Array(kept) }, $"{path} -> none", cause);
        }
        return (true, "");
    }

    /// <summary>Deletes the change's specs/&lt;path&gt;/ folder, then any parent folders left empty (specs/ included), and re-syncs skip_specs.</summary>
    private static (bool Success, string Message) DeleteDelta(string changeDir, int id, string path)
    {
        string specs = Path.Combine(changeDir, "specs"), dir = Path.Combine(specs, path.Replace('/', Path.DirectorySeparatorChar));
        string[] gone = Directory.Exists(dir) ? [.. Directory.EnumerateFiles(dir, "spec.md", SearchOption.AllDirectories).Select(f => "specs/" + Path.GetRelativePath(specs, f).Replace(Path.DirectorySeparatorChar, '/')).Order(StringComparer.Ordinal)] : [];
        (bool ok, string message) = OpenSpecStoreApi.DeleteFolder(dir);
        if (!ok) return (ok, message);
        foreach (string g in gone)   // one per spec, so a sync knows the file is gone on purpose and a replay removes it too
            Emit(changeDir, "spec-removed", $"wi:{id}", new JsonObject { ["cap"] = Path.GetDirectoryName(g["specs/".Length..])!.Replace('\\', '/') }, g);
        for (string? up = Path.GetDirectoryName(dir); up is not null && up.StartsWith(specs) && Directory.Exists(up) && !Directory.EnumerateFileSystemEntries(up).Any(); up = Path.GetDirectoryName(up))
            if (OpenSpecStoreApi.DeleteFolder(up) is { Success: false } failed) return failed;
        return SyncSkipSpecs(changeDir);
    }

    /// <summary>Renames a feature and carries every work item along: delta spec folders for it move, x-rtm links are renamed.</summary>
    internal static (bool Success, string Message, string? NewPath) RenameFeature(string path, string name)
    {
        List<WorkItem> items = [.. Queries.GetAll(includeHidden: true), .. Queries.Archived()];   // the archived ones whole: their feature links
        (bool ok, string message, string? newPath) = Features.FeaturesApi.RenameFeature(path, name);
        if (!ok || newPath == path) return (ok, message, newPath);
        string Rel(string p) => p.Replace('/', Path.DirectorySeparatorChar);
        List<string> Swap(List<string> list) => list.Select(p => p == path ? newPath! : p).ToList();
        string? cause = Features.FeaturesApi.LastEventId;   // the project's feature-renamed event: the links renamed below are caused by it
        foreach (WorkItem it in items)
        {
            string delta = Path.Combine(it.Path, "specs", Rel(path));
            if (Directory.Exists(delta))
            {
                if (OpenSpecStoreApi.MoveFolder(delta, Path.Combine(it.Path, "specs", Rel(newPath!))) is { Success: false } moveFailed) return (false, moveFailed.Message, null);
                Emit(it.Path, "spec-moved", $"wi:{it.Id}", new JsonObject { ["cap"] = path, ["to"] = newPath }, $"specs/{path} -> specs/{newPath}");   // the folder moves whole: one event, so a sync knows each file under it went there
            }
            if (Metadata.TryRead<Rtm>(Queries.Yaml(it.Path), out _) is { } meta && ((meta.Features ?? []).Contains(path) || (meta.UnlinkedFeatures ?? []).Contains(path)))
            {
                JsonObject fields = [];
                if (Update(it.Id, m =>
                {
                    if (m.Features is not null) fields["features"] = ProjectLog.Array(m.Features = Swap(m.Features));
                    if (m.UnlinkedFeatures is not null) fields["unlinked"] = ProjectLog.Array(m.UnlinkedFeatures = Swap(m.UnlinkedFeatures));
                }) is { Success: false } failed) return (false, failed.Message, null);
                ProjectLog.ItemEvent(it.Path, it.Id, "feature", fields, $"{path} -> {newPath}", cause);
            }
        }
        return (true, "", newPath);
    }

    internal static (bool Success, string Message) SetDescription(int id, string body)
    {
        if (Queries.Get(id) is not WorkItem item) return (false, NotFound);
        string path = Path.Combine(item.Path, "proposal.md");
        string was = OpenSpecStoreApi.ReadText(path), text = Proposal.WithBody(was, body);
        (bool ok, string message) = OpenSpecStoreApi.WriteText(path, text);
        // the whole proposal.md is the event's text; the worklog line stays "proposal.md", and editing it again in the session is still one event
        if (ok && text.Replace("\r", "") != was.Replace("\r", "")) Emit(id, "description-edited", new JsonObject { ["text"] = text.Replace("\r\n", "\n") }, "proposal.md", session: true);
        return (ok, message);
    }

    // ── Subtasks. tasks.md holds no ids, so a subtask is known by the id of its subtask-added event (its sid; the target of every later event is st:<sid>). One that came with the item's creation or a merge
    //    has the sid its created event lists; one from before the log (or written straight into tasks.md) gets a stable stand-in made from its text, "x" and 10 hex digits (a rewrite of it is followed by its subtask-edited events). ──

    /// <summary>The sid of each of the item's subtasks (parallel to <paramref name="subtasks"/>), found by replaying the item's log: the live subtasks it knows, matched to the file by their current text, in order.</summary>
    private static string[] SubtaskIds(int id, string dir, IReadOnlyList<Subtask> subtasks)
    {
        List<(string Sid, string Text)> live = [];
        foreach (BoardEvent e in EventLog.ReadEvents(dir).Events.Where(e => e.Source == EventSource.Json))
        {
            string? sid = e.Target is { } t && t.StartsWith("st:", StringComparison.Ordinal) ? t[3..] : null;
            switch (e.Kind)
            {
                case "created" when e.Target == $"wi:{id}" && e.Fields["subtasks"] is JsonArray listed:
                    live.AddRange(listed.OfType<JsonObject>().Select(s => (Str(s["sid"]), Str(s["text"]))));
                    break;
                case "subtask-added" when e.Target == $"wi:{id}" && e.Id is not null:
                    live.Add((e.Id, Str(e.Fields["text"])));
                    break;
                case "subtask-edited" when sid is not null:
                    int at = live.FindIndex(l => l.Sid == sid);
                    if (at >= 0) live[at] = (sid, Str(e.Fields["text"]));
                    else if (sid.StartsWith('x')) live.Add((sid, Str(e.Fields["text"])));   // a stand-in sid is first met when its subtask is rewritten
                    break;
                case "subtask-removed" or "subtask-moved" when sid is not null:
                    live.RemoveAll(l => l.Sid == sid);
                    break;
            }
        }
        string[] sids = new string[subtasks.Count];
        for (int i = 0; i < sids.Length; i++)
        {
            int found = live.FindIndex(l => l.Text == subtasks[i].Text);
            if (found >= 0) { sids[i] = live[found].Sid; live.RemoveAt(found); }
            else sids[i] = StandIn(subtasks[i].Text);
        }
        return sids;
    }

    internal static string StandIn(string text) => "x" + Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(text)))[..10].ToLowerInvariant();

    /// <summary>The subtask <paramref name="number"/> of the item and its sid, null when it has no such subtask (the numbers of unnumbered ones start with #).</summary>
    private static (Subtask Subtask, string Sid, string Dir)? FindSubtask(int id, string number)
    {
        if (Queries.Get(id) is not WorkItem item) return null;
        int at = item.Subtasks.ToList().FindIndex(s => s.Number == number && !s.Number.StartsWith('#'));
        return at < 0 ? null : (item.Subtasks[at], SubtaskIds(id, item.Path, item.Subtasks)[at], item.Path);
    }

    internal static (bool Success, string Message) SetSubtaskDone(int id, string number, bool done)
    {
        (Subtask Subtask, string Sid, string Dir)? before = FindSubtask(id, number);
        (bool ok, string message) = EditTasks(id, text => TasksFile.SetDone(text, number, done));
        if (ok && before is { } b && b.Subtask.Done != done)
            Emit(b.Dir, done ? "subtask-done" : "subtask-reopened", "st:" + b.Sid, new JsonObject { ["done"] = done, ["text"] = b.Subtask.Text, ["number"] = number }, $"{number} {b.Subtask.Text}");
        return (ok, message);
    }

    internal static (bool Success, string Message) SetSubtaskText(int id, string number, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return (false, "A subtask needs some text");
        (Subtask Subtask, string Sid, string Dir)? before = FindSubtask(id, number);
        (bool ok, string message) = EditTasks(id, t => TasksFile.SetText(t, number, text.Trim()));
        if (ok && before is { } b && Queries.Get(id)?.Subtasks.FirstOrDefault(s => s.Number == number) is { } now && now.Text != b.Subtask.Text)
        {
            // one session is one event: it names the text before the first edit and the one after the last
            string target = "st:" + b.Sid;
            string first = SessionPrior(b.Dir, target, "subtask-edited", ["text", "from", "number"]) is { } prior && prior.Fields["text"]?.GetValue<string>() == b.Subtask.Text && prior.Fields["from"]?.GetValue<string>() is { } was ? was : b.Subtask.Text;
            Emit(b.Dir, "subtask-edited", target, new JsonObject { ["text"] = now.Text, ["from"] = first, ["number"] = number }, $"{number} {first} -> {now.Text}", session: true);
        }
        return (ok, message);
    }

    internal static (bool Success, string Message) MarkSubtaskReviewed(int id, string number)
    {
        (Subtask Subtask, string Sid, string Dir)? before = FindSubtask(id, number);
        (bool ok, string message) = EditTasks(id, text => TasksFile.ClearAgent(text, number));
        if (ok && before is { } b && b.Subtask.Agent is not null)   // the stamp was there and is gone
            Emit(b.Dir, "agent-stamped", "st:" + b.Sid, new JsonObject { ["by"] = null }, $"{number} {b.Subtask.Text}");
        return (ok, message);
    }

    /// <summary>The user has looked at what an agent did to this item: ReviewedAt = now. The agent's own stamp stays.</summary>
    internal static (bool Success, string Message) MarkReviewed(int id)
    {
        string? at = null;
        (bool ok, string message) = Update(id, m => m.ReviewedAt = at = ReviewStamp(m.AgentAt));
        if (ok && at is not null) Emit(id, "reviewed", new JsonObject { ["at"] = at, ["by"] = Actor() }, at);
        return (ok, message);
    }

    /// <summary>Now, or one second after the agent's own time when its clock was ahead (UTC, another zone): a review must come after what it reviews.</summary>
    internal static string ReviewStamp(string? agentAt)
    {
        DateTime at = DateTime.Now;
        if (DateTime.TryParse(agentAt, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out DateTime a) && a >= at) at = a.AddSeconds(1);
        return at.ToString("s", System.Globalization.CultureInfo.InvariantCulture);
    }

    internal static (bool Success, string Message) AddSubtask(int id, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return (false, "Type the subtask first");
        WorkItem? item = Queries.Get(id);
        HashSet<string> had = [.. item?.Subtasks.Select(s => s.Number) ?? []];
        string? last = item is { Subtasks.Count: > 0 } ? SubtaskIds(id, item.Path, item.Subtasks)[^1] : null;   // the new one goes behind the last
        (bool ok, string message) = EditTasks(id, t => TasksFile.Append(t, text.Trim()));
        if (ok && Queries.Get(id)?.Subtasks.LastOrDefault(s => !had.Contains(s.Number)) is Subtask added) EmitSubtaskAdded(id, added, last);
        return (ok, message);
    }

    /// <summary>The subtask's own first event: it is the item's (<c>wi:</c> target), its id becomes the subtask's sid, and <c>after</c> is the sid of the subtask it follows (null when it is the first).</summary>
    private static BoardEvent? EmitSubtaskAdded(int id, Subtask added, string? after) =>
        Emit(id, "subtask-added", new JsonObject { ["text"] = added.Text, ["number"] = added.Number, ["group"] = added.Group, ["done"] = added.Done, ["after"] = after }, $"{added.Number} {added.Text}");

    /// <summary>Subtasks written straight into tasks.md (an agent's brief): one subtask-added event each, every one after the one before.</summary>
    internal static void LogSubtasksAdded(int id)
    {
        string? after = null;
        foreach (Subtask s in Queries.Get(id)?.Subtasks ?? []) after = EmitSubtaskAdded(id, s, after)?.Id;
    }

    internal static (bool Success, string Message) RemoveSubtask(int id, string number)
    {
        if (FindSubtask(id, number) is not { } subtask) return (false, Queries.Get(id) is null ? NotFound : "That subtask no longer exists");
        (bool ok, string message) = EditTasks(id, text => TasksFile.Remove(text, [number]));
        if (ok) Emit(subtask.Dir, "subtask-removed", "st:" + subtask.Sid, new JsonObject { ["text"] = subtask.Subtask.Text, ["number"] = number }, $"{number} {subtask.Subtask.Text}");
        return (ok, message);
    }

    private static (bool Success, string Message) EditTasks(int id, Func<string, string> edit)
    {
        if (Queries.Get(id) is not WorkItem item) return (false, NotFound);
        string path = Path.Combine(item.Path, "tasks.md");
        return OpenSpecStoreApi.WriteText(path, edit(OpenSpecStoreApi.ReadText(path)));
    }

    /// <summary>A new item; <paramref name="datedToday"/> (#wi258 n1000: the app's and an agent's new items, NewItems) starts it and makes it due today, the creating computer's local day.</summary>
    internal static (bool Success, string Message, int Id) Create(string title, string status, IEnumerable<string>? features, IEnumerable<string>? contributors, string? folder = null, bool datedToday = false) =>
        CreateFolder(title, status, features, contributors, priority: null, proposalBody: "", tasks: "# Tasks\n\n## 1. Tasks\n\n", deltas: new Dictionary<string, string>(), folder: folder,
            more: m => { m.Moved = Today(); if (datedToday) m.Started = m.Due = Today(); });

    /// <summary>
    /// A folder name no change has ever had: not under changes/ and not under changes/archive/ either (there with its
    /// yyyy-MM-dd- prefix stripped, any date), and not one a merge removed (x-rtm.mergedFolders). Numbers duplicates: name, name-2, name-3, ...
    /// </summary>
    private static string FreeFolderName(string baseName)
    {
        HashSet<string> used = UsedFolderNames();
        string name = baseName;
        for (int n = 2; used.Contains(name); n++) name = $"{baseName}-{n}";
        return name;
    }

    internal static bool FolderExists(string name) => UsedFolderNames().Contains(name);

    private static HashSet<string> UsedFolderNames()
    {
        string changes = Path.Combine(OpenSpecStoreApi.OpenSpecRoot!, "changes"), archive = Path.Combine(changes, "archive");
        HashSet<string> used = new(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(changes)) used.UnionWith(Directory.EnumerateDirectories(changes).Select(d => Path.GetFileName(d)));
        if (Directory.Exists(archive)) used.UnionWith(Directory.EnumerateDirectories(archive).Select(d => DatePrefix().Replace(Path.GetFileName(d), "")));
        used.UnionWith(Queries.Everything().SelectMany(w => w.MergedFolders ?? []));   // a merge deletes its sources' folders, but git remembers them
        return used;
    }

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}-")]
    private static partial Regex DatePrefix();

    /// <summary>
    /// What a <c>created</c> event sets: every header field the new item has, its folder, its proposal.md as <c>description</c>, its subtasks as <c>subtasks[{sid, text, number, done, group}]</c> and its delta specs as <c>specs{capability: text}</c>.
    /// <paramref name="sids"/> names the subtasks that already have an identity (moved or merged in), in tasks.md order; the others get a new one.
    /// </summary>
    private static JsonObject CreatedFields(Rtm m, string folder, string proposal, string tasks, IReadOnlyDictionary<string, string> deltas, IReadOnlyList<string>? sids)
    {
        JsonObject f = new() { ["title"] = m.Title, ["status"] = m.Status, ["folder"] = folder };
        void Put(string key, JsonNode? value) { if (value is not null) f[key] = value; }
        Put("priority", m.Priority); Put("label", m.Label); Put("started", m.Started); Put("due", m.Due); Put("moved", m.Moved); Put("plan", m.Plan);
        if (m.Hidden == true) f["hidden"] = true;
        if (m.Contributors is not null) f["contributors"] = Strings(m.Contributors);
        if (m.Features is { Count: > 0 }) f["features"] = Strings(m.Features);
        if (m.UnlinkedFeatures is { Count: > 0 }) f["unlinked"] = Strings(m.UnlinkedFeatures);
        if (m.Commits is { Count: > 0 }) f["commits"] = Strings(m.Commits);
        if (m.Docs is { Count: > 0 }) f["docs"] = Strings(m.Docs);
        if (m.DependsOn is { Count: > 0 }) f["dependsOn"] = new JsonArray([.. m.DependsOn.Select(d => (JsonNode?)d)]);
        if (m.MergedFrom is { Count: > 0 }) f["mergedFrom"] = new JsonArray([.. m.MergedFrom.Select(d => (JsonNode?)d)]);
        if (m.MergedFolders is { Count: > 0 }) f["mergedFolders"] = Strings(m.MergedFolders);
        if (m.Lanes is { Count: > 0 }) f["lanes"] = new JsonObject(m.Lanes.Select(l => KeyValuePair.Create(l.Key, (JsonNode?)l.Value)));
        if (m.Tests is { Count: > 0 }) f["tests"] = new JsonArray([.. m.Tests.Select(t => (JsonNode?)new JsonObject { ["suite"] = t.Suite, ["test"] = t.Test, ["note"] = t.Note })]);
        f["description"] = proposal;
        IReadOnlyList<Subtask> subtasks = TasksFile.Parse(tasks);
        f["subtasks"] = new JsonArray([.. subtasks.Select((s, i) => (JsonNode?)new JsonObject
            { ["sid"] = sids is not null && i < sids.Count ? sids[i] : StatusLog.NewId(), ["text"] = s.Text, ["number"] = s.Number, ["done"] = s.Done, ["group"] = s.Group })]);
        if (deltas.Count > 0) f["specs"] = new JsonObject(deltas.Select(d => KeyValuePair.Create(d.Key, (JsonNode?)d.Value)));
        return f;
    }

    private static (bool Success, string Message, int Id) CreateFolder(
        string title, string status, IEnumerable<string>? features, IEnumerable<string>? contributors, string? priority,
        string proposalBody, string tasks, IReadOnlyDictionary<string, string> deltas, string? folder = null, bool inArchive = false, Action<Rtm>? more = null, IReadOnlyList<string>? sids = null)
    {
        if (OpenSpecStoreApi.OpenSpecRoot is not string root) return (false, "No repository is open", 0);
        if (string.IsNullOrWhiteSpace(title)) return (false, "Give the work item a title", 0);
        StampProvisionalIds();
        int id = OpenSpecStoreApi.Allocate(OpenSpecStoreApi.ItemCounter, Queries.MaxIdUnder);
        string basePath = inArchive ? Path.Combine("changes", "archive") : "changes";
        string slug = FreeFolderName(folder ?? Proposal.Slug(title));
        string name = inArchive ? $"{DateTime.Today:yyyy-MM-dd}-{slug}" : slug;
        string dir = Path.Combine(root, basePath, name);

        Rtm meta = new()
        {
            Id = id, Title = title.Trim(), Status = status == "Completed" ? "Backlog" : status, Priority = priority,
            Contributors = contributors?.Distinct().ToList(), Features = features?.Distinct().ToList(),
        };
        more?.Invoke(meta);
        string yaml = Queries.Yaml(dir);
        foreach ((string path, string text) in new[]
        {
            (yaml, $"schema: spec-driven\ncreated: {DateTime.Today:yyyy-MM-dd}\n"),
            (Path.Combine(dir, "proposal.md"), Proposal.WithBody("", proposalBody)),
            (Path.Combine(dir, "tasks.md"), tasks),
        }.Concat(deltas.Select(d => (Path.Combine(dir, "specs", d.Key.Replace('/', Path.DirectorySeparatorChar), "spec.md"), d.Value))))
        {
            (bool ok, string message) = OpenSpecStoreApi.WriteText(path, text);
            if (!ok) return (false, message, 0);
        }
        (bool written, string error) = Metadata.Write(yaml, meta);
        if (written) (written, error) = SyncSkipSpecs(dir);
        if (written) Emit(dir, "created", $"wi:{id}", CreatedFields(meta, inArchive ? $"archive/{name}" : name, Proposal.WithBody("", proposalBody), tasks, deltas, sids), meta.Title!);
        return written ? (true, "", id) : (false, error, 0);
    }

    /// <summary>One repair at a time: two callers (the host's change handler and a tool call) must not renumber the same change twice.</summary>
    private static readonly object RepairGate = new();

    /// <summary>
    /// Two changes carrying one number (created in two places, a copied folder, a merge): every one but the keeper takes the
    /// next free number. The keeper is an archived change first (its number is history), then the earliest created, then the
    /// first folder name, so every copy of the repository resolves the same way. What the renumbered change says about itself
    /// (#wiN in its proposal, tasks, notes, events and title) follows it, and its worklog records the renumbering. References other
    /// items hold to the number stay as they are: they most likely meant the keeper. With nothing duplicated nothing is read
    /// again and nothing is written. Returns what was renumbered.
    /// #wi244: a twin with the keeper's folder name (an archive's day aside) that is the same item (see <see cref="SameItem"/>) is not another change but the item
    /// archived on one computer and still open on another: it is folded into the keeper (<see cref="FoldInto"/>), not renumbered; and copies an earlier scan renumbered are folded back first.
    /// </summary>
    internal static IReadOnlyList<(int OldId, int NewId, string Folder)> ResolveDuplicateIds()
    {
        WorkItemsModule.DuplicateScans++;
        if (OpenSpecStoreApi.OpenSpecRoot is null) return [];
        lock (RepairGate)
        {
            static List<List<WorkItem>> Twins() => [.. Queries.Everything().GroupBy(w => w.Id).Where(g => g.Count() > 1).Select(g => g.Select(Queries.Whole).OrderBy(w => w.Archived ? 0 : 1).ThenBy(w => w.Created).ThenBy(w => w.Folder, StringComparer.Ordinal).ToList())];
            foreach ((WorkItem copy, WorkItem keeper) in SplitCopies()) FoldInto(copy, keeper);   // #wi244: what an earlier scan split into two numbers is one item again
            List<List<WorkItem>> groups = Twins();
            if (groups.Count == 0) return [];
            StampProvisionalIds();   // before a new number is handed out, which would shift the provisional ones
            List<(int, int, string)> renumbered = [];
            foreach (List<WorkItem> twins in groups)
            foreach (WorkItem w in twins.Skip(1))
            {
                if (SameItem(twins[0], w)) { FoldInto(w, twins[0]); continue; }   // #wi244: one item in two folders (archived here, still open there): one item, not two numbers
                string yaml = Queries.Yaml(w.Path);
                Rtm meta = Metadata.TryRead<Rtm>(yaml, out string? problem);
                if (problem is not null) continue;   // does not parse: left as it is until fixed, and the warning stays
                int newId = OpenSpecStoreApi.Allocate(OpenSpecStoreApi.ItemCounter, Queries.MaxIdUnder);
                FollowId(w.Path, w.Id, newId);
                meta.Id = newId;
                if (meta.Title is not null) meta.Title = OpenSpecStoreApi.RenameReference(meta.Title, "item", w.Id, newId);
                if (!Metadata.Write(yaml, meta).Success) continue;
                Emit(w.Path, "renumbered", $"wi:{newId}", new JsonObject { ["from"] = w.Id, ["to"] = newId }, $"#wi{w.Id} -> #wi{newId}: the id was taken by \"{twins[0].Title}\" ({twins[0].Folder}) after a merge");
                renumbered.Add((w.Id, newId, w.Folder));
            }
            return renumbered;
        }
    }

    /// <summary>Rewrites the references to the old number in what the change wrote about itself: proposal, tasks, notes and events.</summary>
    private static void FollowId(string dir, int oldId, int newId)
    {
        string notes = Path.Combine(dir, "notes");
        foreach (string file in (IEnumerable<string>)[Path.Combine(dir, "proposal.md"), Path.Combine(dir, "tasks.md"), EventLog.PathIn(dir), .. (Directory.Exists(notes) ? Directory.EnumerateFiles(notes, "n*.md") : [])])
        {
            if (!File.Exists(file)) continue;
            string text = OpenSpecStoreApi.ReadText(file), now = OpenSpecStoreApi.RenameReference(text, "item", oldId, newId);
            if (now != text) OpenSpecStoreApi.WriteText(file, now).Warned($"Renumbering #wi{oldId} to #wi{newId}: {Path.GetFileName(file)} still says #wi{oldId}");
        }
    }

    /// <summary>
    /// Provisional numbers are "highest stored + n", so storing a new number would shift them. Before allocating,
    /// write every provisional number into its change so links like #wi125 never start pointing elsewhere. The number is claimed from the shared counter (#wi254 C4):
    /// it is kept while no worktree or process took it; one the counter already handed out is replaced by the counter's next, and what the change says about itself follows it, with a renumbered event.
    /// </summary>
    private static void StampProvisionalIds()
    {
        foreach (WorkItem w in Queries.WithoutStoredId())   // only those: reading every item's file for a number it already has was most of this scan's cost
        {
            string yaml = Queries.Yaml(w.Path);
            Rtm meta = Metadata.TryRead<Rtm>(yaml, out string? problem);
            if (problem is not null || meta.Id is not null) continue;
            int id = OpenSpecStoreApi.Claim(OpenSpecStoreApi.ItemCounter, w.Id, Queries.MaxIdUnder);
            if (id != w.Id)
            {
                FollowId(w.Path, w.Id, id);
                if (meta.Title is not null) meta.Title = OpenSpecStoreApi.RenameReference(meta.Title, "item", w.Id, id);
            }
            meta.Id = id;
            if (!Metadata.Write(yaml, meta).Warned($"Stamping #wi{id} into {w.Folder}/.openspec.yaml: its number is still provisional").Success || id == w.Id) continue;
            Emit(w.Path, "renumbered", $"wi:{id}", new JsonObject { ["from"] = w.Id, ["to"] = id }, $"#wi{w.Id} -> #wi{id}: the provisional number was taken through the shared counter");
        }
    }

    internal static (bool Success, string Message, int NewId) MoveSubtasksToNew(int id, IReadOnlyCollection<string> numbers)
    {
        if (Queries.Get(id) is not WorkItem item) return (false, NotFound, 0);
        if (item.Archived) return (false, Archived, 0);
        List<Subtask> moved = item.Subtasks.Where(s => numbers.Contains(s.Number)).ToList();
        if (moved.Count == 0) return (false, "Select the subtasks to move first", 0);

        // one subtask becomes the item it describes, so its text is the title; several get a title naming where they came from
        string title = moved is [Subtask only] ? only.Text : $"Split from #wi{id}";
        string[] allSids = SubtaskIds(id, item.Path, item.Subtasks);
        List<string> movedSids = [.. moved.Select(s => allSids[item.Subtasks.ToList().IndexOf(s)])];   // a subtask keeps its identity when it moves
        (bool ok, string message, int newId) = CreateFolder(title, item.Status, item.Features.Select(f => f.Path), item.Contributors, null,
            $"## Why\n\nSplit out of #wi{id} {item.Title}.\n\n## What Changes\n\n- {string.Join("\n- ", moved.Select(s => s.Text))}\n", TasksFile.Create(moved), deltas: new Dictionary<string, string>(), sids: movedSids);
        if (!ok) return (ok, message, 0);
        (ok, message) = EditTasks(id, text => TasksFile.Remove(text, numbers));
        if (ok)
        {
            // one entry per subtask in each feed, by its number before the move, so a person reading either feed can find it again
            for (int i = 0; i < moved.Count; i++)
            {
                Emit(item.Path, "subtask-moved", "st:" + movedSids[i], new JsonObject { ["to"] = newId, ["text"] = moved[i].Text, ["number"] = moved[i].Number }, $"{moved[i].Number} -> #wi{newId}");
                Emit(newId, "made-from-subtask", new JsonObject { ["from"] = id, ["sid"] = movedSids[i], ["text"] = moved[i].Text, ["number"] = moved[i].Number }, $"{moved[i].Number} of #wi{id}");
            }
        }
        return (ok, message, newId);
    }

    /// <summary>Like MoveSubtasksToNew, but the new item becomes a dependency: the source is blocked until it is archived.</summary>
    internal static (bool Success, string Message, int NewId) MoveSubtasksToDependency(int id, IReadOnlyCollection<string> numbers)
    {
        (bool ok, string message, int newId) = MoveSubtasksToNew(id, numbers);
        if (!ok) return (ok, message, 0);
        string was = Queries.Get(id)?.Status ?? "";
        (ok, message) = Update(id, m => { m.DependsOn = [.. m.DependsOn ?? [], newId]; m.Status = "Blocked"; });
        if (ok) EmitDependencyAdded(id, newId, was, blocked: true);
        return ok ? (true, "", newId) : (false, message, 0);
    }

    /// <summary>Makes an existing item a dependency of this one; this one is blocked only while that item is unresolved.</summary>
    internal static (bool Success, string Message) AddDependency(int id, int dependencyId)
    {
        if (Queries.Get(id) is not WorkItem item) return (false, NotFound);
        if (item.Archived) return (false, Archived);
        if (dependencyId == id) return (false, "A work item can't depend on itself");
        if (Queries.Get(dependencyId) is not WorkItem dep) return (false, $"No work item #wi{dependencyId}");
        if ((item.DependsOn ?? []).Contains(dependencyId)) return (false, $"Already waiting on #wi{dep.Id}");
        if ((dep.DependsOn ?? []).Contains(id)) return (false, $"#wi{dep.Id} already waits on #wi{id}, so they can't wait on each other");
        bool blocks = !WorkItemsApi.IsResolved(dep);
        (bool ok, string message) = Update(id, m => { m.DependsOn = [.. m.DependsOn ?? [], dependencyId]; if (blocks) m.Status = "Blocked"; });
        if (ok) EmitDependencyAdded(id, dependencyId, item.Status, blocks);
        return (ok, message);
    }

    /// <summary>The dependency, then the move to Blocked it caused (when the item was not Blocked already).</summary>
    private static void EmitDependencyAdded(int id, int dependencyId, string was, bool blocked)
    {
        BoardEvent? added = EmitDependencies(id, [], [dependencyId]).FirstOrDefault();
        if (blocked && was != "Blocked") Emit(id, "status", new JsonObject { ["status"] = "Blocked" }, $"{was} -> Blocked", causedBy: added?.Id);
    }

    /// <summary>A dependency event per id taken out or put in: its value is the item's number, its line "#wiN".</summary>
    private static List<BoardEvent> EmitDependencies(int id, IEnumerable<int> before, IEnumerable<int> after) =>
        EmitSet(id, "dependency", before.Select(d => $"#wi{d}"), after.Select(d => $"#wi{d}"), "added", "removed", value: s => int.Parse(s[3..]));

    internal static (bool Success, string Message) SetDependencies(int id, IEnumerable<int> ids)
    {
        List<int> now = ids.Distinct().ToList(), before = [];
        (bool ok, string message) = Update(id, m => { before = m.DependsOn ?? []; m.DependsOn = now; });
        if (ok) EmitDependencies(id, before, now);
        return (ok, message);
    }

    internal static (bool Success, string Message, int Id) Merge(IReadOnlyList<int> ids) => Merge(ids, ids.Count > 0 ? ids[0] : 0);

    /// <summary>Merges the items into one that keeps the title and description of <paramref name="into"/>; the other descriptions become notes on it.</summary>
    internal static (bool Success, string Message, int Id) Merge(IReadOnlyList<int> ids, int into)
    {
        lock (OpenSpecStoreApi.StepsGate)   // readers that repair note ids wait: halfway through, a note is in two folders
        {
            string? begun = null;   // decision 7: the intent written before the first file moved
            (bool Success, string Message, int Id) result;
            try { result = MergeSteps(ids, into, ref begun); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)   // #wi247 1.49: a file read on the way (a source's event log, a note) that another program holds: nothing of the sources is dropped before the end
            {
                (false, e.Message).Warned("Merging");
                result = (false, $"The merge stopped: a file could not be read ({e.Message.TrimEnd('.')}). The merged items were kept as they were; if a new item was made, delete it and merge again.", 0);
            }
            ProjectLog.MoveEnded(begun, "merge", result.Success, result.Message);
            return result;
        }
    }

    /// <summary>
    /// Features that were deleted stay on archived items. Two different deleted features cannot merge (the reason is returned); the same deleted
    /// one can; and when an existing feature is among the items it takes over: <paramref name="carried"/> says which feature paths the merged item keeps.
    /// </summary>
    private static string? CategoryRule(IReadOnlyList<WorkItem> items, out Func<string, bool> carried)
    {
        HashSet<string> existing = [.. Features.FeaturesApi.GetAll().Select(f => f.Path)];
        List<(WorkItem Item, string Path)> gone = [.. items.SelectMany(i => i.Features, (i, f) => (Item: i, f.Path)).Where(x => !existing.Contains(x.Path))];
        bool existingWins = items.SelectMany(i => i.Features).Any(f => existing.Contains(f.Path));
        carried = p => !existingWins || existing.Contains(p);
        if (gone.Select(g => g.Path).Distinct().Count() < 2) return null;
        (WorkItem a, string pa) = gone[0];
        (WorkItem b, string pb) = gone.First(g => g.Path != pa);
        return $"#wi{a.Id} and #wi{b.Id} have different features that no longer exist ({pa} and {pb}): move one of them to an existing feature first";
    }

    /// <summary>The system's reason inside a store refusal ("X could not be deleted (reason)"); the whole message when it has no such part.</summary>
    private static string ReasonOf(string refusal) =>
        refusal.IndexOf(" (", StringComparison.Ordinal) is int open and >= 0 && refusal.EndsWith(')') ? refusal[(open + 2)..^1] : refusal.TrimEnd('.');

    private static (bool Success, string Message, int Id) MergeSteps(IReadOnlyList<int> ids, int into, ref string? begun)
    {
        foreach (int id0 in ids) ProjectLog.WarnUnfinishedMoves(id0);
        List<WorkItem> items = ids.Select(Queries.Get).OfType<WorkItem>().ToList();
        if (items.Count < 2) return (false, "Select at least two work items to merge", 0);
        if (items.FirstOrDefault(i => i.Id == into) is not WorkItem main) return (false, $"#wi{into} is not one of the work items to merge", 0);
        bool allArchived = items.All(i => i.Archived);
        if (CategoryRule(items, out Func<string, bool> carried) is string refusal) return (false, refusal, 0);

        // Delta specs: refuse when two active items change the same requirement; otherwise concatenate per capability.
        // An archived item keeps its specs/ folder, but they are already merged into openspec/specs: they can't conflict, and
        // putting them in an active change would apply them twice when it is archived. So they join the merged change only when
        // it is archived too; otherwise they are kept under from-wi<id>/specs/ (see CopyExtras).
        Dictionary<string, string> deltas = [];
        Dictionary<(string Cap, string Req), int> owner = [];
        foreach (WorkItem it in items.Where(i => !i.Archived || allArchived))
        foreach (string cap in Queries.DeltaCapabilities(it.Path))
        {
            string text = OpenSpecStoreApi.ReadText(Path.Combine(it.Path, "specs", cap.Replace('/', Path.DirectorySeparatorChar), "spec.md"));
            foreach (string req in it.Archived ? [] : Proposal.RequirementNames(text))
            {
                if (owner.TryGetValue((cap, req), out int other) && other != it.Id)
                    return (false, $"#wi{other} and #wi{it.Id} both change requirement \"{req}\" in {cap}", 0);
                owner[(cap, req)] = it.Id;
            }
            // ponytail: plain concatenation can repeat "## ADDED Requirements" headers; OpenSpec accepts it, tidy by hand if wanted.
            deltas[cap] = deltas.TryGetValue(cap, out string? prev) ? prev.TrimEnd() + "\n\n" + text : text;
        }

        // Decision 7 (#wi254 C3): the merge's intent goes in the project's log before any folder is made or moved; one that cannot be written stops the merge with nothing changed.
        string target = (allArchived ? "archive/" : "") + "merge-" + string.Join("-", items.Select(i => $"wi{i.Id}"));
        (bool intended, string notIntended, begun) = ProjectLog.MoveBegun("merge", items.Select(i => i.Id), items.Select(i => i.Path), target, into: main.Id);
        if (!intended)
        {
            (false, notIntended).Warned("Merging: the project's event log");
            return (false, $"The merge was not started: the project's event log could not be written ({notIntended.TrimEnd('.')}). Nothing was changed.", 0);
        }

        string status = items.FirstOrDefault(i => !i.Archived)?.Status ?? items[0].Status;
        string body = Queries.GetDescription(main.Id).Trim() + "\n";
        // Task groups stay groups. The main item's keep their headings ("Title · Group" when it had several); each other source's
        // are headed "#wiN Title · merged yyyy-MM-dd" ("#wiN Title · Group · merged yyyy-MM-dd" when it had several), so the
        // Subtasks tile can tell what was merged in, and when. A group that already says where it came from is left as it is.
        string mergedOn = DateTime.Now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        string tasks = TasksFile.CreateGrouped(items.SelectMany(it =>
            it.Subtasks.GroupBy(s => s.Group).ToList() is { Count: > 0 } groups
                ? groups.Select(g => (Heading: GroupHeading(it, g.Key, groups.Count > 1, it.Id == main.Id, mergedOn), Subtasks: (IReadOnlyList<Subtask>)g.ToList()))
                : []));
        HashSet<int> sources = [.. items.Select(i => i.Id)];
        // the subtasks keep their identity in the merged tasks.md: the sids of each source's, in the order CreateGrouped writes them
        List<string> sids = [.. items.SelectMany(it =>
        {
            string[] own = SubtaskIds(it.Id, it.Path, it.Subtasks);
            return it.Subtasks.Select((s, i) => (s.Group, Sid: own[i])).GroupBy(x => x.Group).SelectMany(g => g.Select(x => x.Sid));
        })];
        (bool ok, string message, int id) = CreateFolder(
            main.Title, status,
            items.SelectMany(i => i.Features.Where(f => !f.Locked).Select(f => f.Path).Where(carried)),
            items.SelectMany(i => i.Contributors),
            items.Any(i => i.Priority == "high") ? "high" : null,
            body, tasks, deltas, folder: "merge-" + string.Join("-", items.Select(i => $"wi{i.Id}")), inArchive: allArchived,
            more: m => KeepLinks(m, items, sources), sids: sids);
        if (!ok) return (ok, message, 0);

        // Nothing but the folders is dropped: notes and any other files move over, and items that waited on a source now wait on this one.
        // #wi247 1.49: the sources are dropped only when the merged item has everything of theirs, its event log included: a log another program holds stops the merge here, with the sources as they were.
        string Kept(string problem) => $"#wi{id} was made, but {problem} (another program holds a file), so the merged items were kept as they were: nothing was lost. Delete #wi{id} and merge again.";
        if (Queries.Get(id)?.Path is not string merged)   // the board leaves out a folder it cannot read right now (its log held): the new item is not there to write into
        {
            (false, "the new item cannot be read").Warned($"Merging into #wi{id}");
            return (false, Kept("it could not be read back"), 0);
        }
        (bool Success, string Message) logged = EventLog.Prepend(merged, EventLog.SortedLines(items.Select(i => (i.Path, i.Id == main.Id ? (int?)null : i.Id))));   // every source's events, oldest first, a source's that is not the main item's marked "from #wiN"; then the merged item's own created
        foreach (WorkItem it in items.Where(i => i.Id != main.Id))   // one per item merged into the main one
        {
            if (!logged.Success) break;
            (logged.Success, logged.Message, _) = EmitResult(merged, "merged-from", $"wi:{id}", new JsonObject { ["from"] = it.Id }, $"#wi{it.Id} {it.Title}");
        }
        foreach (WorkItem it in items)   // each source is gone for good; its log lives on in this one
        {
            if (!logged.Success) break;
            (logged.Success, logged.Message, _) = EmitResult(merged, "removed", $"wi:{it.Id}", new JsonObject { ["into"] = id }, $"merged into #wi{id}");
        }
        if (!logged.Success)
        {
            logged.Warned($"Merging into #wi{id}: {EventLog.FileName}");
            return (false, Kept($"{EventLog.FileName} could not be written into it"), 0);
        }
        List<string> unwritten = [];   // #wi247 1.48: a file another program holds is a refusal now, not an exception: the sources are kept when anything of theirs did not arrive
        foreach (WorkItem it in items) CopyExtras(it.Path, merged, it.Id, keepSpecs: it.Archived && !allArchived, unwritten, stampNotes: it.Id == main.Id ? null : mergedOn);
        // Note numbers are repository-wide and WorkItems can't reference Notes (Notes references WorkItems), so the files are written here in the notes format.
        foreach (WorkItem it in items.Where(i => i.Id != main.Id))
        {
            int noteId = NextNoteId();
            string created = DateTime.Now.ToString("s", System.Globalization.CultureInfo.InvariantCulture);
            string note = $"---\nid: {noteId}\nby: Merge\ncreated: {created}\nmergedFrom: {it.Id}\nmergedAt: {mergedOn}\n---\n# Merged from #wi{it.Id} {it.Title}\n\n{Queries.GetDescription(it.Id).Trim()}\n";
            string noteFile = $"n{noteId}.md";
            if (!OpenSpecStoreApi.WriteText(Path.Combine(merged, "notes", noteFile), note).Warned($"Merging into #wi{id}: notes/{noteFile}").Success) unwritten.Add("notes/" + noteFile);
        }
        if (unwritten.Count > 0) return (false, Kept($"{string.Join(", ", unwritten)} could not be written into it"), 0);
        foreach (WorkItem w in Queries.Everything().Where(w => !sources.Contains(w.Id) && (w.DependsOn ?? []).Any(sources.Contains)).ToList())
        {
            List<int> was = [.. w.DependsOn ?? []], now = [];
            if (Update(w.Id, m => m.DependsOn = now = [.. m.DependsOn!.Select(d => sources.Contains(d) ? id : d).Distinct()]).Success) EmitDependencies(w.Id, was, now);   // it waited on a source and now waits on the merged item
        }
        // #wi247 1.49: what is left of a source is deleted by hand. #wi247 1.50: the merged item is made, so the result says so (success) and names each leftover folder, which the page shows.
        List<string> leftovers = [];
        foreach (WorkItem it in items)
        {
            (bool deleted, string why) = OpenSpecStoreApi.DeleteFolder(it.Path).Warned($"Merging into #wi{id}: the folder of #wi{it.Id} ({it.Folder}) was not deleted");
            if (!deleted) leftovers.Add($"the old folder {it.Folder} could not be removed ({ReasonOf(why)}): delete it by hand");
        }
        return (true, leftovers.Count == 0 ? "" : $"#wi{id} was made; " + string.Join("; ", leftovers), id);
    }

    /// <summary>
    /// Decision 7, second half (#wi254 C5): every merge, archive or fold in the project's log that wrote its intent and never its end, whose source folders are still there (a crash or a kill
    /// half-way), and that began at least <paramref name="olderThan"/> ago, is completed through the same command bodies, which skip what is already done: a merge whose sources are all there drops
    /// the half-made new folder and merges again (one whose sources were partly deleted already made its item: the rest of them go), an archive archives again, a fold folds again. Its end is written,
    /// marked as completed. Answers one line per move completed or refused, for the log.
    /// </summary>
    internal static IReadOnlyList<string> CompleteMoves(TimeSpan olderThan)
    {
        if (ProjectLog.Folder() is not string folder) return [];
        List<string> said = [];
        foreach (BoardEvent open in ProjectLog.Unfinished(folder))
        {
            if (olderThan > TimeSpan.Zero && DateTime.Now - open.At.ToLocalTime() < olderThan) continue;   // maybe still running, in another process
            string op = open.Fields["op"]?.ToString() ?? "";
            int[] items = ProjectLog.Items(open);
            string[] from = ProjectLog.From(open), present = [.. from.Where(f => Directory.Exists(Path.Combine(folder, f.Replace('/', Path.DirectorySeparatorChar))))];
            if (present.Length == 0) continue;   // the move got through; only its end was not written
            (bool done, string why) result;
            ProjectLog.Completing(open.Id!);
            try
            {
                result = op switch
                {
                    "merge" => ResumeMerge(folder, open, items, from.Length, present),
                    "archive" when items.Length == 1 => SetStatus(items[0], "Completed", ignoreDependencies: true),
                    "fold" => ResumeFold(folder, present),
                    _ => (false, $"a {op} cannot be completed by the app"),
                };
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { result = (false, e.Message); }
            ProjectLog.MoveEnded(open.Id, op, result.done, result.why, completed: true);
            said.Add($"{op} of {string.Join(", ", items.Select(i => "#wi" + i))} ({open.Say}, event {open.Id}): " + (result.done ? "completed" : "not completed: " + result.why));
        }
        return said;
    }

    private static (bool Success, string Message) ResumeMerge(string folder, BoardEvent open, int[] items, int sources, string[] present)
    {
        if (present.Length < sources)   // the merged item was made in full (sources are deleted last): the rest of them go
        {
            foreach (string f in present)
                if (OpenSpecStoreApi.DeleteFolder(Path.Combine(folder, f.Replace('/', Path.DirectorySeparatorChar))) is { Success: false } kept) return kept;
            return (true, "");
        }
        string target = Path.Combine(folder, (open.Fields["to"]?.ToString() ?? "").Replace('/', Path.DirectorySeparatorChar));
        if (target.TrimEnd(Path.DirectorySeparatorChar) != folder.TrimEnd(Path.DirectorySeparatorChar) && Directory.Exists(target) && Directory.GetCreationTimeUtc(target) >= open.At.ToUniversalTime().AddSeconds(-5)
            && OpenSpecStoreApi.DeleteFolder(target) is { Success: false } stuck) return stuck;   // half made by the merge that was interrupted: its sources still hold everything
        int into = open.Fields["into"] is JsonValue v && v.TryGetValue(out int keep) ? keep : items[0];
        (bool ok, string message, _) = Merge(items, into);
        return (ok, message);
    }

    private static (bool Success, string Message) ResumeFold(string folder, string[] present)
    {
        ResolveDuplicateIds();
        return present.Any(f => Directory.Exists(Path.Combine(folder, f.Replace('/', Path.DirectorySeparatorChar)))) ? (false, "the copy's folder is still there; the next scan folds it") : (true, "");
    }

    /// <summary>
    /// A new note number, from the shared counter and the board's highest note number (the host's index; one scan of this root's note file names without it), as a new note of the Notes module
    /// takes it: merge, archive and fold notes never share a number with a note made elsewhere at the same time, and no note file is opened (#wi254 C1).
    /// </summary>
    private static int NextNoteId() => OpenSpecStoreApi.Allocate(OpenSpecStoreApi.NoteCounter, OpenSpecStoreApi.MaxNoteNameUnder);

    private static string GroupName(string group) => Regex.Replace(group, @"^\d+\.\s*", "").Trim();

    /// <summary>The heading (without its number) of one of an item's task groups in the merged tasks.md; see Merge.</summary>
    private static string GroupHeading(WorkItem it, string group, bool several, bool isMain, string mergedOn)
    {
        string name = GroupName(group);
        if (Regex.IsMatch(name, @"^#wi\d+ .+ · merged \d{4}-\d{2}-\d{2}$")) return name;   // merged in by an earlier merge: it keeps saying so
        string numbered = $"#wi{it.Id} {it.Title}";
        bool Starts(string s) => name == s || name.StartsWith(s + " · ", StringComparison.Ordinal);
        string heading;
        if (Starts(numbered)) heading = name;   // already says whose it is
        else if (Starts(it.Title)) heading = isMain ? name : $"#wi{it.Id} {name}";   // "Title · Group" from an earlier merge: the title is not put on again
        else
        {
            string title = isMain ? it.Title : numbered;
            heading = several && name.Length > 0 ? $"{title} · {name}" : title;
        }
        heading = TasksFile.CollapseSegments(heading);
        return isMain ? heading : $"{heading} · merged {mergedOn}";
    }

    /// <summary>
    /// Adds <c>mergedFrom</c> and <c>mergedAt</c> to a note's frontmatter, after the keys it has (they are never reordered or
    /// rewritten); a note that already says where it was merged in from keeps that. A note with no frontmatter gets one.
    /// </summary>
    internal static string StampMerged(string text, int from, string day)
    {
        string nl = text.Contains("\r\n") ? "\r\n" : "\n";
        string stamp = $"mergedFrom: {from}{nl}mergedAt: {day}{nl}";
        Match fm = Regex.Match(text, @"\A---[ \t]*\r?\n(?<keys>(?:.*\r?\n)*?)---[ \t]*(?:\r?\n|\z)");
        if (!fm.Success) return $"---{nl}{stamp}---{nl}{text}";
        if (Regex.IsMatch(fm.Groups["keys"].Value, @"^mergedFrom:", RegexOptions.Multiline)) return text;
        return text.Insert(fm.Groups["keys"].Index + fm.Groups["keys"].Length, stamp);
    }
    /// <summary>What the sources carried in x-rtm besides the fields CreateFolder sets: label, links, tests, lanes, dependencies, old numbers.</summary>
    private static void KeepLinks(Rtm m, IReadOnlyList<WorkItem> items, HashSet<int> sources)
    {
        m.Label = items.Select(i => i.Label).FirstOrDefault(l => !string.IsNullOrEmpty(l));   // one label: the first set
        if (items.SelectMany(i => i.Commits ?? []).Distinct().ToList() is { Count: > 0 } commits) m.Commits = commits;
        if (items.SelectMany(i => i.Docs ?? []).Distinct().ToList() is { Count: > 0 } docs) m.Docs = docs;
        List<RtmTest> tests = [.. items.SelectMany(i => i.Tests ?? []).GroupBy(t => (t.Suite, t.Test))
            .Select(g => g.FirstOrDefault(t => t.Note is not null) ?? g.First()).Select(t => new RtmTest { Suite = t.Suite, Test = t.Test, Note = t.Note })];
        if (tests.Count > 0) m.Tests = tests;
        Dictionary<string, string> lanes = [];
        foreach ((string column, string lane) in items.SelectMany(i => i.Lanes)) lanes.TryAdd(column, lane);   // first source wins per column
        if (lanes.Count > 0) m.Lanes = lanes;
        if (items.SelectMany(i => i.DependsOn ?? []).Where(d => !sources.Contains(d)).Distinct().ToList() is { Count: > 0 } deps) m.DependsOn = deps;
        m.MergedFrom = [.. items.SelectMany(i => (i.MergedFrom ?? []).Prepend(i.Id)).Distinct()];
        m.MergedFolders = [.. items.SelectMany(i => (i.MergedFolders ?? []).Prepend(i.Folder)).Distinct()];
    }

    /// <summary>Copies a source's notes into the merged change as they are, and its other files under from-wi&lt;id&gt;/.</summary>
    private static void CopyExtras(string from, string to, int id, bool keepSpecs, List<string> unwritten, string? stampNotes = null)
    {
        string[] own = [".openspec.yaml", "proposal.md", "tasks.md", EventLog.FileName];
        foreach (string file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(from, file);
            string top = rel.Split(Path.DirectorySeparatorChar)[0];
            if ((top == "specs" && !keepSpecs) || own.Contains(rel)) continue;   // specs are merged per capability (an archived source's only when the result is not archived), the rest is rebuilt
            string target = top == "notes" ? Path.Combine(to, rel) : Path.Combine(to, $"from-wi{id}", rel);
            if (File.Exists(target)) continue;
            OpenSpecStoreApi.CreateFolder(Path.GetDirectoryName(target)!);
            string shown = rel.Replace(Path.DirectorySeparatorChar, '/');
            try
            {
                if (top == "notes" && stampNotes is not null && rel.EndsWith(".md"))   // a note a merge moves in says from where and when
                {
                    if (!OpenSpecStoreApi.WriteText(target, StampMerged(OpenSpecStoreApi.ReadText(file), id, stampNotes)).Warned($"Merging #wi{id}: {shown}").Success) unwritten.Add(shown);
                }
                else File.Copy(file, target);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)   // #wi247 1.49: a file another program holds cannot be read or copied: the merge keeps its sources, as for a refused write
            {
                (false, e.Message).Warned($"Merging #wi{id}: {shown} could not be copied");
                unwritten.Add(shown);
            }
        }
    }

    /// <summary>A subgroup already in the column (case and surrounding spaces ignored) is a quiet success: nothing is added twice.</summary>
    internal static (bool Success, string Message) AddLane(string column, string lane)
    {
        lane = lane.Trim();
        if (lane.Length == 0) return (false, "Type a name first");
        return EditLanes(column, l => { if (!l.Any(x => string.Equals(x.Trim(), lane, StringComparison.OrdinalIgnoreCase))) l.Add(lane); });
    }

    /// <summary>Places the item in the column's subgroup, creating the subgroup when the column does not have it yet; an existing one keeps its spelling.</summary>
    internal static (bool Success, string Message) SetLane(int id, string column, string lane)
    {
        lane = lane.Trim();
        if (lane.Length == 0) return (false, "Type a name first");
        string name = lane;
        (bool ok, string message) = EditLanes(column, l =>
        {
            if (l.FirstOrDefault(x => string.Equals(x.Trim(), lane, StringComparison.OrdinalIgnoreCase)) is string found) name = found; else l.Add(lane);
        });
        if (!ok) return (ok, message);
        string? was = null;
        (bool placed, string why) = Update(id, m => { m.Lanes?.TryGetValue(column, out was); (m.Lanes ??= [])[column] = name; });
        if (placed && was != name && Queries.PathOf(id) is string dir) ProjectLog.ItemEvent(dir, id, "lane-set", new JsonObject { ["column"] = column, ["lane"] = name }, $"{column}: {name}");
        return (placed, why);
    }

    internal static (bool Success, string Message) EditLanes(string column, Action<List<string>> edit)
    {
        if (OpenSpecStoreApi.RepoRoot is null) return (false, "No repository is open");
        ConfigSection<Dictionary<string, List<string>>> read = OpenSpecStoreApi.ReadConfigSection<Dictionary<string, List<string>>>("lanes");
        if (read.Problem is not null) return (false, read.Problem);   // not written over
        Dictionary<string, List<string>> all = read.Value ?? [];
        List<string> lanes = all.TryGetValue(column, out List<string>? l) ? l : all[column] = [];
        List<string> before = [.. lanes];
        edit(lanes);
        if (lanes.Count == 0) all.Remove(column);
        (bool ok, string message) = OpenSpecStoreApi.WriteConfigSection("lanes", all.Count == 0 ? null : all, flowLists: true);
        if (ok)   // one project event per lane that came or went
        {
            foreach (string gone in before.Except(lanes)) ProjectLog.Append("lane-removed", $"lane:{column}/{gone}", new JsonObject { ["column"] = column, ["lane"] = gone }, $"{column}: {gone}");
            foreach (string added in lanes.Except(before)) ProjectLog.Append("lane-added", $"lane:{column}/{added}", new JsonObject { ["column"] = column, ["lane"] = added }, $"{column}: {added}");
        }
        return (ok, message);
    }

    // ── The project's colour overrides (x-rtm.colours in openspec/config.yaml) ──

    /// <summary>Gives a value of a colour field (<paramref name="field"/>: status, label, priority, feature or contributor) a palette token (a CSS variable name such as --rose), or with a null or empty <paramref name="token"/> takes the override away.</summary>
    internal static (bool Success, string Message) SetColour(string field, string value, string? token)
    {
        if (OpenSpecStoreApi.RepoRoot is null) return (false, "No repository is open");
        field = (field ?? "").Trim(); value = (value ?? "").Trim(); token = string.IsNullOrWhiteSpace(token) ? null : token.Trim();
        if (field.Length == 0 || value.Length == 0) return (false, "Say which value to colour");
        if (token is not null && !System.Text.RegularExpressions.Regex.IsMatch(token, "^--[a-z]+$")) return (false, "A colour is one of the palette's names");
        ConfigSection<Dictionary<string, Dictionary<string, string>>> read = OpenSpecStoreApi.ReadConfigSection<Dictionary<string, Dictionary<string, string>>>("colours");
        if (read.Problem is not null) return (false, read.Problem);   // not written over
        Dictionary<string, Dictionary<string, string>> all = read.Value ?? [];
        if (token is null)
        {
            if (all.TryGetValue(field, out Dictionary<string, string>? had) && had.Remove(value) && had.Count == 0) all.Remove(field);
        }
        else
        {
            if (!all.TryGetValue(field, out Dictionary<string, string>? own)) all[field] = own = [];
            own[value] = token;
        }
        return OpenSpecStoreApi.WriteConfigSection("colours", all.Count == 0 ? null : all, flowLists: true);
    }

    // ── The project's sprints (x-rtm.sprints in openspec/config.yaml, #wi274) ──

    /// <summary>Sets the project's sprints: <paramref name="length"/> (1w, 2w, 3w or month) from <paramref name="start"/>; with a null, empty or "none" length takes them away.</summary>
    internal static (bool Success, string Message) SetSprints(string? length, DateOnly? start)
    {
        if (OpenSpecStoreApi.RepoRoot is null) return (false, "No repository is open");
        length = (length ?? "").Trim();
        JsonObject said = new() { ["length"] = length is "" ? "none" : length };
        (bool ok, string message) written;
        if (length is "" or "none")
            written = OpenSpecStoreApi.WriteConfigSection<Dictionary<string, string>>("sprints", null, flowLists: true);
        else
        {
            if (!SprintSetting.Lengths.Contains(length)) return (false, "A sprint is 1w, 2w, 3w or month long");
            if (start is null && length != "month") return (false, "Say the day the first sprint starts");   // a month begins on the 1st: its start is not used
            if (OpenSpecStoreApi.ReadConfigSection<Dictionary<string, string>>("sprints").Problem is { } problem) return (false, problem);   // not written over
            Dictionary<string, string> value = new() { ["length"] = length };
            if (start is not null) value["start"] = start.Value.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            if (start is not null && length != "month") said["start"] = value["start"];
            written = OpenSpecStoreApi.WriteConfigSection("sprints", value, flowLists: true);
        }
        // #wi274: the change is an event of the project's log, so the board sync carries it (last write wins) and another computer's replay writes it into its config.yaml
        if (written.ok) ProjectLog.Append("sprints-set", "proj", said, length is "" or "none" ? "none" : length + (said["start"] is { } day ? " from " + day : ""), session: true);
        return written;
    }

    /// <summary>Sets or clears the item's milestone flag (#wi274): a work item that marks a day, drawn as a diamond on the calendar.</summary>
    internal static (bool Success, string Message) SetMilestone(int id, bool milestone) =>
        UpdateLogged(id, "milestone", Queries.Get(id)?.Milestone == true ? "milestone" : null, milestone ? "milestone" : null, m => m.Milestone = milestone ? true : null, new JsonObject { ["milestone"] = milestone ? "true" : null });

    // ── The project's statuses (x-rtm.statuses in openspec/config.yaml) ──

    private const int MaxStatusLength = 40;

    /// <summary>Reads the project's list, lets <paramref name="edit"/> change it (returning a reason to refuse, or null) and saves it; the built-in list is saved as no line at all.</summary>
    private static (bool Success, string Message) EditStatuses(Func<List<string>, string?> edit)
    {
        if (OpenSpecStoreApi.RepoRoot is null) return (false, "No repository is open");
        ConfigSection<List<string>> read = OpenSpecStoreApi.ReadConfigSection<List<string>>("statuses");
        if (read.Problem is not null) return (false, read.Problem);   // not written over
        List<string> list = [.. Queries.Normalise(read.Value)];
        if (edit(list) is string refusal) return (false, refusal);
        IReadOnlyList<string> saved = Queries.Normalise(list);
        return OpenSpecStoreApi.WriteConfigSection("statuses", saved.SequenceEqual(WorkItemsApi.Statuses) ? null : saved.ToList(), flowLists: true);
    }

    internal static (bool Success, string Message) AddStatus(string name, bool beforeCompleted = false)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0) return (false, "Type a name first");
        if (name.Length > MaxStatusLength) return (false, $"A status name is at most {MaxStatusLength} characters");
        if (name.Any(char.IsControl)) return (false, "A status name is one line of plain text");
        (bool ok, string message) = EditStatuses(l =>
        {
            if (l.Contains(name)) return $"This project has a status \"{name}\" already";
            if (beforeCompleted && l.Count > 0 && l[^1] == "Completed") l.Insert(l.Count - 1, name);   // Completed means archived: it stays last
            else l.Add(name);
            return null;
        });
        if (ok) LogStatus("added", name, after: Predecessor(name));
        return (ok, message);
    }

    internal static int CountWithStatus(string status) => Queries.GetAll(includeHidden: true).Count(w => w.Status == status);

    /// <summary>
    /// Takes a status out of the project's list: not a fixed one. Open work items (hidden ones included) that have it move to the project's first status
    /// (the uncategorised one); archived items are not touched: they keep the name in their file and show as Completed.
    /// </summary>
    internal static (bool Success, string Message) RemoveStatus(string name)
    {
        if (WorkItemsApi.FixedStatuses.Contains(name)) return (false, $"{name} stays: Backlog, In Progress and Completed are in every project");
        string? first = Queries.GetStatuses().FirstOrDefault(s => s != name && s != "Completed");
        return first is null ? RemoveFromList(name) : RemoveStatusMoving(name, first);
    }

    private static (bool Success, string Message) RemoveFromList(string name)
    {
        (bool ok, string message) = EditStatuses(l => l.Remove(name) ? null : $"This project has no status \"{name}\"");
        if (ok) LogStatus("removed", name);
        return (ok, message);
    }

    /// <summary>Moves every work item that has <paramref name="name"/> to <paramref name="to"/>, then removes the status. Stops at the first item that cannot move (nothing is removed then).</summary>
    internal static (bool Success, string Message) RemoveStatusMoving(string name, string to)
    {
        if (WorkItemsApi.FixedStatuses.Contains(name)) return (false, $"{name} stays: Backlog, In Progress and Completed are in every project");
        IReadOnlyList<string> statuses = Queries.GetStatuses();
        if (!statuses.Contains(name)) return (false, $"This project has no status \"{name}\"");
        if (to == name || !statuses.Contains(to)) return (false, "Pick another of this project's statuses to move the work items to");
        if (to == "Completed") return (false, "Completed means archived: move them to another status");
        foreach (WorkItem item in Queries.GetAll(includeHidden: true).Where(w => w.Status == name).ToList())
            if (SetStatus(item.Id, to, ignoreDependencies: true) is { Success: false } failed) return (false, $"#wi{item.Id} did not move: {failed.Message}");
        return RemoveFromList(name);
    }

    /// <summary>
    /// Renames a status of the project: not a fixed one, and not to a name the project has. The status list keeps the place, every open work item (hidden ones included) that has it takes
    /// the new name (their "in status since" day stays: a rename is not a move), and the lanes of its column follow. Archived items keep the name in their file and show as Completed.
    /// </summary>
    internal static (bool Success, string Message) RenameStatus(string from, string to)
    {
        from = (from ?? "").Trim();
        to = (to ?? "").Trim();
        if (WorkItemsApi.FixedStatuses.Any(f => string.Equals(f, from, StringComparison.OrdinalIgnoreCase))) return (false, $"{from} stays: Backlog, In Progress and Completed are in every project");
        if (to.Length == 0) return (false, "Type a name first");
        if (to.Length > MaxStatusLength) return (false, $"A status name is at most {MaxStatusLength} characters");
        if (to.Any(char.IsControl)) return (false, "A status name is one line of plain text");
        if (!Queries.GetStatuses().Contains(from)) return (false, $"This project has no status \"{from}\"");
        if (Queries.GetStatuses().Contains(to)) return (false, $"This project has a status \"{to}\" already");

        // the items first: once the list lacks "from", an item that has it reads as Backlog
        List<int> renamed = [];
        foreach (WorkItem item in Queries.GetAll(includeHidden: true).Where(w => w.Status == from && !w.Archived).ToList())
        {
            (bool done, string why) = Update(item.Id, m =>
            {
                m.Status = to;
                if (m.Lanes?.Remove(from, out string? lane) == true) m.Lanes[to] = lane;
            });
            if (!done) return Undo($"#wi{item.Id} did not take the new name: {why}");
            renamed.Add(item.Id);
        }
        (bool ok, string message) = EditStatuses(l => { l[l.IndexOf(from)] = to; return null; });
        if (!ok) return Undo(message);
        if (OpenSpecStoreApi.ReadConfigSection<Dictionary<string, List<string>>>("lanes") is { Problem: null, Value: { } lanes } && lanes.Remove(from, out List<string>? mine))
        {
            lanes[to] = mine;
            if (OpenSpecStoreApi.WriteConfigSection("lanes", lanes, flowLists: true) is { Success: false } laneFailed) return laneFailed;
        }
        // its own colour (#wi285) follows the name
        if (OpenSpecStoreApi.ReadConfigSection<Dictionary<string, Dictionary<string, string>>>("colours") is { Problem: null, Value: { } colours }
            && colours.TryGetValue("status", out Dictionary<string, string>? statusColours) && statusColours.Remove(from, out string? colour))
        {
            statusColours[to] = colour;
            if (OpenSpecStoreApi.WriteConfigSection("colours", colours, flowLists: true) is { Success: false } colourFailed) return colourFailed;
        }
        LogStatus("renamed", from, to);
        return (true, "");

        (bool, string) Undo(string reason)
        {
            foreach (int id in renamed) Update(id, m => m.Status = from);
            return (false, reason);
        }
    }

    /// <summary>Moves a status up (<paramref name="by"/> -1) or down (+1) in the project's order; any status, the fixed ones too.</summary>
    internal static (bool Success, string Message) MoveStatus(string name, int by)
    {
        (bool ok, string message) = EditStatuses(l =>
        {
            int at = l.IndexOf(name), to = Math.Clamp(at + by, 0, l.Count - 1);
            if (at < 0) return $"This project has no status \"{name}\"";
            l.RemoveAt(at);
            l.Insert(to, name);
            return null;
        });
        if (ok) LogStatus("moved", name, after: Predecessor(name));
        return (ok, message);
    }

    // ── the statuses' own log: every edit above is an event in the project's events.log (see StatusLog), and the list is what replaying the events leaves ──

    private static readonly AsyncLocal<bool> Replaying = new();

    private static void LogStatus(string op, string name, string? to = null, string? after = null)
    {
        if (!Replaying.Value) StatusLog.Append(Actor(), op, name, to, after);
    }

    /// <summary>The status just before <paramref name="name"/> in the project's list (null when it is the first or not there).</summary>
    private static string? Predecessor(string name)
    {
        IReadOnlyList<string> list = Queries.GetStatuses();
        return list.ToList().IndexOf(name) is > 0 and int at ? list[at - 1] : null;
    }

    /// <summary>Puts <paramref name="name"/> right after <paramref name="after"/> (first when none, or when that status is not in the list).</summary>
    private static (bool Success, string Message) PlaceAfter(string name, string? after) =>
        EditStatuses(l =>
        {
            if (!l.Remove(name)) return $"This project has no status \"{name}\"";
            int at = after is null ? -1 : l.IndexOf(after);
            l.Insert(Math.Min(at + 1, l.Count), name);
            return null;
        });

    internal static IReadOnlyList<StatusEvent> StatusEvents() => StatusLog.Read();

    internal static void LogStatusMerge(string id, string name, IReadOnlyList<string> columns, IReadOnlyList<string> statuses) => StatusLog.Append(Actor(), "merged", name, statuses: statuses, columns: columns, id: id);

    internal static void LogStatusUnmerge(string id, string name) => StatusLog.Append(Actor(), "unmerged", name, id: id);

    /// <summary>
    /// Replays the status events other computers wrote (an id that does not start with this computer's own) and that <paramref name="applied"/> does not name, oldest first, on the project's list: an added status is put
    /// after the one it followed (a status that is there already stays), a rename moves the work items too, a removed status's work items go to the first status, a move puts the status after the one it followed.
    /// Merge events change no list (<see cref="WorkItemsApi.StatusMergesOf"/> reads them). Returns the ids dealt with, which the caller remembers, and whether the list changed. An event that could not be carried out is left for the next time.
    /// </summary>
    internal static (IReadOnlyList<string> Done, bool Changed) ReplayStatusEvents(IReadOnlySet<string> applied)
    {
        string mine = StatusLog.Origin();
        List<string> done = [];
        IReadOnlyList<string> before = Queries.GetStatuses();
        Replaying.Value = true;
        try
        {
            foreach (StatusEvent e in StatusLog.Read().Where(e => e.Origin != mine && !applied.Contains(e.Id)).DistinctBy(e => e.Id))
            {
                IReadOnlyList<string> list = Queries.GetStatuses();
                (bool ok, string _) = e.Op switch
                {
                    "added" when list.Contains(e.Name) => (true, ""),
                    "added" => AddedAfter(e),
                    "renamed" when e.To is null || !list.Contains(e.Name) => (true, ""),
                    "renamed" => list.Contains(e.To) ? RemoveStatusMoving(e.Name, e.To) : RenameStatus(e.Name, e.To),
                    "removed" when !list.Contains(e.Name) || WorkItemsApi.FixedStatuses.Contains(e.Name) => (true, ""),
                    "removed" => RemoveStatus(e.Name),
                    "moved" when !list.Contains(e.Name) => (true, ""),
                    "moved" when e.After is not null && !list.Contains(e.After) => (true, ""),   // the status it followed is gone here: it stays where it is
                    "moved" => PlaceAfter(e.Name, e.After),
                    _ => (true, ""),   // merged, unmerged and kinds a newer version writes: nothing to do to the list
                };
                if (ok) done.Add(e.Id);
            }
        }
        finally { Replaying.Value = false; }
        return (done, !Queries.GetStatuses().SequenceEqual(before));
    }

    private static (bool Success, string Message) AddedAfter(StatusEvent e)
    {
        (bool ok, string message) = AddStatus(e.Name, beforeCompleted: true);
        return ok && e.After is not null && Queries.GetStatuses().Contains(e.After) ? PlaceAfter(e.Name, e.After) : (ok, message);   // the status it followed may be gone here: it stays before Completed
    }

    /// <summary>
    /// A project that has a list of its own and no status event of this computer yet writes what the list differs from the built-in one by as events (a status the built-in list lacks is added, one it has is removed), once,
    /// so what was done before the log existed is carried too. Returns whether it wrote any.
    /// </summary>
    internal static bool SeedStatusEvents()
    {
        string origin = StatusLog.Origin();
        if (StatusLog.Read().Any(e => e.Origin == origin)) return false;
        if (OpenSpecStoreApi.ReadConfigSection<List<string>>("statuses") is not { Problem: null, Unavailable: false, Value: { Count: > 0 } } own) return false;
        IReadOnlyList<string> list = Queries.Normalise(own.Value);
        bool wrote = false;
        foreach (string name in WorkItemsApi.Statuses.Where(s => !list.Contains(s))) { StatusLog.Append(Actor(), "removed", name); wrote = true; }
        for (int i = 0; i < list.Count; i++)
            if (!WorkItemsApi.Statuses.Contains(list[i])) { StatusLog.Append(Actor(), "added", list[i], after: i > 0 ? list[i - 1] : null); wrote = true; }
        return wrote;
    }

    internal static (bool Success, string Message) StampAgent(int id, string agent)
    {
        string at = DateTime.Now.ToString("s", System.Globalization.CultureInfo.InvariantCulture);
        (bool ok, string message) = Update(id, m => { m.AgentBy = agent; m.AgentAt = at; });
        if (ok) Emit(id, "agent-stamped", new JsonObject { ["by"] = agent, ["at"] = at }, agent, session: true);   // every agent call stamps: one session is one stamp
        return (ok, message);
    }

    /// <summary>Hides an item (the board's delete: the folder stays) or shows it again; an event records it with the <paramref name="reason"/> when there is one. Nothing is written when the item is already so.</summary>
    internal static (bool Success, string Message) SetHidden(int id, bool hidden, string? reason = null)
    {
        bool was = Queries.Get(id)?.Hidden == true;
        (bool ok, string message) = Update(id, m => m.Hidden = hidden ? true : null);
        if (ok && was != hidden)
        {
            JsonObject fields = new() { ["hidden"] = hidden };
            if (hidden && !string.IsNullOrWhiteSpace(reason)) fields["reason"] = reason.Trim();
            Emit(id, hidden ? "hidden" : "shown", fields, HiddenSay(hidden, reason));
        }
        return (ok, message);
    }

    /// <summary>The worklog's line of a hidden or shown event: "hidden" (with ": reason" when there is one) or "shown".</summary>
    internal static string HiddenSay(bool hidden, string? reason = null) =>
        !hidden ? "shown" : string.IsNullOrWhiteSpace(reason) ? "hidden" : "hidden: " + reason.Trim();

    internal static (bool Success, string Message) SetDeltaSpec(int id, string capability, string? markdown)
    {
        capability = (capability ?? "").Replace('\\', '/').Trim('/');
        if (capability.Length == 0 || Path.IsPathRooted(capability) || capability.Split('/').Contains("..")) return (false, "A capability is a path under openspec/specs, like billing or functional/banking");
        if (Queries.Get(id) is not WorkItem item) return (false, NotFound);
        string dir = Path.Combine(item.Path, "specs", capability.Replace('/', Path.DirectorySeparatorChar));
        string file = Path.Combine(dir, "spec.md"), was = markdown is null ? "" : OpenSpecStoreApi.ReadText(file);
        string[] gone = markdown is null && Directory.Exists(dir) ? [.. Directory.EnumerateFiles(dir, "spec.md", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(Path.Combine(item.Path, "specs"), f).Replace(Path.DirectorySeparatorChar, '/')).Order(StringComparer.Ordinal)] : [];
        (bool ok, string message) = markdown is null
            ? (Directory.Exists(dir) ? OpenSpecStoreApi.DeleteFolder(dir) : (true, ""))
            : OpenSpecStoreApi.WriteText(file, markdown.Replace("\r\n", "\n"));
        if (ok && markdown is not null && was.Replace("\r\n", "\n") != markdown.Replace("\r\n", "\n"))
            Emit(id, "spec-edited", new JsonObject { ["cap"] = capability, ["text"] = markdown.Replace("\r\n", "\n") }, $"specs/{capability}/spec.md", session: true);
        if (ok)   // one per spec taken out, as DeleteDelta writes them, so a sync knows the file is gone on purpose
            foreach (string g in gone) Emit(id, "spec-removed", new JsonObject { ["cap"] = Path.GetDirectoryName(g)!.Replace('\\', '/') }, "specs/" + g);
        return ok ? SyncSkipSpecs(item.Path) : (ok, message);
    }

    /// <summary>How Validate runs the CLI (tests swap it).</summary>
    internal static Func<string, (bool Success, string Message)> Validator = OpenSpecCli.Validate;

    internal static (bool Success, string Message) Validate(int id) =>
        Queries.Get(id) is WorkItem item ? Validator(item.Folder) : (false, NotFound);
}
