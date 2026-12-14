using Bunit;
using Microsoft.Extensions.DependencyInjection;
using OpenSpecStore;
using Radzen;
using TaskManager.Agents;
using TaskManager.AppState;
using TaskManager.Components;
using TaskManager.Components.Chat;
using TaskManager.Tests.Fakes;
using WorkItems;

namespace TaskManager.Tests;

/// <summary>
/// #wi254 2.20: a page draws again only for news of the projects its workspace has open, and an opening has told the pages everything it wrote by the time <see cref="Workspace.Opened"/> ends.
/// (bUnit tests found an element, then a draw queued by such news replaced its handler before the click: UnknownEventHandlerId.)
/// </summary>
public sealed class RedrawingOnlyForTheOwnProjectTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private readonly DemoRepo mine = new(), other = new();
    private readonly string temp = Directory.CreateTempSubdirectory("rtm-own-").FullName;
    private readonly FakeClock clock = new();   // the workspace's quiet time and the pages' coalescing window pass when the test says

    public void Dispose()
    {
        mine.Dispose();
        other.Dispose();
        try { Directory.Delete(temp, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private readonly List<string> stacks = [];
    private int told, chatChanged;   // the workspace's Changed and the chat's own Changed (the session opened ahead draws the panel too) since the panel was drawn

    private async Task<BunitContext> Panel(ChatSession chat)
    {
        BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<TimeProvider>(clock);
        ctx.Services.AddSingleton<UiService>();
        ctx.Services.AddRadzenComponents();
        ctx.Services.AddSingleton(new SettingsStore(Path.Combine(temp, "settings.json")));
        ctx.Services.AddSingleton<Workspace>();
        ctx.Services.AddSingleton(chat);
        ctx.Services.AddSingleton(new ChatStore(new BoardStorageSettings(Path.Combine(temp, "data"), StorageProviders.Builtin)) { Secrets = () => [] });
        Workspace workspace = ctx.Services.GetRequiredService<Workspace>();
        Assert.True(workspace.Open(mine.Path).Success);
        await workspace.Opened.WaitAsync(Wait);
        workspace.Changed += () => { Interlocked.Increment(ref told); lock (stacks) stacks.Add(Environment.StackTrace); };
        chat.Changed += () => Interlocked.Increment(ref chatChanged);
        chat.Finder.Changed += () => Interlocked.Increment(ref chatChanged);   // what the column shows: the panel draws for it too
        await chat.OpenAsync(mine.Path).WaitAsync(Wait);   // the session the panel would open ahead: opened before it draws, so the chat has no news of its own meanwhile
        IRenderedComponent<ChatPanel> panel = ctx.Render<ChatPanel>();
        await panel.InvokeAsync(() => { });   // what the first draw queued on the renderer has run
        return ctx;
    }

    /// <summary>
    /// After <paramref name="news"/> (if any), the writers have run what it queued and the clock has passed the workspace's quiet time (300 ms) and the pages' coalescing window: the workspace tells its pages
    /// nothing, and the panel draws no more than the chat itself asked (its session opened ahead is the chat's news, not the board's).
    /// </summary>
    private async Task StaysQuiet(string why, Func<Task>? news = null)
    {
        int drawn = RenderCounts.Of<ChatPanel>(), toldBefore = Volatile.Read(ref told), chatBefore = Volatile.Read(ref chatChanged);
        if (news is not null) await news();
        await Quiet.WritersAsync();
        clock.Advance(TimeSpan.FromSeconds(5));   // what a quiet time or a window held back is told now
        await Quiet.WritersAsync();
        Assert.True(Volatile.Read(ref told) == toldBefore, $"{why}: the workspace told its pages {Volatile.Read(ref told) - toldBefore} time(s) " + string.Join(" ===== ", stacks.Skip(toldBefore).Select(t => string.Join(" | ", t.Split('\n').Where(l => l.Contains("TaskManager.") && !l.Contains("Tests.")).Select(l => l.Trim().Split(" in ")[0])))) + " HISTORY " + string.Join(", ", BoardWriter.For(mine.Path).History.Select(h => $"{h.Name}:{h.Seq}:{h.Wrote}")));
        int more = RenderCounts.Of<ChatPanel>() - drawn, asked = Volatile.Read(ref chatChanged) - chatBefore;
        Assert.True(more <= asked, $"{why}: the panel drew {more} more time(s), the chat asked for {asked}");
    }

    [Fact(DisplayName = "An opening tells the pages what it wrote before Opened ends: a page drawn after it is not drawn again")]
    public async Task OpeningIsToldBeforeOpenedEnds()
    {
        mine.CreateItem("An item, so the first reconcile takes the board in");
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent);
        await using BunitContext ctx = await Panel(chat);
        await StaysQuiet("the opening's first reconcile was told after Opened ended");
    }

    [Fact(DisplayName = "A write or a cache landing in a repository the workspace has not open does not draw its pages again")]
    public async Task NewsOfAnotherRepositoryDrawsNothing()
    {
        mine.CreateItem("Mine");
        other.CreateItem("Not open here");
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent);
        await using (BunitContext ctx = await Panel(chat))
        {
            await StaysQuiet("news of a repository this workspace has not open", async () =>
            {
                Assert.True((await BoardWriter.For(other.Path).Do("Write elsewhere", () => WorkItemsApi.Create("Written in the other repository") is var r ? (r.Success, r.Message) : default)).Success);
                using (OpenSpecStoreApi.InRepo(other.Path)) Caches.RaiseLanded();   // a cache of the other repository brought something new
            });

            // the control: the same news of the open project draws the panel again
            int drawn = RenderCounts.Of<ChatPanel>(), toldBefore = Volatile.Read(ref told);
            Assert.True((await BoardWriter.For(mine.Path).Do("Write here", () => WorkItemsApi.Create("Written in the open project") is var r ? (r.Success, r.Message) : default)).Success);
            await Quiet.WritersAsync();
            clock.Advance(TimeSpan.FromSeconds(5));   // the quiet time after the write passes: the pages are told
            await Quiet.WritersAsync();
            await ctx.Renderer.Dispatcher.InvokeAsync(() => { });   // the draw the news queued on the renderer has run
            Assert.True(Volatile.Read(ref told) > toldBefore && RenderCounts.Of<ChatPanel>() > drawn, $"a write in the open project must tell the workspace's pages and draw the panel again (told {Volatile.Read(ref told) - toldBefore} time(s), drew {RenderCounts.Of<ChatPanel>() - drawn} more)");
        }
    }
}
