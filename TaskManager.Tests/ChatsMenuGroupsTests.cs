using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Radzen;
using TaskManager.AppState;
using TaskManager.Agents;
using TaskManager.Components.Chat;
using TaskManager.Tests.Fakes;

namespace TaskManager.Tests;

/// <summary>#wi280 J: the side menu's Chats section groups the stored chats: Feed chats (a work item, no thread), Thread chats (a work item and a thread) and Chats (the rest); each row shows its number and name, newest activity first, an empty group is not drawn.</summary>
public sealed class ChatsMenuGroupsTests : IDisposable
{
    private readonly string temp = Directory.CreateTempSubdirectory("rtm-chats-menu-groups-").FullName;
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(temp, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private ChatStore StoreOn(BoardStorageSettings settings) =>
        new(settings) { Secrets = () => [], Now = () => DateTime.Now, ItemIsOpen = (_, _) => false, EventSay = (_, _, _) => null, ItemTitle = (_, item) => item == 12 ? "Pay the invoice" : null };

    private BoardStorageSettings Settings() => new(Path.Combine(temp, "ui-data"), StorageProviders.Builtin);

    /// <summary>A chat with one answered prompt whose file was last written at <paramref name="active"/>.</summary>
    private static void AddChat(ChatStore store, BoardStorageSettings settings, string root, string prompt, DateTime active, int? item = null, bool thread = false)
    {
        ChatLog log = thread ? store.StartThread(root, "Fake", null, "s", item!.Value, "n1") : store.Start(root, "Fake", null, "s", item: item);
        log.Prompt(prompt);
        log.End("end_turn", null);
        File.SetLastWriteTime(Path.Combine(settings.ChatsFolder(root), log.Id + ".jsonl"), active);
    }

    private async Task<(BunitContext ctx, IRenderedComponent<ChatList> list, ChatSession chat)> Open(DemoRepo repo, ChatStore store, FakeAcpAgent agent)
    {
        ChatSession chat = new(agent, store: store);
        BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<UiService>();
        ctx.Services.AddRadzenComponents();
        ctx.Services.AddSingleton(new SettingsStore(Path.Combine(temp, "ui-settings.json")));
        ctx.Services.AddSingleton<Workspace>();
        ctx.Services.AddSingleton(chat);
        ctx.Services.AddSingleton(store);
        Workspace workspace = ctx.Services.GetRequiredService<Workspace>();
        Assert.True(workspace.Open(repo.Path).Success);
        Assert.True(workspace.Opened.Wait(Wait));
        await Task.CompletedTask;
        return (ctx, ctx.Render<ChatList>(), chat);
    }

    private static string[] Heads(IRenderedComponent<ChatList> list) => [.. list.FindAll(".ov-group-head").Select(h => h.TextContent.Trim())];

    private static string[] Rows(IRenderedComponent<ChatList> list, string group) =>
        [.. list.FindAll($".ov-group[data-group={group}] .ov-chat").Select(r => r.QuerySelector(".ov-no")!.TextContent + " " + r.QuerySelector(".ov-text")!.TextContent)];

    [Fact(DisplayName = "Chats are grouped as Feed chats, Thread chats and Chats, each row with its number and name, newest activity first")]
    public async Task ChatsAreGrouped()
    {
        using DemoRepo repo = new();
        BoardStorageSettings settings = Settings();
        ChatStore store = StoreOn(settings);
        DateTime t = new(2026, 12, 1, 9, 0, 0);
        AddChat(store, settings, repo.Path, "an old free chat", t);                         // c1: created first, active last
        AddChat(store, settings, repo.Path, "the feed of twelve", t.AddHours(2), item: 12);  // c2
        AddChat(store, settings, repo.Path, "branching off", t.AddHours(3), item: 12, thread: true);   // c3
        AddChat(store, settings, repo.Path, "a newer free chat", t.AddHours(1));            // c4: created later, active earlier than c1
        AddChat(store, settings, repo.Path, "the feed of thirteen", t.AddHours(1), item: 13);   // c5: created last, active before c2
        File.SetLastWriteTime(Path.Combine(settings.ChatsFolder(repo.Path), store.List(repo.Path).Single(c => c.No == 1).Id + ".jsonl"), t.AddHours(5));
        await using FakeAcpAgent agent = new("reply");
        (BunitContext ctx, IRenderedComponent<ChatList> list, ChatSession chat) = await Open(repo, store, agent);
        await using (ctx) await using (chat)
        {
            list.WaitForAssertion(() => Assert.Equal(5, list.FindAll(".ov-chats .ov-chat").Count), Wait);

            Assert.Equal(["Feed chats", "Thread chats", "Chats"], Heads(list));
            string[] feed = Rows(list, "feed");
            Assert.Equal(2, feed.Length);
            Assert.Equal("c2 Pay the invoice-feed", feed[0]);   // newest activity first, not newest created
            Assert.StartsWith("c5 ", feed[1]);
            Assert.Equal(["c3 Pay the invoice-feed-thread-2"], Rows(list, "thread"));
            Assert.Equal(["c1 chat-1", "c4 chat-4"], Rows(list, "free"));   // c1 was written to last
        }
    }

    [Fact(DisplayName = "A group with no chat is not drawn")]
    public async Task AnEmptyGroupIsHidden()
    {
        using DemoRepo repo = new();
        BoardStorageSettings settings = Settings();
        ChatStore store = StoreOn(settings);
        AddChat(store, settings, repo.Path, "only a free chat", DateTime.Now.AddHours(-1));
        AddChat(store, settings, repo.Path, "the feed of twelve", DateTime.Now.AddHours(-2), item: 12);
        await using FakeAcpAgent agent = new("reply");
        (BunitContext ctx, IRenderedComponent<ChatList> list, ChatSession chat) = await Open(repo, store, agent);
        await using (ctx) await using (chat)
        {
            list.WaitForAssertion(() => Assert.Equal(2, list.FindAll(".ov-chats .ov-chat").Count), Wait);

            Assert.Equal(["Feed chats", "Chats"], Heads(list));
            Assert.Empty(list.FindAll(".ov-group[data-group=thread]"));
            Assert.Empty(list.FindAll(".ov-empty"));
        }
    }

    [Fact(DisplayName = "A chat picked in a group becomes the pane's chat; a thread chat's hover title is its first prompt")]
    public async Task PickingARowInAGroupStillAdoptsIt()
    {
        using DemoRepo repo = new();
        BoardStorageSettings settings = Settings();
        ChatStore store = StoreOn(settings);
        AddChat(store, settings, repo.Path, "a free chat", DateTime.Now.AddHours(-3));
        AddChat(store, settings, repo.Path, "branching off from the feed", DateTime.Now.AddHours(-1), item: 12, thread: true);
        await using FakeAcpAgent agent = new("reply");
        (BunitContext ctx, IRenderedComponent<ChatList> list, ChatSession chat) = await Open(repo, store, agent);
        await using (ctx) await using (chat)
        {
            list.WaitForAssertion(() => Assert.Equal(2, list.FindAll(".ov-chats .ov-chat").Count), Wait);
            IElement row = list.Find(".ov-group[data-group=thread] .ov-chat");
            Assert.Contains("branching off from the feed", row.GetAttribute("title"));

            await list.InvokeAsync(() => row.ClickAsync(new MouseEventArgs()));

            IElement shown = list.Find(".ov-group[data-group=thread] .ov-chat");
            Assert.Equal("true", shown.GetAttribute("aria-current"));
            Assert.Contains("this chat", shown.TextContent);
            Assert.Null(list.Find(".ov-group[data-group=free] .ov-chat").GetAttribute("aria-current"));
        }
    }
}
