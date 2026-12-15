using System.Text.RegularExpressions;
using OpenSpecStore;
using WorkItems.BusinessRules;
using WorkItems.Infrastructure;
using WorkItems.PublicDTOs;

namespace WorkItems;

internal static partial class Queries
{
    /// <summary>The open work items (#wi254 2.16: the archived ones are <see cref="Everything"/>'s heads, or <see cref="Archived"/> whole).</summary>
    internal static IReadOnlyList<WorkItem> GetAll(bool includeHidden) => All().Where(w => includeHidden || !w.Hidden).ToList();

    /// <summary>The open work items: from the host's cache of the board when it installed one (see WorkItemsApi.UseBoard), else read afresh.</summary>
    private static IReadOnlyList<WorkItem> All() => Board().Items;

    /// <summary>The open items and the heads of the archived ones (number, folder, path, title, dates, dependencies, merged folders): what a rule over every item's name or number needs.</summary>
    internal static IReadOnlyList<WorkItem> Everything(bool includeHidden = true)
    {
        BoardRead board = Board();
        return [.. board.Items.Concat(board.Archived).Where(w => includeHidden || !w.Hidden)];
    }

    /// <summary>The archived items whole (subtasks, tests, features: no description or worklog), read through the host (its index database) when it installed a reader, else from their folders.</summary>
    internal static IReadOnlyList<WorkItem> Archived() => [.. Board().Archived.Select(Whole)];

    /// <summary>An item as a whole: an archived head is read (the host's index, else its folder); an open item is already whole.</summary>
    internal static WorkItem Whole(WorkItem w)
    {
        if (!w.Archived) return w;
        if (WorkItemsModule.Whole?.Invoke(w) is { } whole) return whole;
        return ReadFolder(w.Path, archived: true) is FolderRead f ? Present(f, w.Id, GetStatuses(), WorkItemsModule.Git?.Invoke()) : w;
    }

    /// <summary>The head the board keeps of an archived item: what names and numbers it, and its dates and links; none of its lists of content.</summary>
    public static WorkItem Head(WorkItem w) => w with
    {
        Contributors = [], Features = [], Subtasks = [], Lanes = EmptyLanes, Assigned = null, Commits = null, Tests = null, UnlinkedFeatures = null, Docs = null, Plan = null,
    };

    private static readonly IReadOnlyDictionary<string, string> EmptyLanes = new Dictionary<string, string>();

    private static BoardRead Board() => WorkItemsModule.Board?.Invoke() ?? ReadBoard();

    /// <summary>The whole board read from disk now, nothing kept: every change folder parsed, numbered, given its commit authors and a status the project has; the archived ones whole, apart.</summary>
    internal static BoardRead ReadBoard()
    {
        List<FolderRead> folders = [.. ListFolders().Select(f => ReadFolder(f.Dir, f.Archived)).OfType<FolderRead>()];
        IReadOnlyList<int> ids = Number(folders);
        IReadOnlyList<string> statuses = GetStatuses();   // the project's list: an item with a status outside it (a pull brought it) shows in Backlog
        var git = WorkItemsModule.Git?.Invoke();
        List<WorkItem> items = [.. folders.Select((f, i) => Present(f, ids[i], statuses, git))];
        return new BoardRead([.. items.Where(w => !w.Archived)], [.. folders.Where(f => !f.Archived)]) { Archived = [.. items.Where(w => w.Archived)], ArchivedFolders = [.. folders.Where(f => f.Archived)] };
    }

    /// <summary>
    /// A folder that is being moved, deleted or written while it is read (a merge or an archive moving it, another process
    /// writing a file in it, an edit in Explorer) is left out of this read instead of failing the whole board: the file watcher
    /// reloads the board once the change on disk is done. ponytail: one folder at a time; no retry, the watcher's reload is the retry.
    /// </summary>
    private static T? Tolerant<T>(Func<T> read) where T : class
    {
        try { return read(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The change folders in board order: open changes by folder name, then archived ones.</summary>
    internal static IReadOnlyList<(string Dir, bool Archived)> ListFolders()
    {
        if (OpenSpecStoreApi.OpenSpecRoot is not string root) return [];
        string changes = Path.Combine(root, "changes");
        if (!Directory.Exists(changes)) return [];
        string archive = Path.Combine(changes, "archive");

        return
        [
            .. Directory.GetDirectories(changes).Where(d => !Path.GetFileName(d).Equals("archive", StringComparison.OrdinalIgnoreCase)).Order().Select(d => (d, false)),
            .. (Directory.Exists(archive) ? Directory.GetDirectories(archive) : []).Order().Select(d => (d, true)),
        ];
    }

    /// <summary>
    /// The folder parsed from disk now; null when it is being moved or written (see <see cref="Tolerant{T}"/>). A folder whose events.log another program holds is never left out (#wi247 1.50):
    /// it shows as the board last had it, with a warning (<see cref="LogHeldWarning"/>); when the board never had it, from its other files alone. One read, no retry: the next pass reads the log again.
    /// </summary>
    internal static FolderRead? ReadFolder(string dir, bool archived)
    {
        try { return Parse(dir, archived); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (!Directory.Exists(dir) || LogUnreadable(dir) is not string why) return null;   // being moved or deleted, or another file is held: left out of this read, as before
            string warning = LogHeldWarning + " (" + why.TrimEnd('.') + "); it shows as it was last known";
            if (WorkItemsModule.LastSeen?.Invoke()?.Folders.FirstOrDefault(f => string.Equals(f.Dir, dir, StringComparison.OrdinalIgnoreCase) && f.Archived == archived) is { } known) return Marked(known, warning);
            return Tolerant(() => Marked(Parse(dir, archived, logHeld: true), warning));
        }
    }

    /// <summary>What the warning of an item whose events.log could not be read starts with.</summary>
    internal const string LogHeldWarning = "events.log is held by another program";

    /// <summary>Why the folder's events.log cannot be read now; null when it can (or there is none).</summary>
    private static string? LogUnreadable(string dir)
    {
        try { EventLog.Newest(dir); return null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return e.Message; }
    }

    private static FolderRead Marked(FolderRead folder, string warning) =>
        folder.Item.Warning?.StartsWith(LogHeldWarning, StringComparison.Ordinal) == true
            ? folder
            : new FolderRead { Dir = folder.Dir, Archived = folder.Archived, StoredId = folder.StoredId, Meta = folder.Meta, Item = folder.Item with { Warning = folder.Item.Warning is null ? warning : warning + "; " + folder.Item.Warning } };

    /// <summary>The number each folder shows, in the order given: its stored x-rtm.id, else the next free one after the highest stored (provisional until its first edit).</summary>
    internal static IReadOnlyList<int> Number(IReadOnlyList<FolderRead> folders)
    {
        int next = folders.Select(f => f.StoredId ?? 0).DefaultIfEmpty(0).Max();
        return [.. folders.Select(f => f.StoredId ?? ++next)];
    }

    /// <summary>What the folder shows as: its number, the commit authors standing in as contributors until the list is edited in the app (x-rtm.contributors, possibly []), and Backlog for a status the project does not have.</summary>
    internal static WorkItem Present(FolderRead folder, int id, IReadOnlyList<string> statuses, (string Token, Func<string, IReadOnlyList<string>> AuthorsOf)? git)
    {
        WorkItem item = folder.Item.Id == id ? folder.Item : folder.Item with { Id = id };
        if (git is { } g && item.Assigned is null) item = item with { Contributors = [.. g.AuthorsOf(item.Folder)] };
        else if (item.Assigned is not null && WorkItemsModule.IsPerson is { } isPerson && item.Contributors.Any(c => IsAgentName(c, item, isPerson))) item = item with { Contributors = [.. item.Contributors.Where(c => !IsAgentName(c, item, isPerson))] };   // #wi217: an agent saved earlier is not shown; the owner's next edit of the list writes without it
        return statuses.Contains(item.Status) ? item : item with { Status = "Backlog" };
    }

    /// <summary>#wi217: an agent's name among the saved contributors: not a person (<paramref name="isPerson"/>) and either <c>agent [..]</c>, the item's own agent stamp or a Claude (the default signer). A teammate who never committed stays.</summary>
    private static bool IsAgentName(string name, WorkItem item, Func<string, bool> isPerson) => AgentShaped(name, item) && !isPerson(name);

    private static bool AgentShaped(string name, WorkItem item) =>
        name.StartsWith("agent [", StringComparison.OrdinalIgnoreCase) || name.Equals(item.AgentBy, StringComparison.OrdinalIgnoreCase) || name == "Claude" || name.StartsWith("Claude ", StringComparison.OrdinalIgnoreCase);

    /// <summary>#wi217: the first item (by number, hidden and archived ones too) whose saved contributors hold <paramref name="name"/> (without case), not counting an agent saved there by an older version; null when none does.</summary>
    internal static int? SavedContributorOn(string name)
    {
        string n = name.Trim();
        if (n.Length == 0) return null;
        return GetAll(includeHidden: true).OrderBy(i => i.Id)
            .FirstOrDefault(i => i.Assigned is { } saved && saved.Any(c => c.Trim().Equals(n, StringComparison.OrdinalIgnoreCase)) && !AgentShaped(n, i))?.Id;
    }

    /// <summary>The item with its folder revision attached (an item the host kept between runs has none: it was not built from the folder in this run).</summary>
    internal static WorkItem Restore(WorkItem saved)
    {
        string dir = saved.Path, root = OpenSpecStoreApi.RepoRoot ?? dir;
        return saved with { RevisionOf = new RevisionSource(() => Revision(dir, root)) };
    }

    private static FolderRead Parse(string dir, bool archived, bool logHeld = false)
    {
        List<FileInfo> files = [.. new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories)];   // names, sizes and times of the folder in one pass: no file is opened for it
        WorkItemsModule.FolderParses++;
        string? problem = null;
        Rtm meta;
        string yaml = OpenSpecStoreApi.ReadText(Yaml(dir));   // the header: read once, for the block and the created line
        // A .openspec.yaml that does not parse (a hand edit, an agent) must not take the board down: the item shows from what is readable, with the reason as its warning.
        try { meta = Metadata.ReadFrom<Rtm>(Yaml(dir), yaml, out problem); }   // a value written without quotes that YAML cannot read is mended: the item shows it, with a note
        catch (MetadataException e)
        {
            problem = e.Message + "; fix it and the item's fields will show";
            meta = new Rtm { Id = StoredIdIn(yaml) };   // its number, when the line can still be found, so links to #wiN hold
        }
        WorkItem built = Build(dir, archived, meta, meta.Id ?? 0, files, yaml, problem, logHeld);
        return new FolderRead { Dir = dir, Archived = archived, StoredId = meta.Id, Meta = meta, Item = built };
    }

    /// <summary>Changes that carry no x-rtm.id of their own, so their number is provisional until their first edit; ResolveDuplicateIds writes it down.</summary>
    internal static IReadOnlyList<WorkItem> WithoutStoredId()
    {
        BoardRead board = Board();
        return [.. board.Folders.Select((f, i) => (f, i)).Where(x => x.f.StoredId is null).Select(x => board.Items[x.i]),
                .. board.ArchivedFolders.Select((f, i) => (f, i)).Where(x => x.f.StoredId is null).Select(x => board.Archived[x.i])];
    }

    /// <summary>Changes whenever a change folder appears, goes, is renamed or archived, or a number moves: what the duplicate-number scan needs to know. Names and numbers only, from the cached items.</summary>
    internal static string FolderStamp() =>
        string.Join(';', Everything().Select(w => (w.Archived ? "archive/" : "") + w.Folder + "=" + w.Id).Order(StringComparer.Ordinal));

    /// <summary>The item of that number: an open one as the board holds it, an archived one read whole (#wi254 2.16).</summary>
    internal static WorkItem? Get(int id)
    {
        BoardRead board = Board();
        return board.Items.FirstOrDefault(w => w.Id == id) ?? (board.Archived.FirstOrDefault(w => w.Id == id) is { } head ? Whole(head) : null);
    }

    /// <summary>
    /// An item's folder, for a step that only needs where to write (the event log right after a command wrote in it): the folder the
    /// board last saw, when it is still there, so the command's own write does not make it read the board again. Else the item is looked up afresh.
    /// </summary>
    internal static string? PathOf(int id)
    {
        if (WorkItemsModule.LastSeen?.Invoke() is { } seen && seen.Items.FirstOrDefault(w => w.Id == id) is { } known && Directory.Exists(known.Path)) return known.Path;
        return Get(id)?.Path;
    }

    internal static int NextId() => Everything().Select(w => w.Id).DefaultIfEmpty(0).Max() + 1;

    /// <summary>The highest stored x-rtm id of any change (archived included) under one root; 0 when none. Reads every .openspec.yaml: only the allocator's fallback for a root the host keeps no index of (#wi254 C1).</summary>
    internal static int MaxIdUnder(string repoRoot)
    {
        string changes = Path.Combine(repoRoot, "openspec", "changes");
        if (!Directory.Exists(changes)) return 0;
        int max = 0;
        foreach (string file in Directory.EnumerateFiles(changes, ".openspec.yaml", SearchOption.AllDirectories))
        {
            // ponytail: a regex over the x-rtm block instead of a YAML parse; the first indented "id:" after "x-rtm:" is the item's number.
            if (StoredIdIn(File.ReadAllText(file)) is int id) max = Math.Max(max, id);
        }
        return max;
    }

    private static int? StoredIdIn(string yaml) =>
        StoredId().Match(yaml.Replace("\r\n", "\n").Replace('\r', '\n')) is { Success: true } m && int.TryParse(m.Groups[1].Value, out int id) ? id : null;

    [GeneratedRegex(@"^x-rtm:[^\n]*\n(?:[ \t]+[^\n]*\n|[ \t]*\n)*?[ \t]+id:[ \t]*(\d+)", RegexOptions.Multiline)]
    private static partial Regex StoredId();

    /// <summary>Work items whose x-rtm.dependsOn names this one, i.e. what this item is blocking.</summary>
    internal static IReadOnlyList<WorkItem> GetBlocking(int id) => GetAll(includeHidden: true).Where(w => (w.DependsOn ?? []).Contains(id)).ToList();

    internal static IReadOnlyList<string> GetWarnings() => GetWarnings(All());

    /// <summary>The warnings of the given items (every one, hidden too) and of config.yaml.</summary>
    internal static IReadOnlyList<string> GetWarnings(IReadOnlyList<WorkItem> all) => GetWarnings(all, GetConfigProblems());

    internal static IReadOnlyList<string> GetWarnings(IReadOnlyList<WorkItem> all, IEnumerable<string> configProblems) =>
        all.GroupBy(w => w.Id).Where(g => g.Count() > 1)
            .Select(g => $"#wi{g.Key} is used by {string.Join(" and ", g.Select(w => w.Folder))}")
            .Concat(all.Where(w => !w.Hidden && w.Warning is not null).Select(w => $"#wi{w.Id}: {w.Warning}"))
            .Concat(configProblems)
            .ToList();

    internal static string GetDescription(int id) =>
        Get(id) is WorkItem w ? Proposal.Body(OpenSpecStoreApi.ReadText(Path.Combine(w.Path, "proposal.md"))) : "";

    internal static IReadOnlyDictionary<string, IReadOnlyList<string>> GetLanes()
    {
        // lanes that do not parse: the board shows none until the file is fixed (the warning says so, see GetConfigProblems)
        return (OpenSpecStoreApi.ReadConfigSection<Dictionary<string, List<string>>>("lanes").Value ?? []).ToDictionary(k => k.Key, k => (IReadOnlyList<string>)k.Value);
    }

    /// <summary>The colour overrides of the project: <c>x-rtm.colours</c> in config.yaml, field (status, label, priority, feature, contributor) to value to palette token; none when it has none or does not parse.</summary>
    internal static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> GetColours() =>
        (OpenSpecStoreApi.ReadConfigSection<Dictionary<string, Dictionary<string, string>>>("colours").Value ?? [])
            .Where(f => f.Value is not null).ToDictionary(f => f.Key, f => (IReadOnlyDictionary<string, string>)f.Value);

    /// <summary>The project's sprints (<c>x-rtm.sprints</c> in config.yaml, #wi274); null when it has none, or they do not parse or name an unknown length.</summary>
    internal static SprintSetting? GetSprints()
    {
        if (OpenSpecStoreApi.ReadConfigSection<Dictionary<string, string>>("sprints").Value is not { } v || !v.TryGetValue("length", out string? length) || !SprintSetting.Lengths.Contains(length)) return null;
        bool dated = v.TryGetValue("start", out string? text) && DateOnly.TryParseExact(text, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _);
        return dated ? new SprintSetting(length, DateOnly.ParseExact(text!, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)) : length == "month" ? new SprintSetting(length, default) : null;
    }

    /// <summary>What is wrong with the project's lanes and statuses in config.yaml (each reads as its default until the file is fixed); none when both are fine.</summary>
    internal static IEnumerable<string> GetConfigProblems()
    {
        if (OpenSpecStoreApi.ReadConfigSection<Dictionary<string, List<string>>>("lanes") is { Unavailable: false, Problem: { } lanes }) yield return lanes;
        if (OpenSpecStoreApi.ReadConfigSection<List<string>>("statuses") is { Unavailable: false, Problem: { } statuses }) yield return statuses;
        if (OpenSpecStoreApi.ReadConfigSection<Dictionary<string, Dictionary<string, string>>>("colours") is { Unavailable: false, Problem: { } colours }) yield return colours;
        if (OpenSpecStoreApi.ReadConfigSection<Dictionary<string, string>>("sprints") is { Unavailable: false, Problem: { } sprints }) yield return sprints;
    }

    /// <summary>
    /// The project's statuses in board order: <c>x-rtm.statuses</c> in openspec/config.yaml, else the built-in list. Backlog, In Progress and Completed are always in it
    /// (put back where a hand edit left them out); names are trimmed and a name listed twice counts once.
    /// </summary>
    internal static IReadOnlyList<string> GetStatuses()
    {
        return Normalise(OpenSpecStoreApi.ReadConfigSection<List<string>>("statuses").Value);   // a list that does not parse reads as none: the built-in one until the file is fixed
    }

    internal static IReadOnlyList<string> Normalise(IEnumerable<string?>? saved)
    {
        List<string> list = [.. (saved ?? []).Select(s => (s ?? "").Trim()).Where(s => s.Length > 0).Distinct()];
        if (list.Count == 0) return WorkItemsApi.Statuses;
        if (!list.Contains("Backlog")) list.Insert(0, "Backlog");
        if (!list.Contains("In Progress")) list.Insert(Math.Min(1, list.Count), "In Progress");
        if (!list.Contains("Completed")) list.Add("Completed");
        return list;
    }

    internal static string Yaml(string dir) => Path.Combine(dir, ".openspec.yaml");

    /// <summary>Capability paths this change has delta specs for (specs/&lt;path&gt;/spec.md inside the change).</summary>
    internal static IEnumerable<string> DeltaCapabilities(string dir)
    {
        string specs = Path.Combine(dir, "specs");
        return Directory.Exists(specs)
            ? Directory.EnumerateFiles(specs, "spec.md", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(specs, Path.GetDirectoryName(f)!).Replace('\\', '/')).Order()
            : [];
    }

    /// <summary>The same from the folder's file list already taken (no second walk of the folder).</summary>
    private static IEnumerable<string> DeltaCapabilities(string dir, IReadOnlyList<FileInfo> files)
    {
        string specs = Path.Combine(dir, "specs");
        return files.Where(f => f.Name == "spec.md" && f.FullName.StartsWith(specs + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            .Select(f => Path.GetRelativePath(specs, f.DirectoryName!).Replace('\\', '/')).Order();
    }

    /// <summary>
    /// What the board needs of a folder: the header (<c>.openspec.yaml</c>, already read as <paramref name="yaml"/>), <c>tasks.md</c> for the subtask counts, the names of the spec folders (from the file list), and the
    /// worklog's newest time for "updated". The proposal is read only when the header has no title; notes, events and specs are bodies, read when a page asks (see ItemsCache and NotesCache).
    /// </summary>
    private static WorkItem Build(string dir, bool archived, Rtm meta, int id, IReadOnlyList<FileInfo> files, string yaml, string? problem, bool logHeld = false)
    {
        string folder = Path.GetFileName(dir);
        string root = OpenSpecStoreApi.RepoRoot ?? dir;   // the revision is worked out later, perhaps in another repository's scope
        string? warning = problem;
        string status = archived ? "Completed" : meta.Status ?? "Backlog";
        if (!archived && status == "Completed") (status, warning) = ("Blocked", "Marked Completed but not archived");

        List<string> derived = DeltaCapabilities(dir, files).ToList();
        List<string> unlinked = [.. (meta.UnlinkedFeatures ?? []).Intersect(derived)];
        // one feature per item: the one picked by hand wins over the change's specs, else its first spec (older files may list several)
        List<FeatureLink> features = [.. (meta.Features ?? []).Except(derived).Select(p => new FeatureLink(p, false)), .. derived.Except(unlinked).Select(p => new FeatureLink(p, true))];
        features = features.Take(1).ToList();

        DateTime created = CreatedLine().Match(yaml) is { Success: true } c && DateTime.TryParse(c.Groups["d"].Value, out DateTime d) ? d : Directory.GetCreationTime(dir);
        DateTime modified = WorklogChange(dir, files, archived, logHeld) ?? files.Select(f => f.LastWriteTime).DefaultIfEmpty(created).Max();   // the worklog's last change; a checkout or sync rewrites every file, so file times only stand in when there is no worklog

        return new WorkItem(
            id, folder, dir,
            meta.Title ?? Proposal.Title(OpenSpecStoreApi.ReadText(Path.Combine(dir, "proposal.md"))) ?? Proposal.FolderTitle(folder),
            status, meta.Priority ?? "low",
            meta.Contributors ?? [],
            features,
            TasksFile.Parse(OpenSpecStoreApi.ReadText(Path.Combine(dir, "tasks.md"))),
            meta.Lanes ?? [],
            archived, created, modified, warning, meta.Hidden == true, meta.Contributors,
            meta.Label, meta.Commits ?? [], (meta.Tests ?? []).Select(t => new TestLink(t.Suite, t.Test, t.Note)).ToList(), meta.DependsOn ?? [], meta.MergedFrom ?? [], unlinked,
            meta.AgentBy, Time(meta.AgentAt), Time(meta.ReviewedAt), Day(meta.Started), Day(meta.Due), Day(meta.Moved), meta.Plan, meta.Docs ?? [], meta.MergedFolders ?? [], meta.Milestone == true) { RevisionOf = new RevisionSource(() => Revision(dir, root)) };
    }

    /// <summary>The revisions worked out, by folder, with the look of the folder they were worked out for (see <see cref="Revision"/>).</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Stamp, string Revision)> Revisions = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// First 12 hex chars of SHA-256 over path + content of every file in the change folder, sorted by repo-relative path; "" when the folder cannot be read.
    /// It hashes contents, not the folder's look (sizes and times): an agent compares it across processes and copies of the repository, which times do not survive.
    /// It reads every file of the folder, so it is worked out when asked (see <see cref="WorkItem.Revision"/>), never when the board is built; the answer is kept while the folder looks the same
    /// (names, sizes and times of its files, none of them written in the last two seconds, when two edits can share a timestamp).
    /// </summary>
    private static string Revision(string dir, string root)
    {
        try
        {
            List<FileInfo> files = [.. new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories)];
            string stamp = string.Join('\n', files.Select(f => $"{f.FullName}|{f.Length}|{f.LastWriteTimeUtc.Ticks}"));
            bool settled = files.All(f => f.LastWriteTimeUtc < DateTime.UtcNow.AddSeconds(-2));
            if (settled && Revisions.TryGetValue(dir, out var known) && known.Stamp == stamp) return known.Revision;
            using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
            foreach (string file in files.Select(f => (Path: Path.GetRelativePath(root, f.FullName).Replace('\\', '/'), Full: f.FullName)).OrderBy(f => f.Path, StringComparer.Ordinal).Select(f => f.Full))
                sha.AppendData(System.Text.Encoding.UTF8.GetBytes(Path.GetRelativePath(root, file).Replace('\\', '/') + "\n" + (OpenSpecStoreApi.ReadUnrecorded(file) ?? "")));
            string revision = Convert.ToHexStringLower(sha.GetHashAndReset())[..12];
            if (settled) Revisions[dir] = (stamp, revision);
            return revision;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }

    /// <summary>How much later a note's <c>created</c> may be than its file's modified time and still be found (a hand-written timestamp is a guess; the app's own are the time of the write).</summary>
    private static readonly TimeSpan CreatedAfterWritten = TimeSpan.FromMinutes(10);

    /// <summary>
    /// When the worklog last changed: the newest line of events.log or note's <c>created</c> time; null when the change has neither. events.log is read for its times only. A note is never created
    /// after its file was last written (give or take <see cref="CreatedAfterWritten"/>), so the notes are taken newest file first and a note's head is read only while its file is newer than the newest time
    /// found so far: in a repository somebody has been using that is a note or two, not every note. After a checkout wrote every file now, none can be skipped and each head is read, as before.
    /// An archived change with a log is taken from the log alone (archiving rewrites the folder, so its file times say nothing). A note the host's index knows (<see cref="WorkItemsModule.NoteTimes"/>)
    /// is not opened: its created time is the index's (#wi254 2.18: after a copy or a checkout every head was read, ~50 ms a folder at 50 times the owner's board).
    /// </summary>
    private static DateTime? WorklogChange(string dir, IReadOnlyList<FileInfo> files, bool archived, bool logHeld)
    {
        DateTime? last = logHeld ? null : EventLog.Newest(dir);   // logHeld: the log cannot be read now (see ReadFolder)
        if (archived && last is not null) return last;   // an archived change's files were all written when it was moved: its log says when it last changed, and its notes are not opened for the board
        IReadOnlyDictionary<string, string?>? known = null;
        bool asked = false;
        foreach (FileInfo f in files.Where(f => f.Extension == ".md" && f.Directory?.Name == "notes").OrderByDescending(f => f.LastWriteTime))
        {
            if (last is DateTime best && f.LastWriteTime < best - CreatedAfterWritten) break;   // this and every older file: no note in them can be newer
            if (!asked) (known, asked) = (WorkItemsModule.NoteTimes?.Invoke(dir), true);   // asked once, and only when a note is to be looked at
            string? created;
            if (known is not null && known.TryGetValue(f.Name, out string? held)) created = held;   // the index's row: the file is not opened
            else
                try { created = NoteCreated().Match(OpenSpecStoreApi.ReadHead(f.FullName, 10) ?? "") is { Success: true } m ? m.Groups["d"].Value : null; }
                catch (IOException) { continue; }
            if (DateTime.TryParse(created, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out DateTime at) && at > (last ?? DateTime.MinValue)) last = at;
        }
        return last;
    }

    [GeneratedRegex(@"^created:\s*(?<d>\S+)", RegexOptions.Multiline)]
    private static partial Regex NoteCreated();

    private static DateOnly? Day(string? text) => DateOnly.TryParseExact(text, "yyyy-MM-dd", out DateOnly d) ? d : null;

    private static DateTime? Time(string? text) => DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out DateTime d) ? d : null;

    [GeneratedRegex(@"^created:\s*(?<d>\S+)", RegexOptions.Multiline)]
    private static partial Regex CreatedLine();
}
