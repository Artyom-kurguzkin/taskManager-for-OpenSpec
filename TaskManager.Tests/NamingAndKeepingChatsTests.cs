using System.Text.Json.Nodes;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Radzen;
using TaskManager.Components.Chat;
using Microsoft.Data.Sqlite;
using OpenSpecStore;
using TaskManager.Agents;
using TaskManager.AppState;
using TaskManager.Tests.Fakes;

namespace TaskManager.Tests;

/// <summary>#wi280 B: every chat has a number (c1, c2, ...) and a name, a head that says which work item, thread and feed entry it belongs to, a rename that appends, and a retention counted from the last write. Everything in temporary folders.</summary>
public sealed class NamingAndKeepingChatsTests : IDisposable
{
    private readonly string temp = Directory.CreateTempSubdirectory("rtm-naming-chats-").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(temp, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private sealed class Computer
    {
        public required string Root { get; init; }
        public required BoardStorageSettings Settings { get; init; }
        public required ChatStore Store { get; init; }
        public string Chats => Settings.ChatsFolder(Root);
        public string[] Files => Directory.Exists(Chats) ? [.. Directory.GetFiles(Chats, "*.jsonl").Order(StringComparer.Ordinal)] : [];
        public string FileOf(string id) => Path.Combine(Chats, id + ".jsonl");
    }

    private Computer NewComputer(string name, Func<DateTime>? now = null)
    {
        string root = Path.Combine(temp, name, "project");
        Directory.CreateDirectory(Path.Combine(root, "openspec", "changes"));
        BoardStorageSettings settings = new(Path.Combine(temp, name, "data"), StorageProviders.Builtin);
        return new Computer { Root = root, Settings = settings, Store = StoreOn(settings, now) };
    }

    private static ChatStore StoreOn(BoardStorageSettings settings, Func<DateTime>? now = null) =>
        new(settings) { Secrets = () => [], Now = now ?? (() => DateTime.Now), ItemIsOpen = (_, _) => false, EventSay = (_, _, _) => null, ItemTitle = (_, item) => item == 12 ? "Pay the invoice" : null };

    private static JsonObject[] Lines(string file) => [.. File.ReadAllLines(file).Select(l => (JsonNode.Parse(l) as JsonObject)!)];

    /// <summary>A chat file as the app of before this version wrote it: a head with no number, name, item, thread or anchor.</summary>
    private static string WriteLegacy(Computer a, string id, DateTime created, string prompt)
    {
        Directory.CreateDirectory(a.Chats);
        string file = a.FileOf(id);
        File.WriteAllLines(file,
        [
            $$"""{"k":"chat","id":"{{id}}","repo":"project","agent":"Fake","created":"{{created:o}}","computer":"{{a.Settings.DeviceId()}}","sessionId":null}""",
            $$"""{"k":"prompt","n":1,"at":"{{created:o}}","text":"{{prompt}}","att":[]}""",
            """{"k":"end","n":1,"stopReason":"end_turn"}""",
        ]);
        return file;
    }

    [Fact(DisplayName = "Every new chat gets the next number, shown as c1, c2 and so on, in its head")]
    public void EveryNewChatGetsTheNextNumber()
    {
        Computer a = NewComputer("a");

        ChatLog first = a.Store.Start(a.Root, "Fake", null, "s1");
        ChatLog second = a.Store.Start(a.Root, "Fake", null, "s2");

        ChatSummary[] listed = [.. a.Store.List(a.Root).OrderBy(c => c.No)];
        Assert.Equal(["c1", "c2"], listed.Select(c => c.Label));
        Assert.Equal([first.Id, second.Id], listed.Select(c => c.Id));
        Assert.Equal([1, 2], Lines(a.FileOf(first.Id)).Concat(Lines(a.FileOf(second.Id))).Where(l => (string?)l["k"] == "chat").Select(l => (int)l["no"]!));
    }

    [Fact(DisplayName = "Two windows starting chats at the same moment never get the same number")]
    public async Task TwoWindowsNeverGetTheSameNumber()
    {
        Computer a = NewComputer("a");
        ChatStore otherWindow = StoreOn(a.Settings);   // another process on the same data folder: its own store, the same files

        ChatLog[] logs = await Task.WhenAll(Enumerable.Range(0, 24).Select(i => Task.Run(() => (i % 2 == 0 ? a.Store : otherWindow).Start(a.Root, "Fake", null, "s" + i))));

        Assert.Equal(24, logs.Select(l => l.Id).Distinct().Count());
        Assert.Equal(Enumerable.Range(1, 24), a.Store.List(a.Root).Select(c => c.No).Order());
    }

    [Fact(DisplayName = "Chats written before numbers existed are numbered oldest first the first time they are listed, and their files are not rewritten")]
    public void OldChatsAreNumberedOldestFirstWithoutRewritingTheirFiles()
    {
        Computer a = NewComputer("a");
        string middle = "20261101-100000-abcd", oldest = "20261001-090000-abcd", newest = "20261201-080000-abcd";
        string[] files = [WriteLegacy(a, middle, new DateTime(2026, 11, 1, 10, 0, 0), "second"), WriteLegacy(a, oldest, new DateTime(2026, 10, 1, 9, 0, 0), "first"), WriteLegacy(a, newest, new DateTime(2026, 12, 1, 8, 0, 0), "third")];
        string[] before = [.. files.Select(File.ReadAllText)];

        ChatSummary[] listed = [.. a.Store.List(a.Root)];

        Assert.Equal([newest, middle, oldest], listed.Select(c => c.Id));
        Assert.Equal([3, 2, 1], listed.Select(c => c.No));
        Assert.Equal(before, files.Select(File.ReadAllText));   // append-only files stay as they were
        Assert.Equal([3, 2, 1], a.Store.List(a.Root).Select(c => c.No));   // the same numbers the next time
        string fresh = a.Store.Start(a.Root, "Fake", null, "s").Id;
        Assert.Equal(4, a.Store.List(a.Root).Single(c => c.Id == fresh).No);   // a new chat follows them
    }

    [Fact(DisplayName = "A chat that is not about a work item is named chat-N, never by its first prompt")]
    public void AFreeChatIsNamedChatNumber()
    {
        Computer a = NewComputer("a");
        string legacy = Path.GetFileNameWithoutExtension(WriteLegacy(a, "20250101-100000-abcd", new DateTime(2025, 1, 1, 10, 0, 0), "an old question"));
        ChatLog log = a.Store.Start(a.Root, "Fake", null, "s");
        log.Prompt("Please fix the sync bug in the board");

        ChatSummary[] listed = [.. a.Store.List(a.Root)];

        Assert.Equal("chat-1", listed.Single(c => c.Id == legacy).Name);   // numbered first, as the oldest
        ChatSummary mine = listed.Single(c => c.Id == log.Id);
        Assert.Equal($"chat-{mine.No}", mine.Name);
        Assert.Null(mine.Item);
        Assert.Null(mine.Thread);
        Assert.Null(mine.Anchor);
    }

    [Fact(DisplayName = "A feed-chat is named after its work item, a thread after the item and its thread name, threads being thread-2, thread-3 until renamed")]
    public void FeedChatsAndThreadsAreNamedAfterTheirItem()
    {
        Computer a = NewComputer("a");

        ChatLog feed = a.Store.Start(a.Root, "Fake", null, "s", item: 12);   // the item's title is found through the board
        ChatLog one = a.Store.StartThread(a.Root, "Fake", null, "s", item: 12, anchor: "n1124");
        ChatLog two = a.Store.StartThread(a.Root, "Fake", null, "s", item: 12, anchor: "e40");
        ChatLog named = a.Store.StartThread(a.Root, "Fake", null, "s", item: 12, anchor: "e41", thread: "retry", itemTitle: "Pay the invoice");

        IReadOnlyList<ChatSummary> listed = a.Store.List(a.Root);
        ChatSummary Of(ChatLog log) => listed.Single(c => c.Id == log.Id);
        Assert.Equal(("Pay the invoice-feed", 12, null, null), (Of(feed).Name, Of(feed).Item, Of(feed).Thread, Of(feed).Anchor));
        Assert.Equal(("Pay the invoice-feed-thread-2", 12, "thread-2", "n1124"), (Of(one).Name, Of(one).Item, Of(one).Thread, Of(one).Anchor));
        Assert.Equal(("Pay the invoice-feed-thread-3", "thread-3", "e40"), (Of(two).Name, Of(two).Thread, Of(two).Anchor));
        Assert.Equal(("Pay the invoice-feed-retry", "retry"), (Of(named).Name, Of(named).Thread));
        JsonObject head = Lines(a.FileOf(one.Id))[0];
        Assert.Equal((12, "thread-2", "n1124"), ((int)head["item"]!, (string)head["thread"]!, (string)head["anchor"]!));
        JsonObject free = Lines(a.FileOf(a.Store.Start(a.Root, "Fake", null, "s").Id))[0];
        Assert.True(free.ContainsKey("item") && free["item"] is null && free["thread"] is null && free["anchor"] is null);   // said as null, not left out
    }

    [Fact(DisplayName = "A rename appends a name line and the latest name wins, even after the chat line is written again")]
    public void ARenameAppendsANameLine()
    {
        Computer a = NewComputer("a");
        ChatLog log = a.Store.Start(a.Root, "Fake", null, null, item: 12);
        string file = a.FileOf(log.Id);
        log.Prompt("hello");
        string before = File.ReadAllText(file);

        log.Rename("invoice talk");
        log.Rename("invoice talk, take two");
        log.Session("Fake", "1.0", "session-1");   // the chat line again, whole: it must carry the name the owner chose

        Assert.StartsWith(before, File.ReadAllText(file));   // appended, nothing rewritten
        Assert.Equal(["name", "name", "chat"], Lines(file).Skip(2).Select(l => (string)l["k"]!));
        Assert.Equal("invoice talk, take two", (string)Lines(file)[^2]["name"]!);
        Assert.Equal("invoice talk, take two", Assert.Single(a.Store.List(a.Root)).Name);

        Assert.True(a.Store.Rename(a.Root, log.Id, "renamed from outside"));   // a chat that is not open: the store appends to its file
        Assert.Equal("renamed from outside", Assert.Single(a.Store.List(a.Root)).Name);
        Assert.Equal("renamed from outside", a.Store.Load(a.Root, log.Id)!.Summary.Name);
        a.Store.Open(a.Root, log.Id)!.Session("Fake", "1.0", "session-2");
        Assert.Equal("renamed from outside", Assert.Single(a.Store.List(a.Root)).Name);   // a chat taken up again keeps it
    }

    [Fact(DisplayName = "A chat moves to the trash when its last write is older than the retention, not when it was created")]
    public void RetentionCountsFromTheLastWrite()
    {
        DateTime today = DateTime.Now;
        DateTime now = today.AddDays(-200);
        Computer a = NewComputer("a", () => now);
        ChatLog createdLongAgo = a.Store.Start(a.Root, "Fake", null, "s");   // made 200 days ago, written to yesterday
        createdLongAgo.Prompt("still going");
        now = today;
        ChatLog createdRecently = a.Store.Start(a.Root, "Fake", null, "s");   // made today, last written 100 days ago
        createdRecently.Prompt("long quiet");
        File.SetLastWriteTime(a.FileOf(createdLongAgo.Id), today.AddDays(-1));
        File.SetLastWriteTime(a.FileOf(createdRecently.Id), today.AddDays(-100));

        int moved = a.Store.Prune(a.Root);

        Assert.Equal(1, moved);
        Assert.Equal([createdLongAgo.Id], a.Store.List(a.Root).Select(c => c.Id));
        string trashed = Assert.Single(Directory.GetFiles(Path.Combine(a.Settings.ChatsStateFolder(a.Root), "trash"), "*.jsonl", SearchOption.AllDirectories));
        Assert.Equal(createdRecently.Id, Path.GetFileNameWithoutExtension(trashed));   // the existing trash, as before
        Assert.True(a.Store.List(a.Root)[0].LastActive > today.AddDays(-2));   // the list says when it was last written
    }

    [Fact(DisplayName = "The chat index holds each chat's number, name, item, thread, anchor and last activity, filled when it is built from the files")]
    public void TheIndexHoldsTheIdentity()
    {
        Computer a = NewComputer("a");
        ItemsCache.UseIndex(Path.Combine(temp, "index"));
        string old = Path.GetFileNameWithoutExtension(WriteLegacy(a, "20260101-100000-abcd", new DateTime(2026, 1, 1, 10, 0, 0), "from before"));
        ChatLog feed = a.Store.Start(a.Root, "Fake", null, "s", item: 12);
        ChatLog thread = a.Store.StartThread(a.Root, "Fake", null, "s", item: 12, anchor: "n1124");
        thread.Prompt("what now");
        thread.Rename("the retry thread");
        DateTime written = new(2026, 12, 10, 8, 30, 0, DateTimeKind.Local);
        File.SetLastWriteTime(a.FileOf(thread.Id), written);

        Assert.True(IndexDb.Of(a.Root)!.IndexChats(a.Chats, null, null, null));   // the index is built from the files

        ChatRow[] rows = [.. ChatIndex.Rows(a.Root).OrderBy(r => r.No)];
        Assert.Equal([old, feed.Id, thread.Id], rows.Select(r => r.Id));
        Assert.Equal([1, 2, 3], rows.Select(r => r.No));
        Assert.Equal(["chat-1", "Pay the invoice-feed", "the retry thread"], rows.Select(r => r.Name));
        Assert.Equal([null, 12, 12], rows.Select(r => r.Item));
        Assert.Equal([null, null, "thread-2"], rows.Select(r => r.Thread));
        Assert.Equal([null, null, "n1124"], rows.Select(r => r.Anchor));
        Assert.True((rows[2].LastActive!.Value - written).Duration() < TimeSpan.FromSeconds(1), rows[2].LastActive.ToString());
        ChatSummary listed = ChatIndex.Chats(a.Root, a.Store).Single(c => c.Id == thread.Id);
        Assert.Equal(("c3", "the retry thread", 12, "thread-2", "n1124"), (listed.Label, listed.Name, listed.Item, listed.Thread, listed.Anchor));

        // a rename lands in the index when the chat is indexed again
        a.Store.Rename(a.Root, thread.Id, "renamed again");
        IndexDb.Of(a.Root)!.IndexChats(a.Chats, [thread.Id], null, null);
        Assert.Equal("renamed again", ChatIndex.Rows(a.Root).Single(r => r.Id == thread.Id).Name);
        IndexDb.Release(a.Root);
    }

    [Fact(DisplayName = "An index made before chats had numbers and names gets them from the files")]
    public void AnIndexOfBeforeIsFilledFromTheFiles()
    {
        Computer a = NewComputer("a");
        ItemsCache.UseIndex(Path.Combine(temp, "index"));
        ChatLog log = a.Store.Start(a.Root, "Fake", null, "s", item: 12);
        log.Prompt("hello");
        Assert.True(IndexDb.Of(a.Root)!.IndexChats(a.Chats, null, null, null));
        string db = IndexDb.PathFor(Path.Combine(temp, "index"), a.Root);
        IndexDb.Release(a.Root);
        using (SqliteConnection c = new($"Data Source={db};Pooling=False"))
        {   // as version 5 left it: the chats table without the identity columns
            c.Open();
            using SqliteCommand cmd = c.CreateCommand();
            cmd.CommandText = "ALTER TABLE chats DROP COLUMN num; ALTER TABLE chats DROP COLUMN name; ALTER TABLE chats DROP COLUMN work_item; ALTER TABLE chats DROP COLUMN thread; ALTER TABLE chats DROP COLUMN anchor; ALTER TABLE chats DROP COLUMN last_at; PRAGMA user_version = 5;";
            cmd.ExecuteNonQuery();
        }

        Assert.True(IndexDb.Of(a.Root)!.IndexChats(a.Chats, null, null, null));   // opened again: the columns are added and the chats read again

        ChatRow row = Assert.Single(ChatIndex.Rows(a.Root));
        Assert.Equal((1, "Pay the invoice-feed", 12), (row.No, row.Name, row.Item));
        Assert.Equal(1, row.Prompts);
        IndexDb.Release(a.Root);
    }

    [Fact(DisplayName = "The chats list shows each chat's number beside its name, not its first prompt")]
    public async Task TheChatsListShowsNumberAndName()
    {
        using DemoRepo repo = new();
        BoardStorageSettings settings = new(Path.Combine(temp, "ui-data"), StorageProviders.Builtin);
        ChatStore store = StoreOn(settings);
        ChatLog free = store.Start(repo.Path, "Fake", null, "s1");
        free.Prompt("Please fix the sync bug in the board");
        free.End("end_turn", null);
        ChatLog feed = store.Start(repo.Path, "Fake", null, "s2", item: 12);
        feed.Prompt("what is left to do here");
        feed.End("end_turn", null);
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        await using BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<UiService>();
        ctx.Services.AddRadzenComponents();
        ctx.Services.AddSingleton(new SettingsStore(Path.Combine(temp, "ui-settings.json")));
        ctx.Services.AddSingleton<Workspace>();
        ctx.Services.AddSingleton(chat);
        ctx.Services.AddSingleton(store);
        Workspace workspace = ctx.Services.GetRequiredService<Workspace>();
        Assert.True(workspace.Open(repo.Path).Success);
        await workspace.Opened.WaitAsync(TimeSpan.FromSeconds(20));

        IRenderedComponent<ChatList> list = ctx.Render<ChatList>();

        list.WaitForAssertion(() => Assert.Equal(2, list.FindAll(".ov-chats .ov-chat").Count), TimeSpan.FromSeconds(20));
        var rows = list.FindAll(".ov-chats .ov-chat");   // newest first
        Assert.Equal("c2", rows[0].QuerySelector(".ov-no")!.TextContent);
        Assert.Contains("-feed", rows[0].QuerySelector(".ov-text")!.TextContent);
        Assert.Equal("c1", rows[1].QuerySelector(".ov-no")!.TextContent);
        Assert.Equal("chat-1", rows[1].QuerySelector(".ov-text")!.TextContent);
        Assert.DoesNotContain("Please fix the sync bug", rows[1].TextContent);   // the first prompt is only the hover hint
        Assert.Contains("Please fix the sync bug", rows[1].GetAttribute("title"));
    }
}
