using AngleSharp.Dom;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Notes;
using OpenSpecStore;
using Radzen;
using TaskManager.AppState;
using TaskManager.Components.Layout;
using TaskManager.Components.Pages;
using TaskManager.Tests.Fakes;
using WorkItems;
using WorkItems.PublicDTOs;

namespace TaskManager.Tests;

/// <summary>
/// #wi247 hang (owner, 3 Dec 08:38): "Add note" in the feed froze the window for 78 s. The dump showed the window's thread in
/// Notes.Commands.Create → IdAllocator.Allocate → Notes.Queries.MaxNoteIdUnder → File.ReadAllText: every new number read every note file
/// of every worktree of the repository (26 roots, 24,663 files on the owner's computer). #wi254 C1 (decision 4): no other worktree is read at all;
/// a number is the shared counter's or the app's index's highest plus one, and a number git or the sync brings in raises the counter when the board's pass sees it.
/// #wi247 1.39: the same for a work item's number (and for this worktree's own items: an unchanged .openspec.yaml is not read again), and the
/// window's thread never waits for the id lock or a folder's write lock, which another process (the board server, an agent's tool) may hold for seconds.
/// </summary>
public sealed class NumberingWithoutReadingEveryWorktreeTests : IDisposable
{
    private readonly DemoRepo main = new();
    private readonly Fakes.TrackedPool pool = new();   // the page reads that run on the pool (NewContext), so a test can wait for them to end
    private readonly string other;
    private readonly string otherIndex;
    private readonly string settingsFile = Path.Combine(Path.GetTempPath(), "rtm-offthread-" + Guid.NewGuid().ToString("N")[..8] + ".json");
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    public NumberingWithoutReadingEveryWorktreeTests()
    {
        // a git common dir with one linked worktree, as git writes them (no git process needed: the allocator reads these files)
        string git = Path.Combine(main.Path, ".git");
        Directory.CreateDirectory(Path.Combine(git, "objects"));
        File.WriteAllText(Path.Combine(git, "index"), "main");
        other = main.Path + "-wt";
        string admin = Path.Combine(git, "worktrees", "wt");
        Directory.CreateDirectory(admin);
        File.WriteAllText(Path.Combine(admin, "gitdir"), Path.Combine(other, ".git"));
        otherIndex = Path.Combine(admin, "index");
        File.WriteAllText(otherIndex, "wt");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, ".git"), "gitdir: " + admin);
        WriteNote(other, 500);
    }

    public void Dispose()
    {
        main.Dispose();
        try { File.Delete(settingsFile); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        try { Directory.Delete(other, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static string WriteNote(string root, int id)
    {
        string file = Path.Combine(root, "openspec", "changes", "elsewhere", "notes", $"n{id}.md");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, $"---\nid: {id}\nby: someone\ncreated: 2026-12-01T10:00:00\n---\n# x\n");
        return file;
    }

    private int NewNote(int item)
    {
        using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
        (bool ok, string message, int id) = NotesApi.Create(item, "me", new DateTime(2026, 12, 3, 9, 0, 0));
        Assert.True(ok, message);
        return id;
    }

    [Fact(DisplayName = "A new note's number does not read every other worktree's notes again")]
    public void OtherWorktreesAreNotReadAgain()
    {
        int item = main.CreateItem("Notes here");
        Assert.Equal(1, NewNote(item));   // #wi254 C1 (decision 4): the other worktree's n500 is not looked for; its numbers came through the shared counter, or the duplicate repair settles them

        // held open by another program: reading it would throw (and on the owner's computer took 78 s across 26 worktrees)
        using FileStream held = new(Path.Combine(other, "openspec", "changes", "elsewhere", "notes", "n500.md"), FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.Equal(2, NewNote(item));
    }

    private static string WriteItem(string root, string folder, int id)
    {
        string file = Path.Combine(root, "openspec", "changes", folder, ".openspec.yaml");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, $"schema: spec-driven\nx-rtm:\n  id: {id}\n  title: Item {id}\n  status: Backlog\n");
        return file;
    }

    private static FileStream HeldBySomeoneElse(string file) => new(file, FileMode.Open, FileAccess.Read, FileShare.None);

    /// <summary>The shared counter's file of the repository (in its git common dir): the last number handed out.</summary>
    private string Counter(string name) => File.ReadAllText(Path.Combine(main.Path, ".git", "rtm", name)).Trim();

    private void SetCounter(string name, int last)
    {
        Directory.CreateDirectory(Path.Combine(main.Path, ".git", "rtm"));
        File.WriteAllText(Path.Combine(main.Path, ".git", "rtm", name), last.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private static IEnumerable<int> NoteNumbersIn(string folder) =>
        Directory.Exists(Path.Combine(folder, "notes")) ? Directory.GetFiles(Path.Combine(folder, "notes"), "n*.md").Select(f => int.Parse(Path.GetFileNameWithoutExtension(f)[1..], System.Globalization.CultureInfo.InvariantCulture)) : [];

    [Fact(DisplayName = "With the app's index a new work item's and a new note's number open no board file of this worktree and none of another worktree")]
    public void NumbersComeFromTheIndexAndTheCounter()
    {
        Caches.Install();   // the app's index answers (as at the app's start)
        int first = main.CreateItem("First"), second = main.CreateItem("Second");
        Assert.Equal(1, NewNote(first));
        Assert.Equal(2, NewNote(second));
        string theirs = WriteItem(other, "elsewhere", 600);   // another worktree's numbers are not looked for (decision 4)

        // held open by another program: numbering must not open any of them (on the owner's computer each new number read every file of 26 worktrees)
        string secondFolder = FolderOf(second);
        using FileStream heldTheirs = HeldBySomeoneElse(theirs);
        using FileStream heldTheirNote = HeldBySomeoneElse(Path.Combine(other, "openspec", "changes", "elsewhere", "notes", "n500.md"));
        using FileStream heldMine = HeldBySomeoneElse(Path.Combine(secondFolder, ".openspec.yaml"));
        using FileStream heldMyNote = HeldBySomeoneElse(Path.Combine(secondFolder, "notes", "n2.md"));
        Assert.Equal(3, main.CreateItem("Third"));
        Assert.Equal(3, NewNote(first));
        Assert.Equal("3", Counter("work-item"));
        Assert.Equal("3", Counter("note"));
    }

    [Fact(DisplayName = "A number git brought in above the shared counter raises the counter when the board is verified, and the next number follows it")]
    public void ANumberBroughtInRaisesTheCounter()
    {
        Caches.Install();
        int item = main.CreateItem("First");
        Assert.Equal(1, NewNote(item));

        string pulled = Path.GetDirectoryName(WriteItem(main.Path, "pulled-in", 900))!;   // a pull or a checkout here (or the sync), made without the counter
        Directory.CreateDirectory(Path.Combine(pulled, "notes"));
        File.WriteAllText(Path.Combine(pulled, "notes", "n950.md"), "---\nid: 950\nby: someone\ncreated: 2026-12-01T10:00:00\n---\n# x\n");
        using (IDisposable repo = OpenSpecStoreApi.InRepo(main.Path))
        {
            OpenSpecStoreApi.Verify();
            _ = ItemsCache.Current();   // the board's pass after the look (on the pool in the app)
        }
        Assert.Equal("900", Counter("work-item"));
        Assert.Equal("950", Counter("note"));
        Assert.Equal(901, main.CreateItem("Second"));
        Assert.Equal(951, NewNote(item));
    }

    [Fact(DisplayName = "Two merges at once take their notes' numbers from the shared counter and never share one")]
    public async Task MergesTakeNoteNumbersFromTheCounter()
    {
        Caches.Install();
        int a = main.CreateItem("A"), b = main.CreateItem("B"), c = main.CreateItem("C"), d = main.CreateItem("D");
        SetCounter("note", 700);   // numbers another worktree took through the counter, not on this disk
        (bool Success, string Message, int Id) Merge(int x, int y)
        {
            using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
            return WorkItemsApi.Merge([x, y]);
        }
        var results = await Task.WhenAll(Task.Run(() => Merge(a, b)), Task.Run(() => Merge(c, d)));
        foreach (var r in results) Assert.True(r.Success, r.Message);

        List<int> numbers = [.. results.SelectMany(r => NoteNumbersIn(FolderOf(r.Id)))];
        Assert.Equal(2, numbers.Count);   // one "Merged from" note per merge
        Assert.All(numbers, n => Assert.True(n > 700, $"n{n} was not taken from the counter (700)"));
        Assert.Equal(numbers.Count, numbers.Distinct().Count());
        Assert.Equal(numbers.Max().ToString(System.Globalization.CultureInfo.InvariantCulture), Counter("note"));
    }

    [Fact(DisplayName = "Folding a copy takes the moved note's new number from the shared counter")]
    public void AFoldTakesNoteNumbersFromTheCounter()
    {
        (string keeper, string copy) = OneItemInTwoFolders(keeperNote: "the keeper's", copyNote: "the copy's");
        SetCounter("note", 700);
        using (IDisposable repo = OpenSpecStoreApi.InRepo(main.Path))
        {
            OpenSpecStoreApi.Refresh();
            WorkItemsApi.ResolveDuplicateIds();
        }
        Assert.False(Directory.Exists(copy));
        Assert.Equal([10, 701], NoteNumbersIn(keeper).Order());
        Assert.Equal("701", Counter("note"));
    }

    [Fact(DisplayName = "Without the app's index the allocator scans only the root it is given, by note file names, and no other worktree")]
    public void WithoutAnIndexOnlyThisRootIsScanned()
    {
        Caches.Install();   // installed, but this root's board was never read: no published board to take the numbers from
        WriteNote(main.Path, 7);
        WriteItem(main.Path, "here", 40);
        string theirs = WriteItem(other, "elsewhere", 600);
        using FileStream heldTheirs = HeldBySomeoneElse(theirs);
        using FileStream heldTheirNote = HeldBySomeoneElse(Path.Combine(other, "openspec", "changes", "elsewhere", "notes", "n500.md"));
        using FileStream heldMyNote = HeldBySomeoneElse(Path.Combine(main.Path, "openspec", "changes", "elsewhere", "notes", "n7.md"));   // the name says its number: it is not opened

        Assert.Equal(8, OpenSpecStoreApi.Allocate(main.Path, OpenSpecStoreApi.NoteCounter, OpenSpecStoreApi.MaxNoteNameUnder));
        Assert.Equal(41, OpenSpecStoreApi.Allocate(main.Path, OpenSpecStoreApi.ItemCounter, WorkItems.Queries.MaxIdUnder));
    }

    [Fact(DisplayName = "The notes the board sync writes after a clash take their numbers from the shared counter")]
    public async Task SyncNotesTakeNumbersFromTheCounter()
    {
        string storage = Path.Combine(main.Path + "-sync", "storage"), stateA = Path.Combine(main.Path + "-sync", "A"), stateB = Path.Combine(main.Path + "-sync", "B");
        string a = Path.Combine(other, "openspec", "changes"), b = Changes;   // computer A is the other folder, computer B this repository
        DateTime now = new(2026, 11, 24, 6, 0, 0, DateTimeKind.Utc);
        void Put(string changes, string path, string text)
        {
            string file = Path.Combine(changes, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text);
            File.SetLastWriteTimeUtc(file, now);
        }
        static string Yaml(int id, string title, string? more = null) => $"schema: spec-driven\nskip_specs: true\ncreated: 2026-10-30\nx-rtm:\n  id: {id}\n  title: {title}\n  status: In Progress\n{more}";
        List<int> asked = [];
        async Task Sync(string changes, string state, bool here)
        {
            now = now.AddMinutes(1);
            BoardSync.PublicDTOs.SyncOptions options = new(changes, state, BoardSync.BoardSyncApi.FolderStorage(storage), here ? "B" : "A", () => now)
            {
                NextNoteId = here ? seen => { asked.Add(seen); return OpenSpecStoreApi.Allocate(main.Path, OpenSpecStoreApi.NoteCounter, OpenSpecStoreApi.MaxNoteNameUnder, seen); } : null,
            };
            BoardSync.PublicDTOs.SyncReport report = await BoardSync.BoardSyncApi.Sync(options);
            Assert.True(report.Outcome is BoardSync.PublicDTOs.SyncOutcome.Synced or BoardSync.PublicDTOs.SyncOutcome.NothingToDo, $"{report.Outcome} {report.Message}");
        }
        try
        {
            Directory.Delete(Path.Combine(a, "elsewhere"), recursive: true);
            Put(a, "new-work-item-6/.openspec.yaml", Yaml(33, "Security Alert"));
            Put(a, "new-work-item-6/proposal.md", "# Proposal\n");
            Put(a, "new-work-item-9/.openspec.yaml", Yaml(36, "db lockup incident"));
            Put(a, "new-work-item-9/proposal.md", "# Proposal\n");
            await Sync(a, stateA, here: false);
            await Sync(b, stateB, here: true);

            // A archives #wi33 while B merges it with #wi36: both destinations stay, and a note in each says where the other went
            Directory.CreateDirectory(Path.Combine(a, "archive"));
            Directory.Move(Path.Combine(a, "new-work-item-6"), Path.Combine(a, "archive", "2026-11-25-new-work-item-6"));
            Put(a, "archive/2026-11-25-new-work-item-6/.openspec.yaml", Yaml(33, "Security Alert", "  moved: 2026-11-25\n"));
            await Sync(a, stateA, here: false);
            Directory.Move(Path.Combine(b, "new-work-item-9"), Path.Combine(b, "merge-wi33-wi36"));
            Directory.Delete(Path.Combine(b, "new-work-item-6"), recursive: true);
            Put(b, "merge-wi33-wi36/.openspec.yaml", Yaml(40, "db lockup incident", "  mergedFrom: [33, 36]\n  mergedFolders: [new-work-item-6, new-work-item-9]\n"));
            SetCounter("note", 700);   // numbers taken through the counter elsewhere (the app, an agent) that this disk does not show
            await Sync(b, stateB, here: true);

            List<int> written = [.. Directory.GetFiles(b, "n*.md", SearchOption.AllDirectories).Select(f => int.Parse(Path.GetFileNameWithoutExtension(f)[1..], System.Globalization.CultureInfo.InvariantCulture))];
            Assert.NotEmpty(asked);
            Assert.NotEmpty(written);
            Assert.All(written, n => Assert.True(n > 700, $"the sync's note n{n} did not take its number from the counter (700)"));
            Assert.Equal(written.Count, written.Distinct().Count());
            Assert.Equal(written.Max().ToString(System.Globalization.CultureInfo.InvariantCulture), Counter("note"));
        }
        finally { try { Directory.Delete(main.Path + "-sync", recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }

    private BunitContext NewContext()
    {
        BunitContext ctx = new();
        ctx.Services.AddSingleton<Func<Action, Task>>(pool.Run);   // these tests are of the window's thread never waiting on the disk: the reads run on the pool
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<UiService>();
        ctx.Services.AddRadzenComponents();
        ctx.Services.AddSingleton(new SettingsStore(settingsFile));
        ctx.Services.AddSingleton<Workspace>();
        Workspace workspace = ctx.Services.GetRequiredService<Workspace>();
        Assert.True(workspace.Open(main.Path).Success);
        Assert.True(workspace.Opened.Wait(Wait), "opening did not finish on the pool");   // a project never read shows as loading until the pool has read its board (#wi247 1.43)
        return ctx;
    }

    /// <summary>A lock file of the repository's shared git dir, held as another process holds it while it numbers or writes.</summary>
    private FileStream HoldLock(params string[] under)
    {
        string path = Path.Combine([main.Path, ".git", "rtm", .. under]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    /// <summary>
    /// Raises the event as the window does and says whether its handler gave the thread back while the lock was held. The thread that dispatches the event stands for the
    /// window's: a handler that waits for the lock there holds it until the lock is free or the wait gives up, and Windows calls the window Not Responding.
    /// </summary>
    private static async Task<bool> ReturnsWhileHeld(FileStream held, Func<Task> raise)
    {
        Task<Task> dispatched = Task.Factory.StartNew(raise, CancellationToken.None, TaskCreationOptions.None, TaskScheduler.Default);   // the handler's own task, not unwrapped: its synchronous part is what holds the thread
        bool returned = dispatched.Wait(TimeSpan.FromSeconds(3));
        held.Dispose();   // the other process is done
        Task handler = await dispatched;
        await handler.WaitAsync(Wait);
        return returned;
    }

    [Fact(DisplayName = "New work item in the side menu does not wait on the window's thread for the id lock another process holds")]
    public async Task NewItemDoesNotWaitOnTheWindow()
    {
        await using BunitContext ctx = NewContext();
        IRenderedComponent<SideNav> nav = ctx.Render<SideNav>();
        IElement button = nav.Find("button.nav-new");

        Assert.True(await ReturnsWhileHeld(HoldLock("work-item.lock"), () => button.ClickAsync(new())), "the click waited for the id lock on the window's thread");

        using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
        Assert.Equal(1, Assert.Single(WorkItemsApi.GetAll(includeHidden: true)).Id);   // made once the lock was free
    }

    [Fact(DisplayName = "Leaving a note's editor saves it and makes its checkboxes subtasks without waiting on the window's thread for the folder's write lock")]
    public async Task PromoteSubtasksDoesNotWaitOnTheWindow()
    {
        int item = main.CreateItem("Notes here");
        int note = NewNote(item);
        string folder;
        using (IDisposable repo = OpenSpecStoreApi.InRepo(main.Path))
        {
            Assert.True(NotesApi.SaveBody(note, "Steps:\n\n- [ ] promote me\n").Success);
            folder = Path.GetFileName(WorkItemsApi.Get(item)!.Path);
        }
        await using BunitContext ctx = NewContext();
        IRenderedComponent<NotePage> page = ctx.Render<NotePage>(p => p.Add(c => c.Id, note));
        page.WaitForElement(".note-view", Wait);   // the note is read on the pool (#wi247 1.41)
        await page.InvokeAsync(() => page.Find(".note-view").Click());
        IElement editor = page.Find("textarea.desc-in");

        Assert.True(await ReturnsWhileHeld(HoldLock("locks", folder + ".lock"), () => editor.BlurAsync(new())), "leaving the editor waited for the folder's write lock on the window's thread");

        using IDisposable scope = OpenSpecStoreApi.InRepo(main.Path);
        Assert.Equal(["promote me"], WorkItemsApi.Get(item)!.Subtasks.Select(s => s.Text));
    }

    /// <summary>#wi247 1.40: a work item's notes written as files, the way an agent or git leaves them.</summary>
    private string WriteItemNote(int item, int id, string title)
    {
        using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
        string file = Path.Combine(WorkItemsApi.Get(item)!.Path, "notes", $"n{id}.md");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, $"---\nid: {id}\nby: someone\ncreated: 2026-12-01T10:00:00\n---\n# {title}\n");
        return file;
    }

    [Fact(DisplayName = "An item's notes come from the index when it holds them: its folder is not read from disk again after something moved elsewhere")]
    public void NotesComeFromTheIndex()
    {
        Caches.Install();
        int item = main.CreateItem("Notes here");
        string file = WriteItemNote(item, 1, "First note");
        WriteItemNote(item, 2, "Second note");
        using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
        Assert.Equal(2, NotesCache.Get().Notes.Count);   // the index reads the folder once (the app's start does it on the pool)
        int reads = Notes.NotesModule.FolderReads;
        OpenSpecStoreApi.Refresh();   // the file watcher saw a change somewhere, nobody says where: the index is not "warm" any more

        using FileStream held = new(file, FileMode.Open, FileAccess.Read, FileShare.None);   // opened by another program: reading it would throw
        Assert.Equal(["First note", "Second note"], NotesCache.ForWorkItem(item).Select(n => n.Title).Order());
        Assert.Equal(reads, Notes.NotesModule.FolderReads);   // not read again: the index holds this folder, and its files look the same
    }

    [Fact(DisplayName = "An item's notes that the index does not hold are read, and read again when their files changed")]
    public void NotesTheIndexLacksAreRead()
    {
        Caches.Install();
        int item = main.CreateItem("Notes here");
        WriteItemNote(item, 1, "First note");
        using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
        Assert.Single(NotesCache.Get().Notes);   // the index holds the one note
        WriteItemNote(item, 2, "Second note");   // came with a pull: the index has not seen it
        OpenSpecStoreApi.Refresh();
        Assert.Equal(["First note", "Second note"], NotesCache.ForWorkItem(item).Select(n => n.Title).Order());
    }

    private static async Task<bool> ReturnedWithin(TimeSpan limit, Func<Task> work)
    {
        Task<Task> dispatched = Task.Factory.StartNew(work, CancellationToken.None, TaskCreationOptions.None, TaskScheduler.Default);
        return await Task.WhenAny(dispatched, Task.Delay(limit)) == dispatched;
    }

    [Fact(DisplayName = "The item's page draws its header and the feed's Loading line while its notes are still being read, and the notes follow")]
    public async Task TheItemPageDoesNotWaitForItsNotes()
    {
        int item = main.CreateItem("Item with notes");
        using ManualResetEventSlim release = new(false);
        using ManualResetEventSlim reading = new(false);
        await using BunitContext ctx = NewContext();   // opening reads the notes (the duplicate scan): before the disk turns slow, which is the page's read alone
        PulledNote(item, 1, "A note on disk");
        Caches.S.Notes.Reading = _ => { reading.Set(); release.Wait(Wait); };   // the disk is slow: the read does not come back until the test says so

        IRenderedComponent<WorkItemPage>? page = null;
        bool returned = await ReturnedWithin(TimeSpan.FromSeconds(3), () => { page = ctx.Render<WorkItemPage>(p => p.Add(c => c.Id, item)); return Task.CompletedTask; });
        try
        {
            Assert.True(returned, "the page waited for its notes on the window's thread");
            Assert.True(reading.Wait(Wait), "the notes were never read");
            Assert.Equal($"#wi{item}", page!.Find(".head h2.num").TextContent.Trim());   // the header is there
            Assert.Empty(page!.FindAll("article.wk-note"));
            Assert.NotEmpty(page!.FindAll(".wk-loading"));   // the feed says it is reading
        }
        finally { release.Set(); }
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        await page!.InvokeAsync(() => ui.FilterWorklog(ui.WorklogFilter with { Who = "all" }));   // the note is someone else's: the feed starts on the app's user (#wi215 1.12)
        page!.WaitForAssertion(() => Assert.Contains("A note on disk", page!.Markup), Wait);   // the pool's read arrives and draws (the page's markup is the live one)
        Assert.DoesNotContain("wk-loading", page!.Markup);
    }

    [Fact(DisplayName = "Workspace.Me never waits for git on the window's thread: git's user.name is asked on the pool and kept")]
    public async Task MeDoesNotAskGitOnTheWindow()
    {
        using ManualResetEventSlim release = new(false);
        int asked = 0;
        GitHistory.GitHistoryModule.S.Runner = args =>
        {
            if (args is not ["config", "user.name"]) return (128, "", "fatal: not a git repository");
            Interlocked.Increment(ref asked);
            release.Wait(Wait);   // git is slow
            return (0, "Fake Person\n", "");
        };
        SettingsStore settings = new(settingsFile);
        using Workspace workspace = new(settings, new UiService());
        string? me = null;
        bool returned = await ReturnedWithin(TimeSpan.FromSeconds(3), () => { Assert.True(workspace.Open(main.Path).Success); me = workspace.Me; return Task.CompletedTask; });
        try
        {
            Assert.True(returned, "opening the repository or asking for the user's name waited for git on the window's thread");
            Assert.Equal(Environment.UserName, me);   // until git answers: the system user, as when git has no name
        }
        finally { release.Set(); }

        await workspace.NameResolved.WaitAsync(Wait);
        Assert.Equal("Fake Person", workspace.Me);
        for (int i = 0; i < 5; i++) Assert.Equal("Fake Person", workspace.Me);
        Assert.Equal(1, asked);   // asked once, not on every call
        settings.Update(s => s with { Name = "Typed Name" });
        Assert.Equal("Typed Name", workspace.Me);   // the name in Settings comes first
    }

    // ── #wi247 1.41: the window's thread reads the index's snapshot; files, git and the results file are read on the pool ──

    /// <summary>A note file of the item written the way a pull or an agent leaves it, then the watcher's "something changed, nobody says where".</summary>
    private void PulledNote(int item, int id, string title, string? kind = null)
    {
        string file = WriteItemNote(item, id, title);
        if (kind is not null) File.WriteAllText(file, $"---\nid: {id}\nby: someone\nkind: {kind}\ncreated: 2026-12-01T10:00:00\n---\n# {title}\n");
        using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
        OpenSpecStoreApi.Refresh();
    }

    /// <summary>The notes folders are slow from now on: a read waits until the returned handle is disposed (or the test's wait ends).</summary>
    private static IDisposable SlowNotesDisk()
    {
        ManualResetEventSlim release = new(false);
        Caches.S.Notes.Reading = _ => release.Wait(Wait);
        return new Released(release);
    }

    private sealed class Released(ManualResetEventSlim release) : IDisposable
    {
        public void Dispose() { Caches.S.Notes.Reading = null; release.Set(); }
    }

    private static async Task Eventually(Func<bool> done, int ms = 10_000)
    {
        for (int i = 0; i < ms / 50 && !done(); i++) await Task.Delay(50);
    }

    [Fact(DisplayName = "After an outside change the notes index answers at once with what it holds, and stamps and reads the folders in the background")]
    public async Task NotesServeTheSnapshotAfterAnOutsideChange()
    {
        Caches.Install();
        int item = main.CreateItem("Notes here");
        WriteItemNote(item, 1, "First note");
        using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
        Assert.Single(NotesCache.Get().Notes);   // the index holds the one note
        PulledNote(item, 2, "Second note");

        int count = -1;
        bool returned;
        using (SlowNotesDisk()) returned = await ReturnedWithin(TimeSpan.FromSeconds(3), () => { count = NotesCache.Get().Notes.Count; return Task.CompletedTask; });
        Assert.True(returned, "NotesCache.Get stamped and read every notes folder on the asking thread after an outside change");
        Assert.Equal(1, count);   // the last snapshot
        await Eventually(() => NotesCache.Get().Notes.Count == 2);
        Assert.Equal(2, NotesCache.Get().Notes.Count);   // the background pass brought the pulled note
    }

    [Fact(DisplayName = "The open bugs the cards count come from the notes index's snapshot: the window's thread never reads a notes folder for them")]
    public async Task OpenBugsReadNoFolderOnTheWindow()
    {
        Caches.Install();
        int item = main.CreateItem("Buggy");
        PulledNote(item, 1, "It breaks", "bug");
        using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);

        bool returned;
        using (SlowNotesDisk()) returned = await ReturnedWithin(TimeSpan.FromSeconds(3), () => { _ = TaskManager.Helpers.SubtaskTally.OpenBugs(); return Task.CompletedTask; });
        Assert.True(returned, "counting the open bugs read the notes folders on the window's thread");
        await Eventually(() => TaskManager.Helpers.SubtaskTally.OpenBugs().GetValueOrDefault(item) == 1);
        Assert.Equal(1, TaskManager.Helpers.SubtaskTally.OpenBugs().GetValueOrDefault(item));   // the index was built on the pool and the count follows
    }

    [Fact(DisplayName = "Show all hidden does not read the notes on the window's thread")]
    public async Task ShowAllHiddenDoesNotReadNotesOnTheWindow()
    {
        Caches.Install();
        int item = main.CreateItem("Notes here");
        SettingsStore settings = new(settingsFile);
        using Workspace workspace = new(settings, new UiService());
        Assert.True(workspace.Open(main.Path).Success);
        PulledNote(item, 1, "Pulled");

        bool returned;
        using (SlowNotesDisk()) returned = await ReturnedWithin(TimeSpan.FromSeconds(3), () => { workspace.ShowAllHidden(); return Task.CompletedTask; });
        Assert.True(returned, "Show all hidden read the notes folders on the window's thread");
        Assert.True(await workspace.DrainAsync(Wait));
    }

    [Fact(DisplayName = "Examining an item counts its notes on the pool: the side menu's thread does not wait for its notes folder")]
    public async Task ExamineDoesNotWaitForTheNotes()
    {
        Caches.Install();
        int item = main.CreateItem("Examined");
        WriteItemNote(item, 1, "A note");
        await using BunitContext ctx = NewContext();
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        IRenderedComponent<TaskManager.Components.Shared.ExaminePanel> panel = ctx.Render<TaskManager.Components.Shared.ExaminePanel>();
        PulledNote(item, 2, "Another note");

        bool returned;
        using (SlowNotesDisk()) returned = await ReturnedWithin(TimeSpan.FromSeconds(3), () => { ui.Examine((main.Path, item)); return Task.CompletedTask; });
        Assert.True(returned, "examining read the item's notes folder on the window's thread");
        panel.WaitForAssertion(() => Assert.Equal("2", panel.Find(".ex-line[data-line=notes] b").TextContent.Trim()), Wait);
    }

    [Fact(DisplayName = "A note's page draws while the notes are being read, and the note follows")]
    public async Task NotePageDoesNotWaitForTheNotes()
    {
        Caches.Install();
        int item = main.CreateItem("Notes here");
        int note = NewNote(item);
        await using BunitContext ctx = NewContext();
        PulledNote(item, note + 1, "Pulled in");

        IRenderedComponent<NotePage>? page = null;
        bool returned;
        using (SlowNotesDisk()) returned = await ReturnedWithin(TimeSpan.FromSeconds(3), () => { page = ctx.Render<NotePage>(p => p.Add(c => c.Id, note)); return Task.CompletedTask; });
        Assert.True(returned, "the note's page read the notes on the window's thread");
        page!.WaitForAssertion(() => Assert.Equal($"#n{note}", page!.Find(".head h2.num").TextContent.Trim()), Wait);
    }

    /// <summary>git that answers "this is a repository" at once and is slow, until released, for the commands <paramref name="slow"/> picks.</summary>
    private ManualResetEventSlim SlowGit(Func<string[], bool> slow)
    {
        ManualResetEventSlim release = new(false);
        string top = main.Path;
        GitHistory.GitHistoryModule.S.Runner = args =>
        {
            if (args.Contains("--show-toplevel")) return (0, top + "\n", "");
            if (slow(args)) { release.Wait(Wait); return (0, "", ""); }
            return args.Length > 0 && args[0] is "log" or "status" or "--no-optional-locks" ? (0, "", "") : (128, "", "fatal: not now");
        };
        return release;
    }

    [Fact(DisplayName = "An item's page does not ask git on the window's thread for its last commit or uncommitted mark")]
    public async Task TheItemPageDoesNotAskGitOnTheWindow()
    {
        Caches.Install();
        int item = main.CreateItem("Committed or not");
        bool slow = false;
        using ManualResetEventSlim release = SlowGit(args => Volatile.Read(ref slow) && args.Contains("status"));
        await using BunitContext ctx = NewContext();
        Volatile.Write(ref slow, true);   // git status (the uncommitted set, asked first by the item's page) is slow from here

        IRenderedComponent<WorkItemPage>? page = null;
        bool returned = await ReturnedWithin(TimeSpan.FromSeconds(3), () => { page = ctx.Render<WorkItemPage>(p => p.Add(c => c.Id, item)); return Task.CompletedTask; });
        release.Set();
        Assert.True(returned, "the item's page waited for git on the window's thread");
        Assert.Equal($"#wi{item}", page!.Find(".head h2.num").TextContent.Trim());
    }

    [Fact(DisplayName = "Opening the contributor picker does not ask git for every author on the window's thread")]
    public async Task TheContributorPickerDoesNotAskGitOnTheWindow()
    {
        Caches.Install();
        int item = main.CreateItem("Who did it");
        bool slow = false;
        using ManualResetEventSlim release = SlowGit(args => Volatile.Read(ref slow) && args.Contains("--all"));
        await using BunitContext ctx = NewContext();
        // #wi252: the contributors are in the side menu's Details section, drawn there from the page
        ctx.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo($"item/{item}");
        ctx.Services.GetRequiredService<UiService>().SetMenuExpanded(true);
        IRenderedComponent<SideNav> nav = ctx.Render<SideNav>();
        IRenderedComponent<WorkItemPage> page = ctx.Render<WorkItemPage>(p => p.Add(c => c.Id, item));
        Volatile.Write(ref slow, true);   // git log --all (every author) is slow from here
        IElement picker = nav.WaitForElement("button[aria-label='Add a contributor']", Wait);

        bool returned = await ReturnedWithin(TimeSpan.FromSeconds(3), () => picker.ClickAsync(new()));
        release.Set();
        Assert.True(returned, "opening the contributor picker waited for git on the window's thread");
    }

    [Fact(DisplayName = "A feed whose read failed says so instead of Loading")]
    public async Task AFailedFeedReadSaysSo()
    {
        Caches.Install();
        int item = main.CreateItem("Unreadable");
        WriteItemNote(item, 1, "A note");
        await using BunitContext ctx = NewContext();
        PulledNote(item, 2, "Another");
        Caches.S.Notes.Reading = _ => throw new IOException("The disk went away");
        try
        {
            IRenderedComponent<WorkItemPage> page = ctx.Render<WorkItemPage>(p => p.Add(c => c.Id, item));
            page.WaitForAssertion(() => Assert.DoesNotContain("wk-loading", page.Markup), Wait);
            Assert.Contains("The disk went away", page.Find(".wk-error").TextContent);
        }
        finally { Caches.S.Notes.Reading = null; }
    }

    /// <summary>A page that shows one value read on the pool, and writes it with the page's own optimistic show.</summary>
    public sealed class ReadingPage : TaskManager.Components.RepoPage
    {
        public Func<string> Read = () => "";
        public string Shown = "";
        protected override void Load() => ReadOnPool(Read, v => Shown = v);
        public void Reload() => Refresh();
        public Task Save(string text, Func<(bool, string)> write) => RunInBackground(write, () => Shown = text);
        protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder b) => b.AddContent(0, Shown);
    }

    [Fact(DisplayName = "A pool read that began before the page's own save does not put the old text back when it lands")]
    public async Task AReadOlderThanTheSaveIsDropped()
    {
        await using BunitContext ctx = NewContext();
        string disk = "old";
        IRenderedComponent<ReadingPage> page = ctx.Render<ReadingPage>();
        page.Instance.Read = () => Volatile.Read(ref disk);
        await page.InvokeAsync(page.Instance.Reload);
        page.WaitForAssertion(() => Assert.Equal("old", page.Instance.Shown), Wait);

        using ManualResetEventSlim reading = new(false), release = new(false);
        page.Instance.Read = () => { string seen = Volatile.Read(ref disk); reading.Set(); release.Wait(Wait); return seen; };   // a reload (another page's write, the watcher) reads the old text, slowly
        await page.InvokeAsync(page.Instance.Reload);
        Assert.True(reading.Wait(Wait));
        page.Instance.Read = () => Volatile.Read(ref disk);
        await page.InvokeAsync(() => page.Instance.Save("new", () => { Volatile.Write(ref disk, "new"); return (true, ""); }));
        Assert.Equal("new", page.Instance.Shown);

        release.Set();   // the old read lands after the save
        await pool.IdleAsync();   // the old read has ended and asked the page to take it in
        await page.InvokeAsync(() => { });   // the page has dealt with that
        Assert.Equal("new", page.Instance.Shown);
    }

    /// <summary>A clock moved by hand; the watchdog's timer ticks when the test says.</summary>
    private sealed class HandClock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public TimerCallback? Tick;
        public override DateTimeOffset GetUtcNow() => Now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) { Tick = callback; return new Still(); }
        public void Advance(TimeSpan by) { Now += by; Tick?.Invoke(null); }
        private sealed class Still : ITimer { public bool Change(TimeSpan dueTime, TimeSpan period) => true; public void Dispose() { } public ValueTask DisposeAsync() => default; }
    }

    [Fact(DisplayName = "A window that has not answered for 2 s is warned of once with its thread's top frames; the dump still waits for 30 s")]
    public void TheWatchdogWarnsAtTwoSeconds()
    {
        HandClock clock = new();
        List<Action> pings = [];
        List<string> warnings = [], freezes = [];
        int dumps = 0;
        using TaskManager.Helpers.UiWatchdog dog = new(clock, pings.Add, freezes.Add, () => { dumps++; return "hang.dmp"; }, null, warnings.Add,
            thread => $"Notes.Commands.Create < Worklog.AddNote (thread {thread})");
        dog.Start();
        pings[0]();   // answered: this thread is the window's
        clock.Advance(TimeSpan.FromSeconds(1));   // the next ping goes out and is not answered
        Assert.Equal(2, pings.Count);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Empty(warnings);   // 1 s: nothing yet

        clock.Advance(TimeSpan.FromSeconds(1));   // 2 s
        Assert.Equal($"The window has not answered for 2 s; its thread is in Notes.Commands.Create < Worklog.AddNote (thread {Environment.CurrentManagedThreadId})", Assert.Single(warnings));
        Assert.Equal(0, dumps);

        for (int i = 0; i < 27; i++) clock.Advance(TimeSpan.FromSeconds(1));   // 29 s
        Assert.Single(warnings);
        Assert.Equal(0, dumps);
        clock.Advance(TimeSpan.FromSeconds(1));   // 30 s
        Assert.Equal(1, dumps);
        Assert.StartsWith("The window has not answered for 30 s", Assert.Single(freezes));
        Assert.Equal(2, pings.Count);   // one ping waits at a time

        pings[1]();   // it answers again: the next stall is warned of again
        clock.Advance(TimeSpan.FromSeconds(1));
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(2, warnings.Count);
    }

    // ── #wi247 1.42 (plan single-writer-index C2, second slice): the board, the opening, git and the links read the index; files and git are read on the pool ──

    /// <summary>The change folders are slow from now on: a read waits until the returned handle is disposed (or the test's wait ends).</summary>
    private static IDisposable SlowItemsDisk()
    {
        ManualResetEventSlim release = new(false);
        Caches.S.Items.Reading = _ => release.Wait(Wait);
        return new ReleasedItems(release);
    }

    private sealed class ReleasedItems(ManualResetEventSlim release) : IDisposable
    {
        public void Dispose() { Caches.S.Items.Reading = null; release.Set(); }
    }

    /// <summary>A change folder written the way a pull leaves it, then the watcher's "something changed, nobody says where".</summary>
    private void PulledItem(string folder, int id)
    {
        WriteItem(main.Path, folder, id);
        using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
        OpenSpecStoreApi.Refresh();
    }

    [Fact(DisplayName = "After an outside change the board answers at once with what it holds, and reads the change folders in the background")]
    public async Task TheBoardServesTheSnapshotAfterAnOutsideChange()
    {
        Caches.Install();
        main.CreateItem("Here before");
        using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
        Assert.Single(ItemsCache.Current().Items);   // the index holds the one item (the app's start or the module's read builds it, on the pool)
        PulledItem("pulled-in", 40);

        int count = -1;
        bool returned;
        using (SlowItemsDisk()) returned = await ReturnedWithin(TimeSpan.FromSeconds(3), () => { count = ItemsCache.All().Count; _ = ItemsCache.Get(1); return Task.CompletedTask; });
        Assert.True(returned, "ItemsCache.All/Get read the change folders on the asking thread after an outside change");
        Assert.Equal(1, count);   // the last snapshot
        await Eventually(() => ItemsCache.All().Count == 2);
        Assert.Equal(2, ItemsCache.All().Count);   // the background pass brought the pulled item
    }

    [Fact(DisplayName = "An item's page draws after a pull without reading a change folder on the window's thread, and the pulled item follows")]
    public async Task TheItemPageDoesNotReadTheBoardOnTheWindow()
    {
        Caches.Install();
        int item = main.CreateItem("Waits on the pulled one");
        await using BunitContext ctx = NewContext();
        PulledItem("pulled-in", 40);

        IRenderedComponent<WorkItemPage>? page = null;
        bool returned;
        using (SlowItemsDisk()) returned = await ReturnedWithin(TimeSpan.FromSeconds(3), () => { page = ctx.Render<WorkItemPage>(p => p.Add(c => c.Id, item)); return Task.CompletedTask; });
        Assert.True(returned, "the item's page read the change folders on the window's thread after a pull");
        Assert.Equal($"#wi{item}", page!.Find(".head h2.num").TextContent.Trim());
        await Eventually(() => { using IDisposable r = OpenSpecStoreApi.InRepo(main.Path); return ItemsCache.Get(40) is not null; });
        using IDisposable scope = OpenSpecStoreApi.InRepo(main.Path);
        Assert.NotNull(ItemsCache.Get(40));
    }

    [Fact(DisplayName = "The board page draws after a pull without reading a change folder on the window's thread")]
    public async Task TheBoardPageDoesNotReadTheBoardOnTheWindow()
    {
        Caches.Install();
        main.CreateItem("On the board");
        await using BunitContext ctx = NewContext();
        IRenderedComponent<TaskManager.Components.Pages.BoardPage> page = ctx.Render<TaskManager.Components.Pages.BoardPage>();
        PulledItem("pulled-in", 40);

        bool returned;
        using (SlowItemsDisk()) returned = await ReturnedWithin(TimeSpan.FromSeconds(3), () => page.InvokeAsync(() => ctx.Services.GetRequiredService<Workspace>().Notify()));
        Assert.True(returned, "the board page read the change folders on the window's thread after a pull");
        page.WaitForAssertion(() => Assert.Contains("data-id=\"40\"", page.Markup), Wait);   // the background pass lands and the board draws it
    }

    [Fact(DisplayName = "Opening a repository returns before the duplicate scan reads the notes folders; the repair lands after")]
    public async Task OpeningDoesNotWaitForTheDuplicateScan()
    {
        Caches.Install();
        int first = main.CreateItem("First"), second = main.CreateItem("Second");
        WriteItemNote(first, 7, "One seven");
        WriteItemNote(second, 7, "Another seven");   // a merge left the same number on both sides
        SettingsStore settings = new(settingsFile);
        using Workspace workspace = new(settings, new UiService());

        bool returned;
        using (SlowNotesDisk()) returned = await ReturnedWithin(TimeSpan.FromSeconds(3), () => { Assert.True(workspace.Open(main.Path).Success); return Task.CompletedTask; });
        Assert.True(returned, "opening the repository waited for the duplicate scan of every notes folder");
        await workspace.Resolved.WaitAsync(Wait);
        using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
        List<int> ids = [.. NotesCache.Current().Notes.Select(n => n.Id)];
        Assert.Equal(2, ids.Count);
        Assert.Equal(2, ids.Distinct().Count());   // the scan renumbered one, on the pool
    }

    [Fact(DisplayName = "A slow git command for one cached history value does not hold up a reader of another")]
    public async Task ASlowGitCommandHoldsNoOtherReader()
    {
        Caches.Install();
        using ManualResetEventSlim release = new(false), started = new(false);
        string top = main.Path;
        GitHistory.GitHistoryModule.S.Runner = args =>
        {
            if (args.Contains("--show-toplevel")) return (0, top + "\n", "");
            if (args.Contains("--all")) { started.Set(); release.Wait(Wait); }   // every author: slow
            return (0, "", "");
        };
        GitHistory.GitHistoryApi.Configure(main.Path);
        Task people = Task.Run(() => { _ = GitCache.People(); });
        try
        {
            Assert.True(started.Wait(Wait), "git log --all was never asked");
            bool returned = await ReturnedWithin(TimeSpan.FromSeconds(3), () => { _ = GitCache.Log(); _ = GitCache.Changes(); return Task.CompletedTask; });
            Assert.True(returned, "reading the commit log waited for another value's git command (the cache's lock was held while git ran)");
        }
        finally { release.Set(); }
        await people.WaitAsync(Wait);
    }

    [Fact(DisplayName = "git's user.name is asked again when git's config moved, not on every git change")]
    public async Task GitConfigIsAskedOnlyWhenItMoved()
    {
        int asked = 0;
        string top = main.Path;
        GitHistory.GitHistoryModule.S.Runner = args =>
        {
            if (args is ["config", "user.name"]) { int n = Interlocked.Increment(ref asked); return (0, $"Person {n}\n", ""); }
            if (args.Contains("--show-toplevel")) return (0, top + "\n", "");
            return (0, "", "");
        };
        string config = Path.Combine(main.Path, ".git", "config");
        File.WriteAllText(config, "[core]\n");
        SettingsStore settings = new(settingsFile);
        using Workspace workspace = new(settings, new UiService());
        Assert.True(workspace.Open(main.Path).Success);
        await workspace.NameResolved.WaitAsync(Wait);
        Assert.Equal("Person 1", workspace.Me);

        using (GitHistory.GitHistoryApi.InRepo(main.Path))
            for (int i = 0; i < 5; i++) { GitHistory.GitHistoryApi.RaiseChanged(); await workspace.NameResolved.WaitAsync(Wait); }   // a commit, the uncommitted set's own refresh, a stage...
        Assert.Equal(1, Volatile.Read(ref asked));

        File.WriteAllText(config, "[core]\n[user]\n\tname = Person 2\n");   // the config moved (a new user.name)
        File.SetLastWriteTimeUtc(config, DateTime.UtcNow.AddMinutes(1));
        using (GitHistory.GitHistoryApi.InRepo(main.Path)) GitHistory.GitHistoryApi.RaiseChanged();
        await workspace.NameResolved.WaitAsync(Wait);
        Assert.Equal(2, Volatile.Read(ref asked));
        Assert.Equal("Person 2", workspace.Me);
    }

    [Fact(DisplayName = "Linking the references of a text on the window's thread reads no note and checks no document file; what it lacks follows")]
    public async Task LinksComeFromTheIndex()
    {
        Caches.Install();
        int item = main.CreateItem("Linked");
        WriteItemNote(item, 1, "First note");
        File.WriteAllText(Path.Combine(main.Path, "guide.md"), "# Guide\n");
        using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
        Assert.Single(NotesCache.Get().Notes);
        PulledNote(item, 2, "Pulled note");
        const string text = "see #n1, #n2, #wi1 and [[guide]]";

        string html = "";
        bool returned;
        using (SlowNotesDisk()) returned = await ReturnedWithin(TimeSpan.FromSeconds(3), () => { html = TaskManager.Helpers.Ui.Markdown(text, main.Path).Value; return Task.CompletedTask; });
        Assert.True(returned, "linking the references read the notes folders on the asking thread");
        Assert.Contains("href=\"note/1\"", html);   // from the index
        await Eventually(() => TaskManager.Helpers.Ui.Markdown(text, main.Path).Value is var h && h.Contains("href=\"note/2\"") && h.Contains("<span class=\"wl\">guide</span>"));
        html = TaskManager.Helpers.Ui.Markdown(text, main.Path).Value;
        Assert.Contains("href=\"note/2\"", html);   // the pulled note, once the pool brought it in
        Assert.Contains("href=\"item/1\"", html);
        Assert.Contains("<span class=\"wl\">guide</span>", html);   // the document, from a listing made on the pool
    }

    // ── #wi247 1.43: opening asks git, writes the guide and runs the first pass on the pool; the board reads config.yaml and the status log from a snapshot ──

    /// <summary>git answered by the test: --show-toplevel names <paramref name="top"/>, check-ignore says "not ignored", a command <paramref name="slow"/> says yes to waits for <paramref name="release"/>; every command is kept in <paramref name="asked"/>.</summary>
    private static void FakeGit(string top, System.Collections.Concurrent.ConcurrentQueue<string> asked, Func<string[], bool>? slow = null, ManualResetEventSlim? release = null)
    {
        GitHistory.GitHistoryModule.S.Runner = args =>
        {
            asked.Enqueue(string.Join(' ', args));
            if (slow?.Invoke(args) == true) release!.Wait(Wait);
            if (args.Contains("--show-toplevel")) return (0, top + "\n", "");
            if (args is ["check-ignore", ..]) return (1, "", "");
            return (0, "", "");
        };
    }

    private static bool AsksMerge(string command) => command.Contains("MERGE_HEAD") || command.StartsWith("ls-files -u", StringComparison.Ordinal);

    [Fact(DisplayName = "Opening a repository returns before git is asked about ignored worklogs or an open merge and before the agent guide is written; they follow on the pool")]
    public async Task OpeningAsksGitOnThePool()
    {
        File.WriteAllText(Path.Combine(main.Path, ".git", "MERGE_HEAD"), new string('a', 40) + "\n");   // a merge left open before the app started
        System.Collections.Concurrent.ConcurrentQueue<string> asked = new();
        using ManualResetEventSlim release = new(false);
        FakeGit(main.Path, asked, args => args is ["check-ignore", ..] || AsksMerge(string.Join(' ', args)), release);
        SettingsStore settings = new(settingsFile);
        using Workspace workspace = new(settings, new UiService());
        string guide = Path.Combine(main.Path, "openspec", "REPO-TASKS.md");

        bool returned;
        try { returned = await ReturnedWithin(TimeSpan.FromSeconds(3), () => { Assert.True(workspace.Open(main.Path).Success); return Task.CompletedTask; }); }
        finally { release.Set(); }
        Assert.True(returned, "opening the repository waited on the window's thread for git (check-ignore or the unmerged files)");
        await Eventually(() => asked.Any(a => a.StartsWith("check-ignore", StringComparison.Ordinal)) && asked.Any(a => a.StartsWith("ls-files -u", StringComparison.Ordinal)) && File.Exists(guide));
        Assert.Contains(asked, a => a.StartsWith("check-ignore", StringComparison.Ordinal));   // worklog tracking, on the pool
        Assert.Contains(asked, a => a.StartsWith("ls-files -u", StringComparison.Ordinal));   // the open merge's files, on the pool
        Assert.True(File.Exists(guide));   // the agent guide, written on the pool
    }

    [Fact(DisplayName = "Opening a project never read before returns before its first board pass; the board lands after")]
    public async Task OpeningDoesNotRunTheFirstPassInline()
    {
        Caches.Install();
        WriteItem(main.Path, "on-disk", 30);   // on disk, never read by the app
        SettingsStore settings = new(settingsFile);
        using Workspace workspace = new(settings, new UiService());

        bool returned;
        using (SlowItemsDisk()) returned = await ReturnedWithin(TimeSpan.FromSeconds(3), () => { Assert.True(workspace.Open(main.Path).Success); return Task.CompletedTask; });
        Assert.True(returned, "opening the repository read its change folders (the first board pass) on the window's thread");
        await Eventually(() => { using IDisposable r = OpenSpecStoreApi.InRepo(main.Path); return ItemsCache.LastSeen() is { Items.Count: 1 }; });
        using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
        Assert.Equal(30, Assert.Single(ItemsCache.LastSeen()!.Items).Id);
    }

    [Fact(DisplayName = "The board page draws after config.yaml changed outside without reading it on the window's thread; the new status lands after")]
    public async Task TheBoardPageDoesNotReadTheConfigOnTheWindow()
    {
        Caches.Install();
        main.CreateItem("On the board");
        await using BunitContext ctx = NewContext();
        Workspace workspace = ctx.Services.GetRequiredService<Workspace>();
        IRenderedComponent<TaskManager.Components.Pages.BoardPage> page = ctx.Render<TaskManager.Components.Pages.BoardPage>();
        page.WaitForAssertion(() => Assert.Contains("data-id=\"1\"", page.Markup), Wait);
        File.WriteAllText(Path.Combine(main.Path, "openspec", "config.yaml"), "schema: spec-driven\nx-rtm:\n  statuses: [Backlog, In Progress, Testing, Completed]\n");   // a pull brought a new status
        string pulled = WriteItem(main.Path, "pulled-in", 40);   // and an item in it (a column empty in every project is not drawn)
        File.WriteAllText(pulled, File.ReadAllText(pulled).Replace("status: Backlog", "status: Testing"));
        using (IDisposable r = OpenSpecStoreApi.InRepo(main.Path)) OpenSpecStoreApi.Refresh();

        using ManualResetEventSlim release = new(false);
        OpenSpecStore.OpenSpecStoreModule.State.ConfigReading = _ => release.Wait(Wait);   // config.yaml is slow from now on
        bool returned;
        try { returned = await ReturnedWithin(TimeSpan.FromSeconds(3), () => page.InvokeAsync(() => workspace.Notify())); }
        finally { OpenSpecStore.OpenSpecStoreModule.State.ConfigReading = null; release.Set(); }
        Assert.True(returned, "the board page read config.yaml on the window's thread after a pull");
        page.WaitForAssertion(() => Assert.Contains("Testing", page.Markup), Wait);   // read on the pool, then drawn
    }

    [Fact(DisplayName = "The status log is read again only when its file changed")]
    public void TheStatusLogIsKeptUntilItChanges()
    {
        main.CreateItem("Here");
        using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
        WorkItemsApi.LogStatusMerge(WorkItemsApi.NewStatusEventId(), "Doing", ["In Progress", "Blocked"], ["In Progress", "Blocked"]);
        string log = Path.Combine(main.Path, "openspec", "changes", "events.log");
        File.WriteAllText(log, File.ReadAllText(log));   // as a pull leaves it: not the text the app wrote, so the store opens it
        File.SetLastWriteTimeUtc(log, DateTime.UtcNow.AddMinutes(-1));
        Assert.Single(WorkItemsApi.GetStatusEvents());
        List<string> opened = [];
        OpenSpecStore.OpenSpecStoreModule.State.ReadLog = opened;
        try
        {
            for (int i = 0; i < 3; i++) Assert.Single(WorkItemsApi.GetStatusEvents());
            Assert.DoesNotContain(opened, p => p.Equals(log, StringComparison.OrdinalIgnoreCase));
            WorkItemsApi.LogStatusUnmerge(WorkItemsApi.NewStatusEventId(), "Doing");   // the file changed
            Assert.Equal(2, WorkItemsApi.GetStatusEvents().Count);
        }
        finally { OpenSpecStore.OpenSpecStoreModule.State.ReadLog = null; }
    }

    [Fact(DisplayName = "The history, log and people of a folder with no .git of its own ask git nothing")]
    public void NoGitForAFolderThatIsNoRepository()
    {
        Caches.Install();
        using DemoRepo inner = new();   // no .git of its own (a project folder inside another repository, or in none)
        System.Collections.Concurrent.ConcurrentQueue<string> asked = new();
        FakeGit(main.Path, asked);   // git, asked, would name the repository above
        GitHistory.GitHistoryApi.Configure(inner.Path);
        using (GitHistory.GitHistoryApi.InRepo(inner.Path))
            for (int i = 0; i < 3; i++) { _ = GitCache.Changes(); _ = GitCache.Log(); _ = GitCache.People(); }
        Assert.Empty(asked);
    }

    [Fact(DisplayName = "git's unmerged files are asked only while a merge is open, not on every git change")]
    public async Task UnmergedFilesOnlyWhileAMergeIsOpen()
    {
        System.Collections.Concurrent.ConcurrentQueue<string> asked = new();
        FakeGit(main.Path, asked);
        SettingsStore settings = new(settingsFile);
        using Workspace workspace = new(settings, new UiService());
        Assert.True(workspace.Open(main.Path).Success);
        await Eventually(() => asked.Any(a => a.StartsWith("check-ignore", StringComparison.Ordinal)));   // the opening's git questions were asked
        await workspace.Resolved.WaitAsync(Wait);
        int before = asked.Count(AsksMerge);

        using (GitHistory.GitHistoryApi.InRepo(main.Path))
            for (int i = 0; i < 5; i++) GitHistory.GitHistoryApi.RaiseChanged();   // a commit, a stage, a checkout...
        Assert.Equal(before, asked.Count(AsksMerge));

        File.WriteAllText(Path.Combine(main.Path, ".git", "MERGE_HEAD"), new string('a', 40) + "\n");   // a pull stopped on a conflict
        using (GitHistory.GitHistoryApi.InRepo(main.Path)) GitHistory.GitHistoryApi.RaiseChanged();
        await Eventually(() => asked.Any(a => a.StartsWith("ls-files -u", StringComparison.Ordinal)));
        Assert.Contains(asked, a => a.StartsWith("ls-files -u", StringComparison.Ordinal));
    }

    // ── #wi247 1.44: the settings path ──

    [Fact(DisplayName = "Settings changed from 8 threads at once (Update, UpdateSoon, SaveBoardSoon) lose no change, in memory or in the file")]
    public void SettingsUpdatesFromManyThreadsLoseNothing()
    {
        SettingsStore settings = new(settingsFile);
        const int threads = 8, each = 60;
        using Barrier start = new(threads);
        Thread[] all = [.. Enumerable.Range(0, threads).Select(t => new Thread(() =>
        {
            start.SignalAndWait();
            for (int i = 0; i < each; i++)
            {
                string key = $"t{t}-{i}";
                switch (i % 3)
                {
                    case 0: settings.Update(s => s with { HiddenProjects = [.. s.HiddenProjects ?? [], key] }); break;
                    case 1: settings.UpdateSoon(s => s with { HiddenProjects = [.. s.HiddenProjects ?? [], key] }); break;
                    default: settings.SaveBoardSoon(Path.Combine(main.Path, key), new BoardOptions(), TimeProvider.System, pause: 1); break;
                }
            }
        }))];
        foreach (Thread t in all) t.Start();
        foreach (Thread t in all) Assert.True(t.Join(Wait));
        settings.Flush();

        int lists = threads * Enumerable.Range(0, each).Count(i => i % 3 != 2), boards = threads * Enumerable.Range(0, each).Count(i => i % 3 == 2);
        Assert.Equal(lists, settings.Current.HiddenProjects!.Distinct().Count());
        Assert.Equal(boards, settings.Current.Boards!.Count);
        AppSettings saved = new SettingsStore(settingsFile).Current;   // what the file holds
        Assert.Equal(lists, saved.HiddenProjects!.Distinct().Count());
        Assert.Equal(boards, saved.Boards!.Count);
    }

    [Fact(DisplayName = "A settings change returns at once while config.yaml is slow: the guides follow the plans folder on the pool")]
    public async Task ASettingsChangeDoesNotReadTheConfigOnTheWindow()
    {
        SettingsStore settings = new(settingsFile);
        using Workspace workspace = new(settings, new UiService());
        Assert.True(workspace.Open(main.Path).Success);
        await workspace.Opened.WaitAsync(Wait);
        string guide =Path.Combine(main.Path, "openspec", "REPO-TASKS.md");
        Assert.True(File.Exists(guide));

        File.WriteAllText(Path.Combine(main.Path, "openspec", "config.yaml"), "schema: spec-driven\nx-rtm:\n  plansDir: Docs/plans\n");   // a pull moved the plans folder
        using (IDisposable r = OpenSpecStoreApi.InRepo(main.Path)) OpenSpecStoreApi.Refresh();
        int changed = 0;
        workspace.Changed += () => Interlocked.Increment(ref changed);
        using ManualResetEventSlim release = new(false);
        OpenSpecStore.OpenSpecStoreModule.State.ConfigReading = _ => release.Wait(Wait);   // config.yaml is slow from now on
        bool returned;
        try { returned = await ReturnedWithin(TimeSpan.FromSeconds(3), () => { settings.Update(s => s with { Theme = "dark" }); return Task.CompletedTask; }); }
        finally { OpenSpecStore.OpenSpecStoreModule.State.ConfigReading = null; release.Set(); }
        Assert.True(returned, "a settings change read config.yaml (or rewrote the guides) on the caller's thread");
        await Eventually(() => File.ReadAllText(guide).Contains("plans=Docs/plans", StringComparison.Ordinal));
        Assert.Contains("plans=Docs/plans", File.ReadAllText(guide));   // rewritten on the pool
        await Eventually(() => Volatile.Read(ref changed) > 0);
        Assert.True(Volatile.Read(ref changed) > 0, "the pages were not told when the guides landed");
    }

    [Fact(DisplayName = "Registering the start's project returns before the settings file is written; it is written right after, on the pool")]
    public void RegisterDoesNotWriteTheSettingsOnTheWindow()
    {
        HandClock clock = new();
        SettingsStore settings = new(settingsFile) { Time = clock };
        using Workspace workspace = new(settings, new UiService());
        Assert.True(workspace.Register(main.Path).Success);
        Assert.False(File.Exists(settingsFile), "Register wrote the settings file on the caller's thread");
        Assert.Equal(0, settings.Writes);
        Assert.Equal(SettingsStore.Key(main.Path), SettingsStore.Key(settings.Current.LastRepo!));   // known at once

        clock.Advance(TimeSpan.Zero);   // the pool's turn
        Assert.Equal(1, settings.Writes);
        Assert.Equal(SettingsStore.Key(main.Path), SettingsStore.Key(new SettingsStore(settingsFile).Current.LastRepo!));
    }

    [Fact(DisplayName = "The sides of a conflict find git's state files from the git dir found once, without asking git for their paths")]
    public void ConflictSidesDoNotAskGitForItsPaths()
    {
        System.Collections.Concurrent.ConcurrentQueue<string> asked = new();
        FakeGit(main.Path, asked);
        File.WriteAllText(Path.Combine(main.Path, ".git", "MERGE_HEAD"), new string('a', 40) + "\n");   // a merge is open
        GitHistory.GitHistoryApi.Configure(main.Path);
        using (GitHistory.GitHistoryApi.InRepo(main.Path))
            for (int i = 0; i < 3; i++) _ = GitHistory.GitHistoryApi.ConflictSides("openspec/changes/x/notes/n1.md", "<<<<<<< HEAD\na\n=======\nb\n>>>>>>> theirs\n");
        Assert.Contains(asked, a => a.StartsWith("rev-parse -q --verify HEAD", StringComparison.Ordinal));   // the open merge was found: ours was asked for
        Assert.DoesNotContain(asked, a => a.Contains("--git-path", StringComparison.Ordinal));
    }

    // ── #wi247 1.45: the settings file, the first configuration read and the guides check ──

    [Fact(DisplayName = "A Settings-page toggle returns at once while the settings file is held open; the file is written after the clock moves")]
    public async Task ASettingsToggleDoesNotWriteTheFileOnTheWindow()
    {
        await using BunitContext ctx = NewContext();
        SettingsStore settings = ctx.Services.GetRequiredService<SettingsStore>();
        settings.Flush();   // what opening left pending, on the real clock
        HandClock clock = new();
        settings.Time = clock;
        if (!File.Exists(settingsFile)) File.WriteAllText(settingsFile, "{}");
        int writes = settings.Writes;
        IRenderedComponent<SettingsPage> page = ctx.Render<SettingsPage>();

        using (FileStream held = new(settingsFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))   // another process (a backup, an editor) holds the file
        {
            Exception? thrown = Record.Exception(() => page.Find("#f-menu-labels").Change(false));
            Assert.Null(thrown);   // the window's thread did not write the file (it would fail while held)
            Assert.False(settings.Current.MenuLabels);   // known at once
            Assert.Equal(writes, settings.Writes);
            clock.Advance(TimeSpan.Zero);   // the pool's turn while the file is still held: the write waits and tries again
            Assert.Equal(writes, settings.Writes);
        }
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(writes + 1, settings.Writes);
        Assert.False(new SettingsStore(settingsFile).Current.MenuLabels);   // what the file holds
    }

    // ── #wi247 1.46: the folders in config.yaml, and the settings file at exit ──

    [Fact(DisplayName = "Pointing the plans folder elsewhere returns at once while config.yaml's write lock is held; the file is written after, and the page shows the new folder")]
    public async Task PointingThePlansFolderDoesNotWriteTheConfigOnTheWindow()
    {
        await using BunitContext ctx = NewContext();
        ctx.Services.GetRequiredService<UiService>().SettingsTab = main.Path;
        IRenderedComponent<SettingsPage> page = ctx.Render<SettingsPage>();
        page.Find("[data-folder=plans] input").Change("Docs/plans2");
        IElement point = page.Find("[data-folder=plans] .folder-point");
        string config = Path.Combine(main.Path, "openspec", "config.yaml");

        Assert.True(await ReturnsWhileHeld(HoldLock("locks", "_openspec.lock"), () => point.ClickAsync(new())), "pointing the folder waited for config.yaml's write lock on the window's thread");

        await Eventually(() => File.ReadAllText(config).Contains("plansDir: Docs/plans2", StringComparison.Ordinal));   // written once the lock was free
        page.WaitForAssertion(() => Assert.Equal("Docs/plans2", page.Find("[data-folder=plans] input").GetAttribute("value")), Wait);   // read from the board configuration's snapshot
        Assert.Equal("Docs/plans2", ctx.Services.GetRequiredService<SettingsStore>().PlansDir(main.Path));
    }

    [Fact(DisplayName = "Pointing the images folder elsewhere returns at once while config.yaml's write lock is held; the file is written after")]
    public async Task PointingTheImagesFolderDoesNotWriteTheConfigOnTheWindow()
    {
        await using BunitContext ctx = NewContext();
        ctx.Services.GetRequiredService<UiService>().SettingsTab = main.Path;
        IRenderedComponent<SettingsPage> page = ctx.Render<SettingsPage>();
        page.Find("[data-folder=images] input").Change("Pictures/here");
        IElement point = page.Find("[data-folder=images] .folder-point");
        string config = Path.Combine(main.Path, "openspec", "config.yaml");

        Assert.True(await ReturnsWhileHeld(HoldLock("locks", "_openspec.lock"), () => point.ClickAsync(new())), "pointing the folder waited for config.yaml's write lock on the window's thread");

        await Eventually(() => File.ReadAllText(config).Contains("attachmentsDir: Pictures/here", StringComparison.Ordinal));
        page.WaitForAssertion(() => Assert.Equal("Pictures/here", page.Find("[data-folder=images] input").GetAttribute("value")), Wait);
    }

    [Fact(DisplayName = "The Settings page draws the plans and images folders from the board configuration's snapshot: config.yaml is not read on the window's thread")]
    public async Task TheSettingsPageReadsTheFoldersFromTheSnapshot()
    {
        File.WriteAllText(Path.Combine(main.Path, "openspec", "config.yaml"), "schema: spec-driven\nx-rtm:\n  plansDir: Docs/plans\n  attachmentsDir: Docs/img\n");
        await using BunitContext ctx = NewContext();
        ctx.Services.GetRequiredService<UiService>().SettingsTab = main.Path;
        using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
        OpenSpecStoreApi.Refresh();
        await Eventually(() => BoardConfigCache.Snapshot().ProjectPlansDir == "Docs/plans");   // read on the pool
        int window = Environment.CurrentManagedThreadId;
        List<string> opened = [];
        OpenSpecStore.OpenSpecStoreModule.State.ConfigReading = f => { if (Environment.CurrentManagedThreadId == window) lock (opened) opened.Add(Environment.StackTrace); };   // the window's thread (here: this one) opening config.yaml
        try
        {
            IRenderedComponent<SettingsPage> page = ctx.Render<SettingsPage>();
            Assert.Equal("Docs/plans", page.Find("[data-folder=plans] input").GetAttribute("value"));
            Assert.Equal("Docs/img", page.Find("[data-folder=images] input").GetAttribute("value"));
            Assert.Empty(opened);
        }
        finally { OpenSpecStore.OpenSpecStoreModule.State.ConfigReading = null; }
    }

    private string Pending => settingsFile + ".pending";

    [Fact(DisplayName = "Flush while another process holds the settings file writes it as soon as the file is free, within its wait")]
    public async Task FlushRetriesWhileTheFileIsHeld()
    {
        File.WriteAllText(settingsFile, "{}");
        HandClock clock = new();
        SettingsStore settings = new(settingsFile) { Time = clock, FlushWait = TimeSpan.FromSeconds(10) };
        FileStream held = new(settingsFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        settings.Update(s => s with { MenuLabels = false });
        Task letGo = Task.Run(async () => { await Task.Delay(400); held.Dispose(); });

        Exception? thrown = Record.Exception(settings.Flush);   // the exit: waits for the other program
        await letGo;

        Assert.Null(thrown);
        Assert.False(File.Exists(Pending), "the change was set aside although the file came free in time");
        Assert.False(new SettingsStore(settingsFile).Current.MenuLabels);
    }

    [Fact(DisplayName = "Flush while the settings file stays held keeps the last change in settings.json.pending; the next start applies it and deletes the file")]
    public void FlushKeepsTheLastChangeInAPendingFile()
    {
        File.WriteAllText(settingsFile, "{}");
        HandClock clock = new();
        SettingsStore settings = new(settingsFile) { Time = clock, FlushWait = TimeSpan.FromMilliseconds(300) };
        System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
        using (FileStream held = new(settingsFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            settings.Update(s => s with { MenuLabels = false, Theme = "dark" });
            Exception? thrown = Record.Exception(settings.Flush);
            Assert.Null(thrown);   // the exit goes on
            Assert.InRange(watch.ElapsedMilliseconds, 250, 5000);   // it waited for the file before giving up
            Assert.True(File.Exists(Pending), "the last change was lost: no pending file");
        }
        Assert.DoesNotContain("dark", File.ReadAllText(settingsFile));   // the file itself was never reachable

        SettingsStore next = new(settingsFile);   // the next start
        Assert.False(next.Current.MenuLabels);
        Assert.Equal("dark", next.Current.Theme);
        Assert.False(File.Exists(Pending), "the pending file was applied and must go");
        Assert.Contains("dark", File.ReadAllText(settingsFile));   // now in settings.json
        Assert.Equal("dark", new SettingsStore(settingsFile).Current.Theme);
    }

    [Fact(DisplayName = "The board configuration of a repository never read answers empty at once while its read waits for the pool, and lands after")]
    public void TheFirstConfigReadIsOnThePool()
    {
        main.CreateItem("Here");
        CacheState? before = Caches.Isolated.Value;   // the test's own caches, given back after (null would leave the rest of the test, its Dispose too, on the process-wide ones)
        Caches.Isolated.Value = new CacheState();
        try
        {
            List<Action> queued = [];
            Caches.S.Config.Background = work => { lock (queued) queued.Add(work); return Task.CompletedTask; };   // the pool is busy: the read waits until the test runs it
            int landed = 0;
            Caches.Landed += () => Interlocked.Increment(ref landed);
            using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);

            BoardConfigCache.BoardConfig first = BoardConfigCache.Snapshot();
            Assert.Empty(first.Statuses);
            Assert.Empty(first.StatusEvents);
            Assert.Equal(0, BoardConfigCache.Reads);   // nothing read on the asker's thread
            Action read = Assert.Single(queued);
            Assert.Empty(BoardConfigCache.Snapshot().Statuses);   // asked again before it landed: still empty, no second read queued
            Assert.Single(queued);

            read();
            Assert.Equal(1, BoardConfigCache.Reads);
            Assert.Equal(1, Volatile.Read(ref landed));   // the pages are told
            Assert.NotEmpty(BoardConfigCache.Snapshot().Statuses);
        }
        finally { Caches.Isolated.Value = before; }
    }

    [Fact(DisplayName = "A project configured while another project's plans folder moved does not hide the move from the guides check, which reads config.yaml once")]
    public async Task ConfiguringAProjectKeepsTheGuidesCheckConsistent()
    {
        // No real file system watcher: it reports this test's own config.yaml write whenever the machine gets to it, and the board writer's reconcile and the next guides check
        // then read the file once more (2 reads, not 1, in a full run). The outside change is driven by hand below (MovePlans), as the other watcher-free tests do.
        OpenSpecStore.OpenSpecStoreModule.State.RealWatcher = false;
        using DemoRepo second = new();
        SettingsStore settings = new(settingsFile);
        using Workspace workspace = new(settings, new UiService());
        string guide = Path.Combine(main.Path, "openspec", "REPO-TASKS.md"), secondGuide = Path.Combine(second.Path, "openspec", "REPO-TASKS.md");
        Assert.True(workspace.Open(main.Path).Success);
        await workspace.Opened.WaitAsync(Wait);
        Assert.True(workspace.OpenTab(second.Path).Success);   // a second tab
        await Eventually(() => File.Exists(guide) && File.Exists(secondGuide));
        await Task.Delay(500);   // the openings' own checks are done
        string config = Path.Combine(main.Path, "openspec", "config.yaml");

        void MovePlans(string dir)
        {
            File.WriteAllText(config, $"schema: spec-driven\nx-rtm:\n  plansDir: {dir}\n");   // a pull moved main's plans folder
            using IDisposable r = OpenSpecStoreApi.InRepo(main.Path);
            OpenSpecStoreApi.Refresh();
        }

        // The test thread holds the workspace's guides lock (a Monitor: the calls below enter it again), so the check the outside change starts on the pool waits: the opening comes before any check.
        object scanGate = typeof(Workspace).GetField("guidesGate", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(workspace)!;
        int reads = 0;
        OpenSpecStore.OpenSpecStoreModule.State.ConfigReading = f => { if (string.Equals(Path.GetFullPath(f), Path.GetFullPath(config), StringComparison.OrdinalIgnoreCase)) Interlocked.Increment(ref reads); };
        Monitor.Enter(scanGate);
        try
        {
            MovePlans("Docs/plans");
            workspace.ConfigureProject(second.Path);   // the other project opens meanwhile
            Assert.True(workspace.RefreshGuides(), "the guides check did not see main's plans folder move: configuring another project took it as seen");
            Assert.Contains("plans=Docs/plans", File.ReadAllText(guide));
            Assert.Equal(1, Volatile.Read(ref reads));   // one read of main's config.yaml for the check
            Assert.False(workspace.RefreshGuides());
            Assert.Equal(1, Volatile.Read(ref reads));
        }
        finally { OpenSpecStore.OpenSpecStoreModule.State.ConfigReading = null; Monitor.Exit(scanGate); }

        for (int round = 0; round < 10; round++)
        {
            string dir = $"Docs/plans{round}";
            MovePlans(dir);
            Task a = Task.Run(() => workspace.ConfigureProject(second.Path)), b = Task.Run(() => workspace.RefreshGuides());
            await Task.WhenAll(a, b).WaitAsync(Wait);
            workspace.RefreshGuides();   // whichever ran first, one more check brings every guide level
            Assert.Contains($"plans={dir}", File.ReadAllText(guide));
            Assert.False(workspace.RefreshGuides(), "a check found a change it had already seen");
        }
    }

    // ── #wi247 1.47: a held settings file at start, a config.yaml that cannot be written, a pending file beside the old location ──

    [Fact(DisplayName = "The app starts with default settings, within 3 s, while another process holds the settings file; a write after it let go recovers the file")]
    public void StartingWhileTheSettingsFileIsHeld()
    {
        File.WriteAllText(settingsFile, "{\"MenuLabels\": false}");
        HandClock clock = new();
        System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
        SettingsStore settings;
        using (FileStream held = new(settingsFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            settings = new SettingsStore(settingsFile) { Time = clock };   // must not throw
            Assert.InRange(watch.ElapsedMilliseconds, 0, 3000);
        }
        Assert.True(settings.Current.MenuLabels);   // the file could not be read: defaults

        settings.Update(s => s with { Theme = "dark" });
        settings.Flush();   // the file is free now
        Assert.Equal("dark", new SettingsStore(settingsFile).Current.Theme);
    }

    [Fact(DisplayName = "A settings file held at start is retried for about 2 s, no longer, then the store starts; the pending file's content is used when there is one")]
    public void AHeldSettingsFileIsRetriedThenTheStoreStarts()
    {
        File.WriteAllText(settingsFile, "{}");
        File.WriteAllText(Pending, "{\"MenuLabels\": false, \"Theme\": \"dark\"}");
        using FileStream held = new(settingsFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();

        SettingsStore settings = new(settingsFile);

        Assert.InRange(watch.ElapsedMilliseconds, 1500, 3000);
        Assert.False(settings.Current.MenuLabels);   // the content kept at the last exit
        Assert.Equal("dark", settings.Current.Theme);
        Assert.True(File.Exists(Pending), "the pending file went although the settings file could not be written");
    }

    [Fact(DisplayName = "A settings file that is let go of during the start's retries is read as usual")]
    public async Task AFileLetGoOfDuringTheStartIsRead()
    {
        File.WriteAllText(settingsFile, "{\"MenuLabels\": false}");
        FileStream held = new(settingsFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Task letGo = Task.Run(async () => { await Task.Delay(400); held.Dispose(); });

        SettingsStore settings = new(settingsFile);
        await letGo;

        Assert.False(settings.Current.MenuLabels);
    }

    [Fact(DisplayName = "Pointing the plans or images folder while openspec/config.yaml's write lock stays held is refused with a reason, and nothing is thrown")]
    public void AHeldWriteLockRefusesTheFolder()
    {
        File.WriteAllText(Path.Combine(main.Path, "openspec", "config.yaml"), "schema: spec-driven\n");
        SettingsStore settings = new(settingsFile);
        using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
        OpenSpecStore.FolderLock.WaitLimit.Value = TimeSpan.FromMilliseconds(300);
        try
        {
            using FileStream held = HoldLock("locks", "_openspec.lock");
            (bool Success, string Message) plans = default, images = default, key = default;
            Assert.Null(Record.Exception(() => plans = settings.SetPlansDir(main.Path, "Docs/plans2")));   // what the board sync's WriteFolder calls
            Assert.Null(Record.Exception(() => images = settings.SetAttachmentsDir(main.Path, "Pictures/here")));
            Assert.Null(Record.Exception(() => key = OpenSpecStoreApi.WriteConfigValue("plansDir", "Docs/x", main.Path)));
            Assert.False(plans.Success);
            Assert.False(images.Success);
            Assert.False(key.Success);
            Assert.False(string.IsNullOrEmpty(key.Message));
        }
        finally { OpenSpecStore.FolderLock.WaitLimit.Value = null; }
        Assert.DoesNotContain("plansDir", File.ReadAllText(Path.Combine(main.Path, "openspec", "config.yaml")));
        Assert.True(settings.SetPlansDir(main.Path, "Docs/plans2").Success);   // free again
    }

    [Fact(DisplayName = "A config.yaml that another program holds open is refused with a reason, whether the read or the move over it fails, and nothing is thrown")]
    public void AHeldConfigFileRefusesTheFolder()
    {
        string config = Path.Combine(main.Path, "openspec", "config.yaml");
        File.WriteAllText(config, "schema: spec-driven\n");
        using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
        (bool Success, string Message) denied = default;

        using (FileStream noRead = new(config, FileMode.Open, FileAccess.ReadWrite, FileShare.None))   // not even readable
            Assert.Null(Record.Exception(() => denied = OpenSpecStoreApi.WriteConfigValue("plansDir", "Docs/a", main.Path)));
        Assert.False(denied.Success);
        Assert.False(string.IsNullOrEmpty(denied.Message));

        denied = default;
        using (FileStream noMove = new(config, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))   // readable, but it cannot be replaced
            Assert.Null(Record.Exception(() => denied = OpenSpecStoreApi.WriteConfigValue("plansDir", "Docs/b", main.Path)));
        Assert.False(denied.Success);
        Assert.False(string.IsNullOrEmpty(denied.Message));

        Assert.True(OpenSpecStoreApi.WriteConfigValue("plansDir", "Docs/c", main.Path).Success);   // let go of: it writes
        Assert.Contains("plansDir: Docs/c", File.ReadAllText(config));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(config)!, "config.yaml.*.tmp"));
    }

    [Fact(DisplayName = "A pending file left beside the default location after the settings were moved is applied at the next start, once, and goes")]
    public void APendingFileBesideTheDefaultLocationIsApplied()
    {
        string folder = Path.Combine(Path.GetTempPath(), "rtm-moved-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        string pointer = settingsFile + ".where.txt";
        try
        {
            SettingsStore first = SettingsStore.Open(settingsFile, pointer);
            Assert.True(first.MoveTo(folder).Success);
            File.WriteAllText(Pending, "{\"MenuLabels\": false}");   // left at the old place (a second program, an older build) after the move

            SettingsStore next = SettingsStore.Open(settingsFile, pointer);   // the pointer leads to the new folder

            Assert.Equal(Path.Combine(folder, "settings.json"), next.FilePath);
            Assert.False(next.Current.MenuLabels);
            Assert.False(File.Exists(Pending), "the pending file beside the old location was not used up");
            Assert.False(SettingsStore.Open(settingsFile, pointer).Current.MenuLabels);   // it is in the file now
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            try { File.Delete(pointer); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    [Fact(DisplayName = "Moving the settings carries a pending file along: it is beside the new file, and the next start applies it")]
    public void MovingCarriesThePendingFile()
    {
        string folder = Path.Combine(Path.GetTempPath(), "rtm-moved-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllText(settingsFile, "{}");
            SettingsStore store = new(settingsFile);
            File.WriteAllText(Pending, "{\"MenuLabels\": false}");

            Assert.True(store.MoveTo(folder).Success);

            Assert.False(File.Exists(Pending), "the pending file stayed at the old place");
            string moved = Path.Combine(folder, "settings.json");
            Assert.True(File.Exists(moved + ".pending"));
            Assert.False(new SettingsStore(moved).Current.MenuLabels);
            Assert.False(File.Exists(moved + ".pending"));
        }
        finally { try { Directory.Delete(folder, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }

    // ── #wi247 1.48: a settings file never read is never written over; a held file under the store's writes is a refusal, not an exception ──

    [Fact(DisplayName = "Settings changed while the file was held at start are written over what the file holds once it is free: nothing of the owner's settings is lost")]
    public void ChangesMadeWhileTheFileWasUnreadKeepTheFile()
    {
        File.WriteAllText(settingsFile, "{\"MenuLabels\": false, \"Name\": \"Owner\", \"Editor\": \"code\"}");
        HandClock clock = new();
        SettingsStore settings;
        FileStream held = new(settingsFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        try
        {
            settings = new SettingsStore(settingsFile) { Time = clock };   // could not read the file: defaults for now
            settings.Update(s => s with { Theme = "dark" });
            settings.ToggleMenuSection("Tools");
            clock.Advance(TimeSpan.FromSeconds(1));   // the debounced write comes while the file is still held
        }
        finally { held.Dispose(); }

        settings.Flush();   // free now: read first, then the two changes on top, then written

        AppSettings saved = new SettingsStore(settingsFile).Current;
        Assert.False(saved.MenuLabels);   // the owner's own settings are still there
        Assert.Equal("Owner", saved.Name);
        Assert.Equal("code", saved.Editor);
        Assert.Equal("dark", saved.Theme);   // and both changes
        Assert.Contains("Tools", saved.OpenMenuSections ?? []);
        Assert.False(settings.Current.MenuLabels);   // the running store took the file's settings in too
        Assert.Equal("dark", settings.Current.Theme);
    }

    [Fact(DisplayName = "Settings changed while the file stays held from start to exit go to settings.json.pending only: the file is untouched, and the next start puts the changes on top of it")]
    public void ChangesWhileTheFileIsNeverReadGoToThePendingFile()
    {
        const string original = "{\"MenuLabels\": false, \"Name\": \"Owner\"}";
        File.WriteAllText(settingsFile, original);
        HandClock clock = new();
        using (FileStream held = new(settingsFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            SettingsStore settings = new(settingsFile) { Time = clock, FlushWait = TimeSpan.FromMilliseconds(300) };
            settings.Update(s => s with { Theme = "dark" });
            settings.ToggleMenuSection("Tools");
            Assert.Null(Record.Exception(settings.Flush));
        }
        Assert.Equal(original, File.ReadAllText(settingsFile));   // never written over
        Assert.True(File.Exists(Pending), "the changes were lost: no pending file");
        string pending = File.ReadAllText(Pending);
        Assert.Contains("dark", pending);
        Assert.Contains("Tools", pending);

        SettingsStore next = new(settingsFile);   // the next start, the file free
        Assert.False(next.Current.MenuLabels);
        Assert.Equal("Owner", next.Current.Name);
        Assert.Equal("dark", next.Current.Theme);
        Assert.Contains("Tools", next.Current.OpenMenuSections ?? []);
        Assert.False(File.Exists(Pending), "the pending file was applied and must go");
        AppSettings saved = new SettingsStore(settingsFile).Current;
        Assert.False(saved.MenuLabels);
        Assert.Equal("dark", saved.Theme);
    }

    [Fact(DisplayName = "WriteRtmBlock, WriteRtmSection and WriteConfigSection on a file held past the retries answer with a refusal and throw nothing")]
    public void HeldFilesUnderTheRtmWritesAreRefusals()
    {
        using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
        string config = Path.Combine(main.Path, "openspec", "config.yaml");
        File.WriteAllText(config, "schema: spec-driven\n");
        string yaml = Path.Combine(main.Path, "openspec", "changes", "held", ".openspec.yaml");
        Directory.CreateDirectory(Path.GetDirectoryName(yaml)!);
        File.WriteAllText(yaml, "schema: spec-driven\n");

        foreach (FileShare share in new[] { FileShare.ReadWrite, FileShare.None })   // readable but not replaceable; not even readable
        {
            List<(string What, (bool Success, string Message) Result)> results = [];
            using (new FileStream(yaml, FileMode.Open, FileAccess.Read, share))
            {
                (bool, string) r = default;
                Assert.Null(Record.Exception(() => r = OpenSpecStoreApi.WriteRtmBlock(yaml, "id: 7\n")));
                results.Add(("WriteRtmBlock", r));
                Assert.Null(Record.Exception(() => r = OpenSpecStoreApi.WriteRtmSection(yaml, "label", "x\n")));
                results.Add(("WriteRtmSection", r));
            }
            using (new FileStream(config, FileMode.Open, FileAccess.Read, share))
            {
                (bool, string) r = default;
                Assert.Null(Record.Exception(() => r = OpenSpecStoreApi.WriteConfigSection("statuses", new List<string> { "Todo", "Done" }, flowLists: true, repoRoot: main.Path)));
                results.Add(("WriteConfigSection", r));
            }
            foreach ((string what, (bool success, string message)) in results)
            {
                Assert.False(success, $"{what} with the file held ({share}) said it wrote");
                Assert.False(string.IsNullOrEmpty(message), $"{what} gave no reason");
            }
        }
        Assert.DoesNotContain("id: 7", File.ReadAllText(yaml));
        Assert.True(OpenSpecStoreApi.WriteRtmBlock(yaml, "id: 7\n").Success);   // let go of: it writes
        Assert.True(OpenSpecStoreApi.WriteConfigSection("statuses", new List<string> { "Todo", "Done" }, flowLists: true, repoRoot: main.Path).Success);
    }

    [Fact(DisplayName = "Moving the images folder while a proposal that links them is held says that proposal kept its old links, logs a warning, and throws nothing")]
    public void AProposalThatCannotBeWrittenIsReportedByTheMove()
    {
        int id = main.CreateItem("Has a picture");
        string proposal;
        using (OpenSpecStoreApi.InRepo(main.Path)) proposal = Path.Combine(WorkItemsApi.Get(id)!.Path, "proposal.md");
        File.WriteAllText(proposal, "## Why\n\n![shot](images/a.png)\n");
        Directory.CreateDirectory(Path.Combine(main.Path, "images"));
        File.WriteAllBytes(Path.Combine(main.Path, "images", "a.png"), [1, 2, 3]);
        List<string> warned = [];
        OpenSpecStoreApi.Warning = warned.Add;
        using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);

        global::Notes.PublicDTOs.AttachmentsMoveResult? moved = null;
        using (new FileStream(proposal, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))   // readable, but it cannot be replaced
            Assert.Null(Record.Exception(() => moved = NotesApi.MoveAttachments(main.Path, "images", "pics")));

        Assert.True(File.Exists(Path.Combine(main.Path, "pics", "a.png")));   // the file moved
        Assert.Contains("proposal", moved!.Message);   // the page's result line says which file kept the old links
        Assert.Contains("not be written", moved.Message);
        Assert.Contains(warned, w => w.Contains("proposal.md"));   // and the log has it
        Assert.Contains("images/a.png", File.ReadAllText(proposal));
    }

    // ── #wi247 1.49: a merge, a fold and the store's deletes and moves keep what they could not finish, with a reason, and throw nothing ──

    private string Changes => Path.Combine(main.Path, "openspec", "changes");

    private string FolderOf(int id)
    {
        using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
        return WorkItemsApi.Get(id)!.Path;
    }

    private (bool Success, string Message, int Id) MergeWhile(int a, int b, List<string> warned)
    {
        OpenSpecStoreApi.Warning = warned.Add;
        using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
        (bool, string, int) result = default;
        Assert.Null(Record.Exception(() => result = WorkItemsApi.Merge([a, b])));
        return result;
    }

    private void SourcesAreKept(params int[] ids)
    {
        foreach (int id in ids)
        {
            Assert.True(Directory.Exists(FolderOf(id)), $"#wi{id}'s folder was deleted although the merge was refused");
            Assert.True(File.Exists(Path.Combine(FolderOf(id), "proposal.md")));
        }
    }

    /// <summary>Merges two new items while another program opens the new item's event log (readable by everyone, replaceable by nobody) when the actor is asked for the <paramref name="nth"/> time: the first ask is the merge's own event in the project's log (#wi254 C3, decision 7: written before any folder is made), the second the new item's own created event, the third the first event after the log was prepended.</summary>
    private (bool Success, string Message, int Id) MergeHoldingTheNewLogAtAsk(int nth, int a, int b, List<string> warned)
    {
        string mergedLog = Path.Combine(Changes, $"merge-wi{a}-wi{b}", "events.log");
        FileStream? held = null;
        int asked = 0;
        WorkItemsApi.ConfigureActor(() =>
        {
            if (++asked == nth && Directory.Exists(Path.GetDirectoryName(mergedLog))) held = new FileStream(mergedLog, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
            return "Tester";
        });
        try { return MergeWhile(a, b, warned); }
        finally { held?.Dispose(); WorkItemsApi.ConfigureActor(null); Assert.NotNull(held); }
    }

    [Theory(DisplayName = "A merge whose new item's event log another program holds (while it is written first, or after) is refused with a reason, warns, and keeps the merged items")]
    [InlineData(2)]
    [InlineData(3)]
    public void AMergeThatCannotWriteTheEventLogKeepsItsSources(int nth)
    {
        int a = main.CreateItem("First"), b = main.CreateItem("Second");
        List<string> warned = [];

        (bool Success, string Message, int Id) result = MergeHoldingTheNewLogAtAsk(nth, a, b, warned);

        Assert.False(result.Success, "the merge said it was done with its event log unwritten");
        Assert.Contains("kept", result.Message);
        Assert.Contains("merge again", result.Message);
        Assert.Contains(warned, w => w.Contains("events.log"));
        SourcesAreKept(a, b);
    }

    [Fact(DisplayName = "A merge of an item whose event log another program holds is refused and keeps the merged items")]
    public void AMergeOfAnItemWhoseLogIsHeldKeepsItsSources()
    {
        int a = main.CreateItem("First"), b = main.CreateItem("Second");
        string log = Path.Combine(FolderOf(b), "events.log");
        File.AppendAllText(log, "2026-12-03T09:00:00 | Someone | log | edited by another program\n");   // not what the app wrote last: its text is read from disk again
        List<string> warned = [];
        (bool Success, string Message, int Id) result;
        using (new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.None)) result = MergeWhile(a, b, warned);   // the board leaves the folder out while it is held

        Assert.False(result.Success);
        SourcesAreKept(a, b);
    }

    [Fact(DisplayName = "A merge whose source has a file that another program holds is refused with a reason and keeps the merged items")]
    public void AMergeThatCannotCopyASourceFileKeepsItsSources()
    {
        int a = main.CreateItem("First"), b = main.CreateItem("Second");
        string extra = Path.Combine(FolderOf(b), "attachments", "pic.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(extra)!);
        File.WriteAllBytes(extra, [1, 2, 3]);
        List<string> warned = [];
        (bool Success, string Message, int Id) result;
        using (new FileStream(extra, FileMode.Open, FileAccess.Read, FileShare.None)) result = MergeWhile(a, b, warned);

        Assert.False(result.Success);
        Assert.Contains("pic.bin", result.Message);
        Assert.Contains(warned, w => w.Contains("pic.bin"));
        SourcesAreKept(a, b);
    }

    /// <summary>An item that is two folders (archived on one computer, still open on another): the archive keeps the number, the open copy has a note.</summary>
    private (string Keeper, string Copy) OneItemInTwoFolders(string? keeperNote, string copyNote)
    {
        string keeper = Path.Combine(Changes, "archive", "2026-11-12-new-work-item-4"), copy = Path.Combine(Changes, "new-work-item-4");
        foreach (string dir in new[] { keeper, copy })
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, ".openspec.yaml"), "schema: spec-driven\nskip_specs: true\ncreated: 2026-10-30\nx-rtm:\n  id: 29\n  title: sticky header\n  status: In Review\n");
            File.WriteAllText(Path.Combine(dir, "proposal.md"), "# Proposal\n\n## Why\n\n\n\n## What Changes\n\n- \n");
            File.WriteAllText(Path.Combine(dir, "tasks.md"), "# Tasks\n\n## 1. Tasks\n\n");
        }
        Directory.CreateDirectory(Path.Combine(copy, "notes"));
        File.WriteAllText(Path.Combine(copy, "notes", "n10.md"), $"---\nid: 10\nby: Someone\ncreated: 2026-11-05T17:23:09\n---\n# {copyNote}\n");
        if (keeperNote is not null)
        {
            Directory.CreateDirectory(Path.Combine(keeper, "notes"));
            File.WriteAllText(Path.Combine(keeper, "notes", "n10.md"), $"---\nid: 10\nby: Someone\ncreated: 2026-11-05T17:23:09\n---\n# {keeperNote}\n");
        }
        return (keeper, copy);
    }

    private void FoldWhileHeld(string heldNote, string keeper, string copy)
    {
        List<string> warned = [];
        OpenSpecStoreApi.Warning = warned.Add;
        string[] keepersFiles = [.. Directory.GetFiles(keeper, "*", SearchOption.AllDirectories)];
        using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
        OpenSpecStoreApi.Refresh();
        using (new FileStream(heldNote, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Null(Record.Exception(() => WorkItemsApi.ResolveDuplicateIds()));

        Assert.True(Directory.Exists(copy), "the copy's folder was deleted although a file of it was not folded in");
        Assert.True(File.Exists(Path.Combine(copy, "notes", "n10.md")));
        Assert.Contains(warned, w => w.Contains("n10.md"));
        Assert.Equal(keepersFiles.Order(), Directory.GetFiles(keeper, "*", SearchOption.AllDirectories).Order());   // nothing was put in beside the keeper's own files

        OpenSpecStoreApi.Refresh();   // let go of: the next scan folds the copy
        Assert.Empty(WorkItemsApi.ResolveDuplicateIds());
        Assert.False(Directory.Exists(copy), "the copy was not folded once the file was free");
        Assert.True(Directory.GetFiles(Path.Combine(keeper, "notes"), "*.md").Length >= 1);
    }

    [Fact(DisplayName = "Folding a copy while one of its notes is held by another program keeps the copy and warns; the next scan folds it")]
    public void AFoldThatCannotReadTheCopysNoteKeepsTheCopy()
    {
        (string keeper, string copy) = OneItemInTwoFolders(keeperNote: null, copyNote: "from the copy");
        FoldWhileHeld(Path.Combine(copy, "notes", "n10.md"), keeper, copy);
    }

    [Fact(DisplayName = "Folding a copy while the keeper's note of the same name is held by another program keeps the copy and warns; the next scan folds it")]
    public void AFoldThatCannotReadTheKeepersNoteKeepsTheCopy()
    {
        (string keeper, string copy) = OneItemInTwoFolders(keeperNote: "the keeper's", copyNote: "from the copy");
        FoldWhileHeld(Path.Combine(keeper, "notes", "n10.md"), keeper, copy);
    }

    [Fact(DisplayName = "DeleteFolder, MoveFolder and DeleteFile on something another program holds answer with a refusal and a reason, and throw nothing")]
    public void HeldFilesUnderDeletesAndMovesAreRefusals()
    {
        using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
        string folder = Path.Combine(Changes, "held-folder"), file = Path.Combine(folder, "pic.bin");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(file, [1, 2, 3]);
        List<(string What, (bool Success, string Message) Result)> results = [];

        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            (bool, string) r = default;
            Assert.Null(Record.Exception(() => r = OpenSpecStoreApi.DeleteFile(file)));
            results.Add(("DeleteFile", r));
            Assert.Null(Record.Exception(() => r = OpenSpecStoreApi.MoveFolder(folder, Path.Combine(Changes, "moved-folder"))));
            results.Add(("MoveFolder", r));
            Assert.Null(Record.Exception(() => r = OpenSpecStoreApi.DeleteFolder(folder)));
            results.Add(("DeleteFolder", r));
        }
        foreach ((string what, (bool success, string message)) in results)
        {
            Assert.False(success, $"{what} with a file held said it was done");
            Assert.False(string.IsNullOrEmpty(message), $"{what} gave no reason");
        }
        Assert.True(File.Exists(file));
        Assert.True(OpenSpecStoreApi.DeleteFile(file).Success);   // let go of: it deletes
        Assert.True(OpenSpecStoreApi.DeleteFolder(folder).Success);
    }

    // ── #wi247 1.50: a log held by another program never takes an item off the board; a merge says what it left behind; Prepend and MoveFolder keep their word ──

    [Fact(DisplayName = "A board read while one item's events.log is held by another program still lists that item, with a warning, and the others as they were")]
    public void AnItemWhoseLogIsHeldStaysOnTheBoard()
    {
        int a = main.CreateItem("First"), b = main.CreateItem("Second");
        string log = Path.Combine(FolderOf(b), "events.log");
        Assert.True(File.Exists(log));
        File.AppendAllText(log, "2026-12-03T09:00:00 | Someone | log | edited by another program\n");   // not what the app wrote last: its text is read from disk, not remembered
        using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
        BoardRead before = global::WorkItems.Queries.ReadBoard();
        BoardRead held;
        using (new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.None))   // opened by another program: reading it throws
            held = global::WorkItems.Queries.ReadBoard();

        Assert.Equal(before.Items.Select(w => w.Id), held.Items.Select(w => w.Id));   // nobody left the board
        WorkItem shown = held.Items.Single(w => w.Id == b);
        Assert.StartsWith(WorkItemsApi.LogHeldWarning, shown.Warning);
        Assert.Equal(before.Items.Single(w => w.Id == b).Title, shown.Title);
        Assert.Null(held.Items.Single(w => w.Id == a).Warning);
        Assert.Contains(WorkItemsApi.GetWarnings(held.Items), w => w.Contains($"#wi{b}") && w.Contains(WorkItemsApi.LogHeldWarning));
        Assert.Null(global::WorkItems.Queries.ReadBoard().Items.Single(w => w.Id == b).Warning);   // let go of: no warning
    }

    [Fact(DisplayName = "An item whose events.log is held shows as the board last had it, with a warning, and the folder is read without waiting or retrying")]
    public void AnItemWhoseLogIsHeldShowsAsLastKnown()
    {
        int b = main.CreateItem("Second");
        string log = Path.Combine(FolderOf(b), "events.log");
        using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
        BoardRead known = global::WorkItems.Queries.ReadBoard();
        WorkItemsModule.SeenOverride = () => known;   // this test's own (the host's is process-wide: replacing it showed this board to the tests running at the same time)
        try
        {
            File.AppendAllText(log, "2026-12-03T09:00:00 | Someone | log | a line the last known board did not see\n");   // the log moved on since; its newest time cannot be read now
            FolderRead? shown;
            System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
            using (new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.None)) shown = WorkItemsApi.ReadFolder(FolderOf(b), archived: false);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), "the read waited for the held file");

            Assert.NotNull(shown);
            FolderRead was = known.Folders.Single(f => f.Item.Id == b);
            Assert.Equal(was.Item.Modified, shown.Item.Modified);   // the last known projection
            Assert.Equal(was.Item.Title, shown.Item.Title);
            Assert.StartsWith(WorkItemsApi.LogHeldWarning, shown.Item.Warning);
            Assert.Null(WorkItemsApi.ReadFolder(FolderOf(b), archived: false)!.Item.Warning);   // free again: a fresh read, no warning
        }
        finally { WorkItemsModule.SeenOverride = null; }
    }

    [Fact(DisplayName = "A merge whose source folder cannot be deleted returns the merged item and a line naming the leftover folder")]
    public void AMergeThatCannotDeleteASourceSaysSo()
    {
        int a = main.CreateItem("First"), b = main.CreateItem("Second");
        string folderA = FolderOf(a), folderB = FolderOf(b), nameB = Path.GetFileName(folderB);
        string pic = Path.Combine(folderB, "attachments", "pic.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(pic)!);
        File.WriteAllBytes(pic, [1, 2, 3]);
        List<string> warned = [];
        (bool Success, string Message, int Id) result;
        using (new FileStream(pic, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))   // readable, so it is copied; held, so its folder cannot be deleted
            result = MergeWhile(a, b, warned);

        Assert.True(result.Success, result.Message);
        Assert.True(result.Id > 0);
        Assert.True(Directory.Exists(FolderOf(result.Id)));
        Assert.Contains($"#wi{result.Id} was made", result.Message);
        Assert.Contains($"the old folder {nameB} could not be removed", result.Message);
        Assert.Contains("delete it by hand", result.Message);
        Assert.Contains(warned, w => w.Contains(nameB));
        Assert.False(Directory.Exists(folderA), "the source that could be deleted is still there");
        Assert.True(Directory.Exists(folderB));   // what is left
    }

    [Fact(DisplayName = "A merge whose sources all delete returns the merged item with no message")]
    public void AMergeThatDeletesItsSourcesSaysNothing()
    {
        int a = main.CreateItem("First"), b = main.CreateItem("Second");
        (bool Success, string Message, int Id) result = MergeWhile(a, b, []);
        Assert.True(result.Success);
        Assert.Equal("", result.Message);
    }

    [Fact(DisplayName = "EventLog.Prepend of lines read from a log another program holds answers with a refusal and throws nothing")]
    public void PrependingLinesFromAHeldLogIsARefusal()
    {
        int a = main.CreateItem("First"), b = main.CreateItem("Second");
        string from = FolderOf(a), into = FolderOf(b), log = Path.Combine(from, "events.log");
        File.AppendAllText(log, "2026-12-03T09:00:00 | Someone | log | edited by another program\n");   // not what the app wrote last: its text is read from disk, not remembered
        using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
        string intoBefore = File.ReadAllText(Path.Combine(into, "events.log"));
        (bool Success, string Message) result = default;
        using (new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Null(Record.Exception(() => result = global::WorkItems.Infrastructure.EventLog.Prepend(into, global::WorkItems.Infrastructure.EventLog.SortedLines([(from, (int?)null)]))));

        Assert.False(result.Success);
        Assert.False(string.IsNullOrEmpty(result.Message));
        Assert.Equal(intoBefore, File.ReadAllText(Path.Combine(into, "events.log")));
    }

    /// <summary>A clock that, the first time it is asked after <paramref name="moved"/> says so, runs <paramref name="then"/>: the store asks it right after a folder moved.</summary>
    private sealed class AfterTheMoveClock(Func<bool> moved, Action then) : TimeProvider
    {
        private int done;
        public override DateTimeOffset GetUtcNow()
        {
            if (moved() && Interlocked.Exchange(ref done, 1) == 0) then();
            return DateTimeOffset.UtcNow;
        }
    }

    [Fact(DisplayName = "MoveFolder whose moved folder another program takes away right after the move returns success, not a refusal, and throws nothing")]
    public void AFailureAfterTheMoveIsNotARefusal()
    {
        using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
        string src = Path.Combine(Changes, "to-move"), dst = Path.Combine(Changes, "moved");
        Directory.CreateDirectory(Path.Combine(src, "sub"));
        File.WriteAllBytes(Path.Combine(src, "sub", "pic.bin"), [1, 2, 3]);
        List<string> warned = [];
        OpenSpecStoreApi.Warning = warned.Add;
        OpenSpecStoreModule.State.Time = new AfterTheMoveClock(() => !Directory.Exists(src) && Directory.Exists(dst), () => Directory.Delete(dst, recursive: true));   // another program takes the folder away as soon as anything looks at the clock after the move: nothing after the move may refuse or throw (#wi254 C5: no listing of it is left there)

        (bool Success, string Message) result = default;
        Assert.Null(Record.Exception(() => result = OpenSpecStoreApi.MoveFolder(src, dst)));

        Assert.False(Directory.Exists(src), "the folder did not move");
        Assert.True(result.Success, "a failure after the move was reported as a refusal: " + result.Message);
    }

    // ── #wi254 C3: the board writer, one queue per repository; merge, archive and fold write their event first (decision 7) ──

    [Fact(DisplayName = "Two commands of one repository run in the order asked and each that wrote moves the writer's sequence; another repository's writer goes on while the first is held")]
    public async Task OneWriterPerRepositoryInOrder()
    {
        using DemoRepo second = new();
        int a = main.CreateItem("First"), b = second.CreateItem("Elsewhere");
        BoardWriter one = BoardWriter.For(main.Path), two = BoardWriter.For(second.Path);
        List<string> ran = [];
        using ManualResetEventSlim gate = new(false);
        long before = one.Seq;

        Task<CommandResult> held = one.Do("held", () => { gate.Wait(Wait); lock (ran) ran.Add("held"); return WorkItemsApi.SetTitle(a, "First, renamed"); });
        Task<CommandResult> next = one.Do("next", () => { lock (ran) ran.Add("next"); return WorkItemsApi.SetPriority(a, "high"); });
        CommandResult other = await two.Do("other", () => WorkItemsApi.SetTitle(b, "Elsewhere, renamed")).WaitAsync(Wait);   // while the first repository's writer is held

        Assert.True(other.Success, other.Message);
        Assert.False(held.IsCompleted, "the held command ended before it was let go");
        Assert.False(next.IsCompleted, "a command ran before the one asked before it");
        gate.Set();
        CommandResult first = await held.WaitAsync(Wait), then = await next.WaitAsync(Wait);
        Assert.Equal(["held", "next"], ran);
        Assert.True(first.Success && then.Success, first.Message + then.Message);
        Assert.Equal(before + 1, first.Seq);
        Assert.Equal(before + 2, then.Seq);
        Assert.Equal(then.Seq, one.Seq);
    }

    [Fact(DisplayName = "A page's write returns the board with the write already in it, and the window's snapshot has it at once, with no wait for a background read")]
    public async Task APageWriteReturnsItsOwnSnapshot()
    {
        int item = main.CreateItem("Before");
        using Workspace workspace = new(new SettingsStore(settingsFile), new UiService());
        Assert.True(workspace.Open(main.Path).Success);
        await workspace.Opened.WaitAsync(Wait);
        CommandResult written = await workspace.Writer(main.Path).Do("SetTitle", () => WorkItemsApi.SetTitle(item, "After")).WaitAsync(Wait);

        Assert.True(written.Success, written.Message);
        Assert.Equal("After", Assert.Single(written.Board!.Items, i => i.Id == item).Title);
        using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
        Assert.Equal("After", Assert.Single(ItemsCache.Snapshot().Items, i => i.Id == item).Title);   // what the window reads: published by the writer, not by a pass that lands later
    }

    [Fact(DisplayName = "A command that throws is a refusal with its reason and a warning; the writer goes on with the next command")]
    public async Task AThrowingCommandLeavesTheWriterAlive()
    {
        int item = main.CreateItem("Still writable");
        List<string> warned = [];
        OpenSpecStoreApi.Warning = warned.Add;
        BoardWriter writer = BoardWriter.For(main.Path);

        CommandResult threw = await writer.Do("throws", () => throw new InvalidOperationException("boom")).WaitAsync(Wait);
        CommandResult after = await writer.Do("after", () => WorkItemsApi.SetTitle(item, "Written after")).WaitAsync(Wait);

        Assert.False(threw.Success);
        Assert.Contains("boom", threw.Message);
        Assert.Contains(warned, w => w.Contains("boom"));
        Assert.True(after.Success, after.Message);
        using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
        Assert.Equal("Written after", WorkItemsApi.Get(item)!.Title);
    }

    [Fact(DisplayName = "Adding a status in Settings does not wait on the window's thread for the openspec folder's write lock; the status is written once the lock is free")]
    public async Task AddingAStatusDoesNotWaitOnTheWindow()
    {
        await using BunitContext ctx = NewContext();
        IRenderedComponent<StatusesSection> section = ctx.Render<StatusesSection>(p => p.Add(c => c.Root, main.Path));
        section.Find("input.st-new").Input("Review ready");
        IElement add = section.Find("button.st-add-btn");

        Assert.True(await ReturnsWhileHeld(HoldLock("locks", "_openspec.lock"), () => add.ClickAsync(new())), "adding a status waited for config.yaml's write lock on the window's thread");

        using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
        Assert.Contains("Review ready", WorkItemsApi.GetStatuses());
    }

    private string ProjectLogText => File.Exists(Path.Combine(Changes, "events.log")) ? File.ReadAllText(Path.Combine(Changes, "events.log")) : "";

    [Fact(DisplayName = "A merge writes its event in the project's log before it makes or moves a folder: with the new folder's write lock held it is refused, the event and its refusal are there, no file is moved and the merged items are kept")]
    public void AMergeWritesItsEventFirst()
    {
        int a = main.CreateItem("First"), b = main.CreateItem("Second");
        List<string> warned = [];
        (bool Success, string Message, int Id) result;
        using (HoldLock("locks", $"merge-wi{a}-wi{b}.lock")) result = MergeWhile(a, b, warned);

        Assert.False(result.Success, "the merge said it was done while its new folder could not be written");
        string log = ProjectLogText;
        Assert.Matches(@"\| moving \| .*""op"":""merge""", log);
        Assert.Matches(@"\| moved \| .*""outcome"":""refused""", log);
        string merged = Path.Combine(Changes, $"merge-wi{a}-wi{b}");
        Assert.False(Directory.Exists(merged) && Directory.EnumerateFiles(merged, "*", SearchOption.AllDirectories).Any(), "a file was put in the new folder");
        SourcesAreKept(a, b);
    }

    [Fact(DisplayName = "An archive writes its event in the project's log before the OpenSpec CLI moves the folder; a CLI that cannot run leaves the item where it was, with the event and its refusal")]
    public void AnArchiveWritesItsEventFirst()
    {
        int a = main.CreateItem("To archive");
        bool eventFirst = false;
        WorkItemsApi.ConfigureArchiverWithFlags((folder, flags) => { eventFirst = ProjectLogText.Contains("| moving |"); return (false, "the folder is held by another program", false); });
        (bool Success, string Message) result;
        using (IDisposable repo = OpenSpecStoreApi.InRepo(main.Path)) result = WorkItemsApi.SetStatus(a, "Completed");

        Assert.True(eventFirst, "the CLI was asked to move the folder before the archive's event was written");
        Assert.False(result.Success);
        Assert.Matches(@"\| moving \| .*""op"":""archive""", ProjectLogText);
        Assert.Matches(@"\| moved \| .*""outcome"":""refused""", ProjectLogText);
        SourcesAreKept(a);
    }

    [Fact(DisplayName = "A fold writes its event in the project's log before it moves a file of the copy; a fold stopped by a held note keeps the copy, with the event and its refusal")]
    public void AFoldWritesItsEventFirst()
    {
        (string keeper, string copy) = OneItemInTwoFolders(keeperNote: "the keeper's", copyNote: "from the copy");
        using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
        OpenSpecStoreApi.Refresh();
        using (new FileStream(Path.Combine(keeper, "notes", "n10.md"), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Null(Record.Exception(() => WorkItemsApi.ResolveDuplicateIds()));

        Assert.Matches(@"\| moving \| .*""op"":""fold""", ProjectLogText);
        Assert.Matches(@"\| moved \| .*""outcome"":""refused""", ProjectLogText);
        Assert.True(Directory.Exists(copy));
    }

    [Fact(DisplayName = "A merge whose event has no end and whose items are still there is named in a warning at the next command on one of them, once")]
    public void AnUnfinishedMergeIsWarnedOf()
    {
        int a = main.CreateItem("First"), b = main.CreateItem("Second");
        List<string> warned = [];
        OpenSpecStoreApi.Warning = warned.Add;
        using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
        Assert.True(ProjectLog.MoveBegun("merge", [a, b], [FolderOf(a), FolderOf(b)], $"merge-wi{a}-wi{b}").Success);   // as a merge killed right after writing its event leaves it

        Assert.True(WorkItemsApi.SetTitle(a, "First, renamed").Success);
        Assert.True(WorkItemsApi.SetTitle(a, "First, renamed again").Success);

        string warning = Assert.Single(warned, w => w.Contains("never finished"));
        Assert.Contains($"#wi{a}", warning);
        Assert.Contains("merge", warning);
    }

    // ── #wi254 C4: the duplicate and notes repairs are commands of the board writer; readers never write ──

    private async Task<Workspace> Opened()
    {
        Workspace workspace = new(new SettingsStore(settingsFile), new UiService());
        Assert.True(workspace.Open(main.Path).Success);
        await workspace.Opened.WaitAsync(Wait);
        await workspace.Resolved.WaitAsync(Wait);
        return workspace;
    }

    private Dictionary<string, (long, long)> FilesOf(string root) =>
        Directory.GetFiles(Path.Combine(root, "openspec"), "*", SearchOption.AllDirectories).Where(f => !f.Contains(Path.DirectorySeparatorChar + "locks" + Path.DirectorySeparatorChar))
            .ToDictionary(f => f, f => (new System.IO.FileInfo(f).Length, File.GetLastWriteTimeUtc(f).Ticks));

    [Fact(DisplayName = "A read of a board whose note n5.md holds id 7 returns the notes and changes no file; the queued writer command then sets the id and the next read is clean")]
    public async Task AReadOfAMisnamedNoteWritesNothing()
    {
        Caches.Install();
        int item = main.CreateItem("Notes here");
        using Workspace workspace = await Opened();
        string file = Path.Combine(FolderOf(item), "notes", "n5.md");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "---\nid: 7\nby: someone\ncreated: 2026-12-01T10:00:00\n---\n# misnamed\n");   // from outside: a hand edit, another branch

        using ManualResetEventSlim gate = new(false);
        Task<CommandResult> held = workspace.Writer(main.Path).Do("held", () => { gate.Wait(Wait); return (true, ""); });   // the writer is busy: what the read queues waits behind it
        Notes.PublicDTOs.NotesRead read;
        using (OpenSpecStoreApi.InRepo(main.Path))
        {
            OpenSpecStoreApi.Verify();   // the look that finds the new file
            read = NotesCache.Current();
        }
        Assert.Contains(read.Notes, n => n.Id == 5 && n.Title == "misnamed");   // the file name's number
        Assert.Contains("id: 7", File.ReadAllText(file));   // the read wrote nothing

        gate.Set();
        await held.WaitAsync(Wait);
        await workspace.Resolved.WaitAsync(Wait);
        Assert.Contains("id: 5", File.ReadAllText(file));
        Assert.DoesNotContain("id: 7", File.ReadAllText(file));
        using (OpenSpecStoreApi.InRepo(main.Path)) Assert.Single(NotesCache.Current().Notes, n => n.Id == 5);
    }

    [Fact(DisplayName = "Notify alone, with no outside change, runs no repair and writes nothing")]
    public async Task NotifyAloneRunsNoRepair()
    {
        Caches.Install();
        main.CreateItem("First");
        using Workspace workspace = await Opened();
        CommandResult created = await workspace.Writer(main.Path).Do("CreateNew", () => { (bool ok, string message, int _) = WorkItemsApi.CreateNew("Backlog", null, ["me"]); return (ok, message); }).WaitAsync(Wait);   // the app made a folder: the folder stamp moved
        Assert.True(created.Success, created.Message);
        int scans = WorkItemsModule.DuplicateScans;
        Dictionary<string, (long, long)> files = FilesOf(main.Path);

        for (int i = 0; i < 5; i++) workspace.Notify();
        await workspace.Resolved.WaitAsync(Wait);

        Assert.Equal(scans, WorkItemsModule.DuplicateScans);
        Assert.Equal(files, FilesOf(main.Path));
    }

    [Fact(DisplayName = "Repairs of two repositories run at once: one repository's duplicate is repaired while the other's writer is held")]
    public async Task RepairsOfTwoRepositoriesRunInParallel()
    {
        using DemoRepo second = new();
        int a = main.CreateItem("A"), b = second.CreateItem("B");
        WriteItem(main.Path, "copied-a", a);
        WriteItem(second.Path, "copied-b", b);
        BoardWriter one = BoardWriter.For(main.Path), two = BoardWriter.For(second.Path);
        using ManualResetEventSlim gate = new(false);
        Task<CommandResult> held = one.Do("held", () => { gate.Wait(Wait); return (true, ""); });

        Task<CommandResult> first = one.Repair(BoardWriter.RepairDuplicates), other = two.Repair(BoardWriter.RepairDuplicates);
        CommandResult done = await other.WaitAsync(Wait);
        Assert.True(done.Success, done.Message);
        Assert.False(first.IsCompleted, "the held repository's repair ran before its writer was let go");
        using (OpenSpecStoreApi.InRepo(second.Path)) { OpenSpecStoreApi.Refresh(); Assert.Equal(2, WorkItemsApi.GetAll(includeHidden: true).Select(i => i.Id).Distinct().Count()); }

        gate.Set();
        Assert.True((await first.WaitAsync(Wait)).Success);
        using (OpenSpecStoreApi.InRepo(main.Path)) { OpenSpecStoreApi.Refresh(); Assert.Equal(2, WorkItemsApi.GetAll(includeHidden: true).Select(i => i.Id).Distinct().Count()); }
    }

    private static int StoredId(string folder) =>
        int.Parse(System.Text.RegularExpressions.Regex.Match(File.ReadAllText(Path.Combine(folder, ".openspec.yaml")), @"^\s+id:\s*(\d+)", System.Text.RegularExpressions.RegexOptions.Multiline).Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);

    private static string HandMade(string root, string folder)
    {
        string dir = Path.Combine(root, "openspec", "changes", folder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, ".openspec.yaml"), "schema: spec-driven\ncreated: 2026-12-01\n");   // no x-rtm.id: its number is provisional
        File.WriteAllText(Path.Combine(dir, "proposal.md"), "# Proposal\n");
        return dir;
    }

    [Fact(DisplayName = "A provisional number is stamped from the shared counter: one another worktree took is not stamped again, and two worktrees never stamp the same")]
    public void ProvisionalNumbersComeFromTheCounter()
    {
        int a = main.CreateItem("A");   // #wi1
        string mine = HandMade(main.Path, "hand-made");   // provisional #wi2
        WriteItem(main.Path, "copied-a", a);   // a twin: the repair stamps the provisional numbers before it hands out one
        SetCounter("work-item", 10);   // another worktree took 2..10 through the counter
        using (IDisposable repo = OpenSpecStoreApi.InRepo(main.Path))
        {
            OpenSpecStoreApi.Refresh();
            WorkItemsApi.ResolveDuplicateIds();
        }
        int stamped = StoredId(mine);
        Assert.True(stamped > 10, $"the provisional #wi2 was stamped as #wi{stamped}, a number the counter had handed out");

        string theirs = HandMade(other, "their-hand-made");   // provisional #wi1 in the other worktree
        using (IDisposable repo = OpenSpecStoreApi.InRepo(other))
        {
            OpenSpecStoreApi.Refresh();
            Assert.True(WorkItemsApi.Create("Made there").Success);   // a new item stamps the provisional ones first
        }
        int stampedThere = StoredId(theirs);
        using (IDisposable repo = OpenSpecStoreApi.InRepo(main.Path))
        {
            OpenSpecStoreApi.Refresh();
            List<int> here = [.. WorkItemsApi.GetAll(includeHidden: true).Select(i => i.Id)];
            Assert.Equal(here.Count, here.Distinct().Count());
            Assert.DoesNotContain(stampedThere, here);
        }
        Assert.True(stampedThere > stamped, $"the other worktree stamped #wi{stampedThere}");
    }

    // ── #wi254 C5: one reconcile loop in the writer: one walk, the watcher's paths and errors, the 5 s / 60 s timer, start; decision 7 completed ──

    // ── #wi254 C6: hand edits are adopted by a writer command; git's merge is resolved by one, never on git's watcher ──

    [Fact(DisplayName = "An item file edited by hand with no event becomes an event of this computer through an AdoptEdits command the reconcile queues, with no sync pass")]
    public async Task AHandEditIsAdoptedByAWriterCommand()
    {
        Caches.Install();
        int a = main.CreateItem("First");
        string data = Path.Combine(Path.GetTempPath(), "rtm-adopt-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            BoardStorageSettings storage = new(Path.Combine(data, "data"), StorageProviders.Builtin);
            SettingsStore settings = new(settingsFile);
            using TaskManager.BackgroundJobs.BoardSyncService sync = new(storage, new UiService { ToastLifetime = Timeout.InfiniteTimeSpan },
                new TaskManager.BackgroundJobs.SyncSetup(TimeSpan.FromMinutes(2)) { RealTimers = false, Jitter = () => 0, SettleWindow = TimeSpan.Zero }, settings);
            Assert.True(storage.Connect(main.Path, "folder").Success);
            Assert.True(storage.SetValue(main.Path, "path", Path.Combine(data, "storage")).Success);
            using Workspace workspace = new(settings, new UiService(), sync);
            Assert.True(workspace.Open(main.Path).Success);
            await workspace.Opened.WaitAsync(Wait);
            await sync.LastPass(main.Path).WaitAsync(Wait);   // the first pass seeds the events the files hold
            await workspace.Resolved.WaitAsync(Wait);
            BoardWriter writer = workspace.Writer(main.Path);
            int passes = sync.Runs(main.Path), adopted = writer.Ran("AdoptEdits");
            string yaml, log;
            using (OpenSpecStoreApi.InRepo(main.Path)) { string folder = WorkItemsApi.Get(a)!.Path; (yaml, log) = (Path.Combine(folder, ".openspec.yaml"), Path.Combine(folder, "events.log")); }
            string before = File.ReadAllText(log);

            EditOutside(yaml, "First", "Edited by hand");
            await writer.Reconcile([yaml]).WaitAsync(Wait);   // its walk queued the AdoptEdits on this writer before it ended
            await BoardWriter.Idle().WaitAsync(Wait);   // the AdoptEdits ended: Ran counts a command when it starts, and the log is not read while the command still writes it
            await workspace.Resolved.WaitAsync(Wait);

            Assert.Equal(adopted + 1, writer.Ran("AdoptEdits"));
            string added = File.ReadAllText(log)[before.Length..];
            Assert.Contains("Edited by hand", added);
            Assert.Contains("\"src\":\"file\"", added);   // adopted from the file: this computer's event
            Assert.Equal(passes, sync.Runs(main.Path));   // no pass was needed for it
            Assert.Equal("Edited by hand", TitleOf(a));
        }
        finally { try { Directory.Delete(data, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }

    [Fact(DisplayName = "The board files of an open git merge are resolved by a ResolveMerge command of the writer, never on git's watcher: the watcher's change returns at once, the file is merged when the writer runs it")]
    public async Task AGitMergeIsResolvedByAWriterCommand()
    {
        Caches.Install();
        int a = main.CreateItem("Merged by git");
        System.Collections.Concurrent.ConcurrentQueue<string> asked = new();
        string rel = "";
        const string Base = "# Tasks\n\n## 1. Tasks\n\n- [ ] 1.1 both had it\n", Ours = "# Tasks\n\n## 1. Tasks\n\n- [x] 1.1 both had it\n", Theirs = "# Tasks\n\n## 1. Tasks\n\n- [ ] 1.1 both had it\n- [ ] 1.2 from the other branch\n";
        GitHistory.GitHistoryModule.S.Runner = args =>
        {
            asked.Enqueue(string.Join(' ', args));
            if (args.Contains("--show-toplevel")) return (0, main.Path + "\n", "");
            if (args is ["check-ignore", ..]) return (1, "", "");
            if (args is ["ls-files", "-u", ..]) return (0, $"100644 {new string('1', 40)} 1\t{rel}\0100644 {new string('2', 40)} 2\t{rel}\0100644 {new string('3', 40)} 3\t{rel}\0", "");
            if (args is ["rev-parse", "-q", "--verify", ..]) return (0, new string('b', 40) + "\n", "");
            if (args is ["log", "-1", "--format=%ct", string rev]) return (0, rev.StartsWith('a') ? "200\n" : "100\n", "");
            if (args is ["show", string spec]) return (0, spec.StartsWith(":1:") ? Base : spec.StartsWith(":2:") ? Ours : Theirs, "");
            return (0, "", "");
        };
        using Workspace workspace = await Opened();
        BoardWriter writer = workspace.Writer(main.Path);
        string tasks;
        using (OpenSpecStoreApi.InRepo(main.Path)) tasks = Path.Combine(WorkItemsApi.Get(a)!.Path, "tasks.md");
        rel = Path.GetRelativePath(main.Path, tasks).Replace('\\', '/');
        File.WriteAllText(tasks, "# Tasks\n\n## 1. Tasks\n\n<<<<<<< HEAD\n- [x] 1.1 both had it\n=======\n- [ ] 1.1 both had it\n- [ ] 1.2 from the other branch\n>>>>>>> " + new string('a', 40) + "\n");
        File.WriteAllText(Path.Combine(main.Path, ".git", "MERGE_HEAD"), new string('a', 40) + "\n");   // git stopped in a merge
        int resolved = writer.Ran("ResolveMerge");
        using ManualResetEventSlim gate = new(false);
        Task<CommandResult> held = writer.Do("held", () => { gate.Wait(Wait); return (true, ""); });

        System.Diagnostics.Stopwatch watcher = System.Diagnostics.Stopwatch.StartNew();
        using (GitHistory.GitHistoryApi.InRepo(main.Path)) GitHistory.GitHistoryApi.RaiseChanged();   // what git's watcher does when the merge moved its files
        watcher.Stop();

        Assert.Contains("<<<<<<<", File.ReadAllText(tasks));   // not merged on the watcher's thread
        Assert.Equal(resolved, writer.Ran("ResolveMerge"));
        Assert.DoesNotContain(asked, c => c.StartsWith("ls-files -u", StringComparison.Ordinal));
        Assert.True(watcher.ElapsedMilliseconds < 2000, $"the watcher's change took {watcher.ElapsedMilliseconds} ms");
        gate.Set();
        await held.WaitAsync(Wait);
        await BoardWriter.Idle().WaitAsync(Wait);   // the ResolveMerge the watcher queued ended: Ran counts a command when it starts, and tasks.md is not read while the command still writes it
        await workspace.Resolved.WaitAsync(Wait);

        Assert.Equal(resolved + 1, writer.Ran("ResolveMerge"));
        string merged = File.ReadAllText(tasks);
        Assert.DoesNotContain("<<<<<<<", merged);
        Assert.Contains("1.2 from the other branch", merged);
        Assert.Contains(asked, c => c.StartsWith("add -- ", StringComparison.Ordinal) && c.Contains(rel));   // staged for the user to finish the merge
    }

    private string TitleOf(int id)
    {
        using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
        return ItemsCache.Snapshot().Items.Single(i => i.Id == id).Title;
    }

    private static void EditOutside(string file, string from, string to)
    {
        string text = File.ReadAllText(file);
        Assert.Contains(from, text);
        File.WriteAllText(file, text.Replace(from, to));
    }

    [Fact(DisplayName = "An item's file edited outside the app is on the board after one Reconcile command: one listing of the board, and only that item's folder read again")]
    public async Task OneReconcileTakesInAnOutsideEdit()
    {
        Caches.Install();
        main.CreateItem("First");
        int b = main.CreateItem("Second");
        main.CreateItem("Third");
        using Workspace workspace = await Opened();
        BoardWriter writer = workspace.Writer(main.Path);
        await writer.Reconcile().WaitAsync(Wait);
        EditOutside(Path.Combine(FolderOf(b), ".openspec.yaml"), "title: Second", "title: Second, edited outside");
        int reads = ItemsCache.FolderReads, listings = OpenSpecStoreApi.Listings, parts = OpenSpecStoreApi.FolderListings;

        CommandResult reconciled = await writer.Reconcile().WaitAsync(Wait);

        Assert.True(reconciled.Success, reconciled.Message);
        Assert.Equal("Second, edited outside", TitleOf(b));
        Assert.Equal(reads + 1, ItemsCache.FolderReads);   // that folder, no other
        Assert.Equal(listings + 1, OpenSpecStoreApi.Listings);   // the store's walk
        Assert.Equal(parts, OpenSpecStoreApi.FolderListings);   // and the index fingerprinted from it: no listing of its own
    }

    [Fact(DisplayName = "The writer's own write is no news to the next walk: the Reconcile after it reads no folder again and moves no version")]
    public async Task TheWritersOwnWriteIsNoNews()
    {
        Caches.Install();
        int a = main.CreateItem("First");
        main.CreateItem("Second");
        using Workspace workspace = await Opened();
        BoardWriter writer = workspace.Writer(main.Path);
        CommandResult written = await writer.Do("SetTitle", () => WorkItemsApi.SetTitle(a, "Renamed here")).WaitAsync(Wait);
        Assert.True(written.Success, written.Message);
        int reads = ItemsCache.FolderReads;
        long version, seq = writer.Seq;
        using (OpenSpecStoreApi.InRepo(main.Path)) version = OpenSpecStoreApi.Version;

        await writer.Reconcile().WaitAsync(Wait);

        Assert.Equal(reads, ItemsCache.FolderReads);
        Assert.Equal(seq, writer.Seq);
        using (OpenSpecStoreApi.InRepo(main.Path)) Assert.Equal(version, OpenSpecStoreApi.Version);
        Assert.Equal("Renamed here", TitleOf(a));
    }

    [Fact(DisplayName = "The file watcher's error (a buffer overflow) queues one Reconcile of everything, though it came twice; the watcher's buffer is 64 KB")]
    public async Task AWatcherErrorReconcilesEverythingOnce()
    {
        Caches.Install();
        main.CreateItem("First");
        OpenSpecStoreModule.State.RealWatcher = true;
        using Workspace workspace = await Opened();
        BoardWriter writer = workspace.Writer(main.Path);
        Repo repo;
        lock (OpenSpecStoreModule.Repos) repo = OpenSpecStoreModule.Repos[Path.GetFullPath(main.Path)];
        Assert.Equal(64 * 1024, repo.Watcher!.InternalBufferSize);
        int before = writer.Ran("Reconcile(all)");

        Assert.True(OpenSpecStoreModule.WatcherLost(main.Path, new InternalBufferOverflowException()));
        Assert.True(OpenSpecStoreModule.WatcherLost(main.Path, new InternalBufferOverflowException()));   // again, within the quiet time
        await Eventually(() => writer.Ran("Reconcile(all)") > before);
        await Task.Delay(700);
        await workspace.Resolved.WaitAsync(Wait);

        Assert.Equal(before + 1, writer.Ran("Reconcile(all)"));
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 3, 9, 0, 0, TimeSpan.Zero);
        private TimerCallback? tick;
        public override DateTimeOffset GetUtcNow() => Now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) { tick = callback; return new Still(); }
        public void Advance(TimeSpan by) { Now += by; tick?.Invoke(null); }
        private sealed class Still : ITimer { public bool Change(TimeSpan dueTime, TimeSpan period) => true; public void Dispose() { } public ValueTask DisposeAsync() => default; }
    }

    [Fact(DisplayName = "With no window focused the timer reconciles once a minute: an outside edit lands at 60 s and not before; with a window focused it lands within 5 s")]
    public async Task TheTimerReconcilesEveryMinuteUnfocusedAndEveryFiveSecondsFocused()
    {
        Caches.Install();
        int a = main.CreateItem("First");
        using Workspace workspace = await Opened();
        ManualClock clock = new();
        bool focused = false;
        workspace.StartVerifying(clock, () => focused);
        EditOutside(Path.Combine(FolderOf(a), ".openspec.yaml"), "title: First", "title: Edited while away");

        for (int i = 0; i < 11; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(5));
            await workspace.Resolved.WaitAsync(Wait);
            Assert.Equal("First", TitleOf(a));   // 55 s: not yet
        }
        clock.Advance(TimeSpan.FromSeconds(5));
        await workspace.Resolved.WaitAsync(Wait);
        Assert.Equal("Edited while away", TitleOf(a));   // 60 s

        focused = true;
        EditOutside(Path.Combine(FolderOf(a), ".openspec.yaml"), "title: Edited while away", "title: Edited while looking");
        clock.Advance(TimeSpan.FromSeconds(5));
        await workspace.Resolved.WaitAsync(Wait);
        Assert.Equal("Edited while looking", TitleOf(a));
    }

    private sealed class LinesLog(List<string> into) : Microsoft.Extensions.Logging.ILoggerProvider, Microsoft.Extensions.Logging.ILogger
    {
        public Microsoft.Extensions.Logging.ILogger CreateLogger(string category) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.EventId id, TState state, Exception? error, Func<TState, Exception?, string> format) { lock (into) into.Add(format(state, error)); }
        public void Dispose() { }
    }

    [Fact(DisplayName = "A merge whose event has no end and whose items are still there is completed at start, with one log line and its end in the project's log; a second start does nothing more")]
    public async Task AnUnfinishedMergeIsCompletedAtStart()
    {
        Caches.Install();
        int a = main.CreateItem("First"), b = main.CreateItem("Second");
        string first = FolderOf(a), second = FolderOf(b);
        using (OpenSpecStoreApi.InRepo(main.Path)) Assert.True(ProjectLog.MoveBegun("merge", [a, b], [first, second], $"merge-wi{a}-wi{b}").Success);   // as a merge killed right after writing its event leaves it
        Directory.CreateDirectory(Path.Combine(Changes, $"merge-wi{a}-wi{b}"));   // and the new folder it had begun to make
        List<string> logged = [];
        using Microsoft.Extensions.Logging.LoggerFactory factory = new([new LinesLog(logged)]);
        TaskManager.Helpers.AppLog.Use(factory);

        using (Workspace workspace = await Opened())
        {
            Assert.False(Directory.Exists(first), "the first source was left");
            Assert.False(Directory.Exists(second), "the second source was left");
            using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
            WorkItem merged = Assert.Single(ItemsCache.Snapshot().Items);
            Assert.Equal("First", merged.Title);
            Assert.Equal($"merge-wi{a}-wi{b}", merged.Folder);
            Assert.Single(WorkItemsApi.GetAll(includeHidden: true));
        }
        string[] completedLines = [.. logged.Where(l => l.Contains("Completed an interrupted move"))];
        Assert.Single(completedLines);
        Assert.Matches(@"\| moved \| .*""completed"":true", ProjectLogText);
        int ends = ProjectLogText.Split('\n').Count(l => l.Contains("| moved |"));

        BoardWriter.Close(main.Path);   // the app closed: the next start has a new writer
        using (Workspace again = await Opened())
        {
            using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
            Assert.Single(WorkItemsApi.GetAll(includeHidden: true));
        }
        Assert.Single(logged, l => l.Contains("Completed an interrupted move"));
        Assert.Equal(ends, ProjectLogText.Split('\n').Count(l => l.Contains("| moved |")));
    }

    [Fact(DisplayName = "config.yaml changed outside between the page's read and a command is taken in before the command: no stale refusal, both edits kept; a change between the command's read and its write is still refused")]
    public async Task ACommandTakesInAnOutsideEditFirst()
    {
        Caches.Install();
        int a = main.CreateItem("First");
        string config = Path.Combine(main.Path, "openspec", "config.yaml");
        File.WriteAllText(config, "schema: spec-driven\n");
        using Workspace workspace = await Opened();
        BoardWriter writer = workspace.Writer(main.Path);
        using (OpenSpecStoreApi.InRepo(main.Path)) _ = OpenSpecStoreApi.ReadConfigSection<List<string>>("statuses");   // what the page read
        File.WriteAllText(config, "# edited outside\n" + File.ReadAllText(config));

        CommandResult wrote = await writer.Do("WriteSection", () => OpenSpecStoreApi.WriteConfigSection("reconcileTest", new List<string> { "x" })).WaitAsync(Wait);

        Assert.True(wrote.Success, wrote.Message);
        string text = File.ReadAllText(config);
        Assert.Contains("# edited outside", text);
        Assert.Contains("reconcileTest", text);

        string yaml = Path.Combine(FolderOf(a), ".openspec.yaml");
        CommandResult conflict = await writer.Do(new BoardCommand("Conflict", () =>
        {
            string read = OpenSpecStoreApi.ReadText(yaml);   // the command's own read, after the look
            File.WriteAllText(yaml, read + "# another program, meanwhile\n");
            return OpenSpecStoreApi.WriteText(yaml, read + "# the command's\n");
        }, Folders: [FolderOf(a)])).WaitAsync(Wait);

        Assert.False(conflict.Success, "a file changed between the command's read and its write was written over");
        Assert.Contains("changed on disk", conflict.Message);
        Assert.Contains("another program", File.ReadAllText(yaml));
    }

    [Fact(DisplayName = "A file whose time is the walk's own is looked at again by the next walk: an edit that keeps its size and time is still found")]
    public async Task ARacyFileIsCheckedAgain()
    {
        Caches.Install();
        int a = main.CreateItem("First");
        using Workspace workspace = await Opened();
        BoardWriter writer = workspace.Writer(main.Path);
        string yaml = Path.Combine(FolderOf(a), ".openspec.yaml");
        DateTime stamp = DateTime.UtcNow.AddSeconds(1);   // as close to the walk as a clock tick can tell
        EditOutside(yaml, "title: First", "title: Fir5t");
        File.SetLastWriteTimeUtc(yaml, stamp);
        await writer.Reconcile().WaitAsync(Wait);
        Assert.Equal("Fir5t", TitleOf(a));

        EditOutside(yaml, "title: Fir5t", "title: Fir6t");   // same size
        File.SetLastWriteTimeUtc(yaml, stamp);   // same time
        int reads = ItemsCache.FolderReads;
        await writer.Reconcile().WaitAsync(Wait);

        Assert.Equal("Fir6t", TitleOf(a));
        Assert.Equal(reads + 1, ItemsCache.FolderReads);
    }

    // ── #wi254 2.12: a racy re-check that finds the same content asks nothing; an adoption walks only what the reconcile found changed; a warm start repairs and adopts nothing ──

    /// <summary>The app on <paramref name="root"/> with its sync connected to a folder storage, started the way the app starts (Register, then the load); its first pass and the start's commands done.</summary>
    private async Task<(Workspace Workspace, TaskManager.BackgroundJobs.BoardSyncService Sync)> Started(string data, bool register = true)
    {
        ItemsCache.UseIndex(Path.Combine(data, "index"));
        BoardStorageSettings storage = new(Path.Combine(data, "data"), StorageProviders.Builtin);
        SettingsStore settings = new(Path.Combine(data, "settings.json"));
        TaskManager.BackgroundJobs.BoardSyncService sync = new(storage, new UiService { ToastLifetime = Timeout.InfiniteTimeSpan },
            new TaskManager.BackgroundJobs.SyncSetup(TimeSpan.FromMinutes(2)) { RealTimers = false, Jitter = () => 0, SettleWindow = TimeSpan.Zero }, settings);
        if (storage.Config(main.Path) is null)
        {
            Assert.True(storage.Connect(main.Path, "folder").Success);
            Assert.True(storage.SetValue(main.Path, "path", Path.Combine(data, "storage")).Success);
        }
        Workspace workspace = new(settings, new UiService(), sync);
        if (register) { Assert.True(workspace.Register(main.Path).Success); await workspace.LoadAsync(main.Path).WaitAsync(Wait); }
        else Assert.True(workspace.Open(main.Path).Success);
        await workspace.Opened.WaitAsync(Wait);
        await sync.LastPass(main.Path).WaitAsync(Wait);
        await BoardWriter.Idle().WaitAsync(Wait);
        await workspace.Resolved.WaitAsync(Wait);
        return (workspace, sync);
    }

    [Fact(DisplayName = "An AdoptEdits the reconcile asks walks only the folders it found changed, and a racy file looked at again with the same content asks no AdoptEdits")]
    public async Task AnAdoptionWalksOnlyWhatChangedAndARacyRecheckAsksNothing()
    {
        Caches.Install();
        int a = main.CreateItem("First");
        main.CreateItem("Second");
        main.CreateItem("Third");
        string data = Path.Combine(Path.GetTempPath(), "rtm-racy-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            (Workspace workspace, TaskManager.BackgroundJobs.BoardSyncService sync) = await Started(data, register: false);
            using (workspace)
            using (sync)
            {
                BoardWriter writer = workspace.Writer(main.Path);
                string yaml = Path.Combine(FolderOf(a), ".openspec.yaml");
                int adopted = writer.Ran(BoardWriter.AdoptEdits), visits = WorkItems.WorkItemsModule.ReplayVisits;

                EditOutside(yaml, "First", "Edited by hand");
                File.SetLastWriteTimeUtc(yaml, DateTime.UtcNow.AddSeconds(1));   // as close to the walk as a clock tick can tell: racy
                await writer.Reconcile([yaml]).WaitAsync(Wait);
                await BoardWriter.Idle().WaitAsync(Wait);

                Assert.Equal(adopted + 1, writer.Ran(BoardWriter.AdoptEdits));
                Assert.Equal(visits + 1, WorkItems.WorkItemsModule.ReplayVisits);   // the one folder the walk found changed, not the board's three
                Assert.Contains("Edited by hand", File.ReadAllText(Path.Combine(FolderOf(a), "events.log")));

                await writer.Reconcile().WaitAsync(Wait);   // the racy file is looked at again: the same content
                await BoardWriter.Idle().WaitAsync(Wait);

                Assert.Equal(adopted + 1, writer.Ran(BoardWriter.AdoptEdits));
            }
        }
        finally { try { Directory.Delete(data, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }

    [Fact(DisplayName = "A warm start on an unchanged board: the start's RepairDuplicates and AdoptEdits read no folder (no notes folder, no duplicate scan, no item folder listed or read)")]
    public async Task AWarmStartRepairsAndAdoptsNothing()
    {
        Caches.Install();
        int a = main.CreateItem("First"), b = main.CreateItem("Second");
        using (OpenSpecStoreApi.InRepo(main.Path)) { Assert.True(Notes.NotesApi.Create(a, "me", new DateTime(2026, 12, 3, 9, 0, 0)).Success); Assert.True(Notes.NotesApi.Create(b, "me", new DateTime(2026, 12, 3, 9, 1, 0)).Success); }
        string data = Path.Combine(Path.GetTempPath(), "rtm-warm-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            (Workspace first, TaskManager.BackgroundJobs.BoardSyncService firstSync) = await Started(data);
            Assert.True(first.Writer(main.Path).Ran(BoardWriter.RepairDuplicates) > 0);
            first.SaveIndexes();
            first.Dispose();
            firstSync.Dispose();
            BoardWriter.Close(main.Path);

            IsolatedModuleState.Begin();   // the app closed: the next start is a new process
            (Workspace again, TaskManager.BackgroundJobs.BoardSyncService againSync) = await Started(data);
            using (again)
            using (againSync)
            {
                BoardWriter writer = again.Writer(main.Path);
                Assert.True(writer.Ran(BoardWriter.RepairDuplicates) > 0, "the start asked for the repair");
                Assert.True(writer.Ran(BoardWriter.AdoptEdits) > 0, "the first pass adopted");
                Assert.Equal(0, Notes.NotesModule.FolderReads);
                Assert.Equal(0, WorkItems.WorkItemsModule.DuplicateScans);
                Assert.Equal(0, WorkItems.WorkItemsModule.ReplayFolderReads);
            }
        }
        finally { try { Directory.Delete(data, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }

    // #wi254 C7 (decision #n971): one board per repository, the base checkout's. A path in a linked worktree resolves to the main worktree of its git common dir (read from the .git file, its
    // gitdir and commondir: no git process); a path in another repository keeps that repository; a folder with no git keeps the nearest openspec/.
    [Fact(DisplayName = "The board root of a worktree's path, of a path nested in it and of the base checkout's path is the base checkout; a folder with no git and another repository keep their own")]
    public void ResolveRootMapsAWorktreeToItsBase()
    {
        string tree = main.AddWorktree("c7");
        string nested = Path.Combine(tree, "openspec", "changes", "elsewhere", "notes");
        using DemoRepo plain = new();   // no .git at all
        using DemoRepo another = new();
        string anotherTree = another.AddWorktree("c7-other");
        string Root(string path) => TaskManager.Mcp.BoardTools.ResolveRoot(path);

        Assert.Equal(main.Path, Root(tree));
        Assert.Equal(main.Path, Root(nested));
        Assert.Equal(main.Path, Root(Path.Combine(nested, "n500.md")));
        Assert.Equal(main.Path, Root(Path.Combine(tree, "src", "not-made-yet")));   // a folder the worktree does not have yet
        Assert.Equal(main.Path, Root(other));   // a worktree whose admin folder has no commondir file (git's older layout: <common>/worktrees/<name>)
        Assert.Equal(main.Path, Root(main.Path));
        Assert.Equal(main.Path, Root(Path.Combine(main.Path, "openspec", "changes")));
        Assert.Equal(plain.Path, Root(plain.Path));
        Assert.Equal(plain.Path, Root(Path.Combine(plain.Path, "openspec", "changes")));
        Assert.Equal(another.Path, Root(anotherTree));   // another repository, named explicitly: its own base, not this one
        Assert.Equal(another.Path, Root(another.Path));
        Assert.Equal(main.Path, OpenSpecStoreApi.FindRepoRoot(nested));   // the one rule, for the chat's links too
    }

    // ── #wi254 C8 (decision 5, #n977): the persisted index is a SQLite database, written only by the board writer, one transaction per command; the start paints from it ──

    /// <summary>The app on the demo repository with its index kept under <paramref name="data"/>, started the way the app starts (Register, then the load), with no sync; every start command done.</summary>
    private async Task<Workspace> StartedWithIndex(string data, bool register = true)
    {
        ItemsCache.UseIndex(Path.Combine(data, "index"));
        Caches.Install();
        Workspace workspace = new(new SettingsStore(Path.Combine(data, "settings.json")), new UiService());
        Assert.True(workspace.Register(main.Path).Success);
        if (register) await StartLoad(workspace);
        return workspace;
    }

    private static async Task StartLoad(Workspace workspace)
    {
        string root = workspace.Root!;
        await workspace.LoadAsync(root).WaitAsync(Wait);
        await BoardWriter.Idle().WaitAsync(Wait);
    }

    /// <summary>The app closed: its writer drains and its database is closed, as the process's end would.</summary>
    private void Closed(Workspace workspace)
    {
        workspace.SaveIndexes();
        BoardWriter writer = workspace.Writer(main.Path);
        workspace.Dispose();
        BoardWriter.Close(main.Path);
        Assert.True(writer.WaitClosed(Wait));
        IndexDb.Release(main.Path);
    }

    private static string IndexFileOf(string data, string root) => IndexDb.PathFor(Path.Combine(data, "index"), root);

    private static object? Scalar(string db, string sql)
    {
        using Microsoft.Data.Sqlite.SqliteConnection c = IndexDb.OpenReadOnly(db);
        using Microsoft.Data.Sqlite.SqliteCommand cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    private static string TempData(string name) => Path.Combine(Path.GetTempPath(), "rtm-" + name + "-" + Guid.NewGuid().ToString("N")[..8]);

    private static void DeleteData(string data)
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(data, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    [Fact(DisplayName = "A command's writes are in the index database in one transaction with the writer's Seq: the item row, its event, a new note's body and meta.seq; a reader sees none of it until the commit")]
    public async Task ACommandsWritesAreInTheDatabaseInOneTransaction()
    {
        int a = main.CreateItem("First");
        main.CreateItem("Second");
        string data = TempData("db-commit");
        try
        {
            using Workspace workspace = await StartedWithIndex(data);
            BoardWriter writer = workspace.Writer(main.Path);
            string db = IndexFileOf(data, main.Path);
            Assert.Equal(2L, Scalar(db, "SELECT count(*) FROM items"));
            Assert.Equal((long)IndexDb.SchemaVersion, Scalar(db, "PRAGMA user_version"));

            (object? Status, object? Seq)? inside = null;
            Caches.S.IndexBeforeCommit = () => inside ??= (Scalar(db, $"SELECT status FROM items WHERE id = {a}"), Scalar(db, "SELECT value FROM meta WHERE key = 'seq'"));   // another connection, mid-transaction
            CommandResult done = await writer.Do("SetStatus", () => WorkItemsApi.SetStatus(a, "In Progress")).WaitAsync(Wait);
            Caches.S.IndexBeforeCommit = null;

            Assert.True(done.Success, done.Message);
            Assert.NotNull(inside);
            Assert.NotEqual("In Progress", inside.Value.Status);   // not committed yet: the reader sees the last commit
            Assert.NotEqual(done.Seq.ToString(System.Globalization.CultureInfo.InvariantCulture), inside.Value.Seq);
            Assert.Equal("In Progress", Scalar(db, $"SELECT status FROM items WHERE id = {a}"));
            Assert.Equal(done.Seq.ToString(System.Globalization.CultureInfo.InvariantCulture), Scalar(db, "SELECT value FROM meta WHERE key = 'seq'"));
            Assert.Equal(1L, Scalar(db, $"SELECT count(*) FROM events e JOIN items i ON i.folder = e.folder WHERE i.id = {a} AND e.kind = 'status' AND e.text LIKE '%In Progress%'"));

            CommandResult noted = await writer.Do("AddNote", () =>
            {
                (bool ok, string message, int id) = NotesApi.Create(a, "me", new DateTime(2026, 12, 3, 9, 0, 0));
                return ok ? NotesApi.SaveBody(id, "The bulkhead held under load.") : (ok, message);
            }).WaitAsync(Wait);
            Assert.True(noted.Success, noted.Message);
            Assert.Equal("The bulkhead held under load.", ((string?)Scalar(db, $"SELECT body FROM notes WHERE item_id = {a}"))?.Trim());
            Assert.Equal(noted.Seq.ToString(System.Globalization.CultureInfo.InvariantCulture), Scalar(db, "SELECT value FROM meta WHERE key = 'seq'"));
            Closed(workspace);
        }
        finally { DeleteData(data); }
    }

    [Fact(DisplayName = "A start with an index database paints the open items and their notes from it with no board file opened (a held proposal and note), and the start's reconcile then reads no folder")]
    public async Task AStartPaintsFromTheDatabaseWithoutReadingBoardFiles()
    {
        int a = main.CreateItem("First"), b = main.CreateItem("Second");
        using (OpenSpecStoreApi.InRepo(main.Path)) { Assert.True(NotesApi.Create(a, "me", new DateTime(2026, 12, 3, 9, 0, 0)).Success); Assert.True(NotesApi.Create(b, "me", new DateTime(2026, 12, 3, 9, 1, 0)).Success); }
        foreach (string file in Directory.GetFiles(Changes, "*", SearchOption.AllDirectories)) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-5));   // written a while ago: no folder is racy when the first run reads it
        string data = TempData("db-paint");
        try
        {
            Closed(await StartedWithIndex(data));
            string heldProposal = Path.Combine(FolderOf(a), "proposal.md"), heldNote = Directory.GetFiles(Path.Combine(FolderOf(b), "notes"), "n*.md").Single();

            IsolatedModuleState.Begin();   // the app closed: the next start is a new process
            using FileStream proposal = new(heldProposal, FileMode.Open, FileAccess.Read, FileShare.None);   // held by another program: opening it would fail
            using FileStream note = new(heldNote, FileMode.Open, FileAccess.Read, FileShare.None);
            using Workspace again = await StartedWithIndex(data, register: false);

            Assert.Equal(["First", "Second"], ItemsCache.LastSeen()!.Items.Select(i => i.Title).Order());   // painted at Register, before the load
            Assert.Equal(2, NotesCache.Snapshot().Notes.Count);
            Assert.Equal(0, ItemsCache.FolderReads);

            await StartLoad(again);

            Assert.Equal(0, ItemsCache.FolderReads);   // the reconcile listed the board and found every folder as the database holds it
            Assert.Equal(0, Notes.NotesModule.FolderReads);
            Assert.All(ItemsCache.LastSeen()!.Items, i => Assert.Null(i.Warning));
            Assert.Equal(2, NotesCache.Snapshot().Notes.Count);
            Closed(again);
        }
        finally { DeleteData(data); }
    }

    [Fact(DisplayName = "An index database of another user_version, or a damaged one (truncated), is deleted and built again from the files: nothing painted from it, its rows and an ok integrity check after the load; the old JSON index goes")]
    public async Task AnotherVersionOrADamagedDatabaseIsBuiltAgain()
    {
        main.CreateItem("First");
        main.CreateItem("Second");
        string data = TempData("db-rebuild");
        try
        {
            string oldJson = IndexDb.OldJsonFor(Path.Combine(data, "index"), main.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(oldJson)!);
            File.WriteAllText(oldJson, "{\"version\":1}");
            Closed(await StartedWithIndex(data));
            string db = IndexFileOf(data, main.Path);
            Assert.False(File.Exists(oldJson));   // the format-1 file went with the first build

            using (Microsoft.Data.Sqlite.SqliteConnection c = new($"Data Source={db};Pooling=False"))
            {
                c.Open();
                using Microsoft.Data.Sqlite.SqliteCommand cmd = c.CreateCommand();
                cmd.CommandText = "PRAGMA user_version = 1";
                cmd.ExecuteNonQuery();
            }
            foreach (string damage in new[] { "version", "truncated" })
            {
                if (damage == "truncated")
                {
                    using (FileStream f = new(db, FileMode.Open, FileAccess.Write)) f.SetLength(700);
                    foreach (string side in new[] { db + "-wal", db + "-shm" }) File.Delete(side);
                }
                IsolatedModuleState.Begin();
                using Workspace again = await StartedWithIndex(data, register: false);
                Assert.Null(ItemsCache.LastSeen());   // nothing painted: the database did not fit
                await StartLoad(again);

                Assert.Equal(2, ItemsCache.LastSeen()!.Items.Count);
                Assert.True(ItemsCache.FolderReads >= 2, damage);   // read from the files
                Assert.Equal((long)IndexDb.SchemaVersion, Scalar(db, "PRAGMA user_version"));
                Assert.Equal(2L, Scalar(db, "SELECT count(*) FROM items"));
                Assert.Equal("ok", Scalar(db, "PRAGMA integrity_check"));
                Closed(again);
            }
        }
        finally { DeleteData(data); }
    }

    [Fact(DisplayName = "A commit that dies inside its transaction leaves the database as it was, intact (integrity_check ok); the next command saves what it missed")]
    public async Task ACommitThatDiesMidTransactionLeavesTheDatabaseIntact()
    {
        int a = main.CreateItem("First");
        string data = TempData("db-kill");
        try
        {
            using Workspace workspace = await StartedWithIndex(data);
            BoardWriter writer = workspace.Writer(main.Path);
            string db = IndexFileOf(data, main.Path);
            object? seq = Scalar(db, "SELECT value FROM meta WHERE key = 'seq'");

            Caches.S.IndexBeforeCommit = () => throw new IOException("killed mid-transaction");
            CommandResult done = await writer.Do("SetTitle", () => WorkItemsApi.SetTitle(a, "Renamed")).WaitAsync(Wait);
            Caches.S.IndexBeforeCommit = null;

            Assert.True(done.Success, done.Message);   // the files were written: the command succeeded
            Assert.Equal("First", Scalar(db, $"SELECT title FROM items WHERE id = {a}"));
            Assert.Equal(seq, Scalar(db, "SELECT value FROM meta WHERE key = 'seq'"));
            Assert.Equal("ok", Scalar(db, "PRAGMA integrity_check"));
            Assert.Equal(0L, Scalar(db, "SELECT count(*) FROM items_fts WHERE items_fts MATCH 'Renamed'"));

            await writer.Reconcile().WaitAsync(Wait);   // the next command
            Assert.Equal("Renamed", Scalar(db, $"SELECT title FROM items WHERE id = {a}"));
            Assert.Equal(1L, Scalar(db, "SELECT count(*) FROM items_fts WHERE items_fts MATCH 'Renamed'"));
            Assert.Equal("ok", Scalar(db, "PRAGMA integrity_check"));
            Closed(workspace);
        }
        finally { DeleteData(data); }
    }

    [Fact(DisplayName = "A read-only connection of its own (as another process opens it) reads the index database all the while the writer commits, with no SQLITE_BUSY")]
    public async Task AReadOnlyConnectionReadsWhileTheWriterCommits()
    {
        int a = main.CreateItem("First");
        string data = TempData("db-readers");
        try
        {
            using Workspace workspace = await StartedWithIndex(data);
            BoardWriter writer = workspace.Writer(main.Path);
            string db = IndexFileOf(data, main.Path);
            using CancellationTokenSource stop = new();
            int reads = 0;
            Exception? failed = null;
            Thread reader = new(() =>
            {
                try
                {
                    using Microsoft.Data.Sqlite.SqliteConnection c = IndexDb.OpenReadOnly(db);
                    using Microsoft.Data.Sqlite.SqliteCommand cmd = c.CreateCommand();
                    cmd.CommandText = "SELECT (SELECT count(*) FROM items) + (SELECT count(*) FROM events) + (SELECT length(value) FROM meta WHERE key = 'seq')";
                    while (!stop.IsCancellationRequested) { cmd.ExecuteScalar(); reads++; }
                }
                catch (Exception e) { failed = e; }
            });
            reader.Start();
            for (int i = 0; i < 25; i++)
                Assert.True((await writer.Do("SetTitle", () => WorkItemsApi.SetTitle(a, "Title " + i)).WaitAsync(Wait)).Success);
            stop.Cancel();
            reader.Join(Wait);

            Assert.Null(failed);
            Assert.True(reads > 25, $"{reads} reads");
            Assert.Equal("Title 24", Scalar(db, $"SELECT title FROM items WHERE id = {a}"));
            Closed(workspace);
        }
        finally { DeleteData(data); }
    }

    [Fact(DisplayName = "Search finds an item by a word of its description and a note by a word of its body, best first by bm25, with the words in brackets in the snippet; a newer search replaces one still in its quiet time")]
    public async Task SearchFindsItemsAndNotesRankedWithSnippets()
    {
        int a = main.CreateItem("Valve work"), b = main.CreateItem("Other work");
        main.CreateItem("Unrelated");
        using (OpenSpecStoreApi.InRepo(main.Path))
        {
            Assert.True(WorkItemsApi.SetDescription(a, "The zephyrine valve leaks. Every zephyrine seal was replaced.").Success);
            Assert.True(WorkItemsApi.SetDescription(b, "A long note about pumps, gaskets, hoses and one zephyrine part among many other parts of the line.").Success);
            (bool ok, string message, int id) = NotesApi.Create(b, "me", new DateTime(2026, 12, 3, 9, 0, 0));
            Assert.True(ok, message);
            Assert.True(NotesApi.SaveBody(id, "Found quillwort growing in the drain.").Success);
        }
        string data = TempData("db-search");
        try
        {
            using Workspace workspace = await StartedWithIndex(data);

            IReadOnlyList<SearchHit> valve = await ItemsCache.Search(main.Path, "zephyrine").WaitAsync(Wait);
            Assert.Equal([a, b], valve.Select(h => h.Id));   // ranked: the item that says it twice in a short text first
            Assert.All(valve, h => Assert.Equal("item", h.Kind));
            Assert.Contains("[zephyrine]", valve[0].Snippet);
            Assert.True(valve[0].Rank < valve[1].Rank);

            IReadOnlyList<SearchHit> plant = await ItemsCache.Search(main.Path, "quillwort").WaitAsync(Wait);
            SearchHit hit = Assert.Single(plant);
            Assert.Equal(("note", b), (hit.Kind, hit.ItemId));
            Assert.Contains("[quillwort]", hit.Snippet);

            Task<IReadOnlyList<SearchHit>> typing = ItemsCache.Search(main.Path, "quill"), typed = ItemsCache.Search(main.Path, "quillw");
            Assert.Empty(await typing.WaitAsync(Wait));   // replaced by the next keystroke's search
            Assert.Single(await typed.WaitAsync(Wait));   // the last word is a prefix
            Closed(workspace);
        }
        finally { DeleteData(data); }
    }

    [Fact(DisplayName = "When the writer has been idle a while after a commit, it checkpoints the index database and truncates its WAL")]
    public async Task AnIdleWriterTruncatesTheWal()
    {
        int a = main.CreateItem("First");
        string data = TempData("db-idle");
        try
        {
            Caches.S.IndexIdleAfter = TimeSpan.FromMilliseconds(400);
            Fakes.FakeClock clock = new();
            Caches.S.Time = clock;   // the writer's idle timer fires when the test says
            using Workspace workspace = await StartedWithIndex(data);
            BoardWriter writer = workspace.Writer(main.Path);
            string wal = IndexFileOf(data, main.Path) + "-wal";
            int idle = writer.Ran(BoardWriter.IndexIdle);

            Assert.True((await writer.Do("SetTitle", () => WorkItemsApi.SetTitle(a, "Renamed")).WaitAsync(Wait)).Success);
            Assert.True(new System.IO.FileInfo(wal).Length > 0);

            clock.Advance(TimeSpan.FromMilliseconds(400));   // the writer has been idle a while: its maintenance is queued
            await BoardWriter.Idle().WaitAsync(Wait);   // and has run
            Assert.True(writer.Ran(BoardWriter.IndexIdle) > idle);
            Assert.Equal(0, new System.IO.FileInfo(wal).Length);
            Closed(workspace);
        }
        finally { DeleteData(data); }
    }

    // #wi254 C7 follow-up (decision #n971): a worktree path opened as a project is the base checkout's board, not a second board with the worktree's stale copy.
    [Fact(DisplayName = "Opening a worktree's path as a project opens the base checkout's board: one root, one writer, one tab, the base path in the settings, the worktree named as a hint")]
    public async Task OpeningAWorktreeOpensTheBaseBoard()
    {
        string tree = main.AddWorktree("tab");
        HandClock clock = new();
        SettingsStore settings = new(settingsFile) { Time = clock };
        using Workspace workspace = new(settings, new UiService());
        Assert.True(workspace.OpenTab(tree).Success);
        await workspace.Opened.WaitAsync(Wait);
        string key = SettingsStore.Key(main.Path);

        Assert.Equal([key], OpenSpecStoreApi.OpenRoots.Select(SettingsStore.Key));
        Assert.Equal(key, SettingsStore.Key(workspace.Root!));
        Assert.Equal([key], workspace.OpenRepos.Select(SettingsStore.Key));
        Assert.Equal([key], TaskManager.AppState.Caches.S.Writers.Keys.Select(SettingsStore.Key));
        Assert.Equal(key, SettingsStore.Key(settings.Current.LastRepo!));
        Assert.Equal(Path.GetFileName(tree), workspace.WorktreeHint(main.Path));   // the worktree's folder
        Assert.Null(workspace.WorktreeHint(tree));   // the hint is of the base's tab

        clock.Advance(TimeSpan.Zero);   // the pool's turn
        SettingsStore saved = new(settingsFile);
        Assert.Equal([key], saved.Current.OpenRepos!.Select(SettingsStore.Key));
        Assert.Equal(key, SettingsStore.Key(saved.Current.LastRepo!));
    }

    [Fact(DisplayName = "Opening a worktree's path while its base checkout is open switches to the base's tab and adds none, with no hint; the start's register does the same")]
    public async Task OpeningAWorktreeWhileTheBaseIsOpenActivatesIt()
    {
        string tree = main.AddWorktree("again");
        using DemoRepo second = new();
        SettingsStore settings = new(settingsFile);
        using Workspace workspace = new(settings, new UiService());
        Assert.True(workspace.OpenTab(main.Path).Success);
        Assert.True(workspace.OpenTab(second.Path).Success);   // the second project is the active one
        await workspace.Opened.WaitAsync(Wait);
        Assert.Equal(SettingsStore.Key(second.Path), SettingsStore.Key(workspace.Root!));

        Assert.True(workspace.OpenTab(tree).Success);
        await workspace.Opened.WaitAsync(Wait);
        Assert.Equal(SettingsStore.Key(main.Path), SettingsStore.Key(workspace.Root!));   // the base's tab is the shown one
        Assert.Equal(SettingsStore.Key(main.Path), SettingsStore.Key(workspace.ViewRoot!));
        Assert.Equal(new[] { SettingsStore.Key(main.Path), SettingsStore.Key(second.Path) }.Order(), workspace.OpenRepos.Select(SettingsStore.Key).Order());   // two tabs, as before (the same two, whatever order: the paths are random, and OpenTab of an open tab moves it last)
        Assert.Equal(2, workspace.OpenRepos.Count);
        Assert.Equal(2, OpenSpecStoreApi.OpenRoots.Count);
        Assert.Equal(2, TaskManager.AppState.Caches.S.Writers.Count);
        Assert.Null(workspace.WorktreeHint(main.Path));   // it was open already: the owner did not open it through the worktree
    }

    [Fact(DisplayName = "A worktree path an older version left in the settings is the base's path after the start: the last repository and the open tabs, once")]
    public async Task AWorktreePathInTheSettingsIsMigrated()
    {
        string tree = main.AddWorktree("old");
        using DemoRepo second = new();
        SettingsStore seed = new(settingsFile);
        seed.Update(s => s with { LastRepo = tree, OpenRepos = [second.Path, tree, main.Path] });
        seed.Flush();
        SettingsStore settings = new(settingsFile);
        using Workspace workspace = new(settings, new UiService());
        Assert.True(workspace.Register(settings.Current.LastRepo!).Success);
        await workspace.LoadAsync(main.Path).WaitAsync(Wait);
        string key = SettingsStore.Key(main.Path);

        Assert.Equal([SettingsStore.Key(second.Path), key], settings.Current.OpenRepos!.Select(SettingsStore.Key));
        Assert.Equal(key, SettingsStore.Key(settings.Current.LastRepo!));
        Assert.Equal(key, SettingsStore.Key(workspace.Root!));
        Assert.Equal(2, OpenSpecStoreApi.OpenRoots.Count);
        Assert.Equal(2, TaskManager.AppState.Caches.S.Writers.Count);
        Assert.Equal(Path.GetFileName(tree), workspace.WorktreeHint(main.Path));
    }

    [Fact(DisplayName = "The id counters' git dir and the board root read a worktree's .git file the same way: with a commondir file, with a commondir that is not the usual two levels up, without one, and for a submodule")]
    public void CommonDirAndFindRepoRootAgree()
    {
        string git = Path.Combine(main.Path, ".git");
        string usual = main.AddWorktree("usual");   // commondir: ../..
        Assert.Equal(git, IdAllocator.CommonDir(usual));
        Assert.Equal(main.Path, OpenSpecStoreApi.FindRepoRoot(usual));

        Assert.Equal(git, IdAllocator.CommonDir(other));   // no commondir file: <common>/worktrees/<name>
        Assert.Equal(main.Path, OpenSpecStoreApi.FindRepoRoot(other));

        string nested = main.AddWorktree("deep");   // an admin folder not directly under worktrees/: only its commondir file says where the common dir is
        string admin = Path.Combine(git, "worktrees", "deep"), moved = Path.Combine(git, "worktrees", "group", "deep");
        Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
        Directory.Move(admin, moved);
        File.WriteAllText(Path.Combine(nested, ".git"), "gitdir: " + moved + "\n");
        File.WriteAllText(Path.Combine(moved, "commondir"), "../../..\n");
        Assert.Equal(git, IdAllocator.CommonDir(nested));
        Assert.Equal(main.Path, OpenSpecStoreApi.FindRepoRoot(nested));

        string sub = main.Path + "-sub", subGit = Path.Combine(git, "modules", "sub");   // a submodule: its own git dir and its own board
        Directory.CreateDirectory(Path.Combine(sub, "openspec"));
        Directory.CreateDirectory(subGit);
        File.WriteAllText(Path.Combine(sub, ".git"), "gitdir: " + subGit + "\n");
        try
        {
            Assert.Equal(subGit, IdAllocator.CommonDir(sub));
            Assert.Equal(sub, OpenSpecStoreApi.FindRepoRoot(sub));
        }
        finally { Directory.Delete(sub, recursive: true); }
    }

    [Fact(DisplayName = "A board with its own openspec folder inside a linked worktree is its own board, not the base checkout's (a test app's demo board)")]
    public void ABoardNestedInAWorktreeIsItsOwn()
    {
        string tree = main.AddWorktree("holder");
        string demo = Path.Combine(tree, "tests", "out", "demo");
        Directory.CreateDirectory(Path.Combine(demo, "openspec", "changes"));
        Directory.CreateDirectory(Path.Combine(main.Path, "tests", "out", "demo"));   // the base has the same folder but no board in it: still not the answer
        Assert.Equal(demo, OpenSpecStoreApi.FindRepoRoot(demo));
        Assert.Equal(demo, OpenSpecStoreApi.FindRepoRoot(Path.Combine(demo, "openspec", "changes")));
        Assert.Null(OpenSpecStoreApi.BaseOfWorktree(demo));
        Assert.Equal(main.Path, OpenSpecStoreApi.FindRepoRoot(tree));   // the worktree's own copy of the repository's board still maps to the base
        Assert.Equal(main.Path, OpenSpecStoreApi.FindRepoRoot(Path.Combine(tree, "tests")));
    }

    // ── #wi254 decision 3 (#n973): one app instance per user and app folder; one writer per board, holding <git common dir>/rtm/writer.lock while the repository is open ──

    /// <summary>Another app instance's hold on the board's writer lock, as it leaves it: the lock file open with no sharing and its holder named beside it (writer.lock.who).</summary>
    private static FileStream AnotherInstanceHolds(string root, string who = "pid 4242 on OTHERPC since 2026-12-03 09:00")
    {
        string path = WriterLock.PathFor(root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".who", who);
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact(DisplayName = "Another instance holding the board's writer lock opens it read-only: a page write and a tool write refuse naming the holder, reads work; once it lets go, writes work within 5 s")]
    public async Task AnotherHolderOpensTheBoardReadOnly()
    {
        Caches.Install();
        int a = main.CreateItem("First");
        FileStream held = AnotherInstanceHolds(main.Path);
        try
        {
            using Workspace workspace = await Opened();
            ManualClock clock = new();
            workspace.StartVerifying(clock, () => true);
            Assert.Equal("Another Repo Tasks instance (pid 4242 on OTHERPC since 2026-12-03 09:00) owns this board; opened read-only", workspace.ReadOnly(main.Path));

            (bool made, string why, _) = await workspace.CreateItem();
            Assert.False(made);
            Assert.Contains("pid 4242 on OTHERPC since 2026-12-03 09:00", why);
            TaskManager.Mcp.BoardTools tools = new();
            ModelContextProtocol.McpException refused = await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => tools.BoardLog(a, "started here", agent: "Claude test", repo: main.Path));
            Assert.Contains("pid 4242 on OTHERPC since 2026-12-03 09:00", refused.Message);
            Assert.Equal("First", (await tools.BoardGet(a, repo: main.Path)).Title);   // reads work
            Assert.Single(Directory.GetDirectories(Changes), d => Path.GetFileName(d) != "archive");
            Assert.DoesNotContain("started here", File.ReadAllText(main.LogPath(a)));

            held.Dispose();   // the other instance closed
            clock.Advance(TimeSpan.FromSeconds(5));
            await workspace.Resolved.WaitAsync(Wait);
            Assert.Null(workspace.ReadOnly(main.Path));
            (made, why, _) = await workspace.CreateItem();
            Assert.True(made, why);
            await tools.BoardLog(a, "started here", agent: "Claude test", repo: main.Path);
            Assert.Contains("started here", File.ReadAllText(main.LogPath(a)));
        }
        finally { held.Dispose(); }
    }

    [Fact(DisplayName = "The writer lock lives in the git common dir: a worktree's path and the base checkout's path contend for one lock")]
    public async Task AWorktreeAndItsBaseShareOneWriterLock()
    {
        string tree = main.AddWorktree("lock");
        Assert.Equal(Path.Combine(main.Path, ".git", "rtm", "writer.lock"), WriterLock.PathFor(main.Path));
        Assert.Equal(WriterLock.PathFor(main.Path), WriterLock.PathFor(tree));
        Assert.Equal(WriterLock.PathFor(main.Path), WriterLock.PathFor(other));   // git's older layout, no commondir file
        Caches.Install();
        using FileStream held = AnotherInstanceHolds(tree);   // taken through the worktree's path
        using Workspace workspace = await Opened();
        Assert.Contains("pid 4242 on OTHERPC", workspace.ReadOnly(main.Path));
    }

    [Fact(DisplayName = "A folder with no git keeps its writer lock in openspec/.rtm-writer.lock, held while the project is open and let go when it closes")]
    public async Task AFolderWithNoGitLocksInItsOpenspec()
    {
        using DemoRepo plain = new();
        string path = WriterLock.PathFor(plain.Path);
        Assert.Equal(Path.Combine(plain.Path, "openspec", ".rtm-writer.lock"), path);
        Caches.Install();
        using (Workspace workspace = new(new SettingsStore(settingsFile), new UiService()))
        {
            Assert.True(workspace.Open(plain.Path).Success);
            await workspace.Opened.WaitAsync(Wait);
            Assert.Null(workspace.ReadOnly(plain.Path));
            Assert.ThrowsAny<IOException>(() => new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose());
            Assert.StartsWith($"pid {Environment.ProcessId} on {Environment.MachineName} since ", File.ReadAllText(path + ".who"));
        }
        using FileStream free = new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);   // the closed workspace let go
    }

    [Fact(DisplayName = "An unfinished merge is not completed by a process that does not hold the writer lock; it is once the lock is taken")]
    public async Task UnfinishedMovesWaitForTheWriterLock()
    {
        Caches.Install();
        int a = main.CreateItem("First"), b = main.CreateItem("Second");
        string first = FolderOf(a), second = FolderOf(b);
        using (OpenSpecStoreApi.InRepo(main.Path)) Assert.True(ProjectLog.MoveBegun("merge", [a, b], [first, second], $"merge-wi{a}-wi{b}").Success);   // another instance is mid-merge
        Directory.CreateDirectory(Path.Combine(Changes, $"merge-wi{a}-wi{b}"));
        FileStream held = AnotherInstanceHolds(main.Path);
        try
        {
            using Workspace workspace = await Opened();
            Assert.True(Directory.Exists(first), "a read-only instance completed the other's merge");
            Assert.True(Directory.Exists(second));
            Assert.DoesNotContain("| moved |", ProjectLogText);

            ManualClock clock = new();
            workspace.StartVerifying(clock, () => true);
            held.Dispose();   // the other instance died mid-merge: the OS let go of its lock
            clock.Advance(TimeSpan.FromSeconds(5));
            await workspace.Resolved.WaitAsync(Wait);
            Assert.False(Directory.Exists(first), "the holder did not complete the merge");
            Assert.Matches(@"\| moved \| .*""completed"":true", ProjectLogText);
        }
        finally { held.Dispose(); }
    }

    [Fact(DisplayName = "A second start with the same app folder is told to activate the first instance; the instance mutex name is stable per user and app folder")]
    public void ASecondStartActivatesTheFirst()
    {
        string home = Path.Combine(Path.GetTempPath(), "rtm-single-" + Guid.NewGuid().ToString("N")[..8]);
        string name = SingleInstance.MutexName(home);
        Assert.StartsWith(@"Global\RepoTasks-", name);
        Assert.Equal(name, SingleInstance.MutexName(home + Path.DirectorySeparatorChar));
        Assert.Equal(name, SingleInstance.MutexName(home.ToUpperInvariant()));
        Assert.NotEqual(name, SingleInstance.MutexName(home + "-other"));

        Assert.Equal("first", SingleInstance.Decide(name, out Mutex? first));
        try
        {
            Assert.Equal("activate", SingleInstance.Decide(name, out Mutex? second));
            Assert.Null(second);
        }
        finally { first!.Dispose(); }
        Assert.Equal("first", SingleInstance.Decide(name, out Mutex? again));   // the first one ended (or crashed): the next start is the first
        again!.Dispose();
    }

    [Fact(DisplayName = "The running instance's agent endpoint takes activate with the app's token and brings its window up; without the token nothing happens")]
    public async Task TheEndpointActivatesTheWindow()
    {
        string home = Path.Combine(Path.GetTempPath(), "rtm-activate-" + Guid.NewGuid().ToString("N")[..8]);
        int activated = 0;
        try
        {
            await using (TaskManager.Api.AgentEndpoint endpoint = await TaskManager.Api.AgentEndpoint.StartAsync(new TaskManager.Api.AgentEndpointOptions(0, home, "the-token", "test") { Activate = () => Interlocked.Increment(ref activated) }))
            {
                Assert.True(endpoint.Status.Running);
                Assert.False(await SingleInstance.ActivateAsync(home, "not-the-token"));
                Assert.Equal(0, activated);
                Assert.True(await SingleInstance.ActivateAsync(home, "the-token"));
                Assert.Equal(1, activated);
            }
            Assert.False(await SingleInstance.ActivateAsync(home, "the-token"));   // nobody listens: the second start says so and exits all the same
        }
        finally { try { Directory.Delete(home, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }
    // ── #wi254 C8b: bounded memory (note headers only, bodies read when asked), a first build in batches, linear passes, no script call before the page's scripts ──

    /// <summary>A note with a body, written now through the writer as the app writes it.</summary>
    private static async Task<int> NoteWithBody(BoardWriter writer, int item, string body)
    {
        int id = 0;
        CommandResult done = await writer.Do("AddNote", () =>
        {
            (bool ok, string message, int made) = NotesApi.Create(item, "me", new DateTime(2026, 12, 3, 9, 0, 0));
            id = made;
            return ok ? NotesApi.SaveBody(made, body) : (ok, message);
        }).WaitAsync(Wait);
        Assert.True(done.Success, done.Message);
        return id;
    }

    [Fact(DisplayName = "A board's notes hold their headers only: no note or folder read keeps a body; a body is read from the index database when asked (its file held), and at most 200 bodies are kept")]
    public async Task NotesHoldHeadersAndBodiesComeFromTheDatabase()
    {
        int a = main.CreateItem("First"), b = main.CreateItem("Second");
        string data = TempData("db-bodies");
        try
        {
            using Workspace workspace = await StartedWithIndex(data);
            BoardWriter writer = workspace.Writer(main.Path);
            string[] said = ["The bulkhead held under load.", "Quillwort grows in the drain.", "The pump ran dry at noon."];
            int n1 = await NoteWithBody(writer, a, said[0]), n2 = await NoteWithBody(writer, a, said[1]), n3 = await NoteWithBody(writer, b, said[2]);

            IReadOnlyList<Notes.PublicDTOs.Note> notes = NotesCache.Current().Notes;
            Assert.Equal(3, notes.Count);
            System.Reflection.FieldInfo body = typeof(Notes.PublicDTOs.Note).GetField("body", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            Assert.All(notes, n => Assert.Null(body.GetValue(n)));   // the header: no body string in the note
            foreach (Notes.PublicDTOs.NotesFolderRead folder in NotesCache.Folders())   // nor in what the folder read keeps
                foreach (object raw in (System.Collections.IEnumerable)typeof(Notes.PublicDTOs.NotesFolderRead).GetProperty("Raws", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(folder)!)
                    foreach (System.Reflection.FieldInfo f in raw.GetType().GetFields(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance).Where(f => f.FieldType == typeof(string)))
                        Assert.DoesNotContain(said, t => ((string?)f.GetValue(raw) ?? "").Contains(t, StringComparison.Ordinal));

            Notes.PublicDTOs.Note second = notes.Single(n => n.Id == n2);
            NotesCache.BodyLru lru = Caches.S.NoteBodies;
            lru.Clear();
            int fromDb = lru.DbReads, fromFile = lru.FileReads;
            using (FileStream held = new(second.Path, FileMode.Open, FileAccess.Read, FileShare.None))   // opening the file would fail: the body comes from the database
                Assert.Equal(said[1], second.Body.Trim());
            Assert.Equal(fromDb + 1, lru.DbReads);
            Assert.Equal(fromFile, lru.FileReads);
            Assert.Equal(said[1], second.Body.Trim());   // the second time from the bodies read last
            Assert.Equal(fromDb + 1, lru.DbReads);
            Assert.Null(body.GetValue(second));   // and still not in the note

            File.WriteAllText(second.Path, File.ReadAllText(second.Path).Replace("Quillwort", "Moss", StringComparison.Ordinal));   // edited outside: the header's stamp is not the file's now
            Notes.PublicDTOs.Note stale = second with { Stamp = "1|1" };
            Assert.Contains("Moss grows", stale.Body, StringComparison.Ordinal);   // another look than the database's: the file as it is
            Assert.Equal(fromFile + 1, lru.FileReads);

            for (int i = 0; i < 250; i++) _ = new Notes.PublicDTOs.Note(9000 + i, a, Path.Combine(main.Path, $"gone-{i}.md"), "t", "me", DateTime.Now, DateTime.Now, [], [], []).Body;
            Assert.Equal(NotesCache.BodyLru.Bound, lru.Count);   // bounded: the ones used longest ago made room
            Assert.Equal(200, NotesCache.BodyLru.Bound);
            _ = n1 + n3;
            Closed(workspace);
        }
        finally { DeleteData(data); }
    }

    [Fact(DisplayName = "A first build of the index database is many writer commands of one folder each (a seam): an agent's board_log queued during it completes before the build ends; the build then holds every item and note")]
    public async Task AFirstBuildLetsQueuedCommandsRunBetweenBatches()
    {
        List<int> ids = [.. Enumerable.Range(1, 6).Select(i => main.CreateItem("Item " + i))];
        using (OpenSpecStoreApi.InRepo(main.Path))
            foreach (int id in ids)
            {
                (bool ok, string message, int note) = NotesApi.Create(id, "me", new DateTime(2026, 12, 3, 9, 0, 0));
                Assert.True(ok, message);
                Assert.True(NotesApi.SaveBody(note, $"Body of the note on {id}.").Success);
            }
        string data = TempData("db-batches");
        try
        {
            Caches.S.IndexBatchFolders = 1;   // one folder per commit: the build is a dozen commands
            int batches = 0, batchesWhenLogged = -1;
            Task<string>? logged = null;
            Caches.S.IndexBatched = () =>   // on the writer's thread, between two batches
            {
                int now = Interlocked.Increment(ref batches);
                if (now != 2) return;
                BoardWriter writer = BoardWriter.For(main.Path);
                int queued = writer.Waiting;   // the next batch
                logged = Task.Run(async () =>   // an agent's call arrives while the database is being built
                {
                    string answer = await new TaskManager.Mcp.BoardTools().BoardLog(ids[0], "probe during the build", agent: "probe", repo: main.Path);
                    batchesWhenLogged = Volatile.Read(ref batches);
                    return answer;
                });
                Assert.True(SpinWait.SpinUntil(() => writer.Waiting > queued, Wait), "the agent's call was never queued");   // the build is held here until the call is in the queue
            };
            using Workspace workspace = await StartedWithIndex(data);
            await BoardWriter.Idle().WaitAsync(Wait);
            Assert.NotNull(logged);
            Assert.StartsWith($"#wi{ids[0]} e", await logged!.WaitAsync(Wait));
            string db = IndexFileOf(data, main.Path);
            await Eventually(() => !ItemsCache.Partial(main.Path) && BoardWriter.For(main.Path).Waiting == 0 && Scalar(db, "SELECT value FROM meta WHERE key = 'seq'") is not null);   // #wi254 2.16: the first read is in batches too; each queues the next
            await BoardWriter.Idle().WaitAsync(Wait);
            Assert.True(batchesWhenLogged > 0 && batchesWhenLogged < batches, $"the board_log answered after batch {batchesWhenLogged} of {batches}: it waited for the whole build");
            Assert.True(batches >= ids.Count - 1, $"{batches} batches");

            Assert.Equal((long)ids.Count, Scalar(db, "SELECT count(*) FROM items"));
            Assert.Equal((long)ids.Count, Scalar(db, "SELECT count(*) FROM notes"));
            Assert.Equal(1L, Scalar(db, $"SELECT count(*) FROM notes n JOIN items i ON i.id = n.item_id WHERE i.id = {ids[3]} AND n.body LIKE '%note on {ids[3]}.%'"));
            Assert.NotNull(Scalar(db, "SELECT value FROM meta WHERE key = 'seq'"));   // the meta, with the last batch
            Assert.Equal(1L, Scalar(db, $"SELECT count(*) FROM events e JOIN items i ON i.folder = e.folder WHERE i.id = {ids[0]} AND e.text = 'probe during the build'"));
            Caches.S.IndexBatched = null;
            Closed(workspace);
        }
        finally { DeleteData(data); }
    }

    [Fact(DisplayName = "Which folders the app wrote in is one look-up per folder: 1,000 paths written and 1,000 folders asked take a few thousand look-ups (not a million comparisons), and a pass over a board with 1,000 written files stays linear")]
    public async Task TheWrittenPassIsLinear()
    {
        string changes = Changes;
        List<string> touched = [.. Enumerable.Range(0, 1000).Select(i => Path.Combine(changes, $"item-{i % 50}", "notes", $"n{i}.md"))];
        int before = Caches.S.Items.TouchedSteps;
        ItemsCache.Touched wrote = new(touched);
        List<bool> answers = [.. Enumerable.Range(0, 1000).Select(i => wrote.Has(Path.Combine(changes, $"item-{i}")))];
        int steps = Caches.S.Items.TouchedSteps - before;
        Assert.True(steps < 5000, $"{steps} look-ups for 1,000 paths and 1,000 folders");
        Assert.Equal(50, answers.Count(x => x));   // item-0 … item-49 were written in; item-50 … not, and item-1 is not item-10's prefix match
        Assert.True(wrote.Has(Path.Combine(changes, "item-7", "notes")));
        Assert.True(wrote.Has(Path.Combine(changes, "item-7", "notes", "n7.md")));
        Assert.False(wrote.Has(Path.Combine(changes, "item-7", "notes", "n8.md")));
        Assert.True(wrote.Has(Path.Combine(changes, "item-7").Replace('\\', '/')));   // either separator
        Assert.False(new ItemsCache.Touched([]).Has(changes));

        List<int> items = [.. Enumerable.Range(1, 20).Select(i => main.CreateItem("Item " + i))];
        using (OpenSpecStoreApi.InRepo(main.Path))
        {
            Caches.Install();
            _ = ItemsCache.Current();
            _ = NotesCache.Current();
            string folder = WorkItemsApi.Get(items[4])!.Path;
            for (int i = 0; i < 1000; i++) Assert.True(OpenSpecStoreApi.WriteText(Path.Combine(folder, "extra", $"x{i}.txt"), "x").Success);
            before = Caches.S.Items.TouchedSteps;
            Assert.Equal(20, ItemsCache.Current().Items.Count);
            _ = NotesCache.Current();
            steps = Caches.S.Items.TouchedSteps - before;
        }
        Assert.True(steps < 10 * 1000 + 10 * 20, $"{steps} look-ups for a pass with 1,000 paths written over 20 folders");   // a comparison of every folder with every path: 40,000
    }

    [Fact(DisplayName = "The layout sends nothing to the page's script before its first render's calls came back: a settings change then calls no rtm.setTheme and leaves no unobserved exception; the page starts Blazor after its own scripts")]
    public async Task NoScriptCallBeforeThePageScriptsAreThere()
    {
        List<Exception> unobserved = [];
        EventHandler<UnobservedTaskExceptionEventArgs> seen = (_, e) => { if (e.Exception.ToString().Contains("rtm.", StringComparison.Ordinal)) lock (unobserved) unobserved.Add(e.Exception); };
        TaskScheduler.UnobservedTaskException += seen;
        try
        {
            await using BunitContext ctx = new();
            ctx.Services.AddSingleton<Func<Action, Task>>(Fakes.ThreadPoolSetup.OnThePool);
            ctx.JSInterop.Mode = JSRuntimeMode.Strict;   // a call nobody set up fails, as a call into a page without window.rtm does
            BunitJSInterop js = ctx.JSInterop;
            js.SetupVoid(_ => true).SetVoidResult();   // everything else answers (the pages' own calls); the handlers below, set up later, win for their calls
            SettingsStore settings = null!;
            js.SetupVoid("rtm.setPanelWidths", _ =>
            {
                settings.Update(s => s with { Theme = "dark" });   // a settings change while the first render's calls are on their way: the page's script may not be there yet
                return true;
            }).SetVoidResult();
            js.SetupVoid("rtm.watchPanes", _ => true).SetVoidResult();
            js.Setup<bool>("rtm.watchDark", _ => true).SetResult(false);
            js.Setup<bool>("rtm.watchNarrow", _ => true).SetResult(false);
            js.Setup<int>("rtm.watchFit", _ => true).SetResult(2);
            JSRuntimeInvocationHandler theme = js.SetupVoid("rtm.setTheme", _ => true);
            theme.SetVoidResult();
            string data = TempData("layout");
            ctx.Services.AddSingleton<UiService>();
            ctx.Services.AddRadzenComponents();
            settings = new(Path.Combine(data, "settings.json"));
            ctx.Services.AddSingleton(settings);
            ctx.Services.AddSingleton<Workspace>();
            IRenderedComponent<MainLayout> layout = ctx.Render<MainLayout>(p => p.Add(c => c.Body, b => b.AddContent(0, "page")));

            layout.WaitForAssertion(() => Assert.NotEmpty(js.Invocations["rtm.setTheme"]), Wait);
            await layout.InvokeAsync(() => { });   // what the first render and the settings change queued has run
            Assert.Equal("dark", Assert.Single(js.Invocations["rtm.setTheme"]).Arguments[0]);   // once, by the first render, with the changed setting: the change itself sent nothing
            settings.Update(s => s with { Theme = "light" });
            layout.WaitForAssertion(() => Assert.Equal(2, js.Invocations["rtm.setTheme"].Count), Wait);

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            lock (unobserved) Assert.Empty(unobserved);
            DeleteData(data);
        }
        finally { TaskScheduler.UnobservedTaskException -= seen; }

        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "TaskManager", "wwwroot", "index.html"))) dir = Path.GetDirectoryName(dir);
        string html = File.ReadAllText(Path.Combine(dir!, "TaskManager", "wwwroot", "index.html"));
        Assert.Matches("<script src=\"_framework/blazor.webview.js\" autostart=\"false\"></script>", html);   // Blazor waits …
        Assert.EndsWith("<script src=\"js/boot.js\"></script>", html[..html.IndexOf("</body>", StringComparison.Ordinal)].TrimEnd());   // … for the last script, after app.js and chat.js
        Assert.Contains("Blazor.start()", File.ReadAllText(Path.Combine(dir!, "TaskManager", "wwwroot", "js", "boot.js")), StringComparison.Ordinal);
    }

    // ── #wi254 scale leftovers (2.16): archived items read from the database when shown, a cold read in batches, a listing-only walk the watcher may skip, hashes for the stale check, one note row per note write ──

    /// <summary>Moves the item's folder into changes/archive/ as the OpenSpec CLI archives a change.</summary>
    private void ArchiveByHand(int id)
    {
        string from = FolderOf(id), archive = Path.Combine(Changes, "archive");
        Directory.CreateDirectory(archive);
        Directory.Move(from, Path.Combine(archive, "2026-12-01-" + Path.GetFileName(from)));
    }

    [Fact(DisplayName = "The board's snapshot holds no archived item (a start from the index database); the Completed column reads them from the database, first ones first, with their files held and no body read; an archived item asked by number comes whole")]
    public async Task ArchivedItemsAreReadFromTheDatabaseWhenShown()
    {
        int open = main.CreateItem("Still open"), done1 = main.CreateItem("Done first"), done2 = main.CreateItem("Done second");
        using (OpenSpecStoreApi.InRepo(main.Path)) Assert.True(WorkItemsApi.AddSubtask(done2, "the last step").Success);
        ArchiveByHand(done1);
        ArchiveByHand(done2);
        foreach (string file in Directory.GetFiles(Changes, "*", SearchOption.AllDirectories)) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-5));
        string data = TempData("db-archived");
        try
        {
            Closed(await StartedWithIndex(data));
            IsolatedModuleState.Begin();   // a new process
            using Workspace again = await StartedWithIndex(data, register: false);
            await StartLoad(again);

            using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
            BoardRead board = ItemsCache.Snapshot();
            Assert.Equal([open], board.Items.Select(i => i.Id));   // only the open item is held and drawn
            Assert.DoesNotContain(board.Items, i => i.Archived);
            Assert.Equal([open], ItemsCache.All(includeHidden: true).Select(i => i.Id));

            List<FileStream> held = [.. Directory.GetFiles(Path.Combine(Changes, "archive"), "*", SearchOption.AllDirectories).Select(f => new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.None))];
            try
            {
                int reads = ItemsCache.FolderReads, bodies = ItemsCache.BodyCount;
                (IReadOnlyList<WorkItem> shown, int total) = ItemsCache.Archived(main.Path, take: 1);
                Assert.Equal(2, total);
                Assert.Single(shown);
                Assert.True(shown[0].Archived);
                (IReadOnlyList<WorkItem> all, _) = ItemsCache.Archived(main.Path, take: 10);   // "show more"
                Assert.Equal(["Done first", "Done second"], all.Select(i => i.Title).Order());
                Assert.Equal("the last step", all.Single(i => i.Id == done2).Subtasks.Single().Text);
                Assert.Equal(reads, ItemsCache.FolderReads);   // from the database: no archived file opened
                Assert.Equal(bodies, ItemsCache.BodyCount);    // no description or worklog read
                Assert.Equal("Done second", WorkItemsApi.Get(done2)?.Title);   // the module finds an archived item by its number
                Assert.Same(all, ItemsCache.Archived(main.Path, take: 10).Items);   // asked again with nothing moved: the same list, nothing redraws
            }
            finally { foreach (FileStream f in held) f.Dispose(); }
            Closed(again);
        }
        finally { DeleteData(data); }
    }

    [Fact(DisplayName = "A first read of a board with no index is many writer commands of one folder each (a seam): the board is drawn as it comes in, and an agent's board_log queued during it completes before the read ends")]
    public async Task AColdReadLetsQueuedCommandsRunBetweenBatches()
    {
        List<int> ids = [.. Enumerable.Range(1, 20).Select(i => main.CreateItem("Item " + i))];
        string data = TempData("cold-read");
        try
        {
            Caches.S.IndexBatchFolders = 1;   // one folder per read batch
            const string Logged = "tool BoardLog";
            int batches = 0;
            Task<string>? logged = null;
            TaskCompletionSource asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
            // #wi254 2.20: no time is assumed. The call may wait for a reconcile of its own before its command is queued (on the pool, which a loaded machine runs late), so each batch after the
            // second holds the writer until something besides the next batch is queued (that reconcile, or the call's command) or the call's command ran: the read cannot end before it.
            Caches.S.IndexBatched = () =>   // on the writer's thread, between two batches
            {
                if (!ItemsCache.Partial(main.Path)) return;   // the database's batches: not this test's
                int now = Interlocked.Increment(ref batches);
                BoardWriter writer = BoardWriter.For(main.Path);
                if (now > 2 && logged is not null)
                {
                    Assert.True(SpinWait.SpinUntil(() => writer.Ran(Logged) > 0 || writer.Waiting >= 2, Wait), "the agent's call was never queued");
                    return;
                }
                if (now != 2) return;
                int queued = writer.Waiting;
                logged = Task.Run(() => new TaskManager.Mcp.BoardTools().BoardLog(ids[0], "probe during the read", agent: "probe", repo: main.Path));
                Assert.True(SpinWait.SpinUntil(() => writer.Waiting > queued, Wait), "the agent's call was never queued");
                asked.TrySetResult();
            };
            using Workspace workspace = await StartedWithIndex(data);
            await asked.Task.WaitAsync(Wait);   // the second batch asked (the writer's signal, not the time the start took)
            Assert.StartsWith($"#wi{ids[0]} e", await logged!.WaitAsync(Wait));
            await Eventually(() => !ItemsCache.Partial(main.Path));   // each batch queues the next: the read ends on its own
            Assert.False(ItemsCache.Partial(main.Path));
            Assert.True(batches >= 3, $"{batches} read batches");
            IReadOnlyList<(string Name, long Seq, bool Wrote)> ran = BoardWriter.For(main.Path).History;
            int log = ran.ToList().FindIndex(h => h.Name == Logged);
            Assert.True(log >= 0, "the agent's call is not in the writer's history: " + string.Join(", ", ran.Select(h => h.Name)));
            Assert.True(ran.Skip(log + 1).Any(h => h.Name == BoardWriter.IndexBuild), "the board_log ran after the whole read: " + string.Join(", ", ran.Select(h => h.Name)));   // the writer's order, not a read of Partial on a late continuation
            await Eventually(() => BoardWriter.For(main.Path).Waiting == 0 && Scalar(IndexFileOf(data, main.Path), "SELECT count(*) FROM items") is long n && n == ids.Count);
            using (OpenSpecStoreApi.InRepo(main.Path)) Assert.Equal(ids.Order(), ItemsCache.Snapshot().Items.Select(i => i.Id).Order());   // all of it in the end
            Assert.Equal((long)ids.Count, Scalar(IndexFileOf(data, main.Path), "SELECT count(*) FROM items"));
            Caches.S.IndexBatched = null;
            Closed(workspace);
        }
        finally { DeleteData(data); }
    }

    [Fact(DisplayName = "The reconcile's walk opens no file (every board file held by another program: it succeeds and nothing is read); a tool call's reconcile is skipped while the watcher reported nothing since the last walk, and not after an outside edit")]
    public async Task TheWalkOpensNoFileAndTheWatcherMaySkipIt()
    {
        Caches.Install();
        int a = main.CreateItem("First");
        main.CreateItem("Second");
        foreach (string file in Directory.GetFiles(Changes, "*", SearchOption.AllDirectories)) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-5));
        OpenSpecStoreModule.State.RealWatcher = true;
        using Workspace workspace = await Opened();
        BoardWriter writer = workspace.Writer(main.Path);
        await BoardWriter.Idle().WaitAsync(Wait);

        List<string> opened = [];
        OpenSpecStoreModule.State.ReadLog = opened;
        int reads = ItemsCache.FolderReads;
        List<FileStream> held = [.. Directory.GetFiles(Path.Combine(main.Path, "openspec"), "*", SearchOption.AllDirectories).Select(f => new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.None))];
        try
        {
            CommandResult walked = await writer.Reconcile().WaitAsync(Wait);
            Assert.True(walked.Success, walked.Message);
        }
        finally { foreach (FileStream f in held) f.Dispose(); }
        OpenSpecStoreModule.State.ReadLog = null;
        Assert.Empty(opened);
        Assert.Equal(reads, ItemsCache.FolderReads);

        await Task.Delay(700);   // the watcher's quiet time: holding files reports nothing
        await writer.Reconcile().WaitAsync(Wait);
        Assert.Null(writer.ReconcileIfOlder(TimeSpan.Zero));   // the watcher is healthy and said nothing since that walk: no walk for the tool call
        EditOutside(Path.Combine(FolderOf(a), ".openspec.yaml"), "title: First", "title: Edited outside");
        await Eventually(() => writer.ReconcileIfOlder(TimeSpan.Zero) is not null, 5000);
        Task<CommandResult>? reconcile = writer.ReconcileIfOlder(TimeSpan.Zero) ?? writer.Reconcile();
        await reconcile.WaitAsync(Wait);
        await BoardWriter.Idle().WaitAsync(Wait);
        Assert.Equal("Edited outside", TitleOf(a));
        Closed(workspace);
    }

    [Fact(DisplayName = "What the store remembers of a file it read, for the stale-write check, is a hash of its content, never its text, and at most a bound of files; a file changed since it was read is still refused, an unchanged one written")]
    public void TheStaleCheckKeepsHashesNotTexts()
    {
        int a = main.CreateItem("First");
        using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
        string folder = WorkItemsApi.Get(a)!.Path;
        OpenSpecStoreModule.State.SeenBound = 50;   // the app keeps 4,096
        List<string> files = [];
        for (int i = 0; i < OpenSpecStoreModule.State.SeenBound + 20; i++)
        {
            string file = Path.Combine(folder, "extra", $"x{i}.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, $"the text of file number {i} quillwort");
            files.Add(file);
            Assert.Equal($"the text of file number {i} quillwort", OpenSpecStoreApi.ReadText(file));
        }
        System.Collections.IEnumerable seen = OpenSpecStoreModule.LastSeen.Values;
        foreach (object? value in seen)
        {
            Assert.IsNotType<string>(value);
            if (value is null) continue;
            foreach (System.Reflection.FieldInfo f in value.GetType().GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance))
                Assert.DoesNotContain("quillwort", f.GetValue(value)?.ToString() ?? "", StringComparison.Ordinal);
        }
        Assert.True(OpenSpecStoreModule.LastSeen.Count <= OpenSpecStoreModule.State.SeenBound, $"{OpenSpecStoreModule.LastSeen.Count} files remembered");

        string last = files[^1], before = files[^2];
        File.WriteAllText(last, "changed by someone else");
        (bool ok, string message) = OpenSpecStoreApi.WriteText(last, "the app's edit");
        Assert.False(ok);   // stale: what the app read is not on disk any more
        Assert.Contains("changed", message, StringComparison.OrdinalIgnoreCase);
        Assert.True(OpenSpecStoreApi.WriteText(before, "the app's edit").Success);   // unchanged since read: written
        Assert.Equal("the app's edit", File.ReadAllText(before));
    }

    [Fact(DisplayName = "A note written in a folder of five notes writes one note row of the index database and reads one note file (a seam), and the other rows stay as they were")]
    public async Task ANoteWriteTouchesOneRow()
    {
        int a = main.CreateItem("Many notes");
        List<int> notes = [];
        using (OpenSpecStoreApi.InRepo(main.Path))
            for (int i = 0; i < 5; i++)
            {
                (bool ok, string message, int id) = NotesApi.Create(a, "me", new DateTime(2026, 12, 3, 9, i, 0));
                Assert.True(ok, message);
                Assert.True(NotesApi.SaveBody(id, $"Body {i}.").Success);
                notes.Add(id);
            }
        foreach (string file in Directory.GetFiles(Changes, "*", SearchOption.AllDirectories)) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-5));
        string data = TempData("db-note-row");
        try
        {
            using Workspace workspace = await StartedWithIndex(data);
            BoardWriter writer = workspace.Writer(main.Path);
            string db = IndexFileOf(data, main.Path);
            Assert.Equal(5L, Scalar(db, "SELECT count(*) FROM notes"));
            IndexDb index = IndexDb.Of(main.Path)!;

            CommandResult saved = await writer.Do("SaveBody", () => NotesApi.SaveBody(notes[2], "Edited body.")).WaitAsync(Wait);
            Assert.True(saved.Success, saved.Message);

            Assert.Equal(1, index.LastNoteRows);        // one row written
            Assert.Equal(1, index.LastNoteFilesRead);   // one file read
            Assert.Equal(5L, Scalar(db, "SELECT count(*) FROM notes"));
            Assert.Equal("Edited body.", ((string?)Scalar(db, $"SELECT body FROM notes WHERE id = {notes[2]}"))?.Trim());
            Assert.Equal("Body 4.", ((string?)Scalar(db, $"SELECT body FROM notes WHERE id = {notes[4]}"))?.Trim());
            Closed(workspace);
        }
        finally { DeleteData(data); }
    }
    // ── #wi254 2.18: scale leftovers 2 (memory at 50x, a folder read after a checkout, the writer never waits for the window) ──

    [Fact(DisplayName = "The store's stamps of the walk are keyed by the path inside the repository, never a full path; the walk still finds an outside edit, and the app's own write is still no news")]
    public async Task TheWalksStampsHoldNoFullPaths()
    {
        Caches.Install();
        int a = main.CreateItem("First");
        main.CreateItem("Second");
        foreach (string file in Directory.GetFiles(Changes, "*", SearchOption.AllDirectories)) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-5));
        using Workspace workspace = await Opened();
        BoardWriter writer = workspace.Writer(main.Path);
        await writer.Reconcile().WaitAsync(Wait);
        await BoardWriter.Idle().WaitAsync(Wait);
        Repo repo;
        using (OpenSpecStoreApi.InRepo(main.Path)) repo = OpenSpecStoreModule.Current!;
        void NoFullPath()
        {
            lock (repo.Verified)
            {
                Assert.NotEmpty(repo.Verified.Stamps!);
                Assert.All(repo.Verified.Stamps!.Keys, k => Assert.False(Path.IsPathRooted(k) || k.Contains(main.Path, StringComparison.OrdinalIgnoreCase), k));
                Assert.Contains(repo.Verified.Stamps!.Keys, k => k.EndsWith(".openspec.yaml", StringComparison.Ordinal) && k.StartsWith("openspec", StringComparison.Ordinal));
            }
        }
        NoFullPath();

        CommandResult renamed = await writer.Do("SetTitle", () => WorkItemsApi.SetTitle(a, "Renamed")).WaitAsync(Wait);
        Assert.True(renamed.Success, renamed.Message);
        using (OpenSpecStoreApi.InRepo(main.Path)) Assert.True(Verification.Known(repo, Path.Combine(FolderOf(a), ".openspec.yaml")), "the app's own write was taken for an outside edit");
        NoFullPath();

        File.SetLastWriteTimeUtc(Path.Combine(FolderOf(a), ".openspec.yaml"), DateTime.UtcNow.AddMinutes(-1));
        EditOutside(Path.Combine(FolderOf(a), ".openspec.yaml"), "title: Renamed", "title: Edited outside");
        await writer.Reconcile().WaitAsync(Wait);
        await BoardWriter.Idle().WaitAsync(Wait);
        Assert.Equal("Edited outside", TitleOf(a));
        NoFullPath();
        Closed(workspace);
    }

    private (int Item, List<int> Notes) ItemWithNotes(string title, int count)
    {
        int item = main.CreateItem(title);
        List<int> notes = [];
        using (OpenSpecStoreApi.InRepo(main.Path))
            for (int i = 0; i < count; i++)
            {
                (bool ok, string message, int id) = NotesApi.Create(item, "me", new DateTime(2026, 12, 3, 9, i, 0));
                Assert.True(ok, message);
                Assert.True(NotesApi.SaveBody(id, $"Body {i} of {title}.").Success);
                notes.Add(id);
            }
        return (item, notes);
    }

    /// <summary>The strings held by the fields of these objects (a note's, a folder read's) that name a path in the demo repository, each string object once.</summary>
    private HashSet<string> PathStrings(IEnumerable<object> held)
    {
        HashSet<string> found = new(ReferenceEqualityComparer.Instance);
        foreach (object o in held)
            for (Type? t = o.GetType(); t is not null && t != typeof(object); t = t.BaseType)
                foreach (System.Reflection.FieldInfo f in t.GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly))
                    if (f.FieldType == typeof(string) && f.GetValue(o) is string s && s.Contains(main.Path, StringComparison.OrdinalIgnoreCase)) found.Add(s);
        return found;
    }

    [Fact(DisplayName = "The notes held are the open items' headers, each holding its folder's path shared by the whole folder (no full path of its own); an archived item's notes are not held: its page and a note's number read them from the index database, their files held")]
    public async Task NotesHoldNoFullPathsAndNoArchivedHeaders()
    {
        (int open, List<int> openNotes) = ItemWithNotes("Still open", 5);
        (int done, List<int> doneNotes) = ItemWithNotes("Done", 2);
        string doneFolder = Path.Combine(Changes, "archive", "2026-12-01-" + Path.GetFileName(FolderOf(done)));
        ArchiveByHand(done);
        foreach (string file in Directory.GetFiles(Changes, "*", SearchOption.AllDirectories)) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-5));
        string data = TempData("db-thin-notes");
        try
        {
            Closed(await StartedWithIndex(data));
            IsolatedModuleState.Begin();   // a new process
            using Workspace again = await StartedWithIndex(data, register: false);
            await StartLoad(again);
            await again.Writer(main.Path).Reconcile().WaitAsync(Wait);   // the walk takes in the archived folders too
            await BoardWriter.Idle().WaitAsync(Wait);

            using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
            Notes.PublicDTOs.NotesRead read = NotesCache.Current();
            Assert.Equal(openNotes.Order(), read.Notes.Select(n => n.Id).Order());   // only the open item's notes are held
            Assert.True(read.MaxId >= doneNotes.Max(), "the archived notes' numbers still count");
            Assert.True(Notes.Queries.NextId() > doneNotes.Max());
            Assert.All(read.Notes, n => Assert.Equal(Path.Combine(FolderOf(open), "notes", $"n{n.Id}.md"), n.Path));   // the path a reader asks for is whole

            List<object> held = [.. read.Notes];
            foreach (Notes.PublicDTOs.NotesFolderRead folder in NotesCache.Folders())
                held.AddRange(((System.Collections.IEnumerable)typeof(Notes.PublicDTOs.NotesFolderRead).GetProperty("Raws", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(folder)!).Cast<object>());
            HashSet<string> paths = PathStrings(held);
            Assert.True(paths.Count <= 1, $"{paths.Count} path strings held for 5 notes of one folder: {string.Join(", ", paths.Take(3))}");

            List<FileStream> locked = [.. Directory.GetFiles(Path.Combine(doneFolder, "notes")).Select(f => new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.None))];
            try
            {
                IReadOnlyList<Notes.PublicDTOs.Note> ofDone = NotesApi.GetForWorkItem(done);   // the archived item's page
                Assert.Equal(doneNotes.Order(), ofDone.Select(n => n.Id).Order());
                Assert.All(ofDone, n => Assert.Equal(done, n.WorkItemId));
                Assert.Equal(done, NotesApi.Get(doneNotes[1])?.WorkItemId);   // a note asked by number
                Assert.Equal("Body 1 of Done.", NotesApi.Get(doneNotes[1])!.Body.Trim());
            }
            finally { foreach (FileStream f in locked) f.Dispose(); }
            Assert.DoesNotContain(NotesCache.Current().Notes, n => n.WorkItemId == done);   // and they were not kept
            Closed(again);
        }
        finally { DeleteData(data); }
    }

    [Fact(DisplayName = "A change folder whose files all have new times (a checkout) is read without opening the notes the index database knows: the last change comes from their rows; a note the database does not know is opened")]
    public async Task ACheckedOutFolderTakesNoteTimesFromTheDatabase()
    {
        (int item, List<int> notes) = ItemWithNotes("Many notes", 4);
        foreach (string file in Directory.GetFiles(Changes, "*", SearchOption.AllDirectories)) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-5));
        string data = TempData("db-note-times");
        try
        {
            using Workspace workspace = await StartedWithIndex(data);
            string dir = FolderOf(item);
            string unknown = Path.Combine(dir, "notes", "n9000.md");
            DateTime newest = DateTime.Now.AddMinutes(1);
            newest = new DateTime(newest.Year, newest.Month, newest.Day, newest.Hour, newest.Minute, newest.Second);   // after every event the test wrote
            File.WriteAllText(unknown, $"---\nid: 9000\nby: someone\ncreated: {newest:yyyy-MM-ddTHH:mm:ss}\n---\n# brought by the checkout\n");
            foreach (string file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories)) File.SetLastWriteTimeUtc(file, DateTime.UtcNow);   // the checkout wrote every file now

            List<string> opened = [];
            WorkItems.PublicDTOs.FolderRead? read;
            using (OpenSpecStoreApi.InRepo(main.Path))
            {
                OpenSpecStoreModule.State.ReadLog = opened;
                try { read = WorkItemsApi.ReadFolder(dir, archived: false); }
                finally { OpenSpecStoreModule.State.ReadLog = null; }
            }
            Assert.NotNull(read);
            List<string> notesOpened = [.. opened.Where(p => p.Contains(Path.DirectorySeparatorChar + "notes" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))];
            Assert.Equal([unknown], notesOpened);   // the known notes' times are the database's
            Assert.Equal(newest, read!.Item.Modified);   // the newest, the unknown note's

            File.Delete(unknown);
            opened.Clear();
            using (OpenSpecStoreApi.InRepo(main.Path))
            {
                OpenSpecStoreModule.State.ReadLog = opened;
                try { read = WorkItemsApi.ReadFolder(dir, archived: false); }
                finally { OpenSpecStoreModule.State.ReadLog = null; }
            }
            Assert.DoesNotContain(opened, p => p.Contains(Path.DirectorySeparatorChar + "notes" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
            Assert.True(read!.Item.Modified >= new DateTime(2026, 12, 3, 9, 3, 0), $"{read.Item.Modified:s}: the last note's created time or a later event");
            _ = notes;
            Closed(workspace);
        }
        finally { DeleteData(data); }
    }

    [Fact(DisplayName = "A writer command completes while the window's dispatcher is held: the pages' Changed and a toast raised on the writer's thread (a command that says something, a reconcile that found an outside edit, a burst told at once) are posted, never waited for")]
    public async Task TheWriterNeverWaitsForTheWindow()
    {
        Caches.Install();
        int a = main.CreateItem("First");
        foreach (string file in Directory.GetFiles(Changes, "*", SearchOption.AllDirectories)) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-5));
        UiService ui = new();
        Workspace workspace = new(new SettingsStore(settingsFile), ui);
        try
        {
            Assert.True(workspace.Open(main.Path).Success);
            await workspace.Opened.WaitAsync(Wait);
            await workspace.Resolved.WaitAsync(Wait);
            BoardWriter writer = workspace.Writer(main.Path);
            await BoardWriter.Idle().WaitAsync(Wait);

            using ManualResetEventSlim free = new(false);
            int told = 0, onWriter = 0;
            void Held()   // Photino's dispatch: the caller waits until the window's thread is free, and it is busy drawing
            {
                Interlocked.Increment(ref told);
                if (ItemsCache.InWriter) Interlocked.Increment(ref onWriter);
                free.Wait(Wait);
            }
            workspace.Changed += Held;
            ui.Changed += Held;
            TimeSpan quick = TimeSpan.FromSeconds(5);
            try
            {
                CommandResult said = await writer.Do("Says", () => { workspace.Say("from the writer"); workspace.Notify(); return (true, ""); }).WaitAsync(quick);
                Assert.True(said.Success, said.Message);

                EditOutside(Path.Combine(FolderOf(a), ".openspec.yaml"), "title: First", "title: Edited outside");
                CommandResult walked = await writer.Reconcile().WaitAsync(quick);
                Assert.True(walked.Success, walked.Message);

                for (int i = 0; i < 3; i++)   // writes past the longest a burst is held: told on the writer's thread
                {
                    CommandResult wrote = await writer.Do("SetTitle", () => WorkItemsApi.SetTitle(a, "Title " + i)).WaitAsync(quick);
                    Assert.True(wrote.Success, wrote.Message);
                    await Task.Delay(800);
                }
                await Eventually(() => Volatile.Read(ref told) >= 2);
                Assert.True(Volatile.Read(ref told) >= 2, $"the pages were told {told} times");
                Assert.Equal(0, Volatile.Read(ref onWriter));   // never on the writer's own thread
            }
            finally
            {
                free.Set();
                workspace.Changed -= Held;
                ui.Changed -= Held;
            }
            await BoardWriter.Idle().WaitAsync(Wait);
        }
        finally { Closed(workspace); }
    }

    // ── #wi254 2.19 (scale leftovers 3) ──

    [Fact(DisplayName = "The board page draws while the index database's readers are held: the Completed column says it is loading, its archived items are read on the pool and follow; the analytics view reads the worklogs on the pool too")]
    public async Task TheCompletedColumnIsReadOnThePool()
    {
        int open = main.CreateItem("Still open"), done = main.CreateItem("Done first");
        ArchiveByHand(done);
        foreach (string file in Directory.GetFiles(Changes, "*", SearchOption.AllDirectories)) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-5));
        string data = TempData("db-completed");
        try
        {
            Closed(await StartedWithIndex(data));
            IsolatedModuleState.Begin();   // a new process
            ItemsCache.UseIndex(Path.Combine(data, "index"));
            Caches.Install();
            SettingsStore settings = new(Path.Combine(data, "settings.json"));
            using Workspace again = new(settings, new UiService());
            Assert.True(again.Register(main.Path).Success);
            await StartLoad(again);

            await using BunitContext ctx = new();
            ctx.Services.AddSingleton<Func<Action, Task>>(Fakes.ThreadPoolSetup.OnThePool);
            ctx.JSInterop.Mode = JSRuntimeMode.Loose;
            ctx.Services.AddSingleton<UiService>();
            ctx.Services.AddRadzenComponents();
            ctx.Services.AddSingleton(settings);
            ctx.Services.AddSingleton(again);
            using ManualResetEventSlim free = new(false);
            int held = 0;
            Caches.S.IndexBeforeRead = () => { Interlocked.Increment(ref held); free.Wait(Wait); };   // the database's readers wait (a busy disk, the writer's checkpoint)
            IRenderedComponent<TaskManager.Components.Pages.BoardPage>? page = null;
            bool returned;
            try
            {
                returned = await ReturnedWithin(TimeSpan.FromSeconds(3), () => { page = ctx.Render<TaskManager.Components.Pages.BoardPage>(); return Task.CompletedTask; });
                if (returned)
                {
                    Assert.Contains($"data-id=\"{open}\"", page!.Markup);
                    Assert.DoesNotContain($"data-id=\"{done}\"", page.Markup);
                    Assert.Contains("Completed: loading", page.Markup);
                }
            }
            finally { free.Set(); }
            Assert.True(returned, "the board page read the index database on the window's thread for its Completed column");
            page!.WaitForAssertion(() => Assert.Contains($"data-id=\"{done}\"", page!.Markup), Wait);   // read on the pool, then drawn
            Assert.DoesNotContain("Completed: loading", page!.Markup);
            Assert.True(held > 0);

            free.Reset();
            using (OpenSpecStoreApi.InRepo(main.Path)) Caches.S.Bodies.Clear(main.Path);   // no worklog held: the analytics view must read them
            BoardOptions options = settings.Board(main.Path) with { View = "analytics" };
            try
            {
                Task switched = Task.Run(async () => { await page.InvokeAsync(() => settings.SaveBoard(main.Path, options)); await page.InvokeAsync(() => { }); });   // the second waits for the render the first asked for
                returned = await Task.WhenAny(switched, Task.Delay(TimeSpan.FromSeconds(3))) == switched;
            }
            finally { free.Set(); }
            Assert.True(returned, "the analytics view read the worklogs from the index database on the window's thread");
            Closed(again);
        }
        finally { DeleteData(data); }
    }

    // ── #wi254 2.19 (scale leftovers 3) ──

    [Fact(DisplayName = "A warm start whose paint from the index database is slow (a seam) still paints from it: a reconcile queued meanwhile (the 5 s timer) waits for the paint instead of reading the board in batches, and the writer's sequence goes on from the saved one")]
    public async Task ASlowPaintIsNotOvertakenByAReconcile()
    {
        int a = main.CreateItem("First");
        main.CreateItem("Second");
        foreach (string file in Directory.GetFiles(Changes, "*", SearchOption.AllDirectories)) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-5));
        string data = TempData("db-slow-paint");
        try
        {
            Workspace first = await StartedWithIndex(data);
            using (OpenSpecStoreApi.InRepo(main.Path)) Assert.True(WorkItemsApi.AddSubtask(a, "a step").Success);   // a write: the saved sequence is above 0
            await BoardWriter.Idle().WaitAsync(Wait);
            long saved = first.Writer(main.Path).Seq;
            Assert.True(saved > 0);
            Closed(first);

            IsolatedModuleState.Begin();   // a new process
            ItemsCache.UseIndex(Path.Combine(data, "index"));
            Caches.Install();
            using SemaphoreSlim entered = new(0), go = new(0);
            Caches.S.IndexBeforePaint = () => { entered.Release(); go.Wait(Wait); };   // the paint is slow (a first launch of a new copy, a cold disk)
            using Workspace again = new(new SettingsStore(Path.Combine(data, "settings.json")), new UiService());
            Task<bool> registered = Task.Run(() => again.Register(main.Path).Success);
            Assert.True(await entered.WaitAsync(Wait));
            Task<CommandResult> reconcile;
            using (OpenSpecStoreApi.InRepo(main.Path)) reconcile = BoardWriter.For(main.Path).Reconcile();   // the 5 s timer fires while the paint is still reading
            await Task.WhenAny(reconcile, Task.Delay(1000));
            go.Release();
            Assert.True(await registered.WaitAsync(Wait));
            Assert.False(again.IsLoading(main.Path));   // painted at Register: the board is drawn before the load
            await reconcile.WaitAsync(Wait);
            await StartLoad(again);

            using IDisposable repo = OpenSpecStoreApi.InRepo(main.Path);
            Assert.Equal(["First", "Second"], ItemsCache.LastSeen()!.Items.Select(i => i.Title).Order());
            BoardWriter writer = again.Writer(main.Path);
            Assert.True(writer.Seq >= saved);
            Assert.All(writer.History.Where(h => h.Wrote), h => Assert.True(h.Seq > saved));   // painted: the sequence goes on from the saved one (a board read in batches instead starts again at 0)
            Closed(again);
        }
        finally { DeleteData(data); }
    }

    [Fact(DisplayName = "A change to one item of a board of 40 draws that one card again, not the other 39, and makes no list row while the board view is shown")]
    public async Task AOneItemChangeDrawsOneCard()
    {
        Caches.Install();
        List<int> ids = [.. Enumerable.Range(1, 40).Select(n => main.CreateItem("Item " + n))];
        await using BunitContext ctx = NewContext();
        Workspace workspace = ctx.Services.GetRequiredService<Workspace>();
        IRenderedComponent<TaskManager.Components.Pages.BoardPage> page = ctx.Render<TaskManager.Components.Pages.BoardPage>();
        page.WaitForAssertion(() => Assert.Equal(40, page.FindComponents<WorkItemCard>().Count), Wait);
        await BoardWriter.Idle().WaitAsync(Wait);
        Dictionary<int, int> before = page.FindComponents<WorkItemCard>().ToDictionary(c => c.Instance.Item.Id, c => c.RenderCount);

        int changed = ids[17];
        using (OpenSpecStoreApi.InRepo(main.Path)) Assert.True(WorkItemsApi.AddSubtask(changed, "one more step").Success);
        await page.InvokeAsync(() => workspace.Notify());
        page.WaitForAssertion(() => Assert.Contains("one more step", page.FindComponents<WorkItemCard>().Single(c => c.Instance.Item.Id == changed).Instance.Item.Subtasks.Select(s => s.Text)), Wait);

        List<int> drawn = [.. page.FindComponents<WorkItemCard>().Where(c => c.RenderCount != before.GetValueOrDefault(c.Instance.Item.Id)).Select(c => c.Instance.Item.Id)];
        Assert.Equal([changed], drawn);
        Assert.Equal(0, page.Instance.RowsMade);   // the board view makes no list row
    }

    [Fact(DisplayName = "After a checkout (every note file's time moved, the text the same but one) the index commit and the notes pass parse only the note whose text changed: the others are known by the content hash the index database holds, their rows take the new look and keep their bodies")]
    public async Task ACheckoutParsesOnlyTheNotesWhoseTextChanged()
    {
        (int item, List<int> notes) = ItemWithNotes("Checked out", 5);
        foreach (string file in Directory.GetFiles(Changes, "*", SearchOption.AllDirectories)) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-5));
        string data = TempData("db-checkout");
        try
        {
            using Workspace workspace = await StartedWithIndex(data);
            string db = IndexFileOf(data, main.Path), dir = FolderOf(item);
            Assert.Equal(5L, Scalar(db, "SELECT count(*) FROM notes WHERE hash IS NOT NULL"));
            string changed = Directory.GetFiles(Path.Combine(dir, "notes"), "n*.md").Order(StringComparer.Ordinal).Last();
            File.AppendAllText(changed, "\nChanged by the checkout.\n");
            DateTime checkout = DateTime.UtcNow.AddMinutes(-1);
            foreach (string file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories)) File.SetLastWriteTimeUtc(file, checkout);   // the checkout wrote every file

            List<string> parsed = [];
            Notes.NotesModule.Parsed = parsed;
            try
            {
                using (OpenSpecStoreApi.InRepo(main.Path)) await workspace.Writer(main.Path).Reconcile().WaitAsync(Wait);
                await BoardWriter.Idle().WaitAsync(Wait);
                using (OpenSpecStoreApi.InRepo(main.Path)) Assert.Equal(5, NotesCache.Current().Notes.Count(n => n.WorkItemId == item));   // the notes pass
            }
            finally { Notes.NotesModule.Parsed = null; }

            Assert.Equal([changed], parsed.Distinct(StringComparer.OrdinalIgnoreCase));   // the commit and the notes pass parsed the changed note alone
            string unchanged = Directory.GetFiles(Path.Combine(dir, "notes"), "n*.md").Order(StringComparer.Ordinal).First();
            System.IO.FileInfo info = new(unchanged);
            string rel = Path.GetRelativePath(main.Path, unchanged).Replace('\\', '/');
            Assert.Equal($"{info.Length}|{info.LastWriteTimeUtc.Ticks}", Scalar(db, $"SELECT stamp FROM notes WHERE path = '{rel}'"));   // the row took the new look: the next start trusts it
            Assert.Contains("Body 0 of Checked out.", (string?)Scalar(db, $"SELECT body FROM notes WHERE path = '{rel}'"));
            Assert.Contains("Changed by the checkout.", (string?)Scalar(db, $"SELECT body FROM notes WHERE path = '{Path.GetRelativePath(main.Path, changed).Replace('\\', '/')}'"));
            _ = notes;
            Closed(workspace);
        }
        finally { DeleteData(data); }
    }

    [Fact(DisplayName = "The memory trim (a blocking, compacting collection) runs only when the board is idle: not while a board writer has commands queued, not within 2 s of a landing")]
    public async Task TheMemoryTrimWaitsForIdle()
    {
        Caches.Install();
        main.CreateItem("One");
        BoardWriter writer = BoardWriter.For(main.Path);
        using ManualResetEventSlim go = new(false);
        Task<CommandResult> held, queued;
        using (OpenSpecStoreApi.InRepo(main.Path))
        {
            held = writer.Do("Held", () => { go.Wait(Wait); return (true, ""); });
            queued = writer.Do("Queued", () => (true, ""));
        }
        try
        {
            Assert.True(SpinWait.SpinUntil(() => writer.Running == "Held", Wait));
            Assert.Equal("busy", Caches.TrimMemory("a test"));   // an agent's burst is queued: no pause in the middle of it
        }
        finally { go.Set(); }
        await Task.WhenAll(held, queued).WaitAsync(Wait);
        await BoardWriter.Idle().WaitAsync(Wait);
        using (OpenSpecStoreApi.InRepo(main.Path)) Caches.RaiseLanded();
        Assert.Equal("landed", Caches.TrimMemory("a test"));   // the pages are drawing what just landed
    }

    // ── #wi263: the chat index (schema v5): the chat files indexed in the same database, filled by the board writer's IndexChats, read by the chats list, the prompt search, the resume fallback and board_chats ──

    private TaskManager.Agents.ChatStore ChatStoreIn(string data) => new(new BoardStorageSettings(Path.Combine(data, "data"), StorageProviders.Builtin)) { Secrets = () => [] };

    [Fact(DisplayName = "A chat file written here lands in the index: its prompts, replies, tool calls and events are rows a search finds, a tool's output kept to its first 512 characters with a hash of the whole")]
    public async Task AChatWrittenHereLandsInTheIndex()
    {
        int item = main.CreateItem("The item the chat touched");
        string data = TempData("db-chat");
        try
        {
            using Workspace workspace = await StartedWithIndex(data);
            TaskManager.Agents.ChatStore store = ChatStoreIn(data);
            string db = IndexFileOf(data, main.Path);
            string output = string.Concat(Enumerable.Range(0, 300).Select(i => $"line {i} of the output\n"));   // well past 512 characters

            TaskManager.Agents.ChatLog log = store.Start(main.Path, "Fake", "1.0", null);
            log.Prompt("fix the sync bug");
            log.Session("Fake", "1.0", "session-abc");
            log.Reply("The bulkhead held under load.");
            log.Tool("t1", "Run the tests", "execute", "completed", ["C:/x/tests"], output);
            log.Event(item, "e1", "subtask-added", "1.1 Check the readme");
            log.Perm("Edit README.md", ["Allow once"], "Allow once");
            log.End("end_turn", null);   // the turn ended here: the file is indexed by the board writer
            await BoardWriter.Idle().WaitAsync(Wait);
            await workspace.Writer(main.Path).IndexChats([log.Id]).WaitAsync(Wait);

            Assert.Equal(1L, Scalar(db, "SELECT count(*) FROM chats"));
            Assert.Equal("session-abc", Scalar(db, "SELECT session_id FROM chats"));
            Assert.Equal($",{item},", Scalar(db, "SELECT items FROM chats"));
            Assert.Equal(["event", "prompt", "reply", "tool"], Rows(db, "SELECT kind FROM chat_turns ORDER BY kind"));   // perm and end lines are not indexed; the chat line is the stamp
            Assert.Equal(1L, Scalar(db, "SELECT count(DISTINCT turn) FROM chat_turns"));
            string tool = (string)Scalar(db, "SELECT text FROM chat_turns WHERE kind = 'tool'")!;
            Assert.StartsWith("Run the tests · execute · C:/x/tests", tool);
            Assert.Contains("line 0 of the output", tool);
            Assert.DoesNotContain("line 299 of the output", tool);
            Assert.True(tool.Length <= 512 + "Run the tests · execute · C:/x/tests\n".Length, tool.Length.ToString());
            Assert.Equal(IndexDb.Hash(output[..TaskManager.Agents.ChatStore.ToolOutputLimit] + "…"), Scalar(db, "SELECT out_hash FROM chat_turns WHERE kind = 'tool'"));   // the hash is of the whole out as the file holds it (cut at 2,048 by the store)
            Assert.Equal($"#wi{item} subtask-added: 1.1 Check the readme", Scalar(db, "SELECT text FROM chat_turns WHERE kind = 'event'"));
            Assert.Equal((long)item, Scalar(db, "SELECT item FROM chat_turns WHERE kind = 'event'"));

            // the read API: the list and the search, stemmed
            TaskManager.Agents.ChatSummary listed = Assert.Single(ChatIndex.Chats(main.Path, store));
            Assert.Equal((log.Id, "fix the sync bug", 1, false), (listed.Id, listed.FirstPrompt, listed.Prompts, listed.ReadOnly));
            Assert.Equal([item], listed.Items);
            Assert.Equal(["reply"], ChatIndex.SearchChats(main.Path, "bulkheads").Select(h => h.Kind));
            Assert.Equal(["tool"], ChatIndex.SearchChats(main.Path, "testing", chat: log.Id).Select(h => h.Kind));
            Assert.Equal(["event"], ChatIndex.SearchChats(main.Path, "subtasks").Select(h => h.Kind));
            Assert.Equal(["prompt", "reply", "tool", "event"], ChatIndex.ChatTurns(main.Path, log.Id).Select(t => t.Kind));   // in the file's order
            Assert.Equal(log.Id, Assert.Single(ChatIndex.Chats(main.Path, store, item: item)).Id);
            Assert.Empty(ChatIndex.Chats(main.Path, store, item: item + 1));
            Closed(workspace);
        }
        finally { DeleteData(data); }
    }

    private static List<string> Rows(string db, string sql)
    {
        using Microsoft.Data.Sqlite.SqliteConnection c = IndexDb.OpenReadOnly(db);
        using Microsoft.Data.Sqlite.SqliteCommand cmd = c.CreateCommand();
        cmd.CommandText = sql;
        using Microsoft.Data.Sqlite.SqliteDataReader r = cmd.ExecuteReader();
        List<string> rows = [];
        while (r.Read()) rows.Add(r.GetString(0));
        return rows;
    }

    [Fact(DisplayName = "A turn appended to a chat file is indexed from where the last read stopped; a half-written last line waits for the next read")]
    public async Task AnAppendedTurnIsIndexedFromWhereTheLastReadStopped()
    {
        string data = TempData("db-chat-append");
        try
        {
            using Workspace workspace = await StartedWithIndex(data);
            TaskManager.Agents.ChatStore store = ChatStoreIn(data);
            BoardWriter writer = workspace.Writer(main.Path);
            string db = IndexFileOf(data, main.Path);
            TaskManager.Agents.ChatLog log = store.Start(main.Path, "Fake", null, "s1");
            log.Prompt("first");
            log.Reply("one");
            log.End("end_turn", null);
            await writer.IndexChats([log.Id]).WaitAsync(Wait);
            string file = Path.Combine(store.Folder(main.Path), log.Id + ".jsonl");
            long offset = (long)Scalar(db, "SELECT offset FROM chats")!;
            Assert.Equal(new System.IO.FileInfo(file).Length, offset);   // read to the end

            log.Prompt("second");
            log.Reply("two");
            File.AppendAllText(file, "{\"k\":\"reply\",\"n\":2,\"text\":\"half writ");   // the agent's next line, still being written: no newline yet
            await writer.IndexChats([log.Id]).WaitAsync(Wait);

            Assert.Equal(["first", "one", "second", "two"], Rows(db, "SELECT text FROM chat_turns ORDER BY seq"));   // the first turn's rows once, the half line not yet
            Assert.Equal(2L, Scalar(db, "SELECT prompts FROM chats"));
            long after = (long)Scalar(db, "SELECT offset FROM chats")!;
            Assert.True(after > offset && after < new System.IO.FileInfo(file).Length, $"{offset} < {after} < {new System.IO.FileInfo(file).Length}");

            File.AppendAllText(file, "ten\"}\n");
            log.End("end_turn", null);
            await writer.IndexChats([log.Id]).WaitAsync(Wait);
            Assert.Equal(["first", "one", "second", "two", "half written"], Rows(db, "SELECT text FROM chat_turns ORDER BY seq"));
            Assert.Equal(new System.IO.FileInfo(file).Length, Scalar(db, "SELECT offset FROM chats"));
            Assert.Equal(["half written"], ChatIndex.SearchChats(main.Path, "written").Select(h => h.Snippet.Replace("[", "").Replace("]", "")));
            Closed(workspace);
        }
        finally { DeleteData(data); }
    }

    [Fact(DisplayName = "A chat file the sync brings in, replaces or removes is indexed, read again whole or dropped by the board writer, never on the window's thread")]
    public async Task ASyncedChatIsIndexedReadAgainOrDropped()
    {
        string data = TempData("db-chat-sync");
        try
        {
            using Workspace workspace = await StartedWithIndex(data);
            TaskManager.Agents.ChatStore store = ChatStoreIn(data);
            BoardWriter writer = workspace.Writer(main.Path);
            string db = IndexFileOf(data, main.Path);
            string folder = store.Folder(main.Path), id = "20261130-091000-beef", file = Path.Combine(folder, id + ".jsonl");
            Directory.CreateDirectory(folder);
            string Line(string k, int n, string text) => $"{{\"k\":\"{k}\",\"n\":{n},\"at\":\"2026-11-30T09:10:01\",\"text\":\"{text}\"}}";
            string head = "{\"k\":\"chat\",\"id\":\"" + id + "\",\"agent\":\"Other\",\"created\":\"2026-11-30T09:10:00\",\"computer\":\"beef0000\",\"sessionId\":\"s-other\"}";
            File.WriteAllLines(file, [head, Line("prompt", 1, "from the other computer"), Line("reply", 1, "answered over there"), Line("prompt", 2, "and more"), Line("reply", 2, "more answered")]);

            await writer.IndexChats(changed: [id]).WaitAsync(Wait);   // the sync's Downloaded
            Assert.Equal(4L, Scalar(db, $"SELECT count(*) FROM chat_turns WHERE chat = '{id}'"));
            TaskManager.Agents.ChatSummary listed = Assert.Single(ChatIndex.Chats(main.Path, store));
            Assert.True(listed.ReadOnly);   // another computer ran it
            Assert.Equal(("beef0000", "Other", 2), (listed.Computer, listed.Agent, listed.Prompts));

            // the storage's newer copy replaced the file whole (its first lines differ: a repair or a rewrite there): read again from the start, not from the old offset
            File.WriteAllLines(file, [head, Line("prompt", 1, "rewritten over there"), Line("reply", 1, "a shorter answer")]);
            await writer.IndexChats(replaced: [id]).WaitAsync(Wait);
            Assert.Equal(["rewritten over there", "a shorter answer"], Rows(db, $"SELECT text FROM chat_turns WHERE chat = '{id}' ORDER BY seq"));
            Assert.Equal(1, Assert.Single(ChatIndex.Chats(main.Path, store)).Prompts);

            // deleted here by the sync (removed in the storage): its rows go
            File.Delete(file);
            await writer.IndexChats(removed: [id]).WaitAsync(Wait);
            Assert.Equal(0L, Scalar(db, "SELECT count(*) FROM chat_turns"));
            Assert.Equal(0L, Scalar(db, "SELECT count(*) FROM chats"));
            Assert.Empty(ChatIndex.SearchChats(main.Path, "answered"));
            Assert.Contains(writer.History, h => h.Name == BoardWriter.IndexChatsCommand);   // a command of the writer: on its thread, never the window's
            Closed(workspace);
        }
        finally { DeleteData(data); }
    }

    [Fact(DisplayName = "An index database of version 4 gets the chat tables in place: its items and notes are kept and the chats are read from the files")]
    public async Task AVersion4DatabaseGetsTheChatTablesInPlace()
    {
        int a = main.CreateItem("First");
        main.CreateItem("Second");
        using (OpenSpecStoreApi.InRepo(main.Path)) Assert.True(NotesApi.Create(a, "me", new DateTime(2026, 12, 3, 9, 0, 0)).Success);
        foreach (string file in Directory.GetFiles(Changes, "*", SearchOption.AllDirectories)) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-5));
        string data = TempData("db-chat-v4");
        try
        {
            Closed(await StartedWithIndex(data));
            TaskManager.Agents.ChatStore store = ChatStoreIn(data);
            TaskManager.Agents.ChatLog log = store.Start(main.Path, "Fake", null, "s1");   // a chat file written while the index did not hold chats (the app before this version)
            log.Prompt("an old chat");
            log.Reply("kept in its file only");
            log.End("end_turn", null);
            string db = IndexFileOf(data, main.Path);
            using (Microsoft.Data.Sqlite.SqliteConnection c = new($"Data Source={db};Pooling=False"))
            {   // as version 4 left it: no chat tables
                c.Open();
                using Microsoft.Data.Sqlite.SqliteCommand cmd = c.CreateCommand();
                cmd.CommandText = "DROP TRIGGER chat_turns_ai; DROP TRIGGER chat_turns_ad; DROP TABLE chat_fts; DROP TABLE chat_turns; DROP TABLE chats; PRAGMA user_version = 4;";
                cmd.ExecuteNonQuery();
            }

            IsolatedModuleState.Begin();
            store = ChatStoreIn(data);   // the app's chat store of this start
            using Workspace again = await StartedWithIndex(data, register: false);
            Assert.Equal(["First", "Second"], ItemsCache.LastSeen()!.Items.Select(i => i.Title).Order());   // painted from the database: it was kept, not built again
            Assert.Equal(0, ItemsCache.FolderReads);
            await StartLoad(again);

            Assert.Equal((long)IndexDb.SchemaVersion, Scalar(db, "PRAGMA user_version"));
            Assert.Equal(2L, Scalar(db, "SELECT count(*) FROM items"));
            Assert.Equal(1L, Scalar(db, "SELECT count(*) FROM notes"));
            Assert.Equal(0, ItemsCache.FolderReads);
            await BoardWriter.Idle().WaitAsync(Wait);   // the reconcile's IndexChats, queued behind it
            Assert.Equal(["an old chat", "kept in its file only"], Rows(db, "SELECT text FROM chat_turns ORDER BY seq"));   // the start's reconcile read the chats folder
            Assert.Equal(log.Id, Assert.Single(ChatIndex.Chats(main.Path, store)).Id);
            Assert.Equal("ok", Scalar(db, "PRAGMA integrity_check"));
            Closed(again);
        }
        finally { DeleteData(data); }
    }
}
