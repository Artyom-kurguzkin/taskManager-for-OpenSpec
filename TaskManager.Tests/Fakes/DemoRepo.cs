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

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // a file still held: the temp folder keeps it
    }
}
