using System.Text.Json.Nodes;
using OpenSpecStore;
using TaskManager.Agents;
using TaskManager.Agents.Acp;
using TaskManager.AppState;
using TaskManager.Helpers;
using TaskManager.Mcp;
using TaskManager.Tests.Fakes;
using WorkItems;
using WorkItems.PublicDTOs;

namespace TaskManager.Tests;

/// <summary>
/// #wi248: the owner moves items and creates them; an agent works inside the item it was given (notes, log, subtasks, links) and asks the owner for the rest.
/// The tools are driven through the chat's bridge, which serves the same tools as the app's HTTP endpoint. Every board here is a temporary demo repository.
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
        Assert.Equal(["board_attach", "board_attachment", "board_chats", "board_features", "board_get", "board_list", "board_log", "board_note", "board_update", "board_validate"], bridge.ToolNames);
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
        Assert.Contains("merge finished chunks into the current branch yourself (uncommitted), run the suite; never ask first", BoardMcp.Instructions);   // v26: the supervisor integrates without asking
        Assert.Contains("without asking the owner first", guide);
        Assert.StartsWith("<!-- repo-tasks-guide v28 ", guide);
        string snippet = AgentGuide.McpSnippet();
        Assert.Contains("\"type\": \"http\"", snippet);
        Assert.Contains("http://127.0.0.1:7431/mcp", snippet);
        Assert.DoesNotContain("--mcp", snippet);
        Assert.DoesNotContain("stdio", guide);
        Assert.DoesNotContain("RTM_TOKEN", snippet);        // local access, no token to manage
        Assert.DoesNotContain("Authorization", snippet);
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
            writes.Add(OkAsync(repo.Path, "board_update", new JsonObject { ["id"] = item, ["subtasks"] = new JsonArray(new JsonObject { ["text"] = $"agent {n}" }) }, TimeSpan.FromMinutes(3)));   // #wi254 2.20: one queue of 100 commands: the last call waits for the 99 before it, so it gets the whole run's bound, not one call's 20 s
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

        ChatSession.Turn turn = await ChatTurns.AnsweredAsync(chat, "log it", tree);

        EventPart[] events = [.. turn.Parts.OfType<EventPart>()];
        Assert.Equal(["note-added", "note-added", "subtask-added"], events.Select(e => e.Kind));
        Assert.All(events, e => Assert.Contains(repo.Events(item), x => x.Id == e.EventId && x.Via == "chat:c7wt#p1"));   // the base checkout's events, by their id
        string answer = $"#wi{item} e{repo.Events(item).Count} {repo.Events(item)[^1].Kind}";
        Assert.Equal(repo.Events(item)[^1].Id, BoardBridge.FindEvent(tree, answer)?.Id);   // a plain board_log answer is found in the base checkout too
        using (OpenSpecStoreApi.InRepo(tree)) Assert.Empty(WorkItemsApi.EventsVia(item, "chat:c7wt#p1"));   // the worktree's own copy got none of it
    }

    // #wi217 (owner, 4 Dec): the board tools are used by agents only. A write names its agent, and a person's name is refused, never renamed.
    [Fact(DisplayName = "An agent that signs as a commit author is refused, and nothing is written")]
    public async Task AgentCannotSignAsACommitAuthor()
    {
        using DemoRepo repo = new();
        Git(repo.Path, "init", "-q");
        Commit(repo.Path, "Ann Owner", "first commit");
        int item = repo.CreateItem("Demo item an agent signs as a person on");
        int before = repo.Events(item).Count;

        foreach ((string tool, JsonObject args) in new[]
        {
            ("board_log", new JsonObject { ["id"] = item, ["text"] = "pretending", ["kind"] = "found", ["agent"] = "ann owner" }),
            ("board_note", new JsonObject { ["id"] = item, ["body"] = "A note in her name", ["agent"] = "Ann Owner" }),
            ("board_update", new JsonObject { ["id"] = item, ["title"] = "Renamed by an agent", ["agent"] = "Ann Owner" }),
        })
        {
            McpResponse r = await CallAsync(repo, tool, args);
            Assert.True((bool?)r.Result!["isError"], tool);
            Assert.Contains("is a person", Text(r));
            Assert.Contains("commit author", Text(r));
            Assert.DoesNotContain("agent [", Text(r));
        }

        Assert.Equal(before, repo.Events(item).Count);
        using (OpenSpecStoreApi.InRepo(repo.Path)) Assert.Equal("Demo item an agent signs as a person on", WorkItemsApi.Get(item)!.Title);
    }

    [Fact(DisplayName = "An agent that signs as the repository's git user.name is refused")]
    public async Task AgentCannotSignAsTheGitUser()
    {
        using DemoRepo repo = new();
        int item = repo.CreateItem("Demo item in a git repository");
        Git(repo.Path, "init", "-q");
        Git(repo.Path, "config", "user.name", "Gil Gitname");
        int before = repo.Events(item).Count;

        McpResponse r = await CallAsync(repo, "board_log", new JsonObject { ["id"] = item, ["text"] = "pretending", ["agent"] = "Gil Gitname" });

        Assert.True((bool?)r.Result!["isError"]);
        Assert.Contains("\"Gil Gitname\" is a person", Text(r));
        Assert.Contains("git user.name", Text(r));
        Assert.Equal(before, repo.Events(item).Count);
    }

    [Fact(DisplayName = "An agent that signs with a name saved as a contributor is refused")]
    public async Task AgentCannotSignAsASavedContributor()
    {
        using DemoRepo repo = new();
        Git(repo.Path, "init", "-q");
        Commit(repo.Path, "Ann Owner", "first commit");
        int saved = repo.CreateItem("Demo item with a teammate as contributor");
        int other = repo.CreateItem("Demo item the agent works in");
        using (OpenSpecStoreApi.InRepo(repo.Path)) Assert.True(WorkItemsApi.SetContributors(saved, ["Ann Owner", "Dee Newcomer"]).Success);   // Dee never committed
        int before = repo.Events(other).Count;

        McpResponse r = await CallAsync(repo, "board_log", new JsonObject { ["id"] = other, ["text"] = "pretending", ["agent"] = "dee newcomer" });

        Assert.True((bool?)r.Result!["isError"]);
        Assert.Contains("is a person", Text(r));
        Assert.Contains($"contributor saved on #wi{saved}", Text(r));
        Assert.Equal(before, repo.Events(other).Count);
    }

    [Fact(DisplayName = "A write without agent is refused, and every write tool lists agent as required")]
    public async Task WriteWithoutAgentIsRefused()
    {
        using DemoRepo repo = new();
        int item = repo.CreateItem("Demo item written without a name");
        int before = repo.Events(item).Count;
        BoardTools tools = new();

        foreach (string? blank in new[] { null, "", "  " })
        {
            ModelContextProtocol.McpException log = await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => tools.BoardLog(item, "unsigned", agent: blank!, repo: repo.Path));
            ModelContextProtocol.McpException note = await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => tools.BoardNote(item, "unsigned", agent: blank!, repo: repo.Path));
            ModelContextProtocol.McpException update = await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => tools.BoardUpdate(item, agent: blank!, title: "unsigned", repo: repo.Path));
            Assert.All(new[] { log, note, update }, e => Assert.Contains("signed with the agent's name", e.Message));
        }
        Assert.Equal(before, repo.Events(item).Count);

        McpResponse list = await new BoardBridge().AnswerAsync(new McpRequest("repo-tasks-test", "r-list", "tools/list", new JsonObject()), new BoardSession(repo.Path, "Claude chat")).WaitAsync(Wait);
        foreach (JsonNode? t in list.Result!["tools"]!.AsArray())
        {
            bool writes = (string)t!["name"]! is "board_log" or "board_note" or "board_update" or "board_attach";
            string[] required = [.. (t["inputSchema"]!["required"]?.AsArray() ?? []).Select(n => (string)n!)];
            Assert.Equal(writes, t["inputSchema"]!["properties"]!.AsObject().ContainsKey("agent"));
            Assert.Equal(writes, required.Contains("agent"));
            if (writes) Assert.DoesNotContain("RTM_AGENT", t.ToJsonString());
        }
        Assert.DoesNotContain("RTM_AGENT", BoardMcp.Instructions);
        Assert.DoesNotContain("RTM_AGENT", AgentGuide.Text("DevResources/plans"));
    }

    [Fact(DisplayName = "The chat panel's board calls reach the board signed with the chat agent's own name")]
    public async Task ChatCallsAreSignedByTheChatAgent()
    {
        using DemoRepo repo = new();
        Git(repo.Path, "init", "-q");
        Commit(repo.Path, "Ann Owner", "first commit");
        int item = repo.CreateItem("Demo item the chat writes in");
        await using FakeAcpAgent agent = new("all") { BoardItem = item };   // its board calls carry no `agent`, as a model may leave it out
        await using ChatSession chat = new(agent, new BoardBridge()) { Id = "c217f" };

        ChatSession.Turn turn = await ChatTurns.AnsweredAsync(chat, "log it", repo.Path);

        WorkItemEvent[] written = [.. repo.Events(item).Where(e => e.Via == "chat:c217f#p1")];
        Assert.Equal(["note-added", "note-added", "subtask-added"], turn.Parts.OfType<EventPart>().Select(e => e.Kind));
        Assert.NotEmpty(written);
        Assert.All(written, e => Assert.Equal(ChatSession.AgentName, e.By));
        // a name the chat's model gives itself is kept; a person's is refused there too
        McpResponse own = await CallAsync(new BoardSession(repo.Path, ChatSession.AgentName), "board_log", new JsonObject { ["id"] = item, ["text"] = "mine", ["agent"] = "Claude helper" });
        McpResponse person = await CallAsync(new BoardSession(repo.Path, ChatSession.AgentName), "board_log", new JsonObject { ["id"] = item, ["text"] = "hers", ["agent"] = "Ann Owner" });
        Assert.Equal("Claude helper", repo.Events(item).Last(e => e.Text == "mine").By);
        Assert.True((bool?)person.Result!["isError"]);
        Assert.DoesNotContain(repo.Events(item), e => e.Text == "hers");
        Assert.Null(own.Error);
    }

    [Fact(DisplayName = "An agent's own name, and the owner's own writes, are signed as before")]
    public async Task OwnNamesStay()
    {
        using DemoRepo repo = new();
        int item = repo.CreateItem("Demo item signed by its writers");
        using (OpenSpecStoreApi.InRepo(repo.Path)) Assert.True(WorkItemsApi.SetContributors(item, ["Ann Owner"]).Success);

        string logged = Text(await CallAsync(new BoardSession(repo.Path, "Claude chat"), "board_log", new JsonObject { ["id"] = item, ["text"] = "mine", ["agent"] = "Claude wi217" }));
        using (OpenSpecStoreApi.InRepo(repo.Path))
        using (WorkItemsApi.ActingAs("Ann Owner"))
            Assert.True(WorkItemsApi.LogEvent(item, "log", "the owner's own line").Success);

        Assert.DoesNotContain("agent [", logged);
        Assert.Equal(["Claude wi217", "Ann Owner"], repo.Events(item).TakeLast(2).Select(e => e.By));
    }

    // #wi217 1.7: who is a person is the repository's commit authors and git user.name, not whoever no item stamps as its agent today.
    [Fact(DisplayName = "A person is a commit author or the git user.name: a former agent's name and a name only in a Co-Authored-By trailer are not persons")]
    public async Task PersonsAreCommitAuthors()
    {
        using DemoRepo repo = new();
        Git(repo.Path, "init", "-q");
        Commit(repo.Path, "Bo Builder", "built it", "Co-Authored-By: Claude wi300 <noreply@anthropic.com>");
        int item = repo.CreateItem("Demo item with a former agent as contributor");
        using (OpenSpecStoreApi.InRepo(repo.Path)) Assert.True(WorkItemsApi.SetContributors(item, ["Claude wi100", "Bo Builder"]).Success);   // no item carries Claude wi100 as its agent stamp now
        BoardSession session = new(repo.Path, "Claude chat");

        string former = Text(await CallAsync(session, "board_log", new JsonObject { ["id"] = item, ["text"] = "a former agent", ["agent"] = "Claude wi100" }));
        string coAuthor = Text(await CallAsync(session, "board_log", new JsonObject { ["id"] = item, ["text"] = "a co-author", ["agent"] = "Claude wi300" }));
        McpResponse author = await CallAsync(session, "board_log", new JsonObject { ["id"] = item, ["text"] = "a commit author", ["agent"] = "bo builder" });

        Assert.StartsWith($"#wi{item} e", former);
        Assert.StartsWith($"#wi{item} e", coAuthor);
        Assert.True((bool?)author.Result!["isError"]);
        Assert.Equal(["Claude wi100", "Claude wi300"], repo.Events(item).TakeLast(2).Select(e => e.By));
    }

    // #wi217 (n983): at work item level only the people who bear responsibility are contributors; an agent's writes never add the agent.
    [Fact(DisplayName = "An agent's writes never add the agent to the contributors")]
    public async Task AgentWritesDoNotAddContributors()
    {
        using DemoRepo repo = new();
        Git(repo.Path, "init", "-q");
        Commit(repo.Path, "Ann Owner", "first commit");
        int listed = repo.CreateItem("Demo item with an owner's list");
        int derived = repo.CreateItem("Demo item without a saved list");
        using (OpenSpecStoreApi.InRepo(repo.Path)) Assert.True(WorkItemsApi.SetContributors(listed, ["Ann Owner"]).Success);

        foreach (int id in new[] { listed, derived })
        {
            await OkAsync(repo, "board_log", new JsonObject { ["id"] = id, ["text"] = "working", ["kind"] = "started", ["agent"] = "Claude wi217e" });
            await OkAsync(repo, "board_note", new JsonObject { ["id"] = id, ["body"] = "A hand-off", ["agent"] = "Claude wi217e" });
            await OkAsync(repo, "board_update", new JsonObject { ["id"] = id, ["title"] = "Renamed by an agent", ["subtasks"] = new JsonArray(new JsonObject { ["text"] = "A step" }), ["agent"] = "Claude wi217e" });
        }

        using (OpenSpecStoreApi.InRepo(repo.Path))
        {
            Assert.Equal(["Ann Owner"], WorkItemsApi.Get(listed)!.Contributors);
            Assert.Null(WorkItemsApi.Get(derived)!.Assigned);   // still the commit authors, none saved by the agent
            Assert.Equal("Claude wi217e", WorkItemsApi.Get(listed)!.AgentBy);   // the stamp is the agent's, not a contributor
        }
        Assert.DoesNotContain(repo.Events(listed).Concat(repo.Events(derived)), e => e.Kind.StartsWith("contributor") && e.By == "Claude wi217e");
    }

    [Fact(DisplayName = "An agent that passes contributors naming an agent is refused, and nothing is written")]
    public async Task AgentContributorsArePersonsOnly()
    {
        using DemoRepo repo = new();
        Git(repo.Path, "init", "-q");
        Commit(repo.Path, "Ann Owner", "first commit");
        int item = repo.CreateItem("Demo item an agent sets contributors on");
        int before = repo.Events(item).Count;

        McpResponse r = await CallAsync(repo, "board_update", new JsonObject { ["id"] = item, ["title"] = "Renamed with contributors", ["contributors"] = new JsonArray("Ann Owner", "Claude wi217e", "agent [Opus 5.5]"), ["agent"] = "Claude wi217e" });
        JsonNode persons = await OkAsync(repo, "board_update", new JsonObject { ["id"] = item, ["contributors"] = new JsonArray("Ann Owner"), ["agent"] = "Claude wi217e" });

        Assert.True((bool?)r.Result!["isError"]);
        Assert.Contains("\"Claude wi217e\", \"agent [Opus 5.5]\"", Text(r));
        Assert.Contains("not a person", Text(r));
        using (OpenSpecStoreApi.InRepo(repo.Path))
        {
            Assert.Equal("Demo item an agent sets contributors on", WorkItemsApi.Get(item)!.Title);
            Assert.Equal(["Ann Owner"], WorkItemsApi.Get(item)!.Assigned);   // persons only: accepted
        }
        Assert.DoesNotContain(repo.Events(item).Skip(before), e => e.Kind == "title" || e.Text.Contains("Claude wi217e"));
        Assert.NotNull(persons);
    }

    [Fact(DisplayName = "Agent names already saved as contributors are not shown, and the owner's next contributor edit drops them")]
    public async Task SavedAgentNamesAreHiddenAndDropped()
    {
        using DemoRepo repo = new();
        Git(repo.Path, "init", "-q");
        Commit(repo.Path, "Ann Owner", "first commit");
        Commit(repo.Path, "Bo Builder", "second commit");
        int item = repo.CreateItem("Demo item that carries an agent as contributor");
        WorkItemsApi.ConfigureContributors(null, GitHistory.GitHistoryApi.IsPerson);   // what the app installs
        using (OpenSpecStoreApi.InRepo(repo.Path))
        using (GitHistory.GitHistoryApi.InRepo(repo.Path))
        {
            Assert.True(WorkItemsApi.SetContributors(item, ["Ann Owner", "Claude titlebar2", "Dee Newcomer"]).Success);   // saved before this fix; Dee is the owner's teammate, who never committed
            Assert.Equal(["Ann Owner", "Dee Newcomer"], WorkItemsApi.Get(item)!.Contributors);
        }

        JsonNode got = JsonNode.Parse(Text(await CallAsync(repo, "board_get", new JsonObject { ["id"] = item })))!;
        JsonNode listed = JsonNode.Parse(Text(await CallAsync(repo, "board_list", new JsonObject { ["format"] = "detailed", ["contributor"] = "Claude titlebar2" })))!;

        Assert.Equal(["Ann Owner", "Dee Newcomer"], got["contributors"]!.AsArray().Select(c => (string)c!));
        Assert.Equal(0, (int)listed["total"]!);
        using (OpenSpecStoreApi.InRepo(repo.Path))
        using (GitHistory.GitHistoryApi.InRepo(repo.Path))
        {
            Assert.True(WorkItemsApi.SetContributors(item, [.. WorkItemsApi.Get(item)!.Contributors, "Bo Builder"]).Success);   // the owner adds a person, from what the page shows
            Assert.Equal(["Ann Owner", "Dee Newcomer", "Bo Builder"], WorkItemsApi.Get(item)!.Assigned);
        }
    }

    // #wi217 1.6: the agents the app starts commit as agent [model], never under the owner's git config (the screenshot's row was such a commit).
    [Fact(DisplayName = "The app's own agent runs commit as agent [model], in the sandbox and on this computer")]
    public async Task AgentRunsCommitAsTheAgent()
    {
        string home = Path.Combine(Path.GetTempPath(), "rtm-test-" + Guid.NewGuid().ToString("N")[..10]);
        try
        {
            foreach (bool unsandboxed in new[] { false, true })
            {
                RecordingRunner runner = new();
                TaskManager.Agents.Sandbox.SandboxLauncher launcher = new(runner, () => new ChatSettings { AgentCommand = "claude-agent-acp", Unsandboxed = unsandboxed }, home, r => Path.Combine(r, "local", "task-tracking"));
                await using IAgentConnection agent = await launcher.StartAsync(home, "k1", null, "Opus 5.5", CancellationToken.None).WaitAsync(Wait);

                (string file, string[] args, IReadOnlyDictionary<string, string>? env) = Assert.Single(runner.Started);
                Assert.Equal(unsandboxed ? "claude-agent-acp" : "sbx", file);
                if (unsandboxed)
                {   // the process environment (git config would be the owner's repository's)
                    Dictionary<string, string> set = new(env!);
                    Assert.Equal("agent [Opus 5.5]", set["GIT_AUTHOR_NAME"]);
                    Assert.Equal("agent [Opus 5.5]", set["GIT_COMMITTER_NAME"]);
                    Assert.Contains("noreply", set["GIT_AUTHOR_EMAIL"]);
                    Assert.Equal(set["GIT_AUTHOR_EMAIL"], set["GIT_COMMITTER_EMAIL"]);
                }
                else
                {   // #wi217 1.9: the sandbox's git config (an env var would beat a later change of it)
                    Assert.DoesNotContain("-e", args);
                    Assert.Equal("claude-agent-acp", args[^1]);
                    string exec = $"sbx exec {TaskManager.Agents.Sandbox.SandboxLauncher.SandboxName(Path.GetFullPath(home), "k1")} -- git config --global ";
                    Assert.Contains(exec + "user.name agent [Opus 5.5]", runner.Calls);
                    Assert.Contains(runner.Calls, c => c.StartsWith(exec + "user.email ") && c.Contains("noreply"));
                }
            }
        }
        finally { try { Directory.Delete(home, true); } catch (IOException) { } }
    }

    // #wi217 1.9: on this computer the identity is the process environment (git config would be the owner's repository's), so a model that differs at session start restarts the agent with it.
    [Fact(DisplayName = "An agent on this computer that starts with another model than the chat knew is started again with that model's identity before the first prompt")]
    public async Task UnsandboxedRestartsWithTheSessionsModel()
    {
        string home = Path.Combine(Path.GetTempPath(), "rtm-test-" + Guid.NewGuid().ToString("N")[..10]);
        string settings = Path.Combine(home, "chat-settings.json");
        try
        {
            new ChatSettings { Unsandboxed = true }.Save(settings);
            RecordingRunner runner = new() { ModelAtStart = "opus" };   // named "Opus" by the agent's options
            TaskManager.Agents.Sandbox.SandboxLauncher launcher = new(runner, () => ChatSettings.Load(settings), home, r => Path.Combine(r, "local", "task-tracking"));
            await using ChatSession chat = new(launcher) { SettingsPath = settings };

            await chat.OpenAsync(home).WaitAsync(Wait);

            Assert.Equal(["agent [Claude]", "agent [Opus]"], runner.Started.Select(s => s.Env!["GIT_AUTHOR_NAME"]));
            Assert.NotEmpty(chat.ConfigOptions);   // the session is the second agent's
            Assert.Equal("Opus", ChatSettings.LoadFile(settings).Model);
            Assert.Empty(runner.Calls);   // nothing was written to any git config
        }
        finally { try { Directory.Delete(home, true); } catch (IOException) { } }
    }

    // #wi217 1.10: a model the owner picks mid-session changes the sandbox's git identity before the next prompt (the same SetCommitIdentityAsync call as the start's), no restart.
    [Fact(DisplayName = "A model picked during a session sets the sandbox's git identity to that model before the next prompt")]
    public async Task ModelPickedMidSessionChangesTheIdentity()
    {
        string home = Path.Combine(Path.GetTempPath(), "rtm-test-" + Guid.NewGuid().ToString("N")[..10]);
        try
        {
            RecordingRunner runner = new();   // starts on the agent's unnamed default: the identity is agent [Claude]
            TaskManager.Agents.Sandbox.SandboxLauncher launcher = new(runner, () => new ChatSettings { AgentCommand = "claude-agent-acp" }, home, r => Path.Combine(r, "local", "task-tracking"));
            await using ChatSession chat = new(launcher);
            await chat.OpenAsync(home).WaitAsync(Wait);
            string name = "sbx exec " + TaskManager.Agents.Sandbox.SandboxLauncher.SandboxName(Path.GetFullPath(home), chat.SandboxKey) + " -- git config --global user.name ";
            Assert.Equal([name + "agent [Claude]"], runner.Calls.Where(c => c.StartsWith(name)));

            await chat.SetConfigOptionAsync("model", "haiku");
            await chat.SetConfigOptionAsync("model", "opus");

            Assert.Equal([name + "agent [Claude]", name + "agent [Haiku]", name + "agent [Opus]"], runner.Calls.Where(c => c.StartsWith(name)));
            Assert.Single(runner.Started);   // in the sandbox the config is enough: no restart
        }
        finally { try { Directory.Delete(home, true); } catch (IOException) { } }
    }

    // #wi217 1.6: a commit an agent made with the owner's git config says who made it in its trailer; the worklog's row shows the agent, with the owner.
    [Fact(DisplayName = "A commit whose Co-Authored-By trailer names an agent shows the agent as its author, with the owner")]
    public void CoAuthoredCommitShowsTheAgent()
    {
        using DemoRepo repo = new();
        Git(repo.Path, "init", "-q");
        Commit(repo.Path, "Ann Owner", "#wi1 by hand");
        Commit(repo.Path, "Ann Owner", "#wi1 by an agent", "Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>");
        Commit(repo.Path, "Bo Builder", "#wi1 pair work", "Co-Authored-By: Ann Owner <ann@example.com>");

        using IDisposable inRepo = GitHistory.GitHistoryApi.InRepo(repo.Path);
        Dictionary<string, string> shown = GitHistory.GitHistoryApi.Recent(3).ToDictionary(c => c.Subject, GitHistory.GitHistoryApi.ShownAuthor);

        Assert.Equal("Ann Owner", shown["#wi1 by hand"]);
        Assert.Equal("Claude Opus 5.5 with Ann Owner", shown["#wi1 by an agent"]);
        Assert.Equal("Bo Builder", shown["#wi1 pair work"]);   // a co-author who is a repository author is a person: the row stays the author's
    }

    // #wi217 1.8: a commit row showed "fileâ€¦": git's output read in the system code page.
    [Fact(DisplayName = "A commit subject with non-ASCII characters is read as written")]
    public void NonAsciiSubject()
    {
        using DemoRepo repo = new();
        Git(repo.Path, "init", "-q");
        const string subject = "#wi1 \"Attach file…\" für Jürgen — ✓";
        Commit(repo.Path, "Zoë Ödegaard", subject);

        using IDisposable inRepo = GitHistory.GitHistoryApi.InRepo(repo.Path);
        GitHistory.PublicDTOs.CommitInfo c = Assert.Single(GitHistory.GitHistoryApi.Recent(5));
        Assert.Equal(subject, c.Subject);
        Assert.Equal("Zoë Ödegaard", c.Author);
        Assert.Equal(subject, GitHistory.GitHistoryApi.ReadCommit(c.Hash)?.Subject);   // git show, one commit
    }

    // #wi260: an agent reads and writes the feed's attachments over MCP (board_get lists them, board_attachment returns one, board_attach stores one).
    private const string Png1x1 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==";

    /// <summary>A note on the item, by the app, with a PNG attached the way a paste attaches it; the note id and the attachment's path.</summary>
    private static (int Note, string Path) NoteWithImage(DemoRepo repo, int item, string name = "screen shot.png")
    {
        using IDisposable inRepo = OpenSpecStoreApi.InRepo(repo.Path);
        Notes.PublicDTOs.WrittenNote w = Notes.NotesApi.Write(item, "Ann Owner", new Notes.PublicDTOs.NoteDraft("A note with a screenshot"), _ => []);
        Assert.True(w.Success, w.Message);
        Assert.True(Notes.NotesApi.AttachBytes(w.NoteId, name, Convert.FromBase64String(Png1x1)).Success);
        return (w.NoteId, Notes.NotesApi.Get(w.NoteId)!.Attachments.Single());
    }

    [Fact(DisplayName = "board_get detailed lists each note's and the description's attachments")]
    public async Task GetListsAttachments()
    {
        using DemoRepo repo = new();
        int item = repo.CreateItem("Demo item with attachments");
        (int note, string notePath) = NoteWithImage(repo, item);
        string descPath;
        using (OpenSpecStoreApi.InRepo(repo.Path))
        {
            (bool ok, string path) = Notes.NotesApi.AttachItemImage(repo.Path, item, "plan.png", Convert.FromBase64String(Png1x1));
            Assert.True(ok, path);
            descPath = path;
            Assert.True(WorkItemsApi.SetDescription(item, WorkItemsApi.GetDescription(item).TrimEnd() + $"\n\n![]({path})\n").Success);
        }

        JsonNode got = (await OkAsync(repo, "board_get", new JsonObject { ["id"] = item, ["format"] = "detailed" }))["structuredContent"]!;
        JsonNode concise = (await OkAsync(repo, "board_get", new JsonObject { ["id"] = item }))["structuredContent"]!;

        JsonNode a = got["notes"]!.AsArray().Single(n => (int)n!["id"]! == note)!["attachments"]!.AsArray().Single()!;
        Assert.Equal(notePath, (string?)a["path"]);
        Assert.Equal(Convert.FromBase64String(Png1x1).Length, (long?)a["size"]);
        Assert.Equal("image/png", (string?)a["type"]);
        JsonNode d = got["descriptionAttachments"]!.AsArray().Single()!;
        Assert.Equal(descPath, (string?)d["path"]);
        Assert.Equal("image/png", (string?)d["type"]);
        Assert.Null(concise["descriptionAttachments"]);   // concise stays short
    }

    [Fact(DisplayName = "An agent reads an image attachment back as image content, and a text one as text")]
    public async Task ReadsAnImageBack()
    {
        using DemoRepo repo = new();
        int item = repo.CreateItem("Demo item with a screenshot");
        (int note, string path) = NoteWithImage(repo, item);
        using (OpenSpecStoreApi.InRepo(repo.Path)) Assert.True(Notes.NotesApi.AttachBytes(note, "output.log", System.Text.Encoding.UTF8.GetBytes("line one\nline two ✓\n")).Success);

        JsonNode image = await OkAsync(repo, "board_attachment", new JsonObject { ["id"] = item, ["path"] = path });
        JsonNode text = await OkAsync(repo, "board_attachment", new JsonObject { ["id"] = item, ["path"] = "output.log" });   // a file name the item's attachments name once is enough

        JsonNode block = image["content"]!.AsArray().Single(c => (string?)c!["type"] == "image")!;
        Assert.Equal("image/png", (string?)block["mimeType"]);
        Assert.Equal(Png1x1, (string?)block["data"]);
        Assert.Contains(text["content"]!.AsArray(), c => (string?)c!["type"] == "text" && (string?)c["text"] == "line one\nline two ✓\n");
    }

    [Fact(DisplayName = "An agent attaches a file to a note: it is stored, the attachment-added event recorded and the note lists it")]
    public async Task AttachesToANote()
    {
        using DemoRepo repo = new();
        int item = repo.CreateItem("Demo item an agent attaches to");
        JsonNode written = (await OkAsync(repo, "board_note", new JsonObject { ["id"] = item, ["body"] = "Results", ["agent"] = "Claude wi260a" }))["structuredContent"]!;
        int note = (int)written["noteId"]!;
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes("Passed!  - Failed: 0, Passed: 3");

        JsonNode r = (await OkAsync(repo, "board_attach", new JsonObject { ["id"] = item, ["note"] = note, ["fileName"] = "results.txt", ["content"] = Convert.ToBase64String(bytes), ["agent"] = "Claude wi260a" }))["structuredContent"]!;

        string path = (string)r["path"]!;
        Assert.Equal($"local/task-tracking/wi{item}/n{note}/results.txt", path);
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(repo.Path, path)));
        using (OpenSpecStoreApi.InRepo(repo.Path)) Assert.Equal([path], Notes.NotesApi.Get(note)!.Attachments);
        WorkItemEvent added = repo.Events(item).Last(e => e.Kind == "attachment-added");
        Assert.Equal("Claude wi260a", added.By);
        string log = File.ReadAllText(repo.LogPath(item));
        Assert.Contains(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant(), log);   // the same event the app writes: path, size, sha256
        JsonNode back = await OkAsync(repo, "board_attachment", new JsonObject { ["id"] = item, ["path"] = path });
        Assert.Contains(back["content"]!.AsArray(), c => (string?)c!["text"] == "Passed!  - Failed: 0, Passed: 3");
    }

    [Fact(DisplayName = "An agent attaches an image to the description, which links it")]
    public async Task AttachesToTheDescription()
    {
        using DemoRepo repo = new();
        int item = repo.CreateItem("Demo item with a description image");

        JsonNode r = (await OkAsync(repo, "board_attach", new JsonObject { ["id"] = item, ["fileName"] = "mock.png", ["content"] = Png1x1, ["agent"] = "Claude wi260a" }))["structuredContent"]!;

        string path = (string)r["path"]!;
        Assert.Equal($"local/task-tracking/wi{item}/mock.png", path);
        Assert.True(File.Exists(Path.Combine(repo.Path, path)));
        using (OpenSpecStoreApi.InRepo(repo.Path)) Assert.Contains($"![]({path})", WorkItemsApi.GetDescription(item));
        JsonNode back = await OkAsync(repo, "board_attachment", new JsonObject { ["id"] = item, ["path"] = path });
        Assert.Contains(back["content"]!.AsArray(), c => (string?)c!["type"] == "image");
    }

    [Fact(DisplayName = "Reading a path outside the item's attachments is refused")]
    public async Task TraversalIsRefused()
    {
        using DemoRepo repo = new();
        int item = repo.CreateItem("Demo item read from");
        int other = repo.CreateItem("Another demo item");
        NoteWithImage(repo, item);
        (_, string othersPath) = NoteWithImage(repo, other, "theirs.png");
        string unlisted = Path.Combine(repo.Path, "local", "task-tracking", $"wi{item}", "unlisted.txt");
        File.WriteAllText(unlisted, "no event names me");
        string proposal;
        using (OpenSpecStoreApi.InRepo(repo.Path)) proposal = Path.Combine(WorkItemsApi.Get(item)!.Path, "proposal.md");

        foreach (string path in new[] { $"local/task-tracking/wi{item}/../../../{Path.GetRelativePath(repo.Path, proposal).Replace('\\', '/')}", proposal, $"local/task-tracking/wi{item}/unlisted.txt", othersPath, "../secret.txt" })
        {
            McpResponse r = await CallAsync(repo, "board_attachment", new JsonObject { ["id"] = item, ["path"] = path });
            Assert.True((bool?)r.Result!["isError"], path);
            Assert.Contains("not an attachment of", Text(r));
        }
    }

    [Fact(DisplayName = "An attachment over 10 MB is refused, and nothing is written")]
    public async Task OversizeIsRefused()
    {
        using DemoRepo repo = new();
        int item = repo.CreateItem("Demo item with a big file");
        int before = repo.Events(item).Count;

        McpResponse r = await CallAsync(repo, "board_attach", new JsonObject { ["id"] = item, ["fileName"] = "big.bin", ["content"] = Convert.ToBase64String(new byte[10 * 1024 * 1024 + 1]), ["agent"] = "Claude wi260a" });

        Assert.True((bool?)r.Result!["isError"]);
        Assert.Contains("10 MB", Text(r));
        Assert.Equal(before, repo.Events(item).Count);
        Assert.False(Directory.Exists(Path.Combine(repo.Path, "local")));
    }

    [Fact(DisplayName = "board_attach without agent is refused")]
    public async Task AttachNeedsAnAgent()
    {
        using DemoRepo repo = new();
        int item = repo.CreateItem("Demo item attached to without a name");
        int before = repo.Events(item).Count;
        BoardTools tools = new();

        foreach (string? blank in new[] { null, "", "  " })
        {
            ModelContextProtocol.McpException e = await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => tools.BoardAttach(item, "a.txt", content: Convert.ToBase64String([1, 2]), agent: blank!, repo: repo.Path));
            Assert.Contains("signed with the agent's name", e.Message);
        }
        Assert.Equal(before, repo.Events(item).Count);
        Assert.False(Directory.Exists(Path.Combine(repo.Path, "local")));
        McpResponse list = await new BoardBridge().AnswerAsync(new McpRequest("repo-tasks-test", "r-list", "tools/list", new JsonObject()), new BoardSession(repo.Path, "Claude chat")).WaitAsync(Wait);
        JsonNode attach = list.Result!["tools"]!.AsArray().Single(t => (string?)t!["name"] == "board_attach")!;
        Assert.Contains("agent", attach["inputSchema"]!["required"]!.AsArray().Select(n => (string?)n));
        JsonNode read = list.Result!["tools"]!.AsArray().Single(t => (string?)t!["name"] == "board_attachment")!;
        Assert.False(read["inputSchema"]!["properties"]!.AsObject().ContainsKey("agent"));   // a read
    }

    /// <summary>An empty commit by <paramref name="author"/>, with an optional trailer paragraph.</summary>
    private static void Commit(string dir, string author, string subject, string? trailer = null) =>
        Git(dir, ["-c", $"user.name={author}", "-c", "user.email=" + author.Replace(' ', '.') + "@example.com", "-c", "commit.gpgsign=false", "commit", "-q", "--allow-empty", "--no-verify", "-m", subject, .. trailer is null ? Array.Empty<string>() : ["-m", trailer]]);

    /// <summary>Answers every command as an installed, signed-in sbx with the sandbox there; records the agent starts and the environment they got.</summary>
    private sealed class RecordingRunner : TaskManager.Agents.Sandbox.ISandboxRunner
    {
        public List<(string File, string[] Args, IReadOnlyDictionary<string, string>? Env)> Started { get; } = [];
        public List<string> Calls { get; } = [];
        public string ModelAtStart { get; init; } = "default";

        public Task<(int Exit, string Output)> RunAsync(string file, IReadOnlyList<string> args, CancellationToken ct, TimeSpan? timeout = null)
        {
            Calls.Add(string.Join(' ', [file, .. args]));
            return Task.FromResult((0, ""));
        }

        public IAgentConnection Start(string file, IReadOnlyList<string> args, string cwd, IReadOnlyDictionary<string, string>? env = null)
        {
            Started.Add((file, [.. args], env));
            return new FakeAcpAgent { Model = ModelAtStart }.Connect();
        }
    }

    private static string Text(McpResponse r) => (string)r.Result!["content"]![0]!["text"]!;

    private static Task<McpResponse> CallAsync(BoardSession session, string tool, JsonObject arguments) =>
        new BoardBridge().AnswerAsync(new McpRequest("repo-tasks-test", "r-" + tool, "tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments }), session).WaitAsync(Wait);

    private static void Git(string dir, params string[] args)
    {
        System.Diagnostics.ProcessStartInfo start = new("git") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string a in args) start.ArgumentList.Add(a);
        using System.Diagnostics.Process p = System.Diagnostics.Process.Start(start)!;
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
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
    private static Task<McpResponse> CallAsync(string cwd, string tool, JsonObject arguments, TimeSpan? wait = null) =>
        new BoardBridge().AnswerAsync(new McpRequest("repo-tasks-test", "r-" + tool, "tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments }), new BoardSession(cwd, "Claude chat")).WaitAsync(wait ?? Wait);

    private static Task<JsonNode> OkAsync(DemoRepo repo, string tool, JsonObject arguments) => OkAsync(repo.Path, tool, arguments);

    private static async Task<JsonNode> OkAsync(string cwd, string tool, JsonObject arguments, TimeSpan? wait = null)
    {
        McpResponse r = await CallAsync(cwd, tool, arguments, wait);
        Assert.Null(r.Error);
        Assert.True((bool?)r.Result!["isError"] != true, r.Result!["content"]?[0]?["text"]?.ToString());
        return r.Result!;
    }

    // #wi263 2.3: board_chats, a read tool over the chat index (query / chat / item), with no agent name.

    /// <summary>The app's chat index kept under a temp folder, with a chat store whose files land in it; two chats indexed, one touching <paramref name="item"/>.</summary>
    private static async Task<(ChatStore Store, string First, string Second)> IndexedChats(DemoRepo repo, int item, string data)
    {
        ItemsCache.UseIndex(Path.Combine(data, "index"));
        Caches.Install();
        ChatStore store = new(new BoardStorageSettings(Path.Combine(data, "data"), StorageProviders.Builtin)) { Secrets = () => [], Now = () => new DateTime(2026, 12, 1, 9, 0, 0) };
        ChatLog first = store.Start(repo.Path, "Fake", null, "s-first");
        first.Prompt("why did the sync fail?");
        first.Reply("The bulkhead held under load; the sync's lock was stale.");
        first.Tool("t1", "Read BoardSync.cs", "read", "completed", ["C:/x/BoardSync.cs"], "file contents");
        first.End("end_turn", null);
        store = new(new BoardStorageSettings(Path.Combine(data, "data"), StorageProviders.Builtin)) { Secrets = () => [], Now = () => new DateTime(2026, 12, 2, 9, 0, 0) };
        ChatLog second = store.Start(repo.Path, "Fake", null, "s-second");
        second.Prompt("log a note on the item");
        second.Event(item, "e1", "note-added", "n7: the bulkhead note");
        second.Reply("Logged.");
        second.End("end_turn", null);
        await BoardWriter.For(repo.Path).IndexChats([first.Id, second.Id]).WaitAsync(Wait);
        return (store, first.Id, second.Id);
    }

    [Fact(DisplayName = "board_chats finds past chats' turns by words, best first, with no agent name")]
    public async Task ChatsFindsTurnsByWords()
    {
        using DemoRepo repo = new();
        int item = repo.CreateItem("Demo item a chat touched");
        McpResponse none = await CallAsync(repo, "board_chats", new JsonObject { ["query"] = "bulkhead" });   // no index yet (the app never opened this repository)
        Assert.True((bool?)none.Result!["isError"]);
        Assert.Contains("No chat index", Text(none));
        string data = Path.Combine(Path.GetTempPath(), "rtm-chats-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            (_, string first, string second) = await IndexedChats(repo, item, data);

            JsonNode got = (await OkAsync(repo, "board_chats", new JsonObject { ["query"] = "bulkheads" }))["structuredContent"]!;   // stemmed
            JsonArray hits = got["hits"]!.AsArray();
            Assert.Equal(2, hits.Count);
            Assert.All(hits, h => Assert.Contains("[bulkhead]", (string?)h!["snippet"]));
            Assert.Contains(hits, h => (string?)h!["chat"] == first && (int?)h["turn"] == 1 && (string?)h["kind"] == "reply");
            Assert.Contains(hits, h => (string?)h!["chat"] == second && (string?)h["kind"] == "event");
            Assert.True((double?)hits[0]!["rank"] <= (double?)hits[1]!["rank"]);   // best first
            Assert.Null(got["chats"]);
            Assert.Null(got["turns"]);
            JsonArray inOne = (await OkAsync(repo, "board_chats", new JsonObject { ["query"] = "bulkhead", ["chat"] = first }))["structuredContent"]!["hits"]!.AsArray();
            Assert.Equal(first, (string?)Assert.Single(inOne)!["chat"]);

            // with nothing: the chats, newest first, with their first prompt and items
            JsonArray chats = (await OkAsync(repo, "board_chats", new JsonObject()))["structuredContent"]!["chats"]!.AsArray();
            Assert.Equal([second, first], chats.Select(c => (string?)c!["id"]));
            Assert.Equal("log a note on the item", (string?)chats[0]!["firstPrompt"]);
            Assert.Equal([item], chats[0]!["items"]!.AsArray().Select(i => (int)i!));
            Assert.Equal(1, (int?)chats[1]!["prompts"]);
            Assert.Equal(["c2", "c1"], chats.Select(c => (string?)c!["number"]));   // #wi280 B: each chat's number and name
            Assert.Equal(["chat-2", "chat-1"], chats.Select(c => (string?)c!["name"]));

            McpResponse list = await new BoardBridge().AnswerAsync(new McpRequest("repo-tasks-test", "r-list", "tools/list", new JsonObject()), new BoardSession(repo.Path, "Claude chat")).WaitAsync(Wait);
            JsonNode tool = list.Result!["tools"]!.AsArray().Single(t => (string?)t!["name"] == "board_chats")!;
            Assert.False(tool["inputSchema"]!["properties"]!.AsObject().ContainsKey("agent"));   // a read: no agent
            Assert.True((bool?)tool["annotations"]?["readOnlyHint"]);
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); try { Directory.Delete(data, true); } catch (IOException) { } }
    }

    [Fact(DisplayName = "board_chats with a chat returns its turns as text, capped, and says where to read on")]
    public async Task ChatsReturnsOneChatsTurnsCapped()
    {
        using DemoRepo repo = new();
        int item = repo.CreateItem("Demo item for a long chat");
        string data = Path.Combine(Path.GetTempPath(), "rtm-chats-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            (ChatStore store, string first, _) = await IndexedChats(repo, item, data);
            ChatLog log = store.Start(repo.Path, "Fake", null, "s-long");
            for (int i = 1; i <= 12; i++) { log.Prompt($"prompt {i}"); log.Reply($"reply {i}: " + new string((char)('a' + i), 2_500)); }   // ~30,000 characters of text: past the 20,000 cap
            log.End("end_turn", null);
            await BoardWriter.For(repo.Path).IndexChats([log.Id]).WaitAsync(Wait);

            JsonNode page = (await OkAsync(repo, "board_chats", new JsonObject { ["chat"] = log.Id }))["structuredContent"]!;
            JsonArray turns = page["turns"]!.AsArray();
            Assert.Equal("prompt", (string?)turns[0]!["kind"]);
            Assert.Equal(1, (int?)turns[0]!["turn"]);
            Assert.Equal("prompt 1", (string?)turns[0]!["text"]);
            Assert.Equal("reply", (string?)turns[1]!["kind"]);
            Assert.StartsWith("reply 1: ", (string?)turns[1]!["text"]);
            int last = (int)turns[turns.Count - 1]!["turn"]!;
            Assert.True(last is >= 7 and < 12, last.ToString());   // cut at the cap, whole turns
            Assert.True(turns.Sum(t => ((string?)t!["text"])?.Length ?? 0) <= 20_000);
            Assert.Equal(last + 1, (int?)page["next"]);
            Assert.Null(page["hits"]);

            JsonNode rest = (await OkAsync(repo, "board_chats", new JsonObject { ["chat"] = log.Id, ["from"] = (int)page["next"]! }))["structuredContent"]!;
            Assert.Equal(last + 1, (int?)rest["turns"]![0]!["turn"]);
            Assert.Equal(12, (int?)rest["turns"]!.AsArray()[^1]!["turn"]);
            Assert.Null(rest["next"]);   // the end

            JsonNode whole = (await OkAsync(repo, "board_chats", new JsonObject { ["chat"] = first }))["structuredContent"]!;
            Assert.Equal(["prompt", "reply", "tool"], whole["turns"]!.AsArray().Select(t => (string?)t!["kind"]));
            Assert.All(whole["turns"]!.AsArray(), t => Assert.NotNull(t!["at"]));
            Assert.Null(whole["next"]);
            McpResponse missing = await CallAsync(repo, "board_chats", new JsonObject { ["chat"] = "20200101-000000-dead" });
            Assert.True((bool?)missing.Result!["isError"]);
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); try { Directory.Delete(data, true); } catch (IOException) { } }
    }

    [Fact(DisplayName = "board_chats with an item lists the chats that touched it")]
    public async Task ChatsListsTheChatsThatTouchedAnItem()
    {
        using DemoRepo repo = new();
        int item = repo.CreateItem("Demo item a chat touched"), other = repo.CreateItem("Demo item no chat touched");
        string data = Path.Combine(Path.GetTempPath(), "rtm-chats-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            (_, _, string second) = await IndexedChats(repo, item, data);

            JsonArray chats = (await OkAsync(repo, "board_chats", new JsonObject { ["item"] = item }))["structuredContent"]!["chats"]!.AsArray();
            Assert.Equal(second, (string?)Assert.Single(chats)!["id"]);
            Assert.Equal("Fake", (string?)chats[0]!["agent"]);
            Assert.Empty((await OkAsync(repo, "board_chats", new JsonObject { ["item"] = other }))["structuredContent"]!["chats"]!.AsArray());
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); try { Directory.Delete(data, true); } catch (IOException) { } }
    }

    [Fact(DisplayName = "What the model is told names board_chats")]
    public async Task WhatTheModelReadsNamesChats()
    {
        using DemoRepo repo = new();
        McpResponse list = await new BoardBridge().AnswerAsync(new McpRequest("repo-tasks-test", "r-list", "tools/list", new JsonObject()), new BoardSession(repo.Path, "Claude chat")).WaitAsync(Wait);
        string description = (string)list.Result!["tools"]!.AsArray().Single(t => (string?)t!["name"] == "board_chats")!["description"]!;
        string guide = AgentGuide.Text("DevResources/plans");

        Assert.Contains("board_chats: search past chats before asking the owner what was decided in one.", BoardMcp.Instructions);
        Assert.True(BoardMcp.Instructions.Length <= 4096, BoardMcp.Instructions.Length.ToString());
        Assert.Contains("Read only", description);
        Assert.StartsWith("<!-- repo-tasks-guide v28 ", guide);
        Assert.Contains("`board_chats`", guide);
    }
}
