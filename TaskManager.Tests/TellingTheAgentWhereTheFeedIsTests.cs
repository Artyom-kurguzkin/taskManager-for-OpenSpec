using System.Globalization;
using System.Text.Json.Nodes;
using AngleSharp.Dom;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using Notes;
using OpenSpecStore;
using TaskManager.Agents;
using TaskManager.Agents.Acp;
using TaskManager.AppState;
using TaskManager.Components.Chat;
using TaskManager.Mcp;
using TaskManager.Tests.Fakes;

namespace TaskManager.Tests;

/// <summary>
/// #wi280 C: board_get gains <c>until</c>, and a chat of a work item's feed puts one pointer line before the owner's prompt (decision #n1129): which item, how to read its feed, and for a thread where it stops. The line is
/// kept in the chat file as a prompt line marked injected, indexed like a prompt, shown in the chat pane, and sent as a block of the prompt, not as a turn. Everything in temporary folders, against the scripted fake agent.
/// </summary>
public sealed class TellingTheAgentWhereTheFeedIsTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private readonly DemoRepo repo = new();
    private readonly string temp = Directory.CreateTempSubdirectory("rtm-feed-hint-").FullName;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        repo.Dispose();
        OpenSpecStoreApi.Close();
        try { Directory.Delete(temp, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private BoardStorageSettings Settings => new(Path.Combine(temp, "data"), StorageProviders.Builtin);
    private ChatStore NewStore() => new(Settings) { Secrets = () => [] };

    private int AddNote(int item, string title, DateTime created)
    {
        using IDisposable inRepo = OpenSpecStoreApi.InRepo(repo.Path);
        (bool ok, string why, int id) = NotesApi.Create(item, "Claude test", created);
        Assert.True(ok, why);
        Assert.True(NotesApi.SetTitle(id, title).Success);
        return id;
    }

    private static JsonObject[] Prompts(FakeAcpAgent agent) => [.. agent.Received.Where(m => (string?)m["method"] == "session/prompt").Select(m => m)];
    private static string[] Blocks(JsonObject prompt) => [.. prompt["params"]!["prompt"]!.AsArray().Select(b => (string)b!["text"]!)];
    private static JsonObject[] Lines(string file) => [.. File.ReadAllLines(file).Select(l => (JsonObject)JsonNode.Parse(l)!)];
    private string ChatFile(ChatStore store) => Assert.Single(Directory.GetFiles(store.Folder(repo.Path), "*.jsonl"));

    private static string HintOf(int item, string title) => $"You are working in work item #wi{item} ({title}). Its feed is your context: read it with board_get id={item} (format detailed).";

    // ── board_get until ──

    [Fact(DisplayName = "board_get until gives only the worklog and notes up to then, the mirror of since")]
    public async Task BoardGetUntilStopsTheFeed()
    {
        int item = repo.CreateItem("An item with a long feed");
        // all before now and on today's date: a note titled on a later day than it was written shows at that edit (#wi215 1.37), and the titles are set now (fails only in the 4 minutes after midnight)
        DateTime now = DateTime.Now, start = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, now.Second, now.Kind).AddMinutes(-4);
        int early = AddNote(item, "Early note", start), middle = AddNote(item, "Middle note", start.AddMinutes(1)), late = AddNote(item, "Late note", start.AddMinutes(2));
        BoardTools tools = new();

        GetResult upTo = await tools.BoardGet(item, format: "detailed", until: FeedHint.Stamp(start.AddMinutes(1)), repo: repo.Path);
        GetResult from = await tools.BoardGet(item, format: "detailed", since: FeedHint.Stamp(start.AddSeconds(30)), until: FeedHint.Stamp(start.AddSeconds(90)), repo: repo.Path);
        GetResult all = await tools.BoardGet(item, format: "detailed", repo: repo.Path);

        Assert.Equal([early, middle], upTo.Notes.Select(n => n.Id));   // up to and including the entry written at that very time
        Assert.Equal(["Early note", "Middle note"], upTo.Worklog.Where(w => w.Kind == "note").Select(w => w.Text).Order());
        Assert.DoesNotContain(upTo.Worklog, w => w.Kind == "created");   // the item's creation is newer than the cut-off
        Assert.Equal([middle], from.Notes.Select(n => n.Id));
        Assert.Equal([early, middle, late], all.Notes.Select(n => n.Id));
    }

    [Fact(DisplayName = "board_get until refuses what is not a date, naming the argument, and its description says what it does")]
    public async Task BoardGetUntilIsChecked()
    {
        int item = repo.CreateItem("An item whose until is wrong");

        McpException refused = await Assert.ThrowsAsync<McpException>(() => new BoardTools().BoardGet(item, until: "tomorrow-ish", repo: repo.Path));
        McpResponse list = await new BoardBridge().AnswerAsync(new McpRequest("t", "r-list", "tools/list", new JsonObject()), new BoardSession(repo.Path, "Claude chat")).WaitAsync(Wait);
        JsonNode get = list.Result!["tools"]!.AsArray().Single(t => (string?)t!["name"] == "board_get")!;

        Assert.Contains("`until` must be an ISO date or date-time", refused.Message);
        Assert.Contains("up to then", (string?)get["inputSchema"]!["properties"]!["until"]!["description"]);
        Assert.Contains("`until`", BoardMcp.Instructions);
        Assert.True(BoardMcp.Instructions.Length <= 4096, BoardMcp.Instructions.Length.ToString());
    }

    // ── the hint ──

    [Fact(DisplayName = "The first prompt of a feed-chat goes with one line saying which item it works in and how to read its feed, as a block of the same prompt")]
    public async Task TheFirstPromptOfAFeedChatGetsThePointer()
    {
        int item = repo.CreateItem("Pay the invoice");
        ChatStore store = NewStore();
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store) { Feed = new FeedLink(item) };

        await chat.SendAsync("what is left to do?", repo.Path).WaitAsync(Wait);

        JsonObject prompt = Assert.Single(Prompts(agent));   // one prompt of the agent, not a turn for the line
        Assert.Equal([HintOf(item, "Pay the invoice"), "what is left to do?"], Blocks(prompt));
        Assert.Equal(HintOf(item, "Pay the invoice"), chat.Turns[0].Injected);
        JsonObject[] lines = Lines(ChatFile(store));
        Assert.Equal(["chat", "prompt", "prompt", "chat", "reply", "end"], lines.Select(l => (string)l["k"]!));
        Assert.Equal(item, (int)lines[0]["item"]!);   // the head names the item: it is the item's feed-chat
        JsonObject injected = lines[1], owners = lines[2];
        Assert.Equal((true, HintOf(item, "Pay the invoice")), ((bool)injected["injected"]!, (string)injected["text"]!));
        Assert.Null(owners["injected"]);
        Assert.Equal((1, 1), ((int)injected["n"]!, (int)owners["n"]!));   // one prompt of the chat: the line takes the number of the prompt it goes with
        Assert.True(DateTime.TryParse((string?)injected["at"], out _));
        Assert.Equal(1, store.List(repo.Path).Single().Prompts);   // not counted as a prompt of the chat
        Assert.Equal("what is left to do?", store.List(repo.Path).Single().FirstPrompt);
    }

    [Fact(DisplayName = "The first prompt of a thread also says where the feed stops for it: up to its entry, with the until to read it by")]
    public async Task TheFirstPromptOfAThreadSaysWhereTheFeedStops()
    {
        int item = repo.CreateItem("Pay the invoice");
        DateTime at = new(2026, 12, 10, 14, 30, 5);
        int anchor = AddNote(item, "The entry the thread starts from", at);
        AddNote(item, "Came after", at.AddHours(1));
        ChatStore store = NewStore();
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store) { Feed = new FeedLink(item, Thread: null, Anchor: $"n{anchor}") };

        await chat.SendAsync("go on from here", repo.Path).WaitAsync(Wait);

        string expected = HintOf(item, "Pay the invoice")[..^1] + ", up to 2026-12-10T14:30:05: use until=2026-12-10T14:30:05; ignore what came after.";
        Assert.Equal([expected, "go on from here"], Blocks(Assert.Single(Prompts(agent))));
        ChatSummary summary = store.List(repo.Path).Single();
        Assert.Equal((item, "thread-2", $"n{anchor}"), (summary.Item, summary.Thread, summary.Anchor));
        Assert.Equal(expected, (string)Lines(ChatFile(store)).Single(l => l["injected"] is not null)["text"]!);
    }

    [Fact(DisplayName = "A later prompt gets one line only when the feed has entries newer than the last prompt, not counting what the chat's own agent wrote")]
    public async Task ALaterPromptIsToldOnlyOfNewEntries()
    {
        int item = repo.CreateItem("Pay the invoice");
        ChatStore store = NewStore();
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store) { Feed = new FeedLink(item) };
        await chat.SendAsync("first", repo.Path).WaitAsync(Wait);

        await chat.SendAsync("nothing new since", repo.Path).WaitAsync(Wait);
        await Task.Delay(1100);   // the feed's times are whole seconds
        AddNote(item, "The owner wrote this meanwhile", DateTime.Now);
        await chat.SendAsync("after a note", repo.Path).WaitAsync(Wait);
        await chat.SendAsync("and again", repo.Path).WaitAsync(Wait);

        string[][] blocks = [.. Prompts(agent).Select(Blocks)];
        Assert.Equal(4, blocks.Length);
        Assert.Equal(2, blocks[0].Length);   // the first: the pointer
        Assert.Equal(["nothing new since"], blocks[1]);   // nothing happened in the feed: no line
        Assert.Equal(2, blocks[2].Length);
        Assert.Equal($"The feed of #wi{item} has new entries since {FeedHint.Stamp(chat.Turns[1].At)}: read them with board_get id={item} since={FeedHint.Stamp(chat.Turns[1].At)}.", blocks[2][0]);
        Assert.Equal(["and again"], blocks[3]);   // seen now
        Assert.Equal(blocks[2][0], chat.Turns[2].Injected);
        Assert.Null(chat.Turns[3].Injected);
        Assert.Equal(2, Lines(ChatFile(store)).Count(l => l["injected"] is not null));   // the first prompt's and the third's, each kept as a line
    }

    [Fact(DisplayName = "What the chat's own agent wrote on the item is not new to it")]
    public async Task TheChatsOwnRowsAreNotNews()
    {
        int item = repo.CreateItem("Pay the invoice");
        ChatStore store = NewStore();
        await using FakeAcpAgent agent = new("board") { BoardItem = item };
        await using ChatSession chat = new(agent, new BoardBridge(), store) { Feed = new FeedLink(item) };
        await chat.SendAsync("first", repo.Path).WaitAsync(Wait);   // the agent writes a note on the item, signed by this chat

        await chat.SendAsync("second", repo.Path).WaitAsync(Wait);

        Assert.Equal(2, chat.Turns.Count);
        Assert.Null(chat.Turns[1].Injected);   // its own note and events are not told back to it
        Assert.Equal(["second"], Blocks(Prompts(agent)[1]));
    }

    [Fact(DisplayName = "A chat that is not about an item's feed gets no line, in the file or in what the agent receives")]
    public async Task AFreeChatGetsNoHint()
    {
        repo.CreateItem("Pay the invoice");
        ChatStore store = NewStore();
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);

        await chat.SendAsync("just a question", repo.Path).WaitAsync(Wait);
        await chat.SendAsync("and another", repo.Path).WaitAsync(Wait);

        Assert.Equal([["just a question"], ["and another"]], Prompts(agent).Select(Blocks));
        Assert.All(Lines(ChatFile(store)), l => Assert.Null(l["injected"]));
        Assert.All(chat.Turns, t => Assert.Null(t.Injected));
    }

    // ── stored, indexed and shown ──

    [Fact(DisplayName = "The injected line is kept as a prompt line, comes back with the stored chat, and shows in the chat pane as a muted prompt labelled injected")]
    public async Task TheInjectedLineIsShownInTheChatPane()
    {
        int item = repo.CreateItem("Pay the invoice");
        ChatStore store = NewStore();
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store) { Feed = new FeedLink(item) };
        await chat.SendAsync("what is left to do?", repo.Path).WaitAsync(Wait);
        string hint = HintOf(item, "Pay the invoice");
        IReadOnlyList<ChatSession.Turn> stored = StoredTurns.From(store.Load(repo.Path, chat.Id)!, _ => false);
        await using BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<UiService>();

        foreach (IReadOnlyList<ChatSession.Turn> turns in new[] { chat.Turns, stored })   // the live chat and the same chat read back from its file
        {
            IRenderedComponent<ChatStream> pane = ctx.Render<ChatStream>(p => p.Add(c => c.Turns, turns));

            IElement bubble = pane.Find(".chat-entry.prompt.injected");   // not hidden
            Assert.Equal("injected", bubble.QuerySelector(".kind-tag")!.TextContent.Trim());
            Assert.Equal(hint, bubble.QuerySelector(".chat-injected")!.TextContent.Trim());
            IElement[] prompts = [.. pane.FindAll(".chat-entry.prompt")];
            Assert.Equal(2, prompts.Length);
            Assert.Equal("prompt", prompts[1].QuerySelector(".kind-tag")!.TextContent.Trim());
            Assert.Equal(["what is left to do?"], pane.FindAll(".chat-prompt").Select(e => e.TextContent.Trim()));   // the owner's prompt is the one prompt of the chat
        }
        Assert.Equal(hint, stored[0].Injected);
        Assert.Single(stored);
    }

    [Fact(DisplayName = "The injected line is indexed like a prompt: found by its words in the chat, and not counted among the chat's prompts")]
    public async Task TheInjectedLineIsIndexed()
    {
        int item = repo.CreateItem("Pay the invoice");
        ItemsCache.UseIndex(Path.Combine(temp, "index"));
        Caches.Install();
        ChatStore store = NewStore();
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store) { Feed = new FeedLink(item) };
        await chat.SendAsync("what is left to do?", repo.Path).WaitAsync(Wait);
        await BoardWriter.For(repo.Path).IndexChats([chat.Id]).WaitAsync(Wait);

        McpResponse whole = await new BoardBridge().AnswerAsync(new McpRequest("t", "r-chat", "tools/call", new JsonObject { ["name"] = "board_chats", ["arguments"] = new JsonObject { ["chat"] = chat.Id } }), new BoardSession(repo.Path, "Claude chat")).WaitAsync(Wait);
        McpResponse chats = await new BoardBridge().AnswerAsync(new McpRequest("t", "r-chats", "tools/call", new JsonObject { ["name"] = "board_chats", ["arguments"] = new JsonObject { ["item"] = item } }), new BoardSession(repo.Path, "Claude chat")).WaitAsync(Wait);

        JsonArray turns = whole.Result!["structuredContent"]!["turns"]!.AsArray();
        Assert.Contains(turns, r => (string?)r!["kind"] == "prompt" && ((string?)r["text"])!.Contains($"read it with board_get id={item}"));
        Assert.Contains(turns, r => (string?)r!["kind"] == "prompt" && (string?)r["text"] == "what is left to do?");
        JsonNode summary = Assert.Single(chats.Result!["structuredContent"]!["chats"]!.AsArray())!;
        Assert.Equal(1, (int?)summary["prompts"]);
        Assert.Equal("what is left to do?", (string?)summary["firstPrompt"]);
    }
}
