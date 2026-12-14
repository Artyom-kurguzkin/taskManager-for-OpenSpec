using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Bunit;
using BoardSync;
using BoardSync.PublicDTOs;
using OpenSpecStore;
using TaskManager.AppState;
using TaskManager.Agents;
using TaskManager.BackgroundJobs;
using TaskManager.Helpers;
using TaskManager.Tests.Fakes;
using WorkItems;

namespace TaskManager.Tests;

/// <summary>#wi247 C5: the chat store (one jsonl file per chat), its redactor, loading with association, pruning, and that the sync leaves chats alone. Everything in temporary folders.</summary>
public sealed class KeepingChatsTests : IDisposable
{
    private const string BoardToken = "board-token-VALUE-0123456789";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    private readonly string temp = Directory.CreateTempSubdirectory("rtm-chats-").FullName;
    private readonly List<IDisposable> disposables = [];

    public void Dispose()
    {
        foreach (IDisposable d in disposables) d.Dispose();
        OpenSpecStoreApi.Close();
        try { Directory.Delete(temp, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>One computer: its own app data folder and its own checkout of the project.</summary>
    private sealed class Computer
    {
        public required string Root { get; init; }
        public required BoardStorageSettings Settings { get; init; }
        public required ChatStore Store { get; init; }
        public string Chats => Settings.ChatsFolder(Root);
        public string[] Files => Directory.Exists(Chats) ? [.. Directory.GetFiles(Chats, "*.jsonl").Order(StringComparer.Ordinal)] : [];
    }

    private Computer NewComputer(string name, Func<DateTime>? now = null)
    {
        string root = Path.Combine(temp, name, "project");
        Directory.CreateDirectory(Path.Combine(root, "openspec", "changes"));
        BoardStorageSettings settings = new(Path.Combine(temp, name, "data"), StorageProviders.Builtin);
        ChatStore store = new(settings) { Secrets = () => [BoardToken], Now = now ?? (() => DateTime.Now), ItemIsOpen = (_, _) => false, EventSay = (_, _, _) => null };
        return new Computer { Root = root, Settings = settings, Store = store };
    }

    private static JsonObject[] Lines(string file) => [.. File.ReadAllLines(file).Select(l => (JsonObject)JsonNode.Parse(l)!)];
    private static string[] Kinds(string file) => [.. Lines(file).Select(l => (string)l["k"]!)];

    [Fact(DisplayName = "A turn's lines follow the column: each message its own reply line, with tool and perm lines where they happened")]
    public async Task TurnLinesFollowTheColumn()
    {
        Computer a = NewComputer("a");
        await using FakeAcpAgent agent = new("all");
        await using ChatSession chat = new(agent, store: a.Store);

        ChatSession.Turn turn = await ChatTurns.AnsweredAsync(chat, "go", a.Root);

        string file = Assert.Single(a.Files);
        Assert.Equal(["chat", "prompt", "chat", "reply", "reply", "tool", "perm", "tool", "reply", "end"], Kinds(file));   // the prompt kept as sent, the chat line again once the session is known; a message ends where the plan or the tool call began
        JsonObject[] lines = Lines(file);
        Assert.Equal([FakeAcpAgent.All.First, FakeAcpAgent.All.Second, FakeAcpAgent.All.Last], lines.Where(l => (string?)l["k"] == "reply").Select(l => (string)l["text"]!));
        JsonObject[] tools = [.. lines.Where(l => (string?)l["k"] == "tool")];
        Assert.All(tools, t => Assert.Equal(FakeAcpAgent.All.EditId, (string?)t["id"]));
        Assert.Equal(["pending", "completed"], tools.Select(t => (string)t["status"]!));   // shown, then finished
        Assert.Equal([Path.Combine(a.Root, "README.md")], tools[1]["paths"]!.AsArray().Select(p => (string)p!));
        Assert.Equal(FakeAcpAgent.All.EditOutput, (string?)tools[1]["out"]);
        JsonObject perm = lines.Single(l => (string?)l["k"] == "perm");
        Assert.Equal("Edit README.md", (string?)perm["title"]);
        Assert.Equal(["Allow once", "Reject"], perm["options"]!.AsArray().Select(o => (string)o!));
        Assert.Equal("Allow once", (string?)perm["answer"]);
        Assert.DoesNotContain(lines, l => (string?)l["k"] == "reply" && ((string)l["text"]!).Contains(FakeAcpAgent.All.Thought));   // thoughts are shown, not kept
        Assert.Equal([1, 2, 3], turn.Parts.OfType<ReplyPart>().Select(r => r.Index));   // each reply bubble knows its line (what Turn into note points at)
    }

    [Fact(DisplayName = "An agent that sends no name is recorded under its command's file name, not \"agent\"")]
    public async Task AnAgentWithoutANameIsNamedByItsCommand()
    {
        Computer a = NewComputer("nameless");
        string settings = Path.Combine(temp, "nameless-settings.json");
        new ChatSettings { AgentCommand = "\"C:/my tools/claude-agent-acp.cmd\" --stdio" }.Save(settings);
        await using FakeAcpAgent agent = new("reply");   // its initialize answer has no agentInfo
        await using ChatSession chat = new(agent, store: a.Store) { SettingsPath = settings };

        await chat.SendAsync("hello", a.Root).WaitAsync(Wait);

        JsonObject[] heads = [.. Lines(Assert.Single(a.Files)).Where(l => (string?)l["k"] == "chat")];
        Assert.Equal(2, heads.Length);   // written as the prompt was sent, and again once the session was known
        Assert.All(heads, h => Assert.Equal("claude-agent-acp", (string?)h["agent"]));
    }

    [Fact(DisplayName = "A chat is one file of lines, a reply per message not per chunk")]
    public async Task AChatIsOneFileOfLines()
    {
        Computer a = NewComputer("a");
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: a.Store);

        await chat.SendAsync("hello", a.Root).WaitAsync(Wait);
        await chat.SendAsync("and again", a.Root).WaitAsync(Wait);

        string file = Assert.Single(a.Files);
        Assert.StartsWith(Path.Combine(a.Settings.DataFolder, "chats") + Path.DirectorySeparatorChar, file);   // under the app's data folder, never the repository
        Assert.Equal(["chat", "prompt", "chat", "reply", "end", "prompt", "reply", "end"], Kinds(file));   // two chunks, one reply line; the chat line once more when the first prompt's session is known
        JsonObject[] lines = Lines(file);
        Assert.Matches(@"^\d{8}-\d{6}-[0-9a-f]{4}$", (string)lines[0]["id"]!);
        Assert.Equal(Path.GetFileNameWithoutExtension(file), (string)lines[0]["id"]!);
        Assert.Null((string?)lines[0]["sessionId"]);   // written as the first prompt was sent, before the agent had started
        Assert.Equal(FakeAcpAgent.SessionId, (string)lines[2]["sessionId"]!);
        Assert.Equal(lines[0]["id"]!.ToJsonString(), lines[2]["id"]!.ToJsonString());
        Assert.Equal(a.Settings.DeviceId(), (string)lines[0]["computer"]!);
        Assert.Equal("hello", (string)lines[1]["text"]!);
        Assert.Equal(string.Concat(FakeAcpAgent.ReplyChunks("hello")), (string)lines[3]["text"]!);
        Assert.Equal("end_turn", (string)lines[4]["stopReason"]!);
        Assert.Equal([1, 1, 1, 2, 2, 2], lines.Where(l => (string?)l["k"] != "chat").Select(l => (int)l["n"]!));

        // Only the fields the plan lists are ever written: no mcpServers, env, headers or anything from authenticate.
        Dictionary<string, string[]> allowed = new()
        {
            ["chat"] = ["k", "id", "repo", "agent", "created", "computer", "sessionId", "no", "name", "item", "thread", "anchor", "sandbox", "worktree"],   // #wi280 B: the number, the name and where in the feed; the key of the chat's own sandbox, and whether it ran in the item's worktree
            ["prompt"] = ["k", "n", "at", "text", "att", "injected"],   // #wi280 D: injected marks a line the app wrote
            ["reply"] = ["k", "n", "at", "text"],   // #wi280 D: every line says when it happened
            ["tool"] = ["k", "n", "at", "id", "title", "kind", "status", "paths", "out"],
            ["event"] = ["k", "n", "item", "eventId", "kind", "say"],
            ["perm"] = ["k", "n", "at", "title", "options", "answer"],
            ["note"] = ["k", "n", "reply", "noteId", "item"],
            ["end"] = ["k", "n", "stopReason", "usage", "error"],
        };
        foreach (JsonObject line in lines) Assert.All(line.Select(p => p.Key), key => Assert.Contains(key, allowed[(string)line["k"]!]));

        // The other kinds go through the store's own API (C3, C4 and C7 produce them): one line each, in order.
        // a cancelled turn is written as "cancelled": the wire names, spelled out
        Computer c = NewComputer("c");
        await using FakeAcpAgent waiting = new("permission");
        await using ChatSession cancelling = new(waiting, store: c.Store);
        TaskCompletionSource asked = new();
        cancelling.Changed += () => { if (cancelling.Turns.Count > 0 && cancelling.Turns[^1].Waiting is not null) asked.TrySetResult(); };
        Task turn = cancelling.SendAsync("edit the readme", c.Root);
        await asked.Task.WaitAsync(Wait);
        await cancelling.CancelAsync().WaitAsync(Wait);
        await turn.WaitAsync(Wait);
        Assert.Equal("cancelled", (string)Lines(Assert.Single(c.Files)).Last()["stopReason"]!);

        ChatLog log = a.Store.Start(a.Root, "Fake", "1.0", "s-2");
        log.Prompt("do it", [new ChatAttachment("a.png", "image/png", 12, "ab12")]);
        log.Tool("t1", "Edit README.md", "edit", "completed", ["C:/repo/README.md"], "ok");
        log.Event(7, "e-1", "note-added", "logged a note");
        log.Perm("Edit README.md", ["Allow once", "Reject"], "Allow once");
        int reply = log.Reply("done");
        log.Note(reply, "n3", 7);
        log.End("end_turn", new ChatUsage(10, 100, 0.5m));
        string second = a.Files.Single(f => f != file);
        Assert.Equal(["chat", "prompt", "tool", "event", "perm", "reply", "note", "end"], Kinds(second));
        Assert.Equal(12, (int)Lines(second)[1]["att"]![0]!["size"]!);
        Assert.Equal("ab12", (string)Lines(second)[1]["att"]![0]!["sha256"]!);

        // Tool output stops at 2 KB per line, and a chat file past 5 MB stops recording it (one line says so).
        ChatLog big = a.Store.Start(a.Root, "Fake", null, null);
        big.Prompt(new string('x', 6 * 1024 * 1024));
        big.Tool("t1", "first", "execute", "completed", [], new string('y', 5000));
        big.Tool("t2", "second", "execute", "completed", [], "never kept");
        big.End("end_turn", null);
        string bigFile = a.Files.Single(f => f != file && f != second);
        JsonObject[] bigLines = Lines(bigFile);
        Assert.Equal(["chat", "prompt", "tool", "tool", "tool", "end"], bigLines.Select(l => (string)l["k"]!));
        Assert.All(bigLines.Skip(2).Take(3), l => Assert.Null(l["out"]));   // already over the cap: no tool line keeps output
        Assert.Contains("5 MB", (string)bigLines[2]["title"]! + (string)bigLines[3]["title"]! + (string)bigLines[4]["title"]!);
        Assert.Equal(1, bigLines.Count(l => ((string?)l["title"] ?? "").Contains("5 MB")));   // said once

        ChatLog small = a.Store.Start(a.Root, "Fake", null, null);
        small.Prompt("p");
        small.Tool("t1", "long output", "execute", "completed", [], new string('z', 5000));
        string smallFile = a.Files.Single(f => f != file && f != second && f != bigFile);
        string kept = (string)Lines(smallFile)[2]["out"]!;
        Assert.InRange(kept.Length, 2000, 2100);
        Assert.StartsWith(new string('z', 2000), kept);
    }

    [Fact(DisplayName = "A prompt's attachments are kept by reference, and a reply turned into a note by its note line")]
    public async Task AttachmentsByReferenceAndNoteLine()
    {
        Computer a = NewComputer("a");
        int item;
        using (OpenSpecStoreApi.InRepo(a.Root)) item = WorkItemsApi.Create("Demo item for a note from the chat").Id;
        byte[] picture = [0x89, 0x50, 0x4E, 0x47, .. System.Text.Encoding.UTF8.GetBytes("the bytes of the picture")];
        await using FakeAcpAgent agent = new("reply") { Image = true };
        await using ChatSession chat = new(agent, store: a.Store);

        await chat.SendAsync("what is this", a.Root, [PromptAttachment.FromBytes("pasted.png", picture)]).WaitAsync(Wait);
        ReplyPart reply = chat.Turns[0].Parts.OfType<ReplyPart>().Single();
        (bool ok, string why, int note) = chat.TurnIntoNote(reply, item, decision: false, a.Root, "Owner");
        Assert.True(ok, why);

        string file = Assert.Single(a.Files);
        JsonObject prompt = Lines(file).Single(l => (string?)l["k"] == "prompt");
        JsonObject att = Assert.Single(prompt["att"]!.AsArray())!.AsObject();
        Assert.Equal(("pasted.png", "image/png", picture.Length, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(picture))),
            ((string?)att["name"], (string?)att["type"], (int)att["size"]!, (string?)att["sha256"]));
        Assert.DoesNotContain(Convert.ToBase64String(picture), File.ReadAllText(file));   // never its bytes
        JsonObject noted = Lines(file).Single(l => (string?)l["k"] == "note");
        Assert.Equal((1, reply.Index!.Value, $"n{note}", item), ((int)noted["n"]!, (int)noted["reply"]!, (string?)noted["noteId"], (int)noted["item"]!));
        Assert.Equal([item], a.Store.List(a.Root).Single().Items);   // the chats list's chip
    }

    [Fact(DisplayName = "A board event the agent writes through the chat is kept as an event line")]
    public async Task ABoardEventIsKeptAsAnEventLine()
    {
        using DemoRepo repo = new();
        int item = repo.CreateItem("Demo item for the chat file");
        BoardStorageSettings settings = new(Path.Combine(temp, "data"), StorageProviders.Builtin);
        ChatStore store = new(settings) { Secrets = () => [BoardToken] };
        await using FakeAcpAgent agent = new("board") { BoardItem = item };
        await using ChatSession chat = new(agent, new BoardBridge(), store);

        await chat.SendAsync("A note kept in the chat", repo.Path).WaitAsync(Wait);
        await chat.SendAsync("Another note", repo.Path).WaitAsync(Wait);

        string file = Assert.Single(Directory.GetFiles(settings.ChatsFolder(repo.Path), "*.jsonl"));
        Assert.Matches("^chat,prompt,chat,(event,)+reply,end,prompt,(event,)+reply,end$", string.Join(",", Kinds(file)));   // the events inside their prompt, before its reply
        string chatId = Path.GetFileNameWithoutExtension(file);
        string[] logLines = File.ReadAllLines(repo.LogPath(item));
        for (int n = 1; n <= 2; n++)
        {   // every event the prompt's call wrote (its via) is kept once, with the item, event id, kind and say
            // (kept as written: an editing-session event such as agent-stamped may later be replaced in events.log by the next prompt's, so the file may name more than the log still has)
            string via = $"chat:{chatId}#p{n}";
            (string Id, string Kind, string Say)[] logged = [.. logLines.Where(l => l.Contains($"\"via\":\"{via}\"")).Select(l => l.Split(" | ", 4)).Select(p => (JsonNode.Parse(p[3])!, p[2])).Select(x => ((string)x.Item1["id"]!, x.Item2, (string)x.Item1["say"]!))];
            JsonObject[] kept = [.. Lines(file).Where(l => (string)l["k"]! == "event" && (int)l["n"]! == n)];
            Assert.Contains(logged, e => e.Kind == "note-added");
            foreach ((string id, string kind, string say) in logged)
            {
                JsonObject line = Assert.Single(kept, l => (string)l["eventId"]! == id);
                Assert.Equal((kind, say), ((string)line["kind"]!, (string)line["say"]!));
                Assert.Equal(item, (int)line["item"]!);
            }
        }
        string[] all = [.. Lines(file).Where(l => (string)l["k"]! == "event").Select(l => (string)l["eventId"]!)];
        Assert.Equal(all.Distinct(), all);   // no event twice
        Assert.Equal([item], store.List(repo.Path).Single().Items);   // the chats list's chip for the item
    }

    [Fact(DisplayName = "Tokens and keys never reach the chat file")]
    public void TokensAndKeysNeverReachTheChatFile()
    {
        string[] secrets =
        [
            "Bearer eyJhbGciOiJIUzI1NiJ9.payload-PART_1.sig=",
            "sk-ant-api03-AbCdEf_0123456789-xyz",
            "AKIAIOSFODNN7EXAMPLE",
            "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY",
            "MIIEowIBAAKCAQEAxyz-private-key-body-line-1",
            "line-2-of-the-private-key-body",
            BoardToken,
        ];
        string keyBlock = "-----BEGIN RSA PRIVATE KEY-----\n" + secrets[4] + "\n" + secrets[5] + "\n-----END RSA PRIVATE KEY-----";
        string text = $"header {secrets[0]} then {secrets[1]} and {secrets[2]} with aws_secret_access_key = {secrets[3]} and token {BoardToken}";

        // the redactor on its own: each pattern, and ordinary text left alone
        ChatRedactor redactor = new(() => [BoardToken]);
        foreach (string input in new[] { text, keyBlock, "Authorization: " + secrets[0], secrets[1], secrets[2], "aws_secret_access_key=" + secrets[3], BoardToken })
        {
            string output = redactor.Redact(input);
            foreach (string secret in secrets) Assert.DoesNotContain(secret, output);
            Assert.Contains("[redacted]", output);
        }
        Assert.Equal("nothing secret here, just src/Program.cs", redactor.Redact("nothing secret here, just src/Program.cs"));
        Assert.Equal("short", new ChatRedactor(() => ["abc"]).Redact("short"));   // a value too short to be a secret masks nothing

        // and through the store: every line kind, the raw file text holds none of them and every line still reads as JSON
        Computer a = NewComputer("a");
        // the connected storage's own keys, bare (no "secret_access_key=" before them), as the settings keep them for the project
        string[] storageSecrets = ["plain-access-key-id-7421", "bare/storage+secret/value0123456789ABCD"];
        Assert.True(a.Settings.Connect(a.Root, "s3").Success);
        Assert.True(a.Settings.SetValue(a.Root, "endpoint", "https://example.invalid").Success);
        Assert.True(a.Settings.SetValue(a.Root, "bucket", "board").Success);
        Assert.True(a.Settings.SetValue(a.Root, "accessKey", storageSecrets[0]).Success);
        Assert.True(a.Settings.SetValue(a.Root, "secretKey", storageSecrets[1]).Success);
        string bare = $"the key is {storageSecrets[1]} and the id {storageSecrets[0]}";
        ChatLog log = a.Store.Start(a.Root, "Fake " + secrets[1], null, secrets[1]);
        log.Prompt(text + " " + bare, [new ChatAttachment("note " + secrets[2], "text/plain", 1, "ab")]);
        log.Reply(text + " " + bare);
        log.Tool("t1", keyBlock, "execute", "completed", ["C:/x/" + secrets[2]], keyBlock + text + " " + bare);
        log.Event(1, "e-1", "note-added", text);
        log.Perm(text, [text], text);
        log.End("end_turn", null, text);
        string file = Assert.Single(a.Files);
        string raw = File.ReadAllText(file);
        foreach (string secret in secrets.Concat(storageSecrets)) Assert.DoesNotContain(secret, raw);
        Assert.Contains("[redacted]", raw);
        Assert.Equal(["chat", "prompt", "reply", "tool", "event", "perm", "end"], Kinds(file));
    }

    [Fact(DisplayName = "A chat stays on the computer that ran it: a sync sends none to the storage")]
    public async Task AChatStaysOnTheComputerThatRanIt()
    {
        string storage = Path.Combine(temp, "storage");
        Directory.CreateDirectory(storage);
        (Computer a, BoardSyncService syncA) = Connected("a", storage);
        (Computer b, BoardSyncService syncB) = Connected("b", storage);
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession session = new(agent, store: a.Store);
        await session.SendAsync("hello from A", a.Root).WaitAsync(Wait);

        await syncA.SyncNow(a.Root);
        await syncB.SyncNow(b.Root);

        Assert.Empty(b.Store.List(b.Root));                          // B never hears of it
        ChatSummary onA = Assert.Single(a.Store.List(a.Root));
        Assert.False(onA.ReadOnly);
        Assert.False(Directory.Exists(Path.Combine(storage, "chats")));   // nothing was sent to the storage
    }

    /// <summary>A computer connected to the folder storage, its sync service running the real engine for a whole-files sync of the chats folder only, should one ever be asked for (the board and attachments passes have nothing to do here).</summary>
    private (Computer, BoardSyncService) Connected(string name, string storage)
    {
        Computer c = NewComputer(name);
        OpenSpecStoreApi.Open(c.Root, keepOthers: true);
        SyncSetup timing = new(TimeSpan.FromMinutes(2), o => o.WholeFilesOnly && o.LocalRoot == c.Chats
            ? BoardSyncApi.Sync(o)
            : Task.FromResult(new SyncReport(SyncOutcome.NothingToDo, null, [], [], [], [], [], [], [])))
        { RealTimers = false, Jitter = () => 0, SettleWindow = TimeSpan.Zero };
        BoardSyncService sync = new(c.Settings, new UiService { ToastLifetime = Timeout.InfiniteTimeSpan }, timing, new SettingsStore(Path.Combine(temp, name, "app.json")));
        sync.InProject = (root, work) => { OpenSpecStoreApi.Use(root); work(); };
        disposables.Add(sync);
        Assert.True(c.Settings.Connect(c.Root, "folder").Success);
        Assert.True(c.Settings.SetValue(c.Root, "path", storage).Success);
        sync.Attach(c.Root).GetAwaiter().GetResult();
        sync.LastPass(c.Root).GetAwaiter().GetResult();
        return (c, sync);
    }

    [Fact(DisplayName = "Loading a chat shows each event's current text, or its copy when not synced yet")]
    public void LoadingAChatShowsEachEventsCurrentText()
    {
        Computer a = NewComputer("a");
        string folder = Path.Combine(a.Root, "openspec", "changes", "item-seven");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, ".openspec.yaml"), "schema: spec-driven\ncreated: 2026-12-02\nx-rtm:\n  id: 7\n  title: Seven\n  status: Backlog\n");
        OpenSpecStoreApi.Open(a.Root, keepOthers: true);
        using (OpenSpecStoreApi.InRepo(a.Root)) Assert.True(WorkItemsApi.WriteNoteEvent(7, "note-added", "n:1", [], "CURRENT text of the note").Success);
        string logged = Regex.Match(File.ReadAllText(Path.Combine(folder, "events.log")), "\"id\":\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(logged);

        ChatStore store = new(a.Settings) { Secrets = () => [BoardToken], ItemIsOpen = (_, _) => true };   // the real log reading (EventSay is left at its default)
        ChatLog log = store.Start(a.Root, "Fake", null, "s-1");
        log.Prompt("log a note");
        log.Event(7, logged, "note-added", "the copy kept in the chat");
        log.Event(7, "elsewhere-0000000000", "note-added", "an event that has not reached this computer");
        log.End("end_turn", null);

        StoredChat chat = store.Load(a.Root, log.Id)!;
        StoredLine synced = chat.Lines.First(l => l.Kind == "event");
        Assert.Equal("CURRENT text of the note", synced.Say);   // the log's text now, not the copy
        Assert.False(synced.NotSynced);
        StoredLine missing = chat.Lines.Last(l => l.Kind == "event");
        Assert.Equal("an event that has not reached this computer", missing.Say);   // the copy, marked
        Assert.True(missing.NotSynced);
        Assert.Equal([7], chat.Summary.Items);                                       // the chats list's item chips
        Assert.Null(store.Load(a.Root, "20200101-000000-0000"));
    }

    [Fact(DisplayName = "A stored chat rebuilds the bubbles its column showed")]
    public async Task AStoredChatRebuildsTheBubbles()
    {
        using DemoRepo repo = new();
        int item = repo.CreateItem("Demo item for a stored chat");
        BoardStorageSettings settings = new(Path.Combine(temp, "data"), StorageProviders.Builtin);
        ChatStore store = new(settings) { Secrets = () => [BoardToken] };
        await using FakeAcpAgent agent = new("all") { BoardItem = item };
        await using ChatSession chat = new(agent, new BoardBridge(), store);
        PromptAttachment picture = PromptAttachment.FromBytes("pasted.png", [0x89, 0x50, 0x4E, 0x47, 1, 2, 3]);
        ChatSession.Turn first = await ChatTurns.AnsweredAsync(chat, "first look", repo.Path, attachments: [picture]);
        ChatSession.Turn second = await ChatTurns.AnsweredAsync(chat, "second look", repo.Path);
        // C7's lines: the first reply turned into a note and kept; the second turned into one and taken back (a note line, then one with "undone")
        (bool kept, string whyNot, int note) = chat.TurnIntoNote(first.Parts.OfType<ReplyPart>().First(), item, decision: false, repo.Path, "Owner");
        Assert.True(kept, whyNot);
        (bool made, string whyNot2, int undone) = chat.TurnIntoNote(second.Parts.OfType<ReplyPart>().First(), item, decision: false, repo.Path, "Owner");
        Assert.True(made, whyNot2);
        Assert.True(chat.UndoNote(undone, repo.Path).Success);
        Assert.Equal(note, first.Parts.OfType<ReplyPart>().First().Note);
        Assert.Null(second.Parts.OfType<ReplyPart>().First().Note);
        Assert.Equal([picture.Reference], first.Attachments);

        StoredChat stored = store.Load(repo.Path, chat.Id)!;
        IReadOnlyList<ChatSession.Turn> turns;
        using (OpenSpecStoreApi.InRepo(repo.Path)) turns = StoredTurns.From(stored, n => Notes.NotesApi.Get(n)?.IsDecision == true);

        // what the column showed, but the plan and the thoughts, which are not kept; a permission by the name of the answer
        static string Show(ChatPart p) => p switch
        {
            ReplyPart r => $"reply {r.Index}: {r.Text} → n{r.Note}",
            EventPart e => $"event {e.Bubble} #wi{e.Item} {e.EventId} {e.Kind}: {e.Say} n{e.Note} {e.NotSynced}",
            ToolPart t => $"tool {t.Id} {t.Title} {t.Kind} {t.Status} {string.Join(",", t.Paths)}",
            PermissionPart q => $"perm {q.Title} [{string.Join(",", q.Options.Select(o => o.Name))}] {q.Options.FirstOrDefault(o => o.OptionId == q.Answer)?.Name ?? q.Answer}",
            _ => p.GetType().Name,
        };
        Assert.Equal(["first look", "second look"], turns.Select(t => t.Prompt));
        foreach ((ChatSession.Turn live, ChatSession.Turn back) in new[] { first, second }.Zip(turns))
        {
            Assert.Equal(live.Parts.Where(p => p is not PlanPart).Select(Show), back.Parts.Select(Show));
            Assert.Null(back.Error);
            Assert.InRange(back.At, live.At.AddSeconds(-2), live.At.AddSeconds(2));   // the prompt's time, from its line
            Assert.Equal(live.Attachments, back.Attachments);   // by reference: name, type, size, sha256
        }
        Assert.Contains(turns[0].Parts, p => p is ReplyPart r && r.Note == note);   // "→ #nN" on the reply kept as a note
        Assert.DoesNotContain(turns[1].Parts, p => p is ReplyPart { Note: not null });   // and not on the one taken back
        Assert.Contains(turns[0].Parts, p => p is EventPart { Bubble: EventPart.Decision });
        Assert.Single(turns[0].Parts.OfType<ToolPart>());   // a tool line written when seen and when done is one bubble

        // a failed turn keeps its error; an event not on this computer is its copy, marked
        ChatLog log = store.Start(repo.Path, "Fake", null, "s-2");
        log.Prompt("broken");
        log.Event(item, "elsewhere-0000000000", "note-added", "n1: the copy");
        log.End("error", null, "The agent stopped: it broke");
        ChatSession.Turn failed = Assert.Single(StoredTurns.From(store.Load(repo.Path, log.Id)!, _ => false));
        Assert.Equal("The agent stopped: it broke", failed.Error);
        EventPart copy = Assert.IsType<EventPart>(Assert.Single(failed.Parts));
        Assert.True(copy.NotSynced);
        Assert.Equal("n1: the copy", copy.Say);
    }

    [Fact(DisplayName = "Chats older than 90 days go to the sync's trash unless they touch an open item")]
    public void OldChatsGoToTheTrashUnlessTheyTouchAnOpenItem()
    {
        DateTime today = new(2026, 12, 2, 12, 0, 0, DateTimeKind.Local);
        DateTime now = today.AddDays(-100);
        Computer a = NewComputer("a", () => now);
        string Make(Action<ChatLog>? more = null)
        {
            ChatLog log = a.Store.Start(a.Root, "Fake", null, "s");
            log.Prompt("p");
            more?.Invoke(log);
            log.End("end_turn", null);
            File.SetLastWriteTime(Path.Combine(a.Chats, log.Id + ".jsonl"), now);   // #wi280 B: a chat's age is its last write
            now = now.AddMinutes(1);
            return log.Id;
        }
        string plain = Make();
        string onArchived = Make(l => l.Event(1, "e", "note-added", "x"));
        string onOpen = Make(l => l.Event(2, "e", "note-added", "x"));
        now = today.AddDays(-10);
        string recent = Make();
        now = today;
        a.Store.ItemIsOpen = (_, item) => item == 2;

        int moved = a.Store.Prune(a.Root);

        Assert.Equal(2, moved);
        Assert.Equal([onOpen, recent], a.Store.List(a.Root).Select(c => c.Id).Order(StringComparer.Ordinal));
        string[] trashed = [.. Directory.GetFiles(Path.Combine(a.Settings.ProjectFolder(a.Root), "state-chats", "trash"), "*.jsonl", SearchOption.AllDirectories).Select(Path.GetFileNameWithoutExtension).Order(StringComparer.Ordinal)!];
        Assert.Equal([plain, onArchived], trashed);            // the chats' own trash (the next prune empties it after 30 days)
    }

    [Fact(DisplayName = "A prune deletes the chats' trash folders older than 30 days and keeps the newer ones")]
    public void PruneEmptiesTheChatsTrashAfterThirtyDays()
    {
        DateTime now = new(2026, 12, 11, 12, 0, 0, DateTimeKind.Local);
        Computer a = NewComputer("a", () => now);
        a.Store.Start(a.Root, "Fake", null, "s").End("end_turn", null);   // a folder for the chats exists
        string trash = Path.Combine(a.Settings.ChatsStateFolder(a.Root), "trash");
        string old = Path.Combine(trash, now.AddDays(-31).ToString("yyyyMMdd-HHmmss")), recent = Path.Combine(trash, now.AddDays(-29).ToString("yyyyMMdd-HHmmss")), unnamed = Path.Combine(trash, "keep-me");
        foreach (string dir in new[] { old, recent, unnamed }) { Directory.CreateDirectory(dir); File.WriteAllText(Path.Combine(dir, "c.jsonl"), "{}"); }

        a.Store.Prune(a.Root);

        Assert.False(Directory.Exists(old));
        Assert.True(Directory.Exists(recent));
        Assert.True(Directory.Exists(unnamed));
    }

    [Fact(DisplayName = "A prompt is in its chat file when it is sent, before the agent has started; a file with only a prompt reads back and shows as a turn with no reply")]
    public async Task PromptIsKeptBeforeTheAgentStarts()
    {
        Computer a = NewComputer("a");
        await using FakeAcpAgent agent = new("reply") { StartHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };   // the sandbox takes long to start
        await using ChatSession chat = new(agent, store: a.Store);

        Task turn = chat.SendAsync("keep me", a.Root);   // it runs up to the agent's start, which is held: the prompt is kept and the chat running by the time it returns a task
        Assert.True(chat.Running);

        // the app could crash now: the prompt is on disk already
        string file = Assert.Single(a.Files);
        Assert.Equal(["chat", "prompt"], Kinds(file));
        Assert.Equal("keep me", (string)Lines(file)[1]["text"]!);
        ChatSummary listed = Assert.Single(a.Store.List(a.Root));
        Assert.Equal(("keep me", 1), (listed.FirstPrompt, listed.Prompts));
        ChatSession.Turn only = Assert.Single(StoredTurns.From(a.Store.Load(a.Root, listed.Id)!, _ => false));
        Assert.Equal("keep me", only.Prompt);
        Assert.Empty(only.Parts);
        Assert.Equal(StoredTurns.NoReply, only.Error);   // said, not an empty turn
        await using (BunitContext ctx = new())
        {
            IRenderedComponent<TaskManager.Components.Chat.ChatStream> column = ctx.Render<TaskManager.Components.Chat.ChatStream>(p => p.Add(c => c.Turns, [only]).Add(c => c.Live, false));
            Assert.Equal("keep me", column.Find(".chat-turn .chat-prompt").TextContent);
            Assert.Contains(StoredTurns.NoReply, column.Find(".chat-turn .chat-error").TextContent);
        }

        // the start goes on: the rest of the turn is appended to the same file, whose head now names the agent's session
        agent.StartHold!.SetResult();
        await turn.WaitAsync(Wait);
        Assert.Equal(file, Assert.Single(a.Files));
        Assert.Equal(["chat", "prompt", "chat", "reply", "end"], Kinds(file));
        Assert.Equal(FakeAcpAgent.SessionId, (string)Lines(file)[2]["sessionId"]!);
        Assert.Equal((string)Lines(file)[0]["id"]!, (string)Lines(file)[2]["id"]!);
        ChatSession.Turn answered = Assert.Single(StoredTurns.From(a.Store.Load(a.Root, listed.Id)!, _ => false));
        Assert.Null(answered.Error);
        Assert.Single(answered.Parts.OfType<ReplyPart>());

        // a start that fails: the prompt was kept before it, and the end says why
        Computer b = NewComputer("b");
        await using FakeAcpAgent broken = new("reply") { StartFails = new InvalidOperationException("Docker is not running.") };
        await using ChatSession failing = new(broken, store: b.Store);
        await failing.SendAsync("never sent", b.Root).WaitAsync(Wait);
        string failed = Assert.Single(b.Files);
        Assert.Equal(["chat", "prompt", "end"], Kinds(failed));
        Assert.Equal("Docker is not running.", Assert.Single(StoredTurns.From(b.Store.Load(b.Root, Path.GetFileNameWithoutExtension(failed))!, _ => false)).Error);
    }
}
