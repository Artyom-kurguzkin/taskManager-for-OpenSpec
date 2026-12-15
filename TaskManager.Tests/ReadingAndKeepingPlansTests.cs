using Bunit;
using OpenSpecStore;
using TaskManager.Agents;
using TaskManager.Components.Pages;
using TaskManager.Tests.Fakes;
using WorkItems;

namespace TaskManager.Tests;

/// <summary>
/// #wi255 1.33 (owner #n1163): a plan the agent asks to approve reads as markdown in the feed, not as monospaced raw text; approving it writes it to the project's plans folder as
/// &lt;title-slug&gt;-&lt;yyyy-MM-dd&gt;.md (never over a file) and links it to the item whose chat asked: as its plan, or among its docs when it has one. Everything in temporary folders, against the scripted fake agent.
/// </summary>
public sealed class ReadingAndKeepingPlansTests : FeedChatHarness
{
    private static string Today => DateTime.Now.ToString("yyyy-MM-dd");
    private const string Slug = "wi272-keep-the-sign-in-across-restarts";

    private (ChatSession Chat, ChatSessions Sessions, FakeAcpAgent Agent) Chat(int item, Func<string, string>? plans = null)
    {
        FakeAcpAgent agent = new("plan");
        ChatSession chat = new(agent, store: store) { PlansDir = plans };
        ChatSessions sessions = new(chat, null);
        sessions.ForFeed(item);   // the item's feed-chat: this session
        return (chat, sessions, agent);
    }

    private static async Task Approve(ChatSession chat, string repoPath, string option = "exit-plan-default")
    {
        Task send = chat.SendAsync("plan it", repoPath);
        PermissionPart ask = await ChatTurns.WaitingPermissionAsync(chat);
        await chat.AnswerAsync(ask, option);
        await send.WaitAsync(Wait);
    }

    private string Plan(int item) { using (OpenSpecStoreApi.InRepo(repo.Path)) return WorkItemsApi.Get(item)!.Plan ?? ""; }
    private IReadOnlyList<string> Docs(int item) { using (OpenSpecStoreApi.InRepo(repo.Path)) return WorkItemsApi.Get(item)!.Docs ?? []; }

    [Fact(DisplayName = "The slug of a plan's file comes from its first heading: lower case words joined by dashes, never empty")]
    public void SlugFromTheFirstHeading()
    {
        Assert.Equal("Keep the sign-in", PlanFiles.TitleOf("Some intro\n\n# **Keep** the `sign-in`\n## Later"));
        Assert.Equal(Slug, PlanFiles.Slug(PlanFiles.TitleOf(FakeAcpAgent.PlanText)));
        Assert.Equal("plan", PlanFiles.Slug("  ?!  "));
        Assert.True(PlanFiles.Slug(new string('a', 40) + " " + new string('b', 40)).Length <= 60);
    }

    [Fact(DisplayName = "EnterPlanMode is no plan: its switch_mode output is not drawn or kept as one, ExitPlanMode's is")]
    public void EnterPlanModeIsNoPlan()
    {
        Assert.False(PlanFiles.IsPlanTool("switch_mode", "EnterPlanMode", "EnterPlanMode"));
        Assert.False(PlanFiles.IsPlanTool("switch_mode", null, "EnterPlanMode"));   // a stored feed row: no tool name, its title
        Assert.True(PlanFiles.IsPlanTool("switch_mode", "ExitPlanMode", "Approve Plan"));
        Assert.True(PlanFiles.IsPlanTool("switch_mode", null, "Approve Plan"));
    }

    [Fact(DisplayName = "A plan waiting for approval shows in the feed as markdown (headings, emphasis, lists), not as monospaced raw text")]
    public async Task ThePlanReadsAsMarkdown()
    {
        int item = repo.CreateItem("Item");
        (ChatSession chat, ChatSessions sessions, FakeAcpAgent agent) = Chat(item);
        await using ChatSession c = chat; await using FakeAcpAgent a = agent;
        await using BunitContext ctx = NewContext(chat, sessions);
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);

        Task send = chat.SendAsync("plan it", repo.Path);
        await ChatTurns.WaitingPermissionAsync(chat);

        feed.WaitForAssertion(() =>
        {
            AngleSharp.Dom.IElement command = feed.Find("article.wk-chat[data-kind=command]");
            Assert.Equal("Context", command.QuerySelector(".tool-plan h2")!.TextContent.Trim());
            Assert.Equal("only in memory", command.QuerySelector(".tool-plan strong")!.TextContent);
            Assert.Equal(2, command.QuerySelectorAll(".tool-plan li").Length);
            Assert.Null(command.QuerySelector("pre.tool-cmd"));   // no raw monospaced text of the plan
            Assert.Equal(4, feed.FindAll("article.wk-chat[data-kind=permission] .perm-option").Count);
        }, Wait);
        await chat.CancelAsync();
        await send.WaitAsync(Wait);
    }

    [Fact(DisplayName = "Approving a plan writes it to the plans folder as <title-slug>-<date>.md and links it as the item's plan")]
    public async Task ApprovalWritesAndLinksThePlan()
    {
        int item = repo.CreateItem("Item");
        (ChatSession chat, _, FakeAcpAgent agent) = Chat(item, _ => "DevResources/plans");
        await using ChatSession c = chat; await using FakeAcpAgent a = agent;

        await Approve(chat, repo.Path);

        string path = $"DevResources/plans/{Slug}-{Today}.md";
        Assert.Equal(path, chat.SavedPlan);
        Assert.Equal(FakeAcpAgent.PlanText + "\n", File.ReadAllText(Path.Combine(repo.Path, path)).Replace("\r\n", "\n"));
        Assert.Equal(path, Plan(item));
        Assert.Empty(Docs(item));
        Assert.Contains(repo.Events(item), e => e.Kind == "plan-linked" && e.Text == path);
    }

    [Fact(DisplayName = "Any of the Yes options approves: the plan is kept, in the folder the project's config names")]
    public async Task EveryYesOptionKeepsThePlan()
    {
        int item = repo.CreateItem("Item");
        (ChatSession chat, _, FakeAcpAgent agent) = Chat(item, _ => "notes/my-plans");
        await using ChatSession c = chat; await using FakeAcpAgent a = agent;

        await Approve(chat, repo.Path, "exit-plan-auto");

        Assert.Equal($"notes/my-plans/{Slug}-{Today}.md", Plan(item));
        Assert.True(File.Exists(Path.Combine(repo.Path, "notes", "my-plans", $"{Slug}-{Today}.md")));
    }

    [Fact(DisplayName = "No, keep planning writes nothing and links nothing")]
    public async Task RejectingKeepsNothing()
    {
        int item = repo.CreateItem("Item");
        (ChatSession chat, _, FakeAcpAgent agent) = Chat(item, _ => "DevResources/plans");
        await using ChatSession c = chat; await using FakeAcpAgent a = agent;

        await Approve(chat, repo.Path, "reject");

        Assert.Null(chat.SavedPlan);
        Assert.False(Directory.Exists(Path.Combine(repo.Path, "DevResources")));
        Assert.Equal("", Plan(item));
    }

    [Fact(DisplayName = "An item that has a plan already gets the approved one among its docs, and its plan stays")]
    public async Task AnItemWithAPlanGetsDocs()
    {
        int item = repo.CreateItem("Item");
        using (OpenSpecStoreApi.InRepo(repo.Path)) Assert.True(WorkItemsApi.SetPlan(item, "DevResources/plans/old-2026-01-01.md").Success);
        (ChatSession chat, _, FakeAcpAgent agent) = Chat(item, _ => "DevResources/plans");
        await using ChatSession c = chat; await using FakeAcpAgent a = agent;

        await Approve(chat, repo.Path);

        Assert.Equal("DevResources/plans/old-2026-01-01.md", Plan(item));
        Assert.Equal([$"DevResources/plans/{Slug}-{Today}.md"], Docs(item));
    }

    [Fact(DisplayName = "A plan approved again the same day never overwrites the first: the second is -2")]
    public async Task NeverOverwrites()
    {
        int item = repo.CreateItem("Item");
        (ChatSession chat, _, FakeAcpAgent agent) = Chat(item, _ => "DevResources/plans");
        await using ChatSession c = chat; await using FakeAcpAgent a = agent;

        await Approve(chat, repo.Path);
        string first = Path.Combine(repo.Path, "DevResources", "plans", $"{Slug}-{Today}.md");
        File.WriteAllText(first, "edited by hand");
        await Approve(chat, repo.Path);

        Assert.Equal("edited by hand", File.ReadAllText(first));
        Assert.Equal($"DevResources/plans/{Slug}-{Today}-2.md", chat.SavedPlan);
        Assert.Equal(FakeAcpAgent.PlanText + "\n", File.ReadAllText(Path.Combine(repo.Path, "DevResources", "plans", $"{Slug}-{Today}-2.md")).Replace("\r\n", "\n"));
    }
}
