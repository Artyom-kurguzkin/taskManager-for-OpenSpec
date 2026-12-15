using System.Globalization;
using System.Text.Json.Nodes;
using OpenSpecStore;
using WorkItems.Infrastructure;
using WorkItems.PublicDTOs;

namespace WorkItems.Projection;

/// <summary>
/// The migration's seed (plan section 8): once per computer and project, after a sync pass that left this computer and the storage alike, what the files hold and no event says yet is written as
/// <c>imported</c> events: one per item (the header fields, sets, lanes, description and specs no event set), one per subtask and one per note that no event made, and one for the project's
/// features, lanes and folders. Each takes the clock of its log's newest line, so any real event made later wins. Seeding again finds every field known and writes nothing.
/// </summary>
internal static class Seed
{
    internal static int Run(ReplayHooks hooks)
    {
        if (OpenSpecStoreApi.OpenSpecRoot is null) return 0;
        OpenSpecStoreApi.Refresh();
        int written = Project(hooks);
        foreach (WorkItem item in Queries.GetAll(includeHidden: true).Where(i => !i.Archived).ToList())
        {
            try { written += Item(item, hooks); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // seeded the next time
        }
        return written;
    }

    /// <summary>The origin of every seed event: the seed is the files' state, not one computer's act.</summary>
    internal const string Origin = "seed";

    /// <summary>The clock of a seed: the time of the log's newest line, else the file's last write (an item edited offline before the first sync seeds later than the same item untouched elsewhere).</summary>
    private static Hlc ClockOf(string dir, string file) =>
        Hlc.FromLine(EventLog.Newest(dir) ?? (File.Exists(file) ? File.GetLastWriteTime(file) : DateTime.Now), Origin);

    /// <summary>
    /// A seed line depends only on what it seeds: its id is a hash of the target, the fields and the clock. Two computers that seed the same files write the same line, so the sync has nothing
    /// to carry between them; two that seed different files keep both lines, and the fold picks one the same way on both.
    /// </summary>
    private static bool Write(string dir, string target, JsonObject fields, string say, Hlc clock)
    {
        string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(target + "\n" + Rules.Canon(fields) + "\n" + clock))).ToLowerInvariant()[..10];
        return EventLog.AppendAt(dir, ProjectLog.Actor(), "imported", target, fields, say, clock, Origin + "-" + hash).Success;
    }

    private static int Item(WorkItem item, ReplayHooks hooks)
    {
        if (Replay.ReadMeta(item.Path) is not Rtm m) return 0;   // a file that does not parse is seeded once it is fixed
        string dir = item.Path;
        ItemState state = Fold.Item(EventLog.ReadEvents(dir).Events, item.Id.ToString(CultureInfo.InvariantCulture));
        Dictionary<string, JsonNode?> known = Replay.FromState(state);
        Replay.FileView file = Replay.FromFiles(item, m, hooks);
        Hlc clock = ClockOf(dir, Queries.Yaml(dir));
        int written = 0;

        JsonObject f = [];
        foreach (string k in Replay.Scalars.Append("hidden").Concat(Replay.Lists).Concat(Replay.Sets).Append("description").Where(k => !known.ContainsKey(k)))
            f[k] = file.View[k]?.DeepClone();
        if (!known.ContainsKey("status") && m.Moved is not null) f["moved"] = m.Moved;
        JsonObject lanes = [];
        foreach ((string column, string lane) in m.Lanes ?? []) if (!known.ContainsKey("lane:" + column)) lanes[column] = lane;
        if (lanes.Count > 0) f["lanes"] = lanes;
        JsonObject specs = [];
        foreach (string key in file.View.Keys.Where(k => k.StartsWith("spec:", StringComparison.Ordinal) && !known.ContainsKey(k))) specs[key[5..]] = file.View[key]?.DeepClone();
        if (specs.Count > 0) f["specs"] = specs;
        if (f.Count > 0 && Write(dir, $"wi:{item.Id}", f, m.Title ?? "", clock)) written++;

        // the subtasks no event made: matched with the log's by text, in order; the others get the stand-in id the item commands give them, each after the one before it
        List<SubtaskState> logged = [.. state.Subtasks];
        HashSet<string> sids = [.. state.SubtaskById.Keys];
        string? previous = null;
        foreach (Subtask s in file.Subtasks)
        {
            int at = logged.FindIndex(l => l.Text == s.Text);
            if (at >= 0) { previous = logged[at].Sid; logged.RemoveAt(at); continue; }
            string sid = Commands.StandIn(s.Text);
            for (int n = 2; !sids.Add(sid); n++) sid = Commands.StandIn(s.Text + "#" + n);   // the same text twice: each its own
            if (Write(dir, "st:" + sid, new JsonObject { ["sid"] = sid, ["text"] = s.Text, ["done"] = s.Done, ["group"] = s.Group, ["after"] = previous }, $"{s.Number} {s.Text}", clock)) written++;
            previous = sid;
        }

        foreach ((string nid, JsonObject note) in file.Notes)
            if (!state.NoteById.ContainsKey(nid) && Write(dir, "n:" + nid, (JsonObject)note.DeepClone(), $"n{nid}", clock)) written++;
        return written;
    }

    private static int Project(ReplayHooks hooks)
    {
        if (ProjectLog.Folder() is not string folder) return 0;
        ProjectState p = Fold.Project(EventLog.ReadEvents(folder).Events);
        Dictionary<string, JsonNode?> known = Replay.ProjectFromState(p, hooks), file = Replay.ProjectFromFiles(hooks);
        JsonObject f = [];
        if (!known.ContainsKey("features")) f["features"] = file["features"]?.DeepClone();
        if (!known.ContainsKey("lanes")) f["lanes"] = file["lanes"]?.DeepClone();
        if (!known.ContainsKey("sprints") && file["sprints"] is { } sprints) f["sprints"] = sprints.DeepClone();
        if (hooks.ReadFolder is not null)
            foreach (string k in Replay.Folders) if (p is { } && (k == "plansDir" ? p.PlansDir : p.AttachmentsDir) is null && file[k] is not null) f[k] = file[k]!.DeepClone();
        return f.Count > 0 && Write(folder, "proj", f, "project settings", Hlc.FromLine(EventLog.Newest(folder) ?? DateTime.UnixEpoch, Origin)) ? 1 : 0;   // config.yaml is written by connecting itself: its time says nothing, so a project log with no line yet seeds at the epoch
    }
}
