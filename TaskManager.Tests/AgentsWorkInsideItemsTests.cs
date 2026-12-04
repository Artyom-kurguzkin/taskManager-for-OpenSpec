using System.Text.Json.Nodes;
using OpenSpecStore;
using TaskManager.Agents;
using TaskManager.Agents.Acp;
using TaskManager.Helpers;
using TaskManager.Mcp;
using TaskManager.Tests.Fakes;
using WorkItems;
using WorkItems.PublicDTOs;

namespace TaskManager.Tests;

/// <summary>
/// #wi248: the owner moves items and creates them; an agent works inside the item it was given (notes, log, subtasks, links) and asks the owner for the rest.
/// The tools are driven through the chat's bridge, which serves the same tools as the HTTP endpoint and the stdio shim. Every board here is a temporary demo repository.
/// </summary>
public class AgentsWorkInsideItemsTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    // board_update with a subtask, and a new item, validate through the pinned OpenSpec CLI: a node process of about 2 s, many seconds with the classes running together, which pushed
    // the turns of the chat tests past their waits (#wi247). The test run answers the validation itself.
    [Fact(DisplayName = "A test run never starts the OpenSpec CLI to validate an item")]
    public void ValidationDoesNotStartTheCli()
    {
        Assert.NotEqual(typeof(WorkItems.Infrastructure.OpenSpecCli), WorkItems.Commands.Validator.Method.DeclaringType);
        using DemoRepo repo = new();
        int item = repo.CreateItem("Demo item to validate");
        using IDisposable inRepo = OpenSpecStoreApi.InRepo(repo.Path);
        Assert.True(WorkItemsApi.Validate(item).Success);
    }

    [Fact(DisplayName = "An agent cannot change an item's status, and is told the owner moves items")]
    public async Task CannotChangeStatus()
    {
        using DemoRepo repo = new();
        int item = repo.CreateItem("Demo item an agent may not move");
        string log = File.ReadAllText(repo.LogPath(item));

        McpResponse r = await CallAsync(repo, "board_update", new JsonObject { ["id"] = item, ["status"] = "In Review" });

        Assert.Equal(true, (bool?)r.Result!["isError"]);
        string said = (string)r.Result!["content"]![0]!["text"]!;
        Assert.Contains("owner moves", said);
        Assert.Contains("ask the owner", said);
        Assert.Equal("Backlog", Status(repo, item));
        Assert.Equal(log, File.ReadAllText(repo.LogPath(item)));   // nothing written, not even the agent's stamp
    }

    [Fact(DisplayName = "An agent cannot create a work item")]
    public async Task CannotCreate()
    {
        using DemoRepo repo = new();
        repo.CreateItem("The only item");

        McpResponse r = await CallAsync(repo, "board_create", new JsonObject { ["title"] = "Made by an agent", ["why"] = new string('x', 60), ["whatChanges"] = "- nothing" });

        Assert.Contains("board_create", r.Error?.Message ?? (string?)r.Result?["content"]?[0]?["text"] ?? "");
        using (OpenSpecStoreApi.InRepo(repo.Path)) Assert.Single(WorkItemsApi.GetAll());
        Assert.Single(Directory.GetDirectories(Path.Combine(repo.Path, "openspec", "changes")));
    }

    [Fact(DisplayName = "An agent can still add and tick subtasks, and log notes")]
    public async Task StillWorksInsideTheItem()
    {
        using DemoRepo repo = new();
        int item = repo.CreateItem("Demo item an agent works in");

        await OkAsync(repo, "board_update", new JsonObject { ["id"] = item, ["subtasks"] = new JsonArray(new JsonObject { ["text"] = "Write the test" }) });
        await OkAsync(repo, "board_update", new JsonObject { ["id"] = item, ["subtasks"] = new JsonArray(new JsonObject { ["number"] = "1.1", ["done"] = true }) });
        await OkAsync(repo, "board_note", new JsonObject { ["id"] = item, ["body"] = "Found more work\n\n- [ ] Check the readme" });
        string logged = (string)(await OkAsync(repo, "board_log", new JsonObject { ["id"] = item, ["text"] = "tests are red", ["kind"] = "tests-red" }))["content"]![0]!["text"]!;

        WorkItem now;
        using (OpenSpecStoreApi.InRepo(repo.Path)) now = WorkItemsApi.Get(item)!;
        Assert.Equal([("Write the test", true), ("Check the readme", false)], now.Subtasks.Select(s => (s.Text, s.Done)));
        Assert.Matches($@"^#wi{item} e\d+ tests-red$", logged);
        Assert.Contains(repo.Events(item), e => e.Kind == "note-added");
        Assert.Equal("Backlog", now.Status);   // none of it moved the item
    }

    [Fact(DisplayName = "The tools an agent is offered no longer include board_create")]
    public async Task ToolsOffered()
    {
        using DemoRepo repo = new();
        BoardBridge bridge = new();

        McpResponse list = await bridge.AnswerAsync(new McpRequest("repo-tasks-test", "r-list", "tools/list", new JsonObject()), new BoardSession(repo.Path, "Claude chat")).WaitAsync(Wait);

        JsonArray tools = list.Result!["tools"]!.AsArray();
        Assert.DoesNotContain("board_create", tools.Select(t => (string?)t!["name"]));
        Assert.DoesNotContain("board_create", bridge.ToolNames);   // the chat Settings' list
        Assert.Equal(["board_features", "board_get", "board_list", "board_log", "board_note", "board_update", "board_validate"], bridge.ToolNames);
        JsonObject update = tools.Single(t => (string?)t!["name"] == "board_update")!["inputSchema"]!["properties"]!.AsObject();
        Assert.False(update.ContainsKey("status"));
        Assert.True(update.ContainsKey("subtasks"));
    }

    [Fact(DisplayName = "What the model is told never asks it to create or move an item")]
    public async Task WhatTheModelReads()
    {
        using DemoRepo repo = new();
        McpResponse list = await new BoardBridge().AnswerAsync(new McpRequest("repo-tasks-test", "r-list", "tools/list", new JsonObject()), new BoardSession(repo.Path, "Claude chat")).WaitAsync(Wait);
        string tools = list.Result!["tools"]!.ToJsonString();
        string guide = AgentGuide.Text("DevResources/plans");

        Assert.True(BoardMcp.Instructions.Length <= 4096, $"the instructions are {BoardMcp.Instructions.Length} characters; Claude Code cuts them at 4,096");
        foreach ((string name, string text) in new[] { ("instructions", BoardMcp.Instructions), ("tool descriptions", tools), ("REPO-TASKS.md", guide) })
            foreach (string asks in new[] { "board_create", "In Review", "set the status", "Set `In Progress`", "Look before you create", "status changes" })
                Assert.False(text.Contains(asks, StringComparison.OrdinalIgnoreCase), $"the {name} still say \"{asks}\"");
        foreach (string text in new[] { BoardMcp.Instructions, guide })
            Assert.Contains("ask the owner", text);
        Assert.StartsWith("<!-- repo-tasks-guide v22 ", guide);
        Assert.Contains("one short `board_log` per event", guide);   // an event goes to board_log; board_note is for a hand-off worth a note file
        Assert.DoesNotContain("one short `board_note` per event", guide);
        foreach (string text in new[] { BoardMcp.Instructions, guide })   // #wi254 C7: a worktree's own path reaches the base board; nobody has to name the main repository
        {
            Assert.DoesNotContain("passes `repo` = the main repository", text);
            Assert.Contains("base", text);
        }
    }

    [Fact(DisplayName = "An agent's board_update and a page's write on one item, 100 of them alternating at once, all land: neither loses the other's")]
    public async Task ToolAndPageWritesInterleave()
    {
        using DemoRepo repo = new();
        int item = repo.CreateItem("Two writers at once");
        List<Task> writes = [];
        for (int i = 0; i < 50; i++)
        {
            int n = i;
            writes.Add(OkAsync(repo, "board_update", new JsonObject { ["id"] = item, ["subtasks"] = new JsonArray(new JsonObject { ["text"] = $"agent {n}" }) }));
            writes.Add(Task.Run(async () =>   // what a page does: its project's writer (Workspace.Writer)
            {
                TaskManager.AppState.CommandResult r = await TaskManager.AppState.BoardWriter.For(repo.Path).Do("AddSubtask", () => WorkItemsApi.AddSubtask(item, $"page {n}"));
                Assert.True(r.Success, r.Message);
            }));
        }
        await Task.WhenAll(writes).WaitAsync(TimeSpan.FromMinutes(3));

        WorkItem now;
        using (OpenSpecStoreApi.InRepo(repo.Path)) now = WorkItemsApi.Get(item)!;
        Assert.Equal(Enumerable.Range(0, 50).SelectMany(n => new[] { $"agent {n}", $"page {n}" }).Order(), now.Subtasks.Select(s => s.Text).Order());
    }

    // #wi254 C7 (decision #n971): one board per repository, the base checkout's; a subagent in a git worktree reaches it with its own path or no path at all, and its worktree's copy is git's alone.
    [Fact(DisplayName = "board_log with repo = a worktree's path writes the base checkout's board, and the worktree's openspec/ is not even opened")]
    public async Task WorktreeLogWritesTheBase()
    {
        using DemoRepo repo = new();
        int item = repo.CreateItem("Logged from a worktree");
        string tree = repo.AddWorktree("wt-log");
        string copy = Path.Combine(tree, Path.GetRelativePath(repo.Path, repo.LogPath(item)));
        Dictionary<string, string> before = Snapshot(tree);

        string logged;
        using (FileStream held = new(copy, FileMode.Open, FileAccess.Read, FileShare.None))   // the worktree's copy of the item: opening it would throw
            logged = (string)(await OkAsync(tree, "board_log", new JsonObject { ["id"] = item, ["text"] = "logged from the worktree", ["kind"] = "found", ["repo"] = tree }))["content"]![0]!["text"]!;

        Assert.Matches($@"^#wi{item} e\d+ found$", logged);
        Assert.Contains(repo.Events(item), e => e.Kind == "found" && e.Text == "logged from the worktree");
        Assert.Equal(before, Snapshot(tree));   // nothing in the worktree's openspec/ changed, and nothing was added
    }

    [Fact(DisplayName = "Two subagents, one passing the base checkout's path and one in its worktree passing none, see each other's writes through board_get")]
    public async Task BaseAndWorktreeSeeEachOther()
    {
        using DemoRepo repo = new();
        int item = repo.CreateItem("Shared by two subagents");
        string tree = repo.AddWorktree("wt-two");

        await OkAsync(repo.Path, "board_log", new JsonObject { ["id"] = item, ["text"] = "from the base", ["repo"] = repo.Path });
        await OkAsync(tree, "board_log", new JsonObject { ["id"] = item, ["text"] = "from the worktree" });   // no repo: the session's working directory, the worktree
        await OkAsync(Path.Combine(tree, "openspec", "changes"), "board_update", new JsonObject { ["id"] = item, ["subtasks"] = new JsonArray(new JsonObject { ["text"] = "a step found in the worktree" }) });

        foreach (string from in new[] { repo.Path, tree })
        {
            string got = (await OkAsync(from, "board_get", new JsonObject { ["id"] = item, ["format"] = "detailed", ["repo"] = from }))["content"]![0]!["text"]!.ToString();
            Assert.Contains("from the base", got);
            Assert.Contains("from the worktree", got);
            Assert.Contains("a step found in the worktree", got);
        }
        Assert.DoesNotContain("from the", File.ReadAllText(Path.Combine(tree, Path.GetRelativePath(repo.Path, repo.LogPath(item)))));
    }

    [Fact(DisplayName = "Tool calls from the base checkout and from two of its worktrees make one board writer and one index entry, the base checkout's")]
    public async Task OneWriterForTheBaseAndItsWorktrees()
    {
        using DemoRepo repo = new();
        int item = repo.CreateItem("One writer");
        string one = repo.AddWorktree("wt-a"), two = repo.AddWorktree("wt-b");

        await OkAsync(repo.Path, "board_log", new JsonObject { ["id"] = item, ["text"] = "base" });
        await OkAsync(one, "board_log", new JsonObject { ["id"] = item, ["text"] = "worktree a", ["repo"] = one });
        await OkAsync(two, "board_list", new JsonObject { ["repo"] = Path.Combine(two, "openspec", "changes") });
        await OkAsync(two, "board_log", new JsonObject { ["id"] = item, ["text"] = "worktree b" });

        string key = Path.GetFullPath(repo.Path).TrimEnd(Path.DirectorySeparatorChar);
        Assert.Equal([key], TaskManager.AppState.Caches.S.Writers.Keys, StringComparer.OrdinalIgnoreCase);
        StoreState store = OpenSpecStoreModule.State;
        lock (store.Repos)
            Assert.DoesNotContain(store.Repos.Keys.Concat(store.Guests.Keys), k => k.StartsWith(key + "-wt", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(TaskManager.AppState.Caches.S.Items.Entries.Keys, k => k.StartsWith(key + "-wt", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(["base", "worktree a", "worktree b"], repo.Events(item).Where(e => e.Kind == "log").Select(e => e.Text));
    }

    [Fact(DisplayName = "A chat whose working directory is a worktree links its board events to the base checkout's item")]
    public async Task ChatInAWorktreeLinksTheBaseItem()
    {
        using DemoRepo repo = new();
        int item = repo.CreateItem("Linked from a worktree chat");
        string tree = repo.AddWorktree("wt-chat");
        await using FakeAcpAgent agent = new("all") { BoardItem = item };
        await using ChatSession chat = new(agent, new BoardBridge()) { Id = "c7wt" };

        ChatSession.Turn turn = await ChatTurns.AnsweredAsync(chat, "log it", tree, Wait);

        EventPart[] events = [.. turn.Parts.OfType<EventPart>()];
        Assert.Equal(["note-added", "note-added", "subtask-added"], events.Select(e => e.Kind));
        Assert.All(events, e => Assert.Contains(repo.Events(item), x => x.Id == e.EventId && x.Via == "chat:c7wt#p1"));   // the base checkout's events, by their id
        string answer = $"#wi{item} e{repo.Events(item).Count} {repo.Events(item)[^1].Kind}";
        Assert.Equal(repo.Events(item)[^1].Id, BoardBridge.FindEvent(tree, answer)?.Id);   // a plain board_log answer is found in the base checkout too
        using (OpenSpecStoreApi.InRepo(tree)) Assert.Empty(WorkItemsApi.EventsVia(item, "chat:c7wt#p1"));   // the worktree's own copy got none of it
    }

    /// <summary>Every file under the folder's openspec/, by path, with its size and modified time.</summary>
    private static Dictionary<string, string> Snapshot(string root) =>
        Directory.EnumerateFiles(Path.Combine(root, "openspec"), "*", SearchOption.AllDirectories).ToDictionary(f => f, f => $"{new FileInfo(f).Length} {File.GetLastWriteTimeUtc(f).Ticks}");

    private static string Status(DemoRepo repo, int item)
    {
        using IDisposable r = OpenSpecStoreApi.InRepo(repo.Path);
        return WorkItemsApi.Get(item)!.Status;
    }

    private static Task<McpResponse> CallAsync(DemoRepo repo, string tool, JsonObject arguments) => CallAsync(repo.Path, tool, arguments);

    /// <summary>A board call of a session whose working directory is <paramref name="cwd"/> (a subagent's: the base checkout, or a worktree of it).</summary>
    private static Task<McpResponse> CallAsync(string cwd, string tool, JsonObject arguments) =>
        new BoardBridge().AnswerAsync(new McpRequest("repo-tasks-test", "r-" + tool, "tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments }), new BoardSession(cwd, "Claude chat")).WaitAsync(Wait);

    private static Task<JsonNode> OkAsync(DemoRepo repo, string tool, JsonObject arguments) => OkAsync(repo.Path, tool, arguments);

    private static async Task<JsonNode> OkAsync(string cwd, string tool, JsonObject arguments)
    {
        McpResponse r = await CallAsync(cwd, tool, arguments);
        Assert.Null(r.Error);
        Assert.True((bool?)r.Result!["isError"] != true, r.Result!["content"]?[0]?["text"]?.ToString());
        return r.Result!;
    }
}
