using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TaskManager.Agents;
using TaskManager.Agents.Acp;
using TaskManager.AppState;
using BoardSync;
using TaskManager.Tests.Fakes;
using WorkItems.PublicDTOs;

namespace TaskManager.Tests;

/// <summary>
/// #wi247 C3: the board served to the chat's agent over the ACP pipe (mcp/message, MCP-over-ACP as the pinned claude-agent-acp speaks it), the prompt link (<c>via</c>)
/// on the events its tools write, the session's tool allowlist, and finding an event from a tool's answer alone. Every board here is a temporary demo repository.
/// </summary>
public class LinkingBoardEventsToPromptsTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    [Fact(DisplayName = "A note the agent logs through the chat carries the chat and prompt")]
    public async Task NoteCarriesChatAndPrompt()
    {
        using DemoRepo repo = new();
        int item = repo.CreateItem("Demo item for the chat");
        await using FakeAcpAgent agent = new("board") { BoardItem = item };
        await using ChatSession chat = new(agent, new BoardBridge()) { Id = "c3test" };

        await chat.SendAsync("First note from the chat", repo.Path).WaitAsync(Wait);
        await chat.SendAsync("Second note from the chat", repo.Path).WaitAsync(Wait);

        Assert.All(chat.Turns, t => Assert.Null(t.Error));
        // the board was declared as the client's own MCP server, served over this connection
        JsonObject newSession = agent.Received.Single(m => (string?)m["method"] == "session/new");
        JsonObject server = Assert.Single(newSession["params"]!["mcpServers"]!.AsArray())!.AsObject();
        Assert.Equal("acp", (string?)server["type"]);
        Assert.Equal("repo-tasks", (string?)server["name"]);
        Assert.False(string.IsNullOrEmpty((string?)server["serverId"]));
        // discovery and the tool list answered in-process
        JsonObject discover = agent.McpAnswers.First(a => a.Method == "server/discover").Answer;
        Assert.Contains("2026-07-28", discover["result"]!["result"]!["supportedVersions"]!.AsArray().Select(v => (string?)v));
        Assert.Contains("board_note", agent.McpAnswers.First(a => a.Method == "tools/list").Answer["result"]!["result"]!["tools"]!.AsArray().Select(t => (string?)t!["name"]));
        // each note's line in events.log names the chat and its prompt
        string[] lines = [.. File.ReadAllLines(repo.LogPath(item)).Where(l => l.Contains(" | note-added | "))];
        Assert.Equal(2, lines.Length);
        Assert.Contains("\"via\":\"chat:c3test#p1\"", lines[0]);
        Assert.Contains("\"via\":\"chat:c3test#p2\"", lines[1]);
        Assert.Equal(["chat:c3test#p1", "chat:c3test#p2"], repo.Events(item).Where(e => e.Kind == "note-added").Select(e => e.Via));
        Assert.Null(repo.Events(item).First().Via);   // the item was made outside the chat
    }

    [Fact(DisplayName = "The via names the chat file and its prompt line, also after the agent restarts")]
    public async Task ViaNamesChatFileAndPromptLine()
    {
        using DemoRepo repo = new();
        int item = repo.CreateItem("Demo item for a stored chat");
        string data = Path.Combine(Path.GetTempPath(), "rtm-test-data-" + Guid.NewGuid().ToString("N")[..10]);   // the app data folder: temporary, never the real one
        try
        {
            BoardStorageSettings settings = new(data, StorageProviders.Builtin);
            ChatStore store = new(settings) { Secrets = () => [] };
            await using FakeAcpAgent first = new("board") { BoardItem = item };
            await using FakeAcpAgent second = new("board") { BoardItem = item };
            await using ChatSession chat = new(new InTurn(first, second), new BoardBridge(), store);

            await chat.SendAsync("note one", repo.Path).WaitAsync(Wait);
            await chat.SendAsync("note two", repo.Path).WaitAsync(Wait);
            first.Script = "die";
            await chat.SendAsync("the agent dies here", repo.Path).WaitAsync(Wait);
            for (int i = 0; i < 100 && !first.Closed; i++) await Task.Delay(50);   // the chat has dropped the dead connection
            Assert.True(first.Closed);
            await chat.SendAsync("note three", repo.Path).WaitAsync(Wait);   // a new agent session: a new chat file

            string folder = settings.ChatsFolder(repo.Path);
            (string Chat, int N)[] vias = [.. repo.Events(item).Where(e => e.Kind == "note-added").Select(e => Regex.Match(e.Via ?? "", @"^chat:(.+)#p(\d+)$")).Select(m => (m.Groups[1].Value, m.Success ? int.Parse(m.Groups[2].Value) : 0))];
            Assert.Equal([1, 2, 1], vias.Select(v => v.N));
            Assert.Equal(vias[0].Chat, vias[1].Chat);
            Assert.NotEqual(vias[0].Chat, vias[2].Chat);
            Assert.Equal(vias[2].Chat, chat.Id);   // the chat's id is its current file's
            string[] bodies = ["note one", "note two", "note three"];
            for (int i = 0; i < vias.Length; i++)
            {   // the file named by the via holds the prompt whose n the via names
                string file = Path.Combine(folder, vias[i].Chat + ".jsonl");
                Assert.True(File.Exists(file), $"no chat file {file}");
                JsonObject prompt = File.ReadAllLines(file).Select(l => JsonNode.Parse(l)!.AsObject()).Single(l => (string?)l["k"] == "prompt" && (int)l["n"]! == vias[i].N);
                Assert.Equal(bodies[i], (string?)prompt["text"]);
            }
        }
        finally
        {
            try { Directory.Delete(data, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Starts each given agent in turn: a chat whose agent died gets the next one.</summary>
    private sealed class InTurn(params FakeAcpAgent[] agents) : IAgentLauncher
    {
        private int next;
        public Task<IAgentConnection> StartAsync(string cwd, CancellationToken ct, Action<string>? progress = null) => agents[next++].StartAsync(cwd, ct);
    }

    [Fact(DisplayName = "A board tool call shows in the turn as the event it wrote, not also as a tool call")]
    public async Task BoardCallShowsAsItsEvent()
    {
        using DemoRepo repo = new();
        int item = repo.CreateItem("Demo item for the column");
        await using FakeAcpAgent agent = new("all") { BoardItem = item };
        await using ChatSession chat = new(agent, new BoardBridge()) { Id = "c4test" };

        ChatSession.Turn turn = await ChatTurns.AnsweredAsync(chat, "log it", repo.Path, Wait);

        Assert.Equal([FakeAcpAgent.All.EditId], turn.Parts.OfType<ToolPart>().Select(t => t.Id));   // the three board calls are not tool bubbles: one place per fact
        EventPart[] events = [.. turn.Parts.OfType<EventPart>()];
        Assert.Equal([EventPart.NoteBubble, EventPart.Decision, EventPart.Board], events.Select(e => e.Bubble));
        Assert.All(events, e => Assert.Equal(item, e.Item));   // #wi248: all inside the item it was given
        // each one is the item's own event, by its id, linked to this prompt
        Assert.All(events, e => Assert.Contains(repo.Events(e.Item), x => x.Id == e.EventId && x.Via == "chat:c4test#p1" && x.Kind == e.Kind));
        Assert.Equal(["note-added", "note-added", "subtask-added"], events.Select(e => e.Kind));
        Assert.NotNull(events[0].Note);
        Assert.NotNull(events[1].Note);
        Assert.NotEqual(events[0].Note, events[1].Note);
        Assert.Contains(FakeAcpAgent.All.Subtask, events[2].Say);
        // in the turn's order: after the first message, before the second
        int first = turn.Parts.ToList().IndexOf(events[0]), second = turn.Parts.ToList().FindIndex(p => p is ReplyPart { Text: FakeAcpAgent.All.Second });
        Assert.True(first > 0 && first < second);
    }

    [Fact(DisplayName = "A board tool that is not allowed for the session is refused")]
    public async Task NotAllowedToolRefused()
    {
        using DemoRepo repo = new();
        int item = repo.CreateItem("Demo item with a short allowlist");
        await using FakeAcpAgent agent = new("board") { BoardItem = item };
        await using ChatSession chat = new(agent, new BoardBridge()) { BoardTools = new HashSet<string> { "board_get", "board_list" } };

        await chat.SendAsync("A note the session may not write", repo.Path).WaitAsync(Wait);

        // only the allowed tools are listed
        JsonObject list = agent.McpAnswers.Single(a => a.Method == "tools/list").Answer;
        Assert.Equal(["board_get", "board_list"], list["result"]!["result"]!["tools"]!.AsArray().Select(t => (string)t!["name"]!).Order());
        // and calling another one is refused as an MCP error, with nothing written
        JsonObject call = agent.McpAnswers.Single(a => a.Method == "tools/call").Answer;
        Assert.Null(call["error"]);   // not a failure of the ACP binding
        Assert.Null(call["result"]!["result"]);
        Assert.Contains("board_note", (string?)call["result"]!["error"]!["message"]);
        Assert.DoesNotContain(repo.Events(item), e => e.Kind == "note-added");
        Assert.Contains("not allowed", Assert.Single(chat.Turns).Reply);
    }

    [Fact(DisplayName = "The board tools a project's chat settings switch off are not listed or run in its chats, and only there")]
    public async Task ProjectAllowlistFromSettings()
    {
        using DemoRepo repo = new(), other = new();
        int item = repo.CreateItem("Demo item with board_note off"), elsewhere = other.CreateItem("Demo item in another project");
        string settings = Path.Combine(Path.GetTempPath(), "rtm-c7-chat-settings-" + Guid.NewGuid().ToString("N")[..8] + ".json");
        try
        {
            new ChatSettings().With(repo.Path, new ProjectChatSettings { BoardToolsOff = ["board_note"] }).Save(settings);
            await using FakeAcpAgent agent = new("board") { BoardItem = item };
            await using ChatSession chat = new(agent, new BoardBridge()) { SettingsPath = settings };
            await using FakeAcpAgent agentElsewhere = new("board") { BoardItem = elsewhere };
            await using ChatSession chatElsewhere = new(agentElsewhere, new BoardBridge()) { SettingsPath = settings };

            await chat.SendAsync("A note this project does not allow", repo.Path).WaitAsync(Wait);
            await chatElsewhere.SendAsync("A note the other project allows", other.Path).WaitAsync(Wait);

            Assert.DoesNotContain("board_note", agent.McpAnswers.Single(a => a.Method == "tools/list").Answer["result"]!["result"]!["tools"]!.AsArray().Select(t => (string?)t!["name"]));
            Assert.Contains("not allowed", Assert.Single(chat.Turns).Reply);
            Assert.DoesNotContain(repo.Events(item), e => e.Kind == "note-added");
            Assert.Contains("board_note", agentElsewhere.McpAnswers.Single(a => a.Method == "tools/list").Answer["result"]!["result"]!["tools"]!.AsArray().Select(t => (string?)t!["name"]));
            Assert.Single(other.Events(elsewhere), e => e.Kind == "note-added");
        }
        finally { File.Delete(settings); }
    }

    [Fact(DisplayName = "Without the link, a tool's answer still finds its event")]
    public async Task AnswerFindsEvent()
    {
        using DemoRepo repo = new();
        int item = repo.CreateItem("Demo item for answers");
        BoardBridge bridge = new();
        BoardSession unlinked = new(repo.Path, "Claude chat");   // no chat and prompt: what a gateway route would see

        string logged = await CallAsync(bridge, unlinked, "board_log", new JsonObject { ["id"] = item, ["text"] = "found the wire format", ["kind"] = "found" });
        string noted = await CallAsync(bridge, unlinked, "board_note", new JsonObject { ["id"] = item, ["body"] = "A note without a link" });

        Assert.Matches($@"^#wi{item} e\d+ found$", logged);
        WorkItemEvent progress = Assert.IsType<WorkItemEvent>(BoardBridge.FindEvent(repo.Path, logged));
        Assert.Equal(("found", "found the wire format", "Claude chat"), (progress.Kind, progress.Text, progress.By));
        WorkItemEvent note = Assert.IsType<WorkItemEvent>(BoardBridge.FindEvent(repo.Path, noted));
        Assert.Equal("note-added", note.Kind);
        Assert.Contains("A note without a link", note.Text);
        Assert.Null(note.Via);
        Assert.Null(BoardBridge.FindEvent(repo.Path, "Done, nothing to report."));
    }

    [Fact(DisplayName = "An event with via reads the same in an older reader")]
    public async Task ViaIgnoredByOlderReader()
    {
        using DemoRepo repo = new();
        int item = repo.CreateItem("Demo item for an older reader");
        await CallAsync(new BoardBridge(), new BoardSession(repo.Path, "Claude chat", "old-reader", 3), "board_note", new JsonObject { ["id"] = item, ["body"] = "A note from prompt three" });
        string path = repo.LogPath(item);
        string written = File.ReadAllText(path);
        string line = Assert.Single(written.Split('\n'), l => l.Contains(" | note-added | "));
        Assert.Contains("\"via\":\"chat:old-reader#p3\"", line);
        Assert.Contains("\"v\":1", line);   // the envelope's version stays 1: an older reader would skip a newer one, not ignore one field
        IReadOnlyList<WorkItemEvent> withVia = repo.Events(item);

        File.WriteAllText(path, Regex.Replace(written, ",\"via\":\"[^\"]*\"", ""));   // the same log as a writer without via makes it
        IReadOnlyList<WorkItemEvent> without = repo.Events(item);

        Assert.Equal("chat:old-reader#p3", withVia.Single(e => e.Kind == "note-added").Via);
        Assert.Equal(without, [.. withVia.Select(e => e with { Via = null })]);
    }

    /// <summary>One tools/call through the bridge, as an mcp/message carries it; the text of its first content block.</summary>
    private static async Task<string> CallAsync(BoardBridge bridge, BoardSession session, string tool, JsonObject arguments)
    {
        McpResponse r = await bridge.AnswerAsync(new McpRequest("repo-tasks-test", "r-" + tool, "tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments }), session).WaitAsync(Wait);
        Assert.Null(r.Error);
        Assert.NotEqual(true, (bool?)r.Result!["isError"]);
        return (string)r.Result!["content"]![0]!["text"]!;
    }
}
