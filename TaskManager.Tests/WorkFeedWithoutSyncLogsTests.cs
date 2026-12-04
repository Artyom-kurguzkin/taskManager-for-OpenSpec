using System.Text.Json.Nodes;
using BoardSync;
using BoardSync.PublicDTOs;
using Notes;
using OpenSpecStore;
using TaskManager.Agents;
using TaskManager.Agents.Acp;
using TaskManager.AppState;
using TaskManager.BackgroundJobs;
using TaskManager.Mcp;
using TaskManager.Tests.Fakes;
using WorkItems;

namespace TaskManager.Tests;

/// <summary>
/// #wi251 (owner, 3 Dec): the sync's own lines ("put back notes/n51.md: it was missing on this computer ...") are technical logs, not domain events: they are not in the work item's feed
/// (the page's and the MCP worklog's, both read the Notes module's feed), whether an older sync wrote them into events.log or not, and the sync no longer writes them there.
/// Every board here is a temporary demo repository.
/// </summary>
public sealed class WorkFeedWithoutSyncLogsTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("rtm-synclog-");

    public void Dispose() { try { _temp.Delete(true); } catch (IOException) { } }

    private const string PutBack = "put back notes/n51.md: it was missing on this computer and nothing says it was removed on purpose";

    [Fact(DisplayName = "A sync line already in events.log is not in the item's feed nor in its events, while the item's other events and a sync conflict are")]
    public void AnOldSyncLineIsHiddenFromTheFeed()
    {
        using DemoRepo repo = new();
        int item = repo.CreateItem("Demo item synced before");
        using IDisposable inRepo = OpenSpecStoreApi.InRepo(repo.Path);
        Assert.True(WorkItemsApi.LogEvent(item, "sync", PutBack).Success);   // what an older version wrote
        Assert.True(WorkItemsApi.LogEvent(item, "sync-conflict", "title: kept \"a\", dropped \"b\"").Success);
        Assert.True(WorkItemsApi.LogEvent(item, "found", "a domain event").Success);
        Assert.Contains("| sync |", File.ReadAllText(repo.LogPath(item)).Replace("\r", ""));   // it is in the file, so the reader is what hides it

        Assert.DoesNotContain(WorkItemsApi.ReadEvents(item), e => e.Kind == "sync");
        Assert.DoesNotContain(NotesApi.GetWorklog(item), e => e.Kind == "sync");
        Assert.Contains(NotesApi.GetWorklog(item), e => e.Kind == "found");
        Assert.Contains(NotesApi.GetWorklog(item), e => e.Kind == "sync-conflict");
    }

    [Fact(DisplayName = "board_get's worklog does not list a sync line, and its total does not count it")]
    public async Task TheMcpWorklogHidesSyncLines()
    {
        using DemoRepo repo = new();
        int item = repo.CreateItem("Demo item an agent reads");
        using (OpenSpecStoreApi.InRepo(repo.Path)) Assert.True(WorkItemsApi.LogEvent(item, "sync", PutBack).Success);

        McpResponse r = await new BoardBridge().AnswerAsync(new McpRequest("repo-tasks-test", "r-get", "tools/call", new JsonObject
        {
            ["name"] = "board_get",
            ["arguments"] = new JsonObject { ["id"] = item, ["format"] = "detailed" },
        }), new BoardSession(repo.Path, "Claude chat")).WaitAsync(Wait);

        Assert.Null(r.Error);
        string said = (string)r.Result!["content"]![0]!["text"]!;
        Assert.DoesNotContain("put back", said);
        Assert.DoesNotContain("\"kind\":\"sync\"", said);
    }

    [Fact(DisplayName = "A sync that put a file back writes nothing to the item's events.log: it is in the app log only")]
    public async Task TheSyncDoesNotWriteItsNotesToEvents()
    {
        Caches.Install();
        using DemoRepo repo = new();
        int item = repo.CreateItem("Demo item the sync touches");
        string log = File.ReadAllText(repo.LogPath(item));
        string data = Path.Combine(_temp.FullName, "app");
        BoardStorageSettings storage = new(Path.Combine(data, "data"), StorageProviders.Builtin);
        SettingsStore settings = new(Path.Combine(data, "settings.json"));
        Func<SyncOptions, Task<SyncReport>> run = async o => (await BoardSyncApi.Sync(o)) with { Notes = [new SyncNote(item, "", "put-back", PutBack)] };
        SyncSetup setup = new(TimeSpan.FromMinutes(2), run, null) { RealTimers = false, Jitter = () => 0, SettleWindow = TimeSpan.Zero, Wait = (_, _) => Task.CompletedTask };
        using BoardSyncService sync = new(storage, new UiService { ToastLifetime = Timeout.InfiniteTimeSpan }, setup, settings);
        Assert.True(storage.Connect(repo.Path, "folder").Success);
        Assert.True(storage.SetValue(repo.Path, "path", Path.Combine(_temp.FullName, "storage")).Success);
        using Workspace workspace = new(settings, new UiService(), sync);
        Assert.True(workspace.Open(repo.Path).Success);
        await workspace.Opened.WaitAsync(Wait);
        await workspace.Resolved.WaitAsync(Wait);
        await sync.LastPass(repo.Path).WaitAsync(Wait);
        await workspace.Resolved.WaitAsync(Wait);

        Assert.DoesNotContain(repo.Events(item), e => e.Kind == "sync");
        Assert.DoesNotContain("| sync |", File.ReadAllText(repo.LogPath(item)).Replace("\r", ""));
        Assert.DoesNotContain(PutBack, File.ReadAllText(repo.LogPath(item)));
    }
}
