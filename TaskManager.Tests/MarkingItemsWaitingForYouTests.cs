using System.Text.Json.Nodes;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using TaskManager.Agents;
using TaskManager.AppState;
using TaskManager.Components.Pages;
using TaskManager.Tests.Fakes;
using WorkItems.PublicDTOs;

namespace TaskManager.Tests;

/// <summary>
/// #wi255 1.34 (owner #n1166): a work item whose chat waits on the owner (a permission to answer, a plan to approve) wears a second, red dot beside its dot on the board's cards, the list's rows and the calendar's rows, from one
/// set; it goes when the request is answered or the chat ends.
/// </summary>
public sealed class MarkingItemsWaitingForYouTests : FeedChatHarness
{
    private (ChatSession Chat, ChatSessions Sessions, FakeAcpAgent Agent) Chat(int item, string script = "permission")
    {
        FakeAcpAgent agent = new(script);
        ChatSession chat = new(agent, store: store);
        ChatSessions sessions = new(chat, null);
        sessions.ForFeed(item);
        return (chat, sessions, agent);
    }

    private IRenderedComponent<BoardPage> Board(BunitContext ctx, string view)
    {
        SettingsStore settings = ctx.Services.GetRequiredService<SettingsStore>();
        settings.SaveBoard(repo.Path, settings.Board(repo.Path) with { View = view, ListGroupBy = "status", ListSwimlane = BoardModel.NoSwimlane, CalendarItemsOpen = true });   // the calendar's items column open: folded, it shows no dots (#wi256 1.3)
        return ctx.Render<BoardPage>();
    }

    private static string Dot(string view, int id) => view switch
    {
        "board" => $"article.card[data-id='{id}'] .wait-dot",
        "list" => $"tr[data-id='{id}'] .wait-dot",
        _ => $".rm-row[data-id='{id}'] .wait-dot",
    };

    private static string Row(string view, int id) => view switch { "board" => $"article.card[data-id='{id}']", "list" => $"tr[data-id='{id}']", _ => $".rm-row[data-id='{id}']" };

    [Theory(DisplayName = "An item whose chat waits for a permission wears a red dot on its card, list row and calendar row, and it goes once answered")]
    [InlineData("board")]
    [InlineData("list")]
    [InlineData("calendar")]
    public async Task TheRedDotFollowsTheWaitingChat(string view)
    {
        int waiting = repo.CreateItem("Waiting item"), other = repo.CreateItem("Other item");
        (ChatSession chat, ChatSessions sessions, FakeAcpAgent agent) = Chat(waiting);
        await using ChatSession c = chat; await using FakeAcpAgent a = agent;
        await using BunitContext ctx = NewContext(chat, sessions);
        IRenderedComponent<BoardPage> page = Board(ctx, view);
        page.WaitForElement(Row(view, other), Wait);
        Assert.Empty(page.FindAll(".wait-dot"));

        Task send = chat.SendAsync("edit the readme", repo.Path);
        PermissionPart ask = await ChatTurns.WaitingPermissionAsync(chat);

        page.WaitForAssertion(() => Assert.Equal("Waiting for your answer", page.Find(Dot(view, waiting)).GetAttribute("data-hint")), Wait);
        Assert.Empty(page.FindAll(Dot(view, other)));   // only the item whose chat waits

        await chat.AnswerAsync(ask, "allow");
        await send.WaitAsync(Wait);
        page.WaitForAssertion(() => Assert.Empty(page.FindAll(".wait-dot")), Wait);
    }

    private static void Git(string dir, params string[] args)
    {
        System.Diagnostics.ProcessStartInfo start = new("git") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string a in args) start.ArgumentList.Add(a);
        using System.Diagnostics.Process p = System.Diagnostics.Process.Start(start)!;
        p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }

    [Theory(DisplayName = "The red dot is the second dot, right after the uncommitted one, in the card, the list row and the calendar row alike")]
    [InlineData("board")]
    [InlineData("list")]
    [InlineData("calendar")]
    public async Task BesideTheUncommittedDot(string view)
    {
        repo.CreateItem("Committed already");
        Git(repo.Path, "init", "-q");
        Git(repo.Path, "add", "-A");
        Git(repo.Path, "-c", "user.name=Test", "-c", "user.email=t@example.com", "commit", "-q", "-m", "first");
        int waiting = repo.CreateItem("Changed and waiting");
        (ChatSession chat, ChatSessions sessions, FakeAcpAgent agent) = Chat(waiting);
        await using ChatSession c = chat; await using FakeAcpAgent a = agent;
        await using BunitContext ctx = NewContext(chat, sessions);
        Task send = chat.SendAsync("edit the readme", repo.Path);
        await ChatTurns.WaitingPermissionAsync(chat);

        IRenderedComponent<BoardPage> page = Board(ctx, view);

        page.WaitForAssertion(() =>
        {
            AngleSharp.Dom.IElement red = page.Find(Dot(view, waiting));
            Assert.Equal("dirty-dot", red.PreviousElementSibling!.ClassName);
        }, Wait);
        await chat.CancelAsync();
        await send.WaitAsync(Wait);
    }

    [Fact(DisplayName = "A plan waiting for approval marks its item, and the item is unmarked once its chat ends")]
    public async Task APlanToApproveMarksTheItemUntilTheChatEnds()
    {
        int item = repo.CreateItem("Planning item");
        (ChatSession chat, ChatSessions sessions, FakeAcpAgent agent) = Chat(item, "plan");
        await using FakeAcpAgent a = agent;
        Assert.Empty(sessions.WaitingItems(repo.Path));

        Task send = chat.SendAsync("plan it", repo.Path);
        await ChatTurns.WaitingPermissionAsync(chat);
        Assert.Equal([item], sessions.WaitingItems(repo.Path));
        Assert.Empty(sessions.WaitingItems(Path.Combine(Path.GetTempPath(), "another-project")));   // another project's items are not this one's

        await chat.DisposeAsync();   // the chat ends with the request open
        await send.WaitAsync(Wait);
        Assert.Empty(sessions.WaitingItems(repo.Path));
        Assert.False(chat.WaitsForOwner);
    }
}
