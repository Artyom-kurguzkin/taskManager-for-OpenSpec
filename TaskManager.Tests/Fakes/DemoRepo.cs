using OpenSpecStore;
using WorkItems;
using WorkItems.PublicDTOs;

namespace TaskManager.Tests.Fakes;

/// <summary>A throwaway repository with an empty board in the temp folder (never this repository's openspec/); deleted on dispose.</summary>
public sealed class DemoRepo : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rtm-test-" + Guid.NewGuid().ToString("N")[..10]);

    public DemoRepo() => Directory.CreateDirectory(System.IO.Path.Combine(Path, "openspec", "changes"));

    /// <summary>A new work item made the way the app makes one; its id.</summary>
    public int CreateItem(string title)
    {
        using IDisposable repo = OpenSpecStoreApi.InRepo(Path);
        (bool ok, string message, int id) = WorkItemsApi.Create(title);
        Assert.True(ok, message);
        return id;
    }

    /// <summary>The item's events as the worklog reads them.</summary>
    public IReadOnlyList<WorkItemEvent> Events(int id)
    {
        using IDisposable repo = OpenSpecStoreApi.InRepo(Path);
        return WorkItemsApi.ReadEvents(id);
    }

    /// <summary>The item's events.log file.</summary>
    public string LogPath(int id)
    {
        using IDisposable repo = OpenSpecStoreApi.InRepo(Path);
        return System.IO.Path.Combine(WorkItemsApi.Get(id)!.Path, "events.log");
    }

    private readonly List<string> worktrees = [];

    /// <summary>
    /// A linked git worktree of this repository, as <c>git worktree add</c> writes it (no git process): this folder becomes the main worktree (a <c>.git</c> folder), the worktree gets a
    /// <c>.git</c> file naming its admin folder <c>.git/worktrees/&lt;name&gt;</c> (with <c>commondir</c> and <c>gitdir</c>), and a copy of the board as it is now (the branch's own, soon stale). Its path.
    /// </summary>
    public string AddWorktree(string name)
    {
        string admin = System.IO.Path.Combine(Path, ".git", "worktrees", name);
        Directory.CreateDirectory(System.IO.Path.Combine(Path, ".git", "objects"));
        Directory.CreateDirectory(admin);
        string tree = Path + "-" + name;
        worktrees.Add(tree);
        Directory.CreateDirectory(tree);
        File.WriteAllText(System.IO.Path.Combine(tree, ".git"), "gitdir: " + admin + "\n");
        File.WriteAllText(System.IO.Path.Combine(admin, "gitdir"), System.IO.Path.Combine(tree, ".git") + "\n");
        File.WriteAllText(System.IO.Path.Combine(admin, "commondir"), "../..\n");
        string board = System.IO.Path.Combine(Path, "openspec");
        foreach (string dir in Directory.EnumerateDirectories(board, "*", SearchOption.AllDirectories).Prepend(board))
            Directory.CreateDirectory(System.IO.Path.Combine(tree, System.IO.Path.GetRelativePath(Path, dir)));
        foreach (string file in Directory.EnumerateFiles(board, "*", SearchOption.AllDirectories))
            File.Copy(file, System.IO.Path.Combine(tree, System.IO.Path.GetRelativePath(Path, file)));
        return tree;
    }

    public void Dispose()
    {
        foreach (string dir in worktrees.Prepend(Path))
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // a file still held: the temp folder keeps it
        }
    }
}
