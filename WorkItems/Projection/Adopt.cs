using System.Globalization;
using System.Text.Json.Nodes;
using WorkItems.Infrastructure;
using WorkItems.PublicDTOs;

namespace WorkItems.Projection;

/// <summary>
/// A file changed with no event (an editor, a git pull of a commit made outside the app) becomes events of this computer (plan section 9, owner's decision 3): per changed field, the kind the app's own
/// command writes for it, with this computer's clock and <c>src: "file"</c> in the fields. The hand edit is the owner's latest act, so it wins. A file that does not parse never gets here.
/// Invariant: only a difference the user or git made in the file is adopted, never one that exists because a log event is not written yet or because another computer's copy arrived;
/// the callers enforce it (<see cref="Replay.Decide"/>, <see cref="Replay.NotFromAnotherComputer"/>, and the sync's projected rule), so every key handed in here is such an edit.
/// </summary>
internal static class Adopt
{
    /// <summary>Writes the events for <paramref name="keys"/> of an item and answers the keys it adopted (their file value is now the log's).</summary>
    internal static IReadOnlyList<string> Item(WorkItem item, ItemState state, Dictionary<string, JsonNode?> proj, Replay.FileView file, List<string> keys, Outcome o)
    {
        List<string> adopted = [];
        string dir = item.Path, target = $"wi:{item.Id}";
        bool features = false, stamped = false;
        bool Emit(string kind, string to, JsonObject fields, string say) => Adopt.Emit(dir, kind, to, fields, say, o, $"{to} {kind}");

        foreach (string key in keys)
        {
            JsonNode? p = proj.GetValueOrDefault(key), f = file.View.GetValueOrDefault(key);
            string? text = Text(f), before = Text(p);
            bool ok = true;
            switch (key)
            {
                case "title" or "status" or "priority" or "label" or "milestone":
                    ok = Emit(key, target, new JsonObject { [key] = text }, $"{Shown(before)} -> {Shown(text)}");
                    break;
                case "started" or "due":
                    ok = Emit("dates", target, new JsonObject { [key] = text }, $"{key}: {Shown(before)} -> {Shown(text)}");
                    break;
                case "plan":
                    ok = text is null ? Emit("plan-unlinked", target, new JsonObject { ["path"] = before }, before ?? "") : Emit("plan-linked", target, new JsonObject { ["path"] = text }, text);
                    break;
                case "agentBy" or "agentAt":   // one stamp: who and when
                    if (!stamped) ok = Emit("agent-stamped", target, new JsonObject { ["by"] = Text(file.View["agentBy"]), ["at"] = Text(file.View["agentAt"]) }, Shown(Text(file.View["agentBy"])));
                    stamped = true;
                    break;
                case "reviewedAt":
                    ok = Emit("reviewed", target, new JsonObject { ["at"] = text, ["by"] = ProjectLog.Actor() }, Shown(text));
                    break;
                case "hidden":
                    bool hidden = f is JsonValue h && h.TryGetValue(out bool b) && b;
                    ok = Emit(hidden ? "hidden" : "shown", target, new JsonObject { ["hidden"] = hidden }, Commands.HiddenSay(hidden));
                    break;
                case "features" or "unlinked":
                    if (!features) ok = Emit("feature", target, new JsonObject { ["features"] = file.View["features"]?.DeepClone(), ["unlinked"] = file.View["unlinked"]?.DeepClone() }, string.Join(", ", Rules.Strings(file.View["features"])));
                    features = true;
                    break;
                case "contributors" or "dependsOn" or "commits" or "docs" or "tests":
                    (string noun, string add, string remove) = key switch
                    {
                        "contributors" => ("contributor", "added", "removed"),
                        "dependsOn" => ("dependency", "added", "removed"),
                        "commits" => ("commit", "linked", "unlinked"),
                        "docs" => ("doc", "linked", "unlinked"),
                        _ => ("test", "linked", "unlinked"),
                    };
                    Dictionary<string, JsonNode> had = Elements(p), now = Elements(f);
                    foreach ((string canon, JsonNode value) in had.Where(e => !now.ContainsKey(e.Key))) ok &= Emit($"{noun}-{remove}", target, SetFields(key, value), Say(value));
                    foreach ((string canon, JsonNode value) in now.Where(e => !had.ContainsKey(e.Key))) ok &= Emit($"{noun}-{add}", target, SetFields(key, value), Say(value));
                    break;
                case "description":
                    ok = Emit("description-edited", target, new JsonObject { ["text"] = text ?? "" }, "proposal.md");
                    break;
                case "subtasks":
                    ok = Subtasks(dir, item.Id, state, file.Subtasks, o);
                    break;
                default:
                    if (key.StartsWith("lane:", StringComparison.Ordinal))
                        ok = Emit("lane-set", target, new JsonObject { ["column"] = key[5..], ["lane"] = text }, $"{key[5..]}: {Shown(text)}");
                    else if (key.StartsWith("spec:", StringComparison.Ordinal))
                        ok = text is null ? Emit("spec-removed", target, new JsonObject { ["cap"] = key[5..] }, $"specs/{key[5..]}/spec.md") : Emit("spec-edited", target, new JsonObject { ["cap"] = key[5..], ["text"] = text }, $"specs/{key[5..]}/spec.md");
                    else if (key.StartsWith("note:", StringComparison.Ordinal))
                        ok = Note(dir, key[5..], proj.ContainsKey(key) ? p as JsonObject : null, f as JsonObject, file.Notes.GetValueOrDefault(key[5..]), o);
                    break;
            }
            if (ok) adopted.Add(key);
        }
        return adopted;
    }

    private static bool Emit(string dir, string kind, string target, JsonObject fields, string say, Outcome o, string what)
    {
        fields["src"] = "file";
        (bool ok, string _, BoardEvent? _) = EventLog.AppendEvent(dir, ProjectLog.Actor(), kind, target, fields, say);
        if (ok) o.Adopted.Add(what);
        return ok;
    }

    private static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue(out string? s) ? s : null;
    private static string Shown(string? s) => string.IsNullOrWhiteSpace(s) ? "none" : s;
    private static string Say(JsonNode value) => Text(value) ?? value.ToJsonString();

    private static Dictionary<string, JsonNode> Elements(JsonNode? list) =>
        (list as JsonArray ?? []).OfType<JsonNode>().GroupBy(Rules.Canon).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

    /// <summary>The fields a set event of that list carries, as the item commands write them (a test also names its suite and test).</summary>
    private static JsonObject SetFields(string key, JsonNode value)
    {
        JsonObject f = new() { ["value"] = value.DeepClone() };
        if (key == "tests" && Text(value) is string name && name.IndexOf(" / ", StringComparison.Ordinal) is int at and >= 0)
        {
            f["suite"] = name[..at];
            f["test"] = name[(at + 3)..];
        }
        return f;
    }

    /// <summary>
    /// tasks.md edited by hand: the subtasks are matched with the log's by their text, in order. One the file no longer has is removed, one only the file has is added (after the one before it),
    /// and a box ticked or cleared is done or reopened. A change of order alone writes nothing.
    /// </summary>
    private static bool Subtasks(string dir, int id, ItemState state, IReadOnlyList<Subtask> file, Outcome o)
    {
        IReadOnlyList<SubtaskState> known = state.Subtasks;
        bool[] used = new bool[known.Count];
        bool ok = true;
        string? previous = null;
        foreach (Subtask s in file)
        {
            int at = Enumerable.Range(0, known.Count).FirstOrDefault(i => !used[i] && known[i].Text == s.Text, -1);
            if (at >= 0)
            {
                used[at] = true;
                if (known[at].Done != s.Done) ok &= Emit(dir, s.Done ? "subtask-done" : "subtask-reopened", "st:" + known[at].Sid, new JsonObject { ["done"] = s.Done, ["text"] = s.Text }, $"{s.Number} {s.Text}", o, "st:" + known[at].Sid);
                previous = known[at].Sid;
                continue;
            }
            JsonObject fields = new() { ["text"] = s.Text, ["number"] = s.Number, ["group"] = s.Group, ["done"] = s.Done, ["after"] = previous, ["src"] = "file" };
            (bool added, string _, BoardEvent? e) = EventLog.AppendEvent(dir, ProjectLog.Actor(), "subtask-added", $"wi:{id}", fields, $"{s.Number} {s.Text}");
            if (added) o.Adopted.Add($"wi:{id} subtask-added");
            ok &= added;
            previous = e?.Id ?? previous;
        }
        for (int i = 0; i < known.Count; i++)
            if (!used[i]) ok &= Emit(dir, "subtask-removed", "st:" + known[i].Sid, new JsonObject { ["text"] = known[i].Text }, known[i].Text, o, "st:" + known[i].Sid);
        return ok;
    }

    /// <summary>A note file that came without an event (note-added), went without one (note-deleted), or was edited (note-edited with the fields that differ; attachments as attachment-added/-removed).</summary>
    private static bool Note(string dir, string nid, JsonObject? logView, JsonObject? fileView, JsonObject? fileNote, Outcome o)
    {
        string target = "n:" + nid;
        if (fileView is null) return Emit(dir, "note-deleted", target, [], $"n{nid}", o, target);
        if (logView is null)
        {
            JsonObject all = (JsonObject)(fileNote ?? fileView).DeepClone();
            all["nid"] = int.Parse(nid, CultureInfo.InvariantCulture);
            return Emit(dir, "note-added", target, all, $"n{nid}: {Rules.Str(all, "title")}", o, target);
        }
        bool ok = true;
        JsonObject changed = [];
        foreach ((string name, JsonNode? value) in fileView)
            if (name != "attachments" && Rules.Canon(value) != Rules.Canon(logView[name])) changed[name] = value?.DeepClone();
        if (changed.Count > 0) ok &= Emit(dir, "note-edited", target, changed, $"n{nid}: edited", o, target);
        HashSet<string> had = [.. Rules.Strings(logView["attachments"])], now = [.. Rules.Strings(fileView["attachments"])];
        foreach (string gone in had.Except(now)) ok &= Emit(dir, "attachment-removed", target, new JsonObject { ["path"] = gone }, $"n{nid}: {gone}", o, target);
        foreach (string added in now.Except(had)) ok &= Emit(dir, "attachment-added", target, new JsonObject { ["path"] = added }, $"n{nid}: {added}", o, target);
        return ok;
    }

    // ---------------------------------------------------------------- the project

    internal static IReadOnlyList<string> Project(Dictionary<string, JsonNode?> proj, Dictionary<string, JsonNode?> file, List<string> keys, Outcome o)
    {
        List<string> adopted = [];
        foreach (string key in keys)
        {
            bool ok = true;
            JsonNode? p = proj.GetValueOrDefault(key), f = file.GetValueOrDefault(key);
            switch (key)
            {
                case "features":
                    HashSet<string> had = [.. Rules.Strings(p)], now = [.. Rules.Strings(f)];
                    foreach (string gone in had.Except(now)) ok &= Project("feature-removed", "feat:" + gone, new JsonObject { ["path"] = gone }, gone, o);
                    foreach (string added in now.Except(had)) ok &= Project("feature-added", "feat:" + added, new JsonObject { ["path"] = added }, added, o);
                    break;
                case "lanes":
                    HashSet<(string, string)> was = Lanes(p), are = Lanes(f);
                    foreach ((string column, string lane) in was.Except(are)) ok &= Project("lane-removed", $"lane:{column}/{lane}", new JsonObject { ["column"] = column, ["lane"] = lane }, $"{column}: {lane}", o);
                    foreach ((string column, string lane) in are.Except(was)) ok &= Project("lane-added", $"lane:{column}/{lane}", new JsonObject { ["column"] = column, ["lane"] = lane }, $"{column}: {lane}", o);
                    break;
                case "sprints":   // the file's sprints, as the same event the settings page writes; none is length "none"
                    JsonObject sprintsFile = f is JsonObject sf ? (JsonObject)sf.DeepClone() : new JsonObject { ["length"] = "none" };
                    ok = Project("sprints-set", "proj", sprintsFile, Text(sprintsFile["length"]) ?? "none", o);
                    break;
                default:   // plansDir, attachmentsDir
                    ok = Project(key == "plansDir" ? "plans-dir-set" : "attachments-dir-set", "proj", new JsonObject { ["from"] = Text(p), ["to"] = Text(f) }, $"{Text(p)} -> {Text(f)}", o);
                    break;
            }
            if (ok) adopted.Add(key);
        }
        return adopted;
    }

    private static bool Project(string kind, string target, JsonObject fields, string say, Outcome o)
    {
        fields["src"] = "file";
        bool ok = ProjectLog.Append(kind, target, fields, say) is not null;
        if (ok) o.Adopted.Add($"{target} {kind}");
        return ok;
    }

    private static HashSet<(string, string)> Lanes(JsonNode? view) =>
        [.. (view as JsonObject ?? []).SelectMany(c => Rules.Strings(c.Value).Select(l => (c.Key, l)))];
}
