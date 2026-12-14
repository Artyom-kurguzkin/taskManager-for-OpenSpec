using AngleSharp.Dom;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using OpenSpecStore;
using Radzen;
using TaskManager.Agents;
using TaskManager.AppState;
using TaskManager.Components.Pages;
using TaskManager.Tests.Fakes;
using WorkItems;
using WorkItems.PublicDTOs;

namespace TaskManager.Tests;

/// <summary>
/// #wi280 G: the feed has the chat column's strip in place of its scrollbar: a thin thumb, and, only under "who: everyone", one dot per entry the owner created (notes, asks, ...; not the agent's, not a line the app
/// injected), coloured with that kind's colour. A dot names its time and head and scrolls the feed to its entry; a click on the strip off a dot opens the side menu's Worklog filter. Everything in temporary folders.
/// </summary>
public sealed class FeedStripTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private const string Me = "Ann Owner";
    private readonly DemoRepo repo = new();
    private readonly string temp = Directory.CreateTempSubdirectory("rtm-feed-strip-").FullName;
    private DateTime clock = new(2026, 12, 10, 9, 10, 0);
    private readonly ChatStore store;

    public FeedStripTests()
    {
        BoardStorageSettings settings = new(Path.Combine(temp, "data"), StorageProviders.Builtin);
        store = new ChatStore(settings) { Secrets = () => [], Now = () => clock, ItemIsOpen = (_, _) => true, EventSay = (_, _, _) => null, ItemTitle = (_, item) => "Feed item " + item };
    }

    public void Dispose()
    {
        try { IndexDb.Release(repo.Path); } catch (Exception e) when (e is InvalidOperationException) { }
        repo.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(temp, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private DateTime At(int hour, int minute) => new(2026, 12, 10, hour, minute, 0);

    private BunitContext NewContext()
    {
        BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<UiService>();
        ctx.Services.AddRadzenComponents();
        SettingsStore settings = new(Path.Combine(temp, "settings.json"));
        settings.Update(s => s with { Name = Me });
        ctx.Services.AddSingleton(settings);
        ctx.Services.AddSingleton<Workspace>();
        ctx.Services.AddSingleton(store);
        Workspace workspace = ctx.Services.GetRequiredService<Workspace>();
        Assert.True(workspace.Open(repo.Path).Success);
        Assert.True(workspace.Opened.Wait(Wait), "opening did not finish on the pool");
        return ctx;
    }

    private async Task<IRenderedComponent<Worklog>> Feed(BunitContext ctx, int item, bool everyone = true)
    {
        WorkItem shown;
        using (OpenSpecStoreApi.InRepo(repo.Path)) shown = WorkItemsApi.Get(item)!;
        IRenderedComponent<Worklog> feed = ctx.Render<Worklog>(p => p.Add(c => c.Item, shown).Add(c => c.Root, repo.Path));
        feed.WaitForElement(".wk-desc", Wait);
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        if (everyone) await feed.InvokeAsync(() => ui.FilterWorklog(ui.WorklogFilter with { Who = "all" }));
        return feed;
    }

    private void WriteNote(int item, int id, string title, DateTime created, string by, string? kind = null)
    {
        using IDisposable inRepo = OpenSpecStoreApi.InRepo(repo.Path);
        string folder = Path.Combine(WorkItemsApi.Get(item)!.Path, "notes");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, $"n{id}.md"), $"---\nid: {id}\nby: {by}\ncreated: {created:yyyy-MM-ddTHH:mm:ss}\n{(kind is null ? "" : "kind: " + kind + "\n")}---\n# {title}\n\nThe text of {title}.\n");
    }

    /// <summary>An owner's note (09:00), an owner's decision (09:05), an agent's note (09:06), and a chat: an injected line, an ask (09:10), its reply and a command, and a thread.</summary>
    private void Entries(int item)
    {
        WriteNote(item, 9001, "My note", At(9, 0), Me);
        WriteNote(item, 9002, "My decision", At(9, 5), Me, "decision");
        WriteNote(item, 9003, "Agent note", At(9, 6), "Claude wi9");
        clock = At(9, 10);
        ChatLog log = store.Start(repo.Path, "Fake", null, "s", item: item);
        log.Prompt("a line the app wrote", injected: true);
        log.Prompt("my ask");
        log.Reply("an answer", At(9, 11));
        log.Tool("t1", "git status", "execute", "completed", [], "clean", At(9, 12));
        log.End("end_turn", null);
        clock = At(9, 30);
        store.StartThread(repo.Path, "Fake", null, "th", item, "n9001");
    }

    private static string[] DotKeys(IRenderedComponent<Worklog> feed) => [.. feed.FindAll(".prompt-strip .strip-dot").Select(d => d.GetAttribute("data-entry")!)];

    private static string KeyOf(IRenderedComponent<Worklog> feed, string kind, string containing) =>
        feed.FindAll($"article.wk-chat[data-kind={kind}]").First(e => e.TextContent.Contains(containing)).GetAttribute("data-chat-key")!;

    [Fact(DisplayName = "The feed has the chat's strip with its thumb in place of its scrollbar, and asks chat.js to place it")]
    public async Task TheFeedHasTheStrip()
    {
        int item = repo.CreateItem("Item");
        await using BunitContext ctx = NewContext();

        IRenderedComponent<Worklog> feed = await Feed(ctx, item, everyone: false);

        IElement strip = feed.Find(".prompt-strip");
        Assert.Contains("feed-strip", strip.ClassList);
        Assert.NotNull(strip.QuerySelector(".strip-thumb"));
        Assert.Contains(ctx.JSInterop.Invocations, i => i.Identifier == "rtmChat.feedStrip");
    }

    [Fact(DisplayName = "Under who: everyone there is one dot for each entry the owner created, and none for the agent's rows or the lines the app injected")]
    public async Task DotsMarkTheOwnersEntries()
    {
        int item = repo.CreateItem("Item");
        Entries(item);
        await using BunitContext ctx = NewContext();

        IRenderedComponent<Worklog> feed = await Feed(ctx, item);

        string[] keys = DotKeys(feed);
        Assert.Contains("n9001", keys);
        Assert.Contains("n9002", keys);
        Assert.Contains(KeyOf(feed, "ask", "my ask"), keys);
        Assert.DoesNotContain("n9003", keys);   // the agent's note
        Assert.DoesNotContain(KeyOf(feed, "reply", "an answer"), keys);
        Assert.DoesNotContain(KeyOf(feed, "command", "git status"), keys);
        Assert.DoesNotContain(KeyOf(feed, "injected", "a line the app wrote"), keys);
        Assert.DoesNotContain(KeyOf(feed, "thread", "thread"), keys);
        Assert.Equal(keys.Length, keys.Distinct().Count());
    }

    [Fact(DisplayName = "A dot is coloured with its entry's kind colour and names its time and head; it points at an entry of the feed")]
    public async Task DotsAreColouredAndNamed()
    {
        int item = repo.CreateItem("Item");
        Entries(item);
        await using BunitContext ctx = NewContext();

        IRenderedComponent<Worklog> feed = await Feed(ctx, item);

        IElement note = feed.Find(".strip-dot[data-entry='n9001']");
        IElement decision = feed.Find(".strip-dot[data-entry='n9002']");
        IElement ask = feed.Find($".strip-dot[data-entry='{KeyOf(feed, "ask", "my ask")}']");
        Assert.Contains("kind-notes", note.ClassList);
        Assert.Contains("kind-decisions", decision.ClassList);
        Assert.Contains("kind-asks", ask.ClassList);
        Assert.Contains("09:00", note.GetAttribute("data-hint"));
        Assert.Contains("My note", note.GetAttribute("data-hint"));
        Assert.Contains("my ask", ask.GetAttribute("data-hint"));
        Assert.Contains("09:10", ask.GetAttribute("data-hint"));
        Assert.All(DotKeys(feed), key => Assert.NotEmpty(feed.FindAll($"article[data-entry='{key}']")));   // each dot's entry is drawn in the feed
    }

    [Fact(DisplayName = "With who set to one person there are no dots, and a filter that hides a kind takes its dots away")]
    public async Task DotsFollowTheFilter()
    {
        int item = repo.CreateItem("Item");
        Entries(item);
        await using BunitContext ctx = NewContext();
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);
        Assert.NotEmpty(DotKeys(feed));

        await feed.InvokeAsync(() => ui.ClickWorklogKind("Asks"));   // only asks show
        Assert.Equal([KeyOf(feed, "ask", "my ask")], DotKeys(feed));
        await feed.InvokeAsync(() => ui.FilterWorklog(ui.WorklogFilter.ShowAllKinds()));

        await feed.InvokeAsync(() => ui.FilterWorklog(ui.WorklogFilter with { Who = Me }));
        Assert.Empty(DotKeys(feed));   // only the owner's rows show: the dots would say nothing
        Assert.NotNull(feed.Find(".prompt-strip .strip-thumb"));   // the strip stays, as the feed's scrollbar
        await feed.InvokeAsync(() => ui.FilterWorklog(ui.WorklogFilter with { Who = "Claude wi9" }));
        Assert.Empty(DotKeys(feed));
    }

    [Fact(DisplayName = "A click on a dot scrolls the feed to its entry and opens nothing else")]
    public async Task ADotScrollsToItsEntry()
    {
        int item = repo.CreateItem("Item");
        Entries(item);
        await using BunitContext ctx = NewContext();
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        int asked = 0;
        ui.WorklogFilterAsked += () => asked++;
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);

        await feed.InvokeAsync(() => feed.Find(".strip-dot[data-entry='n9001']").Click());

        JSRuntimeInvocation jump = Assert.Single(ctx.JSInterop.Invocations, i => i.Identifier == "rtmChat.feedJump");
        Assert.Equal("n9001", jump.Arguments[1]);
        Assert.Equal(0, asked);   // the click stayed on the dot
        Assert.False(ui.MenuExpanded);
    }

    [Fact(DisplayName = "A click on the strip off a dot opens the side menu's Worklog filter")]
    public async Task TheStripOpensTheFilter()
    {
        int item = repo.CreateItem("Item");
        Entries(item);
        await using BunitContext ctx = NewContext();
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        int asked = 0;
        ui.WorklogFilterAsked += () => asked++;
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);
        Assert.False(ui.MenuExpanded);

        await feed.InvokeAsync(() => feed.Find(".prompt-strip").Click());

        Assert.Equal(1, asked);
        Assert.True(ui.MenuExpanded);   // a collapsed menu opens
        await feed.InvokeAsync(() => feed.Find(".prompt-strip").Click());   // open already: it stays, and takes the focus again
        Assert.Equal(2, asked);
        Assert.True(ui.MenuExpanded);
    }
}
