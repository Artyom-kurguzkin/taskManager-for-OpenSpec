using Bunit;
using Microsoft.Extensions.DependencyInjection;
using OpenSpecStore;
using Radzen;
using TaskManager.Agents;
using TaskManager.AppState;
using TaskManager.Components.Pages;
using WorkItems;
using WorkItems.PublicDTOs;

namespace TaskManager.Tests.Fakes;

/// <summary>
/// #wi280 E and I: what the tests of Add entry's Ask and Run command share: a demo repository, a chat store in a temporary folder, a bUnit context with the window's chats registered, and the work item's feed drawn in it.
/// </summary>
public abstract class FeedChatHarness : IDisposable
{
    protected static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    protected const string Me = "Ann Owner";
    protected readonly DemoRepo repo = new();
    protected readonly string temp = Directory.CreateTempSubdirectory("rtm-feed-ask-").FullName;
    protected readonly ChatStore store;
    /// <summary>When set, the chat store's clock (a test places the lines it writes on a day it names); the real time otherwise.</summary>
    protected DateTime? Clock;

    protected FeedChatHarness()
    {
        BoardStorageSettings settings = new(Path.Combine(temp, "data"), StorageProviders.Builtin);
        store = new ChatStore(settings) { Secrets = () => [], Now = () => Clock ?? DateTime.Now, ItemIsOpen = (_, _) => true, EventSay = (_, _, _) => null, ItemTitle = (_, item) => "Feed item " + item };
    }

    public virtual void Dispose()
    {
        try { IndexDb.Release(repo.Path); } catch (Exception e) when (e is InvalidOperationException) { }
        repo.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(temp, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>A context whose window chat is <paramref name="window"/> and whose chats come from <paramref name="sessions"/>.</summary>
    protected BunitContext NewContext(ChatSession window, ChatSessions sessions, IAgentLauncher? launcher = null)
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
        ctx.Services.AddSingleton(window);
        ctx.Services.AddSingleton(sessions);
        if (launcher is not null) ctx.Services.AddSingleton(launcher);   // the chat's input builds its sandbox when it opens: the app registers its launcher
        Workspace workspace = ctx.Services.GetRequiredService<Workspace>();
        Assert.True(workspace.Open(repo.Path).Success);
        Assert.True(workspace.Opened.Wait(Wait), "opening did not finish on the pool");
        return ctx;
    }

    /// <summary>The feed of <paramref name="item"/>, drawn, with who: everyone.</summary>
    protected async Task<IRenderedComponent<Worklog>> Feed(BunitContext ctx, int item)
    {
        WorkItem shown;
        using (OpenSpecStoreApi.InRepo(repo.Path)) shown = WorkItemsApi.Get(item)!;
        IRenderedComponent<Worklog> feed = ctx.Render<Worklog>(p => p.Add(c => c.Item, shown).Add(c => c.Root, repo.Path));
        feed.WaitForElement(".wk-desc", Wait);
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        await feed.InvokeAsync(() => ui.FilterWorklog(ui.WorklogFilter with { Who = "all" }));
        return feed;
    }

    /// <summary>The chat rows the feed shows now, newest first, by their kind.</summary>
    protected static string[] ChatKinds(IRenderedComponent<Worklog> feed) => [.. feed.FindAll("article.wk-chat").Select(e => e.GetAttribute("data-kind")!)];

    /// <summary>Add entry's menu of the day (Shift-click on today's date), opened.</summary>
    protected static async Task OpenDayMenu(IRenderedComponent<Worklog> feed)
    {
        await feed.InvokeAsync(() => feed.Find(".wk-date").Click(new Microsoft.AspNetCore.Components.Web.MouseEventArgs { ShiftKey = true }));
        feed.WaitForElement(".wk-day-menu [role=menuitem]", Wait);
    }

    /// <summary>Picks an entry of the day menu by its letter, as the keyboard does.</summary>
    protected static async Task PickByLetter(IRenderedComponent<Worklog> feed, string letter)
    {
        await OpenDayMenu(feed);
        await feed.InvokeAsync(() => feed.Find(".wk-day-menu [role=menuitem][tabindex='0']").KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = letter }));
    }
}
