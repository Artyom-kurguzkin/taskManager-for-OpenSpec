using System.Text.Json.Nodes;
using TaskManager.Agents;
using TaskManager.Agents.Acp;
using TaskManager.AppState;
using TaskManager.Tests.Fakes;

namespace TaskManager.Tests;

/// <summary>#wi247 C1: the app's own ACP client and a chat session, against the scripted fake agent.</summary>
public class TalkingToAnAgentTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [Fact(DisplayName = "A prompt streams the reply and the turn ends with end_turn")]
    public async Task PromptStreamsReply()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent);
        List<string> replies = [];
        chat.Changed += () => { if (chat.Turns.Count > 0) replies.Add(chat.Turns[^1].Reply); };

        await chat.SendAsync("hello", Environment.CurrentDirectory).WaitAsync(Wait);

        ChatSession.Turn turn = Assert.Single(chat.Turns);
        Assert.Equal("hello", turn.Prompt);
        Assert.Equal(string.Concat(FakeAcpAgent.ReplyChunks("hello")), turn.Reply);
        Assert.Equal(StopReason.EndTurn, turn.StopReason);
        Assert.Null(turn.Error);
        Assert.False(chat.Running);
        Assert.Contains(FakeAcpAgent.ReplyChunks("hello")[0], replies);   // the first chunk was shown before the second arrived
        JsonObject prompt = agent.Received.Single(m => (string?)m["method"] == "session/prompt");
        Assert.Equal(FakeAcpAgent.SessionId, (string?)prompt["params"]!["sessionId"]);
        Assert.Equal("hello", (string?)prompt["params"]!["prompt"]![0]!["text"]);
    }

    [Fact(DisplayName = "The client never offers file access or a terminal to the agent")]
    public async Task NoFilesNoTerminal()
    {
        await using FakeAcpAgent agent = new();
        await using AcpClient client = agent.Connect();

        AgentInfo info = await client.InitializeAsync(CancellationToken.None).WaitAsync(Wait);

        Assert.Equal(1, info.ProtocolVersion);
        JsonObject init = agent.Received.Single(m => (string?)m["method"] == "initialize");
        Assert.Equal(1, (int)init["params"]!["protocolVersion"]!);
        JsonNode caps = init["params"]!["clientCapabilities"]!;
        Assert.False((bool)caps["fs"]!["readTextFile"]!);
        Assert.False((bool)caps["fs"]!["writeTextFile"]!);
        Assert.False((bool)caps["terminal"]!);
        // and asking anyway is refused, not served
        foreach (string method in new[] { "fs/read_text_file", "fs/write_text_file", "terminal/create" })
        {
            JsonObject answer = await agent.CallClientAsync(method, new JsonObject { ["sessionId"] = FakeAcpAgent.SessionId, ["path"] = "C:/secret.txt", ["command"] = "whoami" });
            Assert.Null(answer["result"]);
            Assert.Equal(-32601, (int)answer["error"]!["code"]!);
        }
    }

    [Fact(DisplayName = "Cancel sends session/cancel and answers a waiting permission cancelled")]
    public async Task CancelAnswersPermission()
    {
        await using FakeAcpAgent agent = new("permission");
        await using AcpClient client = agent.Connect();
        TaskCompletionSource<PermissionRequest> asked = new();
        client.RequestPermission = r => { asked.TrySetResult(r); return new TaskCompletionSource<PermissionOutcome>().Task; };   // the owner never answers
        await client.InitializeAsync(CancellationToken.None).WaitAsync(Wait);
        SessionInfo session = await client.NewSessionAsync(Environment.CurrentDirectory, [], CancellationToken.None).WaitAsync(Wait);

        Task<StopReason> turn = client.PromptAsync(session.SessionId, [ContentBlock.FromText("edit the readme")], CancellationToken.None);
        PermissionRequest request = await asked.Task.WaitAsync(Wait);
        Assert.Equal("Edit README.md", request.Title);
        Assert.Equal(["allow", "reject"], request.Options.Select(o => o.OptionId));

        await client.CancelAsync(session.SessionId).WaitAsync(Wait);

        JsonObject answer = await agent.PermissionAnswer.Task.WaitAsync(Wait);
        Assert.Equal("cancelled", (string?)answer["result"]!["outcome"]!["outcome"]);
        Assert.Equal(StopReason.Cancelled, await turn.WaitAsync(Wait));
        JsonObject cancel = agent.Received.Single(m => (string?)m["method"] == "session/cancel");
        Assert.Null(cancel["id"]);   // a notification
        Assert.Equal(session.SessionId, (string?)cancel["params"]!["sessionId"]);
    }

    [Fact(DisplayName = "A turn keeps what the agent did in order: a message with its thought, the plan in place, a tool call, a permission")]
    public async Task PartsInOrder()
    {
        await using FakeAcpAgent agent = new("all");
        await using ChatSession chat = new(agent);
        string cwd = Environment.CurrentDirectory;

        ChatSession.Turn turn = await ChatTurns.AnsweredAsync(chat, "go", cwd);

        string readme = Path.Combine(cwd, "README.md");
        Assert.Collection(turn.Parts,
            p => Assert.Equal(new ReplyPart(FakeAcpAgent.All.First, FakeAcpAgent.All.Thought), p),   // the thought is folded into the message it came with
            p =>
            {   // one plan, replaced in place by the later update
                PlanPart plan = Assert.IsType<PlanPart>(p);
                Assert.Equal(FakeAcpAgent.All.Plan, plan.Entries.Select(e => e.Content));
                Assert.All(plan.Entries, e => Assert.Equal("completed", e.Status));
            },
            p => Assert.Equal(new ReplyPart(FakeAcpAgent.All.Second), p),   // the plan ended the first message
            p =>
            {
                ToolPart tool = Assert.IsType<ToolPart>(p);
                Assert.Equal((FakeAcpAgent.All.EditId, FakeAcpAgent.All.EditTitle, "edit", "completed"), (tool.Id, tool.Title, tool.Kind, tool.Status));
                Assert.Equal([readme], tool.Paths);
                Assert.Contains("Edited by the chat.", Assert.Single(tool.Diffs).NewText);
            },
            p =>
            {
                PermissionPart ask = Assert.IsType<PermissionPart>(p);
                Assert.Equal(("Edit README.md", FakeAcpAgent.All.EditId, "allow"), (ask.Title, ask.ToolCallId, ask.Answer));
                Assert.Equal(["Allow once", "Reject"], ask.Options.Select(o => o.Name));
            },
            p => Assert.Equal(new ReplyPart(FakeAcpAgent.All.Last), p));
        Assert.Equal(FakeAcpAgent.All.First + FakeAcpAgent.All.Second + FakeAcpAgent.All.Last, turn.Reply);
        Assert.Equal(StopReason.EndTurn, turn.StopReason);
        Assert.Null(turn.Waiting);
    }

    [Fact(DisplayName = "Esc while a permission waits answers it cancelled and the column shows it so")]
    public async Task EscCancelsWaitingPermission()
    {
        await using FakeAcpAgent agent = new("permission");
        await using ChatSession chat = new(agent);
        Task send = chat.SendAsync("edit the readme", Environment.CurrentDirectory);
        PermissionPart ask = await ChatTurns.WaitingPermissionAsync(chat);
        Assert.NotNull(chat.Turns[0].Waiting);

        await chat.CancelAsync().WaitAsync(Wait);
        await send.WaitAsync(Wait);

        JsonObject answer = await agent.PermissionAnswer.Task.WaitAsync(Wait);
        Assert.Equal("cancelled", (string?)answer["result"]!["outcome"]!["outcome"]);
        PermissionPart shown = Assert.Single(chat.Turns[0].Parts.OfType<PermissionPart>());
        Assert.Equal((ask.Id, PermissionPart.Cancelled), (shown.Id, shown.Answer));
        Assert.Equal(StopReason.Cancelled, chat.Turns[0].StopReason);
    }

    [Fact(DisplayName = "A dead agent process ends the turn with its last error line")]
    public async Task DeadAgentEndsTurn()
    {
        await using FakeAcpAgent agent = new("die");
        await using ChatSession chat = new(agent);

        await chat.SendAsync("hello", Environment.CurrentDirectory).WaitAsync(Wait);

        ChatSession.Turn turn = Assert.Single(chat.Turns);
        Assert.Null(turn.StopReason);
        Assert.Equal("The agent stopped: " + FakeAcpAgent.DeathLine, turn.Error);
        Assert.False(chat.Running);
    }

    [Fact(DisplayName = "Attachments go on the wire as an image, a resource_link for a repository file and an embedded resource for another")]
    public async Task AttachmentsOnTheWire()
    {
        string temp = Directory.CreateTempSubdirectory("rtm-att-").FullName;
        try
        {
            string repo = Path.Combine(temp, "my repo"), outside = Path.Combine(temp, "notes.txt"), linked = Path.Combine(repo, "src", "a b.cs");
            Directory.CreateDirectory(Path.GetDirectoryName(linked)!);
            File.WriteAllText(linked, "class A { }");
            File.WriteAllText(outside, "a file outside the repository");
            byte[] png = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3];
            PromptAttachment picture = PromptAttachment.FromBytes("pasted.png", png), file = PromptAttachment.FromFile(linked), other = PromptAttachment.FromFile(outside);

            // an agent without embedded context: the outside file is refused, with why; the repository file needs no capability
            await using FakeAcpAgent plain = new("reply") { EmbeddedContext = false };
            await using ChatSession first = new(plain);
            await first.SendAsync("hello", repo).WaitAsync(Wait);
            Assert.Null(first.Refusal(file, repo));
            Assert.Contains("embedded", first.Refusal(other, repo));

            await using FakeAcpAgent agent = new("reply") { Image = true, EmbeddedContext = true };
            await using ChatSession chat = new(agent);
            await chat.SendAsync("look", repo, [picture, file, other]).WaitAsync(Wait);

            Assert.Null(chat.Turns[^1].Error);
            JsonArray content = agent.Received.Single(m => (string?)m["method"] == "session/prompt")["params"]!["prompt"]!.AsArray();
            Assert.Equal(["text", "image", "resource_link", "resource"], content.Select(c => (string?)c!["type"]));
            Assert.Equal("look", (string?)content[0]!["text"]);
            Assert.Equal((Convert.ToBase64String(png), "image/png"), ((string?)content[1]!["data"], (string?)content[1]!["mimeType"]));
            Assert.Equal(new Uri(linked).AbsoluteUri, (string?)content[2]!["uri"]);   // unsandboxed, the session's paths are the host's
            Assert.Equal(("a b.cs", 11), ((string?)content[2]!["name"], (int)content[2]!["size"]!));
            Assert.Equal("a file outside the repository", (string?)content[3]!["resource"]!["text"]);
        }
        finally { try { Directory.Delete(temp, true); } catch (IOException) { } }
    }

    [Fact(DisplayName = "Config options, usage and slash commands come from the agent, and a choice is sent with session/set_config_option")]
    public async Task ConfigOptionsFromTheAgent()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent);
        Assert.Empty(chat.ConfigOptions);   // nothing before the agent says

        await chat.SendAsync("hello", Environment.CurrentDirectory).WaitAsync(Wait);

        Assert.Equal(["model", "mode"], chat.ConfigOptions.Select(o => o.Category));
        Assert.Equal(["default", "opus", "haiku"], chat.ConfigOptions[0].Choices.Select(c => c.Value));
        Assert.Equal("default", chat.ConfigOptions[1].Current);
        Assert.Equal(FakeAcpAgent.Commands.Select(c => c.Name), chat.Commands.Select(c => c.Name));

        await chat.SetConfigOptionAsync("mode", "plan").WaitAsync(Wait);
        JsonObject set = agent.Received.Single(m => (string?)m["method"] == "session/set_config_option");
        Assert.Equal((FakeAcpAgent.SessionId, "mode", "plan"), ((string?)set["params"]!["sessionId"], (string?)set["params"]!["configId"], (string?)set["params"]!["value"]));
        Assert.Equal("plan", chat.ConfigOptions[1].Current);   // the agent's answer carries the options after the change

        // updates between turns: the options, the mode alone, and the usage
        await agent.SendUpdateAsync(new JsonObject { ["sessionUpdate"] = "config_option_update", ["configOptions"] = FakeAcpAgent.Options("haiku", "plan") });
        await agent.SendUpdateAsync(new JsonObject { ["sessionUpdate"] = "current_mode_update", ["currentModeId"] = "acceptEdits" });
        await agent.SendUpdateAsync(new JsonObject { ["sessionUpdate"] = "usage_update", ["used"] = 1200, ["size"] = 200000, ["cost"] = new JsonObject { ["amount"] = 0.5, ["currency"] = "USD" } });
        await ChatTurns.Until(chat, () => chat.Usage is not null);   // the updates arrive in the order they were sent: the usage is the last
        Assert.Equal("haiku", chat.ConfigOptions[0].Current);
        Assert.Equal("acceptEdits", chat.ConfigOptions[1].Current);
        Assert.Equal(new ChatUsage(1200, 200000, 0.5m, "USD"), chat.Usage);
    }

    // ── #wi263 2.2: a stored chat, adopted, continues its agent session: session/resume, else session/load, else a new session with the chat as context ──

    /// <summary>A demo repository with the app's chat index kept under a temp folder, and a chat store whose files land in it.</summary>
    private sealed class Indexed : IDisposable
    {
        public readonly DemoRepo Repo = new();
        public readonly string Data = Path.Combine(Path.GetTempPath(), "rtm-resume-" + Guid.NewGuid().ToString("N")[..8]);
        public readonly ChatStore Store;

        public Indexed()
        {
            ItemsCache.UseIndex(Path.Combine(Data, "index"));
            Caches.Install();
            Store = new(new BoardStorageSettings(Path.Combine(Data, "data"), StorageProviders.Builtin)) { Secrets = () => [] };
        }

        /// <summary>A chat of <paramref name="prompts"/> turns run here by the fake agent, ended and indexed; the stored chat.</summary>
        public async Task<StoredChat> OlderChat(params string[] prompts)
        {
            await using FakeAcpAgent older = new("reply");
            await using ChatSession done = new(older, store: Store);
            foreach (string p in prompts) await done.SendAsync(p, Repo.Path);   // each ends with its turn (no clock): the chat file is written and handed to the index by then
            await BoardWriter.Idle();   // the writer has indexed it: its queue is empty (the signal, not a time)
            return Store.Load(Repo.Path, Assert.Single(Store.List(Repo.Path)).Id)!;
        }

        public IReadOnlyList<ChatSession.Turn> TurnsOf(StoredChat stored) { using (OpenSpecStore.OpenSpecStoreApi.InRepo(Repo.Path)) return StoredTurns.From(stored, _ => false); }

        public void Dispose()
        {
            Repo.Dispose();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(Data, true); } catch (IOException) { }
        }
    }

    private static string[] Methods(FakeAcpAgent agent) => [.. agent.Received.Select(m => (string?)m["method"]).OfType<string>().Where(m => m.StartsWith("session/", StringComparison.Ordinal))];

    [Fact(DisplayName = "A stored chat's first message resumes its session with session/resume when the agent offers it, and nothing is replayed")]
    public async Task AStoredChatResumesItsSession()
    {
        using Indexed x = new();
        StoredChat stored = await x.OlderChat("first", "second");
        Assert.Equal(FakeAcpAgent.SessionId, stored.Summary.SessionId);
        await using FakeAcpAgent agent = new("reply") { Resume = true, LoadSession = true };
        await using ChatSession chat = new(agent, store: x.Store);

        await chat.AdoptAsync(stored, x.Repo.Path, x.TurnsOf(stored));
        Assert.Equal(ChatKind.Stored, chat.Kind);
        Assert.Equal(stored.Summary.Id, chat.Id);
        Assert.Equal(["first", "second"], chat.Turns.Select(t => t.Prompt));
        await chat.SendAsync("third", x.Repo.Path).WaitAsync(Wait);

        Assert.Equal(["session/resume", "session/prompt"], Methods(agent));   // resumed: no session/new, no session/load, nothing replayed
        JsonObject resume = agent.Received.Single(m => (string?)m["method"] == "session/resume");
        Assert.Equal(FakeAcpAgent.SessionId, (string?)resume["params"]!["sessionId"]);
        Assert.Equal(x.Repo.Path, (string?)resume["params"]!["cwd"]);
        Assert.NotNull(resume["params"]!["mcpServers"]);   // the board is passed again
        JsonObject prompt = agent.Received.Single(m => (string?)m["method"] == "session/prompt");
        Assert.Equal(FakeAcpAgent.SessionId, (string?)prompt["params"]!["sessionId"]);
        Assert.Equal("third", (string?)Assert.Single(prompt["params"]!["prompt"]!.AsArray())!["text"]);   // no context block: the agent has the session
        Assert.Equal(["first", "second", "third"], chat.Turns.Select(t => t.Prompt));
        Assert.Equal(ChatKind.Live, chat.Kind);
        Assert.Null(chat.ContinueLine);
        ChatSummary kept = Assert.Single(x.Store.List(x.Repo.Path));   // the same file, one prompt more
        Assert.Equal((stored.Summary.Id, 3), (kept.Id, kept.Prompts));
        Assert.Equal(["model", "mode"], chat.ConfigOptions.Select(o => o.Category));   // resume's configOptions are the bar's
    }

    [Fact(DisplayName = "Without resume, session/load is used and the replayed updates add no turn and no line to the chat file")]
    public async Task WithoutResumeTheSessionIsLoaded()
    {
        using Indexed x = new();
        StoredChat stored = await x.OlderChat("first");
        string file = Path.Combine(x.Store.Folder(x.Repo.Path), stored.Summary.Id + ".jsonl");
        int lines = File.ReadAllLines(file).Length;
        await using FakeAcpAgent agent = new("reply") { LoadSession = true, Replay = [("user", "first"), ("agent", "Hello from the fake agent. You said: **first**")] };
        await using ChatSession chat = new(agent, store: x.Store);
        await chat.AdoptAsync(stored, x.Repo.Path, x.TurnsOf(stored));

        await chat.SendAsync("second", x.Repo.Path).WaitAsync(Wait);

        Assert.Equal(["session/load", "session/prompt"], Methods(agent));
        Assert.Equal(["first", "second"], chat.Turns.Select(t => t.Prompt));   // the replay added nothing: the file already showed those turns
        Assert.Equal(string.Concat(FakeAcpAgent.ReplyChunks("first")), chat.Turns[0].Reply);
        Assert.Equal(string.Concat(FakeAcpAgent.ReplyChunks("second")), chat.Turns[1].Reply);
        string[] after = File.ReadAllLines(file);
        Assert.Equal(lines + 3, after.Length);   // the new prompt, its reply and its end only
        Assert.Equal(2, Assert.Single(x.Store.List(x.Repo.Path)).Prompts);
    }

    [Fact(DisplayName = "A session the agent no longer knows (-32002) starts a new session whose first prompt carries the chat's turns as context within the budget")]
    public async Task AForgottenSessionStartsANewOneWithContext()
    {
        using Indexed x = new();
        StoredChat stored = await x.OlderChat([.. Enumerable.Range(1, 5).Select(i => $"turn {i} " + new string((char)('a' + i), 3000))]);   // five turns of ~3,000 characters each
        string settings = Path.Combine(x.Data, "chat-settings.json");
        new ChatSettings { ContextBudget = 2000 }.Save(settings);   // 2,000 tokens, about 8,000 characters: the last three turns alone pass it
        await using FakeAcpAgent agent = new("reply") { Resume = true, LoadSession = true, EmbeddedContext = true };
        agent.KnownSessions.Clear();   // the sandbox was rebuilt, or the transcript pruned: the agent has no such session
        await using ChatSession chat = new(agent, store: x.Store) { SettingsPath = settings };
        await chat.AdoptAsync(stored, x.Repo.Path, x.TurnsOf(stored));
        Assert.Contains("continues its session fake-ses…", chat.ContinueLine);

        await chat.SendAsync("what did we decide?", x.Repo.Path).WaitAsync(Wait);

        Assert.Equal(["session/resume", "session/new", "session/prompt"], Methods(agent));   // -32002 on resume: straight to a new session (load would fail the same way)
        JsonObject prompt = agent.Received.Single(m => (string?)m["method"] == "session/prompt");
        Assert.Equal("fake-session-2", (string?)prompt["params"]!["sessionId"]);
        JsonArray blocks = prompt["params"]!["prompt"]!.AsArray();
        Assert.Equal(2, blocks.Count);
        Assert.Equal("resource", (string?)blocks[0]!["type"]);   // the agent takes embedded context
        Assert.Equal($"chat:{stored.Summary.Id}", (string?)blocks[0]!["resource"]!["uri"]);
        Assert.Equal("text/markdown", (string?)blocks[0]!["resource"]!["mimeType"]);
        string context = (string)blocks[0]!["resource"]!["text"]!;
        Assert.Contains("turn 3", context);
        Assert.Contains("turn 4", context);
        Assert.Contains("turn 5", context);   // the last three turns always
        Assert.DoesNotContain("turn 1 ", context);   // the budget is spent
        Assert.Contains("You said: **turn 5", context);   // replies too
        Assert.Equal("what did we decide?", (string?)blocks[1]!["text"]);
        Assert.Equal("The agent no longer had session fake-ses…: a new session started with 3 of 5 turns of this chat as context.", chat.ContinueLine);
        Assert.Equal(6, chat.Turns.Count);
        JsonObject head = File.ReadLines(Path.Combine(x.Store.Folder(x.Repo.Path), stored.Summary.Id + ".jsonl")).Select(l => JsonNode.Parse(l)!.AsObject()).Last(l => (string?)l["k"] == "chat");
        Assert.Equal("fake-session-2", (string?)head["sessionId"]);   // the file names the new session, and how it was seeded
        Assert.Equal((3, 5), ((int)head["seeded"]!["turns"]!, (int)head["seeded"]!["of"]!));

        await chat.SendAsync("and then?", x.Repo.Path).WaitAsync(Wait);
        Assert.Null(chat.ContinueLine);   // the line stays until the next turn ended
        Assert.Single(agent.Received, m => (string?)m["method"] == "session/new");
    }

    [Fact(DisplayName = "An agent without loadSession starts a new session with the chat as context")]
    public async Task AnAgentWithoutLoadSessionStartsANewSessionWithContext()
    {
        using Indexed x = new();
        StoredChat stored = await x.OlderChat("the first question", "the second question");
        await using FakeAcpAgent agent = new("reply");   // neither loadSession nor resume
        await using ChatSession chat = new(agent, store: x.Store);
        await chat.AdoptAsync(stored, x.Repo.Path, x.TurnsOf(stored));
        Assert.StartsWith("Stored chat of ", chat.ContinueLine);
        Assert.EndsWith(" Your next message starts a new session with this chat as context.", chat.ContinueLine);

        await chat.SendAsync("a third", x.Repo.Path).WaitAsync(Wait);

        Assert.Equal(["session/new", "session/prompt"], Methods(agent));
        JsonArray blocks = agent.Received.Single(m => (string?)m["method"] == "session/prompt")["params"]!["prompt"]!.AsArray();
        Assert.Equal(["text", "text"], blocks.Select(b => (string?)b!["type"]));   // no embeddedContext: a text block before the prompt
        Assert.Contains("the first question", (string?)blocks[0]!["text"]);
        Assert.Contains("the second question", (string?)blocks[0]!["text"]);
        Assert.Contains("2 of 2 turns", (string?)blocks[0]!["text"]);
        Assert.Equal("a third", (string?)blocks[1]!["text"]);
        Assert.Equal(3, chat.Turns.Count);
    }
}
