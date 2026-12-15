using System.Text;
using BoardSync;
using BoardSync.PublicDTOs;
using Notes;
using Notes.PublicDTOs;
using OpenSpecStore;
using TaskManager.AppState;
using TaskManager.BackgroundJobs;
using TaskManager.Tests.Fakes;
using WorkItems;
using WorkItems.PublicDTOs;

namespace TaskManager.Tests;

/// <summary>
/// #wi244 (owner, 3 Dec): after a board sync the board showed "sticky header" twice. Two computers (two throwaway repositories, two state folders) share one storage (a temp folder);
/// between passes each runs the scan the app runs when change folders appear (<see cref="NotesApi.RepairDuplicates"/>). One item must stay one item, with everything both computers wrote on it.
/// The items are written the way the owner's board has them (an item archived on one computer while the other still had it open from git).
/// </summary>
public sealed class SyncingWithoutDuplicateItemsTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("rtm-dupes-");
    private DateTime _now = new(2026, 11, 24, 6, 0, 0, DateTimeKind.Utc);

    public void Dispose() { try { _temp.Delete(true); } catch (IOException) { } }

    // ---- two computers and one storage ------------------------------------------------------------------------------------------------------

    private sealed record Computer(string Id, string Repo, string State, IBoardStorage Storage)
    {
        public string Changes => Path.Combine(Repo, "openspec", "changes");
    }

    private Computer NewComputer(string id)
    {
        string repo = Path.Combine(_temp.FullName, id, "repo");
        Directory.CreateDirectory(Path.Combine(repo, "openspec", "changes"));
        return new(id, repo, Path.Combine(_temp.FullName, id, "state"), BoardSyncApi.FolderStorage(Path.Combine(_temp.FullName, "storage")));
    }

    private async Task<SyncReport> Sync(Computer c)
    {
        _now = _now.AddMinutes(1);
        SyncReport report = await BoardSyncApi.Sync(new SyncOptions(c.Changes, c.State, c.Storage, c.Id, () => _now));
        Assert.True(report.Outcome is SyncOutcome.Synced or SyncOutcome.NothingToDo, $"{c.Id}: {report.Outcome} {report.Message}");
        return report;
    }

    /// <summary>The scan the app runs when change folders appeared, moved or went (Workspace.Resolve): numbers used twice are settled.</summary>
    private static DuplicateRepairs Scan(Computer c)
    {
        using IDisposable repo = OpenSpecStoreApi.InRepo(c.Repo);
        OpenSpecStoreApi.Refresh();
        return NotesApi.RepairDuplicates();
    }

    private static IReadOnlyList<WorkItem> Items(Computer c)
    {
        using IDisposable repo = OpenSpecStoreApi.InRepo(c.Repo);
        OpenSpecStoreApi.Refresh();
        return [.. WorkItemsApi.GetAll(includeHidden: true), .. WorkItemsApi.GetArchived()];   // the open items and the archived ones whole (#wi254 2.16: the board holds the archived ones as heads)
    }

    private void Write(Computer c, string path, string text)
    {
        string file = Path.Combine(c.Changes, path.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text, new UTF8Encoding(false));
        File.SetLastWriteTimeUtc(file, _now);
    }

    private static string Read(Computer c, string path) => File.ReadAllText(Path.Combine(c.Changes, path.Replace('/', Path.DirectorySeparatorChar)));
    private static bool Exists(Computer c, string path) => File.Exists(Path.Combine(c.Changes, path.Replace('/', Path.DirectorySeparatorChar)));
    private static bool FolderExists(Computer c, string folder) => Directory.Exists(Path.Combine(c.Changes, folder.Replace('/', Path.DirectorySeparatorChar)));

    private static string Yaml(int id, string title, string created = "2026-10-30", string status = "In Review", string? more = null) =>
        $"schema: spec-driven\nskip_specs: true\ncreated: {created}\nx-rtm:\n  id: {id}\n  title: {title}\n  status: {status}\n  contributors: [Hassan Riaz]\n  features: [general-ux]\n  label: enhancement\n{more}";

    private const string EmptyProposal = "# Proposal\n\n## Why\n\n\n\n## What Changes\n\n- \n";
    private const string NoTasks = "# Tasks\n\n## 1. Tasks\n\n";
    private const string OneTask = "# Tasks\n\n## 1. Tasks\n\n- [ ] 1.1 jumps when scrolled over y-max limit\n";
    private const string Note10 = "---\nid: 10\nby: Artyom-kurguzkin\ncreated: 2026-11-05T17:23:09\n---\n# issues only on edge\n\n";

    /// <summary>"sticky header" as one computer archived it on 12 Nov (the owner's archive/2026-11-12-new-work-item-4).</summary>
    private void ArchivedOn12Nov(Computer c)
    {
        const string dir = "archive/2026-11-12-new-work-item-4";
        Write(c, dir + "/.openspec.yaml", Yaml(29, "sticky header", more: "  moved: 2026-11-12\n"));
        Write(c, dir + "/proposal.md", EmptyProposal);
        Write(c, dir + "/tasks.md", NoTasks);
        Write(c, dir + "/events.log", "2026-11-12T11:52:31 | Artyom-kurguzkin | status | In Review -> Completed\n");
    }

    /// <summary>The same item still open on the other computer (it came from git), where a note and a subtask were added meanwhile.</summary>
    private void StillOpenFromGit(Computer c)
    {
        const string dir = "new-work-item-4";
        Write(c, dir + "/.openspec.yaml", Yaml(29, "sticky header"));
        Write(c, dir + "/proposal.md", EmptyProposal);
        Write(c, dir + "/tasks.md", OneTask);
        Write(c, dir + "/notes/n10.md", Note10);
        Write(c, dir + "/events.log", "2026-11-20T09:00:00 | Hassan Riaz | subtask-added | 1.1 jumps when scrolled over y-max limit\n");
    }

    /// <summary>
    /// What the old scan made of the two (the owner's board today): the open copy was renumbered #wi29 -> #wi38 with a note saying so, and archived again on 25 Nov,
    /// so "sticky header" is two archived items.
    /// </summary>
    private void SplitByTheOldScan(Computer c)
    {
        ArchivedOn12Nov(c);
        const string dir = "archive/2026-11-25-new-work-item-4";
        Write(c, dir + "/.openspec.yaml", Yaml(38, "sticky header", more: "  moved: 2026-11-25\n"));
        Write(c, dir + "/proposal.md", EmptyProposal);
        Write(c, dir + "/tasks.md", OneTask);
        Write(c, dir + "/notes/n10.md", Note10);
        Write(c, dir + "/notes/n21.md", "---\nid: 21\nby: App\ncreated: 2026-11-24T17:21:28\ntitle: 'Renumbered from #wi29'\n---\nTwo changes carried the number #wi29. This one (new-work-item-4) was created later, so it is now #wi38. Anything that refers to #wi29 means the other change.\n");
        Write(c, dir + "/events.log",
            "2026-11-20T09:00:00 | Hassan Riaz | subtask-added | 1.1 jumps when scrolled over y-max limit\n" +
            "2026-11-24T17:21:28 | Artyom-kurguzkin | renumbered | #wi29 -> #wi38: the id was taken by \"sticky header\" (2026-11-12-new-work-item-4) after a merge\n" +
            "2026-11-25T10:44:42 | Artyom-kurguzkin | status | In Review -> Completed\n");
    }

    /// <summary>One item for the id on the computer, and its folder holds everything both computers wrote on "sticky header".</summary>
    private static void OneStickyHeader(Computer c)
    {
        IReadOnlyList<WorkItem> items = Items(c);
        WorkItem only = Assert.Single(items, i => i.Title.Equals("sticky header", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(29, only.Id);
        Assert.True(only.Archived, $"{c.Id}: the item stays archived");
        Assert.Equal("2026-11-12-new-work-item-4", only.Folder);
        Assert.Equal(items.Count, items.Select(i => i.Id).Distinct().Count());
        Assert.Contains(only.Subtasks, s => s.Text == "jumps when scrolled over y-max limit");
        Assert.True(Exists(c, "archive/2026-11-12-new-work-item-4/notes/n10.md"), $"{c.Id}: the note made on the other computer is kept");
        string log = Read(c, "archive/2026-11-12-new-work-item-4/events.log");
        Assert.Contains("In Review -> Completed", log);
        Assert.Contains("subtask-added", log);
        Assert.False(FolderExists(c, "new-work-item-4"), $"{c.Id}: the open copy is gone");
        Assert.False(FolderExists(c, "archive/2026-11-25-new-work-item-4"), $"{c.Id}: the second archive is gone");
    }

    // ---- the cause: the archive and the open copy met with no common sync ----------------------------------------------------------

    [Fact(DisplayName = "An item archived on one computer while the other still had it open is one item on both after they sync, with the other's note and subtask")]
    public async Task ArchivedHereOpenThereIsOneItem()
    {
        Computer a = NewComputer("A"), b = NewComputer("B");
        ArchivedOn12Nov(a);
        StillOpenFromGit(b);

        await Sync(a);
        await Sync(b);      // B's first pass: the storage has the archive, B the open folder, and nothing was synced before
        Scan(b);            // the app's scan of the folders that arrived
        await Sync(b);
        await Sync(a);
        Scan(a);
        await Sync(a);
        await Sync(b);
        Scan(b);

        OneStickyHeader(a);
        OneStickyHeader(b);
    }

    [Fact(DisplayName = "The same, when the computer with the open copy syncs first")]
    public async Task OpenCopySyncedFirstIsOneItem()
    {
        Computer a = NewComputer("A"), b = NewComputer("B");
        ArchivedOn12Nov(a);
        StillOpenFromGit(b);

        await Sync(b);
        await Sync(a);
        Scan(a);
        await Sync(a);
        await Sync(b);
        Scan(b);
        await Sync(b);
        await Sync(a);
        Scan(a);

        OneStickyHeader(a);
        OneStickyHeader(b);
    }

    [Fact(DisplayName = "Two different items that took the same number and folder name on two computers stay two items")]
    public async Task SameNumberAndFolderNameDifferentItemsStayTwo()
    {
        Computer a = NewComputer("A"), b = NewComputer("B");
        Write(a, "archive/2026-12-02-new-work-item-14/.openspec.yaml", Yaml(51, "Optimise the schema", created: "2026-12-01", status: "Backlog"));
        Write(a, "archive/2026-12-02-new-work-item-14/proposal.md", EmptyProposal);
        Write(a, "archive/2026-12-02-new-work-item-14/events.log", Created("aaaaaa", 51, "Optimise the schema"));
        Write(b, "new-work-item-14/.openspec.yaml", Yaml(51, "Split the dashboard", created: "2026-12-01", status: "Backlog"));
        Write(b, "new-work-item-14/proposal.md", EmptyProposal);
        Write(b, "new-work-item-14/events.log", Created("bbbbbb", 51, "Split the dashboard"));

        await Sync(a);
        await Sync(b);
        Scan(b);
        await Sync(b);
        await Sync(a);
        Scan(a);

        foreach (Computer c in new[] { a, b })
        {
            IReadOnlyList<WorkItem> items = Items(c);
            Assert.Single(items, i => i.Title == "Optimise the schema");
            Assert.Single(items, i => i.Title == "Split the dashboard");
            Assert.Equal(items.Count, items.Select(i => i.Id).Distinct().Count());
        }
    }

    [Fact(DisplayName = "Two different items made in the same folder on two computers (both new-work-item-14) are not made into one")]
    public async Task SameFolderDifferentItemsAreNotMerged()
    {
        Computer a = NewComputer("A"), b = NewComputer("B");
        Write(a, "new-work-item-14/.openspec.yaml", Yaml(51, "Optimise the schema", created: "2026-12-01", status: "Backlog"));
        Write(a, "new-work-item-14/proposal.md", "# Proposal\n\nThe schema uses too much memory.\n");
        Write(b, "new-work-item-14/.openspec.yaml", Yaml(51, "Split the dashboard", created: "2026-12-01", status: "Backlog"));
        Write(b, "new-work-item-14/proposal.md", "# Proposal\n\nThe dashboard file is 3k lines.\n");
        // each computer's app wrote the item's own created event (#wi246): two events, two items
        Write(a, "new-work-item-14/events.log", Created("aaaaaa", 51, "Optimise the schema"));
        Write(b, "new-work-item-14/events.log", Created("bbbbbb", 51, "Split the dashboard"));

        await Sync(a);
        await Sync(b);
        Scan(b);
        await Sync(b);
        await Sync(a);
        Scan(a);

        foreach (Computer c in new[] { a, b })
        {
            IReadOnlyList<WorkItem> items = Items(c);
            Assert.Single(items, i => i.Title == "Optimise the schema");
            Assert.Single(items, i => i.Title == "Split the dashboard");
            Assert.Equal(items.Count, items.Select(i => i.Id).Distinct().Count());
            Assert.Contains("too much memory", Read(c, items.Single(i => i.Title == "Optimise the schema").Folder + "/proposal.md"));
            Assert.Contains("3k lines", Read(c, items.Single(i => i.Title == "Split the dashboard").Folder + "/proposal.md"));
        }
    }

    private static string Created(string computer, int id, string title) =>
        $"2026-12-01T10:00:00+10:30 | Artyom-kurguzkin | created | {{\"id\":\"{computer}-0000000001\",\"c\":\"2026-11-30T23:30:00.000Z/0000/{computer}\",\"t\":\"wi:{id}\",\"f\":{{\"title\":\"{title}\"}},\"say\":\"{title}\",\"v\":1}}\n";

    // ---- moves the sync already followed: still one item -------------------------------------------------------------------------

    [Fact(DisplayName = "A folder renamed on one computer is one item under the new name on both")]
    public async Task RenamedFolderIsOneItem()
    {
        Computer a = NewComputer("A"), b = NewComputer("B");
        Write(a, "new-work-item-3/.openspec.yaml", Yaml(28, "identify actioned followups", status: "In Progress"));
        Write(a, "new-work-item-3/proposal.md", EmptyProposal);
        await Sync(a);
        await Sync(b);

        Directory.Move(Path.Combine(a.Changes, "new-work-item-3"), Path.Combine(a.Changes, "identify-unbilled-items"));
        await Sync(a);
        await Sync(b);
        Scan(b);

        foreach (Computer c in new[] { a, b })
        {
            WorkItem only = Assert.Single(Items(c));
            Assert.Equal((28, "identify-unbilled-items"), (only.Id, only.Folder));
        }
    }

    [Fact(DisplayName = "Two items merged on one computer are one merged item on both, and the sources do not come back")]
    public async Task MergedItemsStayMerged()
    {
        Computer a = NewComputer("A"), b = NewComputer("B");
        Write(a, "new-work-item-6/.openspec.yaml", Yaml(33, "Security Alert", status: "In Progress"));
        Write(a, "new-work-item-6/proposal.md", EmptyProposal);
        Write(a, "new-work-item-9/.openspec.yaml", Yaml(36, "db lockup incident", status: "In Progress"));
        Write(a, "new-work-item-9/proposal.md", EmptyProposal);
        Write(a, "new-work-item-9/notes/n13.md", "---\nid: 13\nby: Cathy Nguyen\ncreated: 2026-11-20T10:00:00\n---\n# New note\n\n");
        await Sync(a);
        await Sync(b);

        Directory.Move(Path.Combine(a.Changes, "new-work-item-9"), Path.Combine(a.Changes, "merge-wi33-wi36"));
        Directory.Delete(Path.Combine(a.Changes, "new-work-item-6"), true);
        Write(a, "merge-wi33-wi36/.openspec.yaml", Yaml(40, "db lockup incident", status: "In Review", more: "  mergedFrom: [33, 36]\n  mergedFolders: [new-work-item-6, new-work-item-9]\n"));
        Write(a, "merge-wi33-wi36/events.log", "2026-11-25T10:48:39 | Artyom-kurguzkin | merged-from | #wi36 Security Alert\n");
        await Sync(a);
        await Sync(b);
        Scan(b);
        await Sync(b);
        await Sync(a);

        foreach (Computer c in new[] { a, b })
        {
            WorkItem only = Assert.Single(Items(c));
            Assert.Equal(40, only.Id);
            Assert.True(Exists(c, "merge-wi33-wi36/notes/n13.md"));
            Assert.False(FolderExists(c, "new-work-item-6"));
            Assert.False(FolderExists(c, "new-work-item-9"));
        }
    }

    // ---- the owner's board today: healed by the next scan, and the heal reaches the other computer ---------------------------------

    [Fact(DisplayName = "An item the old scan split into two numbers is one item again after the next scan, with its notes, subtasks and events")]
    public void SplitCopyIsHealed()
    {
        Computer a = NewComputer("A");
        SplitByTheOldScan(a);
        Write(a, "polish-ui/.openspec.yaml", Yaml(50, "Polish UI", status: "Backlog", more: "  dependsOn: [38]\n"));
        Write(a, "polish-ui/proposal.md", EmptyProposal);
        // an item the owner merged on purpose keeps its own number, though a renumbered line in its log names the archive
        Write(a, "archive/2026-11-12-refactor-ui-project/.openspec.yaml", Yaml(30, "refactor UI proj", created: "2026-10-27"));
        Write(a, "merge-wi31-wi39/.openspec.yaml", Yaml(45, "refactor UI proj", created: "2026-10-27", more: "  mergedFrom: [31, 39]\n  mergedFolders: [new-work-item, refactor-ui-project]\n"));
        Write(a, "merge-wi31-wi39/events.log", "2026-11-24T17:21:28 | Artyom-kurguzkin | renumbered | #wi30 -> #wi39: the id was taken by \"refactor UI proj\" (2026-11-12-refactor-ui-project) after a merge\n");

        Scan(a);

        OneStickyHeader(a);
        string log = Read(a, "archive/2026-11-12-new-work-item-4/events.log");
        Assert.Contains("renumbered | #wi29 -> #wi38", log);    // the history stays, marked as the copy's
        Assert.Contains("merged-from", log);
        Assert.False(Exists(a, "archive/2026-11-12-new-work-item-4/notes/n21.md"), "the note that said the copy was another item is not carried: it is no longer true");
        Assert.Equal<int>([29], Items(a).Single(i => i.Id == 50).DependsOn ?? []);
        Assert.Contains(Items(a), i => i.Id == 45);
        Assert.Contains(Items(a), i => i.Id == 30);
        Assert.Empty(Scan(a).Items);    // a second scan finds nothing
    }

    [Fact(DisplayName = "The heal made on one computer reaches the other through the sync: one item there too, nothing put back")]
    public async Task HealReachesTheOtherComputer()
    {
        Computer a = NewComputer("A"), b = NewComputer("B");
        SplitByTheOldScan(a);
        await Sync(a);
        await Sync(b);
        Assert.Equal(2, Items(b).Count);

        Scan(a);
        await Sync(a);
        await Sync(b);      // B runs no scan: the sync alone follows the heal
        OneStickyHeader(b);
        Scan(b);
        await Sync(b);
        await Sync(a);
        OneStickyHeader(a);
        OneStickyHeader(b);
    }

    [Fact(DisplayName = "Both computers heal before they sync: still one item, nothing doubled")]
    public async Task BothHealBeforeSync()
    {
        Computer a = NewComputer("A"), b = NewComputer("B");
        SplitByTheOldScan(a);
        await Sync(a);
        await Sync(b);

        Scan(a);
        Scan(b);
        await Sync(a);
        await Sync(b);
        await Sync(a);
        OneStickyHeader(a);
        OneStickyHeader(b);
        Assert.Single(Read(b, "archive/2026-11-12-new-work-item-4/tasks.md").Split('\n'), l => l.Contains("jumps when scrolled"));
    }

    // ---- #wi254 C4: the repair is a command of the repository's board writer --------------------------------------------------------------

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    private async Task<Workspace> Opened(DemoRepo repo)
    {
        Workspace workspace = new(new SettingsStore(Path.Combine(_temp.FullName, "settings-" + Guid.NewGuid().ToString("N")[..6] + ".json")), new UiService());
        Assert.True(workspace.Open(repo.Path).Success);
        await workspace.Opened.WaitAsync(Wait);
        await workspace.Resolved.WaitAsync(Wait);
        return workspace;
    }

    private static Dictionary<string, (long, long)> FilesOf(string root) =>
        Directory.GetFiles(Path.Combine(root, "openspec"), "*", SearchOption.AllDirectories).ToDictionary(f => f, f => (new FileInfo(f).Length, File.GetLastWriteTimeUtc(f).Ticks));

    [Fact(DisplayName = "A folder copied in from outside with a number already used is repaired by one RepairDuplicates command of the writer, though two looks found it in one burst, and the renumbering moves Seq")]
    public async Task ACopiedFolderIsRepairedByOneWriterCommand()
    {
        Caches.Install();
        using DemoRepo repo = new();
        int a = repo.CreateItem("Original");
        using Workspace workspace = await Opened(repo);
        BoardWriter writer = workspace.Writer(repo.Path);
        int ranBefore = writer.Ran(BoardWriter.RepairDuplicates);
        using ManualResetEventSlim gate = new(false);
        Task<CommandResult> held = writer.Do("held", () => { gate.Wait(Wait); return (true, ""); });   // the burst lands while the writer is busy

        string copy = Path.Combine(repo.Path, "openspec", "changes", "copied-in");
        Directory.CreateDirectory(copy);
        File.WriteAllText(Path.Combine(copy, ".openspec.yaml"), $"schema: spec-driven\ncreated: 2099-01-01\nx-rtm:\n  id: {a}\n  title: Copied in\n  status: Backlog\n");
        using (OpenSpecStoreApi.InRepo(repo.Path)) OpenSpecStoreApi.Verify();   // the watcher's look
        File.WriteAllText(Path.Combine(copy, "proposal.md"), "# Proposal\n");
        using (OpenSpecStoreApi.InRepo(repo.Path)) OpenSpecStoreApi.Verify();   // and the next one, within the burst

        Task<CommandResult> repair = writer.Repair(BoardWriter.RepairDuplicates);   // joins the one the looks queued

        gate.Set();
        CommandResult before = await held.WaitAsync(Wait), repaired = await repair.WaitAsync(Wait);
        await workspace.Resolved.WaitAsync(Wait);

        Assert.Equal(ranBefore + 1, writer.Ran(BoardWriter.RepairDuplicates));
        Assert.True(repaired.Success, repaired.Message);
        Assert.Equal(before.Seq + 1, repaired.Seq);   // the repair wrote: one step of the writer's sequence, after the command ahead of it
        Assert.Equal(repaired.Seq, writer.Seq);
        using IDisposable scope = OpenSpecStoreApi.InRepo(repo.Path);
        List<WorkItem> items = [.. WorkItemsApi.GetAll(includeHidden: true)];
        Assert.Equal(2, items.Select(i => i.Id).Distinct().Count());
        WorkItem copied = Assert.Single(items, i => i.Folder == "copied-in");
        Assert.NotEqual(a, copied.Id);
        Assert.Contains(WorkItemsApi.ReadEvents(copied.Id), e => e.Kind == "renumbered");
    }

    [Fact(DisplayName = "A repair that finds nothing writes no file and leaves the writer's Seq where it was")]
    public async Task ARepairThatFindsNothingWritesNothing()
    {
        Caches.Install();
        using DemoRepo repo = new();
        int a = repo.CreateItem("First");
        repo.CreateItem("Second");
        using (OpenSpecStoreApi.InRepo(repo.Path)) Assert.True(NotesApi.Create(a, "me", new DateTime(2026, 12, 3, 9, 0, 0)).Success);
        using Workspace workspace = await Opened(repo);
        BoardWriter writer = workspace.Writer(repo.Path);
        long seq = writer.Seq;
        Dictionary<string, (long, long)> files = FilesOf(repo.Path);

        ItemsCache.Rescan(Path.GetFullPath(repo.Path));   // the work items are scanned too, not only the notes
        CommandResult items = await writer.Repair(BoardWriter.RepairDuplicates).WaitAsync(Wait);
        CommandResult notes = await writer.Repair(BoardWriter.SettleNotes).WaitAsync(Wait);

        Assert.True(items.Success && notes.Success, items.Message + notes.Message);
        Assert.Equal(seq, writer.Seq);
        Assert.Equal(files, FilesOf(repo.Path));
    }

    // ---- #wi254 C6: the sync enters through the writer. Computer A is the app (a workspace and its sync service on the folder storage); computer B is a plain engine on its own copy ----------

    private string SharedStorage => Path.Combine(_temp.FullName, "storage");

    private sealed record App(Workspace Workspace, BoardSyncService Sync, BoardWriter Writer, SettingsStore Settings) : IDisposable
    {
        public void Dispose() { Workspace.Dispose(); Sync.Dispose(); }
    }

    /// <summary>The app on <paramref name="repo"/>, connected to the shared folder storage, after its first pass. <paramref name="run"/> wraps the engine (a test steps in at the apply).</summary>
    private async Task<App> Connected(DemoRepo repo, Func<SyncOptions, Task<SyncReport>>? run = null, Func<DateTime>? now = null, TimeSpan? settle = null, Func<TimeSpan, CancellationToken, Task>? wait = null, Action<BoardSyncService>? before = null)
    {
        string data = Path.Combine(_temp.FullName, "app-" + Guid.NewGuid().ToString("N")[..6]);
        BoardStorageSettings storage = new(Path.Combine(data, "data"), StorageProviders.Builtin);
        SettingsStore settings = new(Path.Combine(data, "settings.json"));
        SyncSetup setup = new(TimeSpan.FromMinutes(2), run, now) { RealTimers = false, Jitter = () => 0, SettleWindow = settle ?? TimeSpan.Zero, Wait = wait ?? ((_, _) => Task.CompletedTask) };
        BoardSyncService sync = new(storage, new UiService { ToastLifetime = Timeout.InfiniteTimeSpan }, setup, settings);
        before?.Invoke(sync);
        Assert.True(storage.Connect(repo.Path, "folder").Success);
        Assert.True(storage.SetValue(repo.Path, "path", SharedStorage).Success);
        Workspace workspace = new(settings, new UiService(), sync);
        Assert.True(workspace.Open(repo.Path).Success);
        await workspace.Opened.WaitAsync(Wait);
        await workspace.Resolved.WaitAsync(Wait);
        await sync.LastPass(repo.Path).WaitAsync(Wait);
        await workspace.Resolved.WaitAsync(Wait);
        return new App(workspace, sync, workspace.Writer(repo.Path), settings);
    }

    /// <summary>Computer B: a copy of the board in its own folder, synced by the engine alone (no app), the item files claimed as rebuilt from the logs as the app claims them.</summary>
    private string ComputerB() => Path.Combine(_temp.FullName, "B", "repo");

    private async Task SyncB()
    {
        string repo = ComputerB();
        Directory.CreateDirectory(Path.Combine(repo, "openspec", "changes"));
        SyncReport report = await BoardSyncApi.Sync(new SyncOptions(Path.Combine(repo, "openspec", "changes"), Path.Combine(_temp.FullName, "B", "state"), BoardSyncApi.FolderStorage(SharedStorage), "bbbbbb", () => DateTime.UtcNow)
        { Projected = SyncOptions.EveryProjectedFile });
        Assert.True(report.Outcome is SyncOutcome.Synced or SyncOutcome.NothingToDo, $"B: {report.Outcome} {report.Message}");
    }

    private void OnB(Action edit)
    {
        using IDisposable repo = OpenSpecStoreApi.InRepo(ComputerB());
        OpenSpecStoreApi.Refresh();
        edit();
    }

    private static WorkItem ItemOn(DemoRepo repo, int id)
    {
        using IDisposable scope = OpenSpecStoreApi.InRepo(repo.Path);
        return ItemsCache.Snapshot().Items.Single(i => i.Id == id);
    }

    /// <summary>The writer's commands of these names that ran after <paramref name="after"/> (its sequence), in order.</summary>
    private static List<(string Name, long Seq, bool Wrote)> Ran(BoardWriter writer, int from, params string[] names) =>
        [.. writer.History.Skip(from).Where(h => names.Contains(h.Name))];

    [Fact(DisplayName = "A change made on another computer lands through one ApplyRemote command of the writer: in the snapshot with a new Seq, and the next walk finds nothing new and reads no folder")]
    public async Task ARemoteChangeLandsThroughTheWriter()
    {
        Caches.Install();
        using DemoRepo a = new();
        a.CreateItem("Shared");
        using App app = await Connected(a);
        await SyncB();
        int made = 0;
        OnB(() => { (bool ok, string message, int id) = WorkItemsApi.Create("Made on B"); Assert.True(ok, message); made = id; });
        await SyncB();
        long seq = app.Writer.Seq;
        int from = app.Writer.History.Count;

        await app.Sync.SyncNow(a.Path).WaitAsync(Wait);
        await app.Workspace.Resolved.WaitAsync(Wait);

        (_, long applied, bool wrote) = Assert.Single(Ran(app.Writer, from, "ApplyRemote"));
        Assert.True(wrote, "the apply wrote the item B made");
        Assert.True(applied > seq, $"the apply moved the writer's sequence ({seq} -> {applied})");
        Assert.Contains(app.Writer.History.Skip(from), h => h.Name == BoardWriter.RepairDuplicates && h.Seq >= applied);   // a folder from another computer: the duplicate repair follows the apply
        using (OpenSpecStoreApi.InRepo(a.Path)) Assert.Contains(ItemsCache.LastSeen()!.Items, i => i.Title == "Made on B" && i.Id == made);   // in the published snapshot, no read asked for it
        int reads = ItemsCache.FolderReads;
        long now = app.Writer.Seq, version;
        using (OpenSpecStoreApi.InRepo(a.Path)) version = OpenSpecStoreApi.Version;

        await app.Writer.Reconcile().WaitAsync(Wait);   // the walk after the sync: the sync's writes are the writer's own, no news

        Assert.Equal(reads, ItemsCache.FolderReads);
        Assert.Equal(now, app.Writer.Seq);
        using (OpenSpecStoreApi.InRepo(a.Path)) Assert.Equal(version, OpenSpecStoreApi.Version);
    }

    [Fact(DisplayName = "An agent's write queued while the sync applies: in another folder both land in order; in the same folder the agent's write is kept and the next pass brings the other computer's change")]
    public async Task AnAgentsWriteAndTheApplyBothLand()
    {
        Caches.Install();
        using DemoRepo a = new();
        int x = a.CreateItem("Other folder"), y = a.CreateItem("Same folder");
        bool armed = false;
        long agentSeq = 0;
        Func<SyncOptions, Task<SyncReport>> run = o => BoardSyncApi.Sync(o with
        {
            ApplyThrough = async apply =>
            {
                if (armed)   // the agent's tool call arrives after the pass planned, before its apply is queued
                {
                    armed = false;
                    CommandResult agent = await BoardWriter.For(a.Path).Do("board_update", () => WorkItemsApi.SetTitle(y, "Agent title"));
                    Assert.True(agent.Success, agent.Message);
                    agentSeq = agent.Seq;
                }
                await o.ApplyThrough!(apply);
            },
        });
        using App app = await Connected(a, run);
        await SyncB();
        OnB(() => { Assert.True(WorkItemsApi.SetStatus(x, "In Progress").Success); Assert.True(WorkItemsApi.SetStatus(y, "In Progress").Success); });
        await SyncB();
        int from = app.Writer.History.Count;

        armed = true;
        await app.Sync.SyncNow(a.Path).WaitAsync(Wait);
        await app.Workspace.Resolved.WaitAsync(Wait);

        List<(string Name, long Seq, bool Wrote)> order = Ran(app.Writer, from, "board_update", "ApplyRemote");
        Assert.Equal(["board_update", "ApplyRemote"], order.Select(o => o.Name));
        Assert.True(order[0].Wrote && order[1].Wrote, "both wrote");
        Assert.Equal(agentSeq, order[0].Seq);
        Assert.True(order[1].Seq > order[0].Seq, "strictly after the agent's write");
        Assert.Equal("In Progress", ItemOn(a, x).Status);   // the other folder: the other computer's change landed
        WorkItem same = ItemOn(a, y);
        Assert.Equal("Agent title", same.Title);             // the same folder: changed meanwhile, left as it is
        Assert.Equal("Backlog", same.Status);

        await app.Sync.SyncNow(a.Path).WaitAsync(Wait);      // planned again: both
        await app.Workspace.Resolved.WaitAsync(Wait);

        same = ItemOn(a, y);
        Assert.Equal(("Agent title", "In Progress"), (same.Title, same.Status));
        Assert.Equal("In Progress", ItemOn(a, x).Status);
    }

    [Fact(DisplayName = "A pass's marker repair, adoption, apply and replay are commands of the writer, in that order by Seq, each moving it")]
    public async Task APassRunsItsStepsAsWriterCommandsInOrder()
    {
        Caches.Install();
        using DemoRepo a = new();
        int x = a.CreateItem("Changed on B"), y = a.CreateItem("Merged by git");
        Directory.CreateDirectory(Path.Combine(a.Path, ".git"));   // the pass looks for git's markers in a project with git
        GitHistory.GitHistoryModule.S.Runner = _ => (128, "", "not a git repository");   // no git process: no sides, the hunks in the file are the sides
        using App app = await Connected(a);
        await SyncB();
        OnB(() => Assert.True(WorkItemsApi.SetStatus(x, "In Progress").Success));
        await SyncB();
        string tasks;
        using (OpenSpecStoreApi.InRepo(a.Path)) tasks = Path.Combine(WorkItemsApi.Get(y)!.Path, "tasks.md");
        File.WriteAllText(tasks, "# Tasks\n\n## 1. Tasks\n\n<<<<<<< HEAD\n- [ ] 1.1 from this branch\n=======\n- [ ] 1.1 from the other branch\n>>>>>>> other\n");   // git left markers
        int from = app.Writer.History.Count;

        await app.Sync.SyncNow(a.Path).WaitAsync(Wait);
        await app.Workspace.Resolved.WaitAsync(Wait);

        List<(string Name, long Seq, bool Wrote)> steps = Ran(app.Writer, from, "RepairMarkers", BoardWriter.AdoptEdits, "ApplyRemote", "ReplayEvents");
        Assert.Equal(["RepairMarkers", BoardWriter.AdoptEdits, "ApplyRemote", "ReplayEvents"], steps.Select(s => s.Name));
        Assert.All(steps, s => Assert.True(s.Wrote, $"{s.Name} wrote"));
        Assert.True(steps.Zip(steps.Skip(1)).All(p => p.Second.Seq > p.First.Seq), string.Join(", ", steps.Select(s => $"{s.Name} {s.Seq}")));
        Assert.DoesNotContain("<<<<<<<", File.ReadAllText(tasks));
        Assert.Equal("In Progress", ItemOn(a, x).Status);
    }

    [Fact(DisplayName = "An apply waits for an agent's burst to settle: it is queued once a settle window passed with no write (manual clock), after the burst's writes")]
    public async Task TheApplyWaitsForAnAgentsBurstToSettle()
    {
        Caches.Install();
        using DemoRepo a = new();
        int x = a.CreateItem("Written by the agent"), y = a.CreateItem("Changed on B");
        DateTime clock = DateTime.UtcNow.AddHours(1);
        int waits = 0, burst = int.MaxValue;
        bool armed = false;
        async Task Agent(string title)
        {
            CommandResult r = await BoardWriter.For(a.Path).Do("board_update", () => WorkItemsApi.SetTitle(x, title));
            Assert.True(r.Success, r.Message);
        }
        Func<SyncOptions, Task<SyncReport>> run = o => BoardSyncApi.Sync(o with
        {
            ApplyThrough = async apply =>
            {
                if (armed) await Agent("burst 0");   // the agent is writing when the pass comes to its apply
                await o.ApplyThrough!(apply);
            },
        });
        async Task Pause(TimeSpan span, CancellationToken _)
        {
            clock += span;
            if (++waits <= burst) await Agent($"burst {waits}");
        }
        using App app = await Connected(a, run, () => clock, TimeSpan.FromSeconds(10), Pause);
        await SyncB();
        OnB(() => Assert.True(WorkItemsApi.SetStatus(y, "In Progress").Success));
        await SyncB();
        int from = app.Writer.History.Count;
        (waits, burst, armed) = (0, 2, true);
        DateTime start = clock;

        await app.Sync.SyncNow(a.Path).WaitAsync(Wait);
        await app.Workspace.Resolved.WaitAsync(Wait);

        Assert.Equal(3, waits);   // two windows with a write, then one quiet
        Assert.Equal(TimeSpan.FromSeconds(30), clock - start);
        List<(string Name, long Seq, bool Wrote)> order = Ran(app.Writer, from, "board_update", "ApplyRemote");
        Assert.Equal(["board_update", "board_update", "board_update", "ApplyRemote"], order.Select(o => o.Name));
        Assert.True(order[3].Seq > order[2].Seq);
        Assert.Equal("In Progress", ItemOn(a, y).Status);
        Assert.Equal("burst 2", ItemOn(a, x).Title);
    }

    [Fact(DisplayName = "An agent that never stops writing holds the apply back no longer than the postponement cap (5 minutes of settle windows), then it lands")]
    public async Task AnEndlessBurstHoldsTheApplyOnlyUntilTheCap()
    {
        Caches.Install();
        using DemoRepo a = new();
        int x = a.CreateItem("Written by the agent"), y = a.CreateItem("Changed on B");
        DateTime clock = DateTime.UtcNow.AddHours(1);
        int waits = 0;
        bool armed = false;
        async Task Agent(string title)
        {
            CommandResult r = await BoardWriter.For(a.Path).Do("board_update", () => WorkItemsApi.SetTitle(x, title));
            Assert.True(r.Success, r.Message);
        }
        Func<SyncOptions, Task<SyncReport>> run = o => BoardSyncApi.Sync(o with
        {
            ApplyThrough = async apply =>
            {
                if (armed) await Agent("burst 0");
                await o.ApplyThrough!(apply);
            },
        });
        async Task Pause(TimeSpan span, CancellationToken _)
        {
            clock += span;
            if (armed) await Agent($"burst {++waits}");
        }
        using App app = await Connected(a, run, () => clock, TimeSpan.FromSeconds(10), Pause);
        await SyncB();
        OnB(() => Assert.True(WorkItemsApi.SetStatus(y, "In Progress").Success));
        await SyncB();
        int from = app.Writer.History.Count;
        (waits, armed) = (0, true);
        DateTime start = clock;

        SyncReport? report = await app.Sync.SyncNow(a.Path).WaitAsync(Wait);
        Assert.True(report?.Outcome == SyncOutcome.Synced, $"the pass: {report?.Outcome} {report?.Message}");   // a pass that failed meanwhile would show as a wait count that is too low
        armed = false;
        await app.Workspace.Resolved.WaitAsync(Wait);

        Assert.Equal(30, waits);   // 5 minutes of 10 s windows
        Assert.Equal(TimeSpan.FromMinutes(5), clock - start);
        (_, _, bool wrote) = Assert.Single(Ran(app.Writer, from, "ApplyRemote"));
        Assert.True(wrote);
        Assert.Equal("In Progress", ItemOn(a, y).Status);
    }

    [Fact(DisplayName = "The change report taking the app's write first (its quiet time ends just as the settle wait wakes) does not end the settle wait: the apply still waits for a quiet window")]
    public async Task AWriteTheChangeReportSawFirstStillHoldsTheApply()
    {
        Caches.Install();
        using DemoRepo a = new();
        int x = a.CreateItem("Written by the agent"), y = a.CreateItem("Changed on B");
        DateTime clock = DateTime.UtcNow.AddHours(1);
        int waits = 0, burst = int.MaxValue;
        bool armed = false;
        BoardSyncService? service = null;
        async Task Agent(string title)
        {
            CommandResult r = await BoardWriter.For(a.Path).Do("board_update", () => WorkItemsApi.SetTitle(x, title));
            Assert.True(r.Success, r.Message);
        }
        Func<SyncOptions, Task<SyncReport>> run = o => BoardSyncApi.Sync(o with
        {
            ApplyThrough = async apply =>
            {
                if (armed) await Agent("burst 0");
                await o.ApplyThrough!(apply);
            },
        });
        async Task Pause(TimeSpan span, CancellationToken _)
        {
            clock += span;
            if (++waits > burst) return;
            await Agent($"burst {waits}");
            service!.BoardChanged();   // the burst's quiet time ends right here: the change report looks at the store's record before the settle wait does
        }
        using App app = await Connected(a, run, () => clock, TimeSpan.FromSeconds(10), Pause, s => service = s);
        await SyncB();
        OnB(() => Assert.True(WorkItemsApi.SetStatus(y, "In Progress").Success));
        await SyncB();
        (waits, burst, armed) = (0, 2, true);
        DateTime start = clock;

        await app.Sync.SyncNow(a.Path).WaitAsync(Wait);
        armed = false;
        await app.Workspace.Resolved.WaitAsync(Wait);

        Assert.Equal(3, waits);   // two windows with a write, then one quiet
        Assert.Equal(TimeSpan.FromSeconds(30), clock - start);
        Assert.Equal("In Progress", ItemOn(a, y).Status);
        Assert.Equal("burst 2", ItemOn(a, x).Title);
    }

    // ---- #wi254 2.12: the sync's unsent edits are the app's own writes, never what the walk found changed outside; the memory files are read inside the commands ----------

    [Fact(DisplayName = "A file a checkout puts back to its older content, with no event, is not an unsent edit and does not go up (the storage wins); the app's own write goes up, and so does a hand edit adopted as an event")]
    public async Task OldContentACheckoutBringsBackIsNotUploaded()
    {
        Caches.Install();
        using DemoRepo a = new();
        int x = a.CreateItem("Has a design"), y = a.CreateItem("Edited by hand");
        using App app = await Connected(a);
        string folder = Path.GetFileName(ItemOn(a, x).Path), design = Path.Combine(ItemOn(a, x).Path, "design.md"), rel = folder + "/design.md";

        foreach (string version in new[] { "# Design\n\nfirst\n", "# Design\n\nsecond\n" })   // the app's own writes: each goes up
        {
            CommandResult wrote = await app.Writer.Do("WriteDesign", () => OpenSpecStoreApi.WriteText(design, version)).WaitAsync(Wait);
            Assert.True(wrote.Success, wrote.Message);
            Assert.Contains(rel, app.Sync.Unsent(a.Path));
            SyncReport? sent = await app.Sync.SyncNow(a.Path).WaitAsync(Wait);
            Assert.Contains(rel, sent!.Uploaded);
        }

        File.WriteAllText(design, "# Design\n\nfirst\n");   // a checkout brings the first version back: no event, the app did not write it
        await app.Writer.Reconcile([design]).WaitAsync(Wait);   // the walk finds it changed
        await BoardWriter.Idle().WaitAsync(Wait);

        Assert.DoesNotContain(rel, app.Sync.Unsent(a.Path));
        SyncReport? pass = await app.Sync.SyncNow(a.Path).WaitAsync(Wait);
        await app.Workspace.Resolved.WaitAsync(Wait);
        Assert.DoesNotContain(rel, pass!.Uploaded);
        Assert.Contains(rel, pass.Stale);
        Assert.Equal("# Design\n\nsecond\n", File.ReadAllText(design));   // the storage's newer version won

        string yaml = Path.Combine(ItemOn(a, y).Path, ".openspec.yaml"), log = Path.GetFileName(ItemOn(a, y).Path) + "/events.log";
        int adopted = app.Writer.Ran(BoardWriter.AdoptEdits);
        File.WriteAllText(yaml, File.ReadAllText(yaml).Replace("Edited by hand", "Retitled by hand"));   // a hand edit: adopted as an event of this computer
        await app.Writer.Reconcile([yaml]).WaitAsync(Wait);
        await BoardWriter.Idle().WaitAsync(Wait);   // the walk queued the adoption before it ended: the writer's queue is empty once it ran
        Assert.True(app.Writer.Ran(BoardWriter.AdoptEdits) > adopted, "the hand edit was not adopted");
        Assert.Contains(log, app.Sync.Unsent(a.Path));
        SyncReport? adoptedPass = await app.Sync.SyncNow(a.Path).WaitAsync(Wait);
        Assert.Contains(log, adoptedPass!.Uploaded.Concat(adoptedPass.Merged));
        await SyncB();
        Assert.Contains("Retitled by hand", File.ReadAllText(Path.Combine(ComputerB(), "openspec", "changes", log.Replace('/', Path.DirectorySeparatorChar))));
    }

    [Fact(DisplayName = "The seeds, the status replay and the attachments folder's follow read the sync's memory files inside their writer commands, never beside a write")]
    public async Task TheMemoryFilesAreReadInsideTheCommands()
    {
        Caches.Install();
        using DemoRepo a = new();
        a.CreateItem("First");
        System.Collections.Concurrent.ConcurrentQueue<(string File, string? Running)> reads = new();
        string[] commands = ["SeedEvents", BoardWriter.AdoptEdits, "ReplayStatusEvents", "ReplayEvents", "FollowAttachments"];
        using App app = await Connected(a, before: sync => sync.MemoryReading = file => reads.Enqueue((file, BoardWriter.For(a.Path).Running)));
        Assert.True(app.Settings.SetAttachmentsDir(a.Path, "docs/pictures").Success);   // the project's attachments folder moved (a pull): the next pass follows it

        await app.Sync.SyncNow(a.Path).WaitAsync(Wait);
        await app.Workspace.Resolved.WaitAsync(Wait);

        foreach (string file in new[] { "status-events.json", "board-events.json", "attachments-dir.txt" })
            Assert.Contains(reads, r => r.File == file);
        Assert.All(reads.Where(r => r.File is "status-events.json" or "board-events.json" or "attachments-dir.txt"), r => Assert.Contains(r.Running, commands));
    }

    private static SprintSetting? SprintsOn(string repo)
    {
        using IDisposable scope = OpenSpecStoreApi.InRepo(repo);
        return WorkItemsApi.GetSprints();
    }

    [Fact(DisplayName = "Sprints set on one computer reach the other through the board storage like the statuses do, the last write winning")]
    public async Task SprintsSyncThroughTheStorage()
    {
        Caches.Install();
        using DemoRepo a = new();
        a.CreateItem("Shared");
        using App app = await Connected(a);
        await SyncB();

        OnB(() => Assert.True(WorkItemsApi.SetSprints("2w", new DateOnly(2026, 12, 2)).Success));   // computer B sets them: an event of the project's log
        await SyncB();
        await app.Sync.SyncNow(a.Path).WaitAsync(Wait);
        await app.Workspace.Resolved.WaitAsync(Wait);
        Assert.Equal(new SprintSetting("2w", new DateOnly(2026, 12, 2)), SprintsOn(a.Path));   // A's replay wrote them into its config.yaml
        Assert.Contains("2w", File.ReadAllText(Path.Combine(a.Path, "openspec", "config.yaml")));
        SprintSetting? shown = null;   // the pages' snapshot of the configuration follows the write on its own (a read on the pool)
        for (int tries = 0; tries < 100 && shown is null; tries++)
        {
            using (OpenSpecStoreApi.InRepo(a.Path)) shown = BoardConfigCache.Snapshot().Sprints;
            if (shown is null) await Task.Delay(50);
        }
        Assert.Equal(new SprintSetting("2w", new DateOnly(2026, 12, 2)), shown);

        CommandResult mine = await app.Writer.Do("SetSprints", () => { using IDisposable scope = OpenSpecStoreApi.InRepo(a.Path); return WorkItemsApi.SetSprints("3w", new DateOnly(2026, 12, 7)); }).WaitAsync(Wait);   // A changes them later
        Assert.True(mine.Success, mine.Message);
        await app.Sync.SyncNow(a.Path).WaitAsync(Wait);
        await SyncB();
        Assert.Contains(File.ReadAllLines(Path.Combine(ComputerB(), "openspec", "changes", "events.log")), l => l.Contains("sprints-set") && l.Contains("3w"));   // B holds A's event

        OnB(() => Assert.True(WorkItemsApi.SetSprints("month", null).Success));   // B changes them again, after A: its word is the last
        await SyncB();
        await app.Sync.SyncNow(a.Path).WaitAsync(Wait);
        await app.Workspace.Resolved.WaitAsync(Wait);
        Assert.Equal("month", SprintsOn(a.Path)?.Length);

        OnB(() => Assert.True(WorkItemsApi.SetSprints("none", null).Success));   // taking them away travels too
        await SyncB();
        await app.Sync.SyncNow(a.Path).WaitAsync(Wait);
        await app.Workspace.Resolved.WaitAsync(Wait);
        Assert.Null(SprintsOn(a.Path));
        Assert.DoesNotContain("sprints", File.ReadAllText(Path.Combine(a.Path, "openspec", "config.yaml")));
    }

    [Fact(DisplayName = "A sprint setting edited in config.yaml by a pull, with no event, becomes this computer's event and reaches the other computer")]
    public async Task SprintsEditedInTheFileGoUp()
    {
        Caches.Install();
        using DemoRepo a = new();
        a.CreateItem("Shared");
        using App app = await Connected(a);
        CommandResult wrote = await app.Writer.Do("Pull", () =>   // the section as a pull leaves it: written to config.yaml with no event
        {
            using IDisposable scope = OpenSpecStoreApi.InRepo(a.Path);
            return OpenSpecStoreApi.WriteConfigSection("sprints", new Dictionary<string, string> { ["length"] = "1w", ["start"] = "2026-12-07" }, flowLists: true);
        }).WaitAsync(Wait);
        Assert.True(wrote.Success, wrote.Message);
        await app.Sync.SyncNow(a.Path).WaitAsync(Wait);
        await SyncB();
        Assert.Contains(File.ReadAllLines(Path.Combine(ComputerB(), "openspec", "changes", "events.log")), l => l.Contains("sprints-set") && l.Contains("1w") && l.Contains("2026-12-07"));
    }

    [Fact(DisplayName = "A milestone flag set on one computer reaches the other with the item, and clearing it travels too")]
    public async Task MilestonesSyncWithTheItem()
    {
        Caches.Install();
        using DemoRepo a = new();
        int x = a.CreateItem("A day to hit");
        using App app = await Connected(a);
        await SyncB();

        OnB(() => { Assert.True(WorkItemsApi.SetMilestone(x, true).Success); Assert.True(WorkItemsApi.SetDue(x, new DateOnly(2026, 12, 16)).Success); });
        await SyncB();
        await app.Sync.SyncNow(a.Path).WaitAsync(Wait);
        await app.Workspace.Resolved.WaitAsync(Wait);
        WorkItem there = ItemOn(a, x);
        Assert.True(there.Milestone);
        Assert.Equal(new DateOnly(2026, 12, 16), there.Due);
        Assert.Contains("milestone: true", File.ReadAllText(Path.Combine(there.Path, ".openspec.yaml")));

        OnB(() => Assert.True(WorkItemsApi.SetMilestone(x, false).Success));
        await SyncB();
        await app.Sync.SyncNow(a.Path).WaitAsync(Wait);
        await app.Workspace.Resolved.WaitAsync(Wait);
        Assert.False(ItemOn(a, x).Milestone);
        Assert.DoesNotContain("milestone", File.ReadAllText(Path.Combine(ItemOn(a, x).Path, ".openspec.yaml")));
    }
}
