using System.Text.Json.Nodes;
using AngleSharp.Dom;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Notes;
using Notes.PublicDTOs;
using OpenSpecStore;
using Radzen;
using TaskManager.Agents;
using TaskManager.AppState;
using TaskManager.Components.Chat;
using TaskManager.Tests.Fakes;
using WorkItems.PublicDTOs;

namespace TaskManager.Tests;

/// <summary>
/// #wi247 C7: the chat's input pane, bottom bar and Settings popover, and turning a reply into a note. Rendered with bUnit against the scripted fake agent;
/// every board is a temporary demo repository and every settings file a temporary one (never the app's own folder).
/// </summary>
public sealed class SendingAndKeepingAnswersTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private readonly DemoRepo repo = new();
    private readonly string temp = Directory.CreateTempSubdirectory("rtm-c7-").FullName;
    private string AppSettings => Path.Combine(temp, "settings.json");
    private string ChatSettingsFile => Path.Combine(temp, "chat-settings.json");

    public void Dispose()
    {
        repo.Dispose();
        try { Directory.Delete(temp, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private BunitContext NewContext(ChatSession chat, BoardBridge? bridge = null)
    {
        BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton(new UiService { ToastLifetime = Timeout.InfiniteTimeSpan });
        ctx.Services.AddRadzenComponents();
        ctx.Services.AddSingleton(new SettingsStore(AppSettings));
        ctx.Services.AddSingleton<Workspace>();
        ctx.Services.AddSingleton(chat);
        if (bridge is not null) ctx.Services.AddSingleton(bridge);
        return ctx;   // the project is passed as Root: the workspace's open project is the process's, which other tests change
    }

    private static IElement[] MenuItems(IRenderedComponent<ChatBottomBar> bar, string label) => [.. bar.FindAll($"[role=menu][aria-label='{label}'] [role=menuitem]")];

    [Fact(DisplayName = "Model and mode lists come from the agent's config options")]
    public async Task ModelAndModeFromConfigOptions()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent) { SettingsPath = ChatSettingsFile };
        await using BunitContext ctx = NewContext(chat);
        IRenderedComponent<ChatBottomBar> bar = ctx.Render<ChatBottomBar>(p => p.Add(c => c.Root, repo.Path));

        // before the agent has started there is nothing to list: no list of our own
        Assert.True(bar.Find("button.chat-model").HasAttribute("disabled"));
        Assert.True(bar.Find("button.chat-mode").HasAttribute("disabled"));

        await chat.SendAsync("hello", repo.Path).WaitAsync(Wait);
        bar.WaitForAssertion(() => Assert.False(bar.Find("button.chat-model").HasAttribute("disabled")), Wait);

        // the model button lists the model option's values, as the agent named them, and shows the current one
        Assert.Contains("Default (recommended)", bar.Find("button.chat-model").TextContent);
        await bar.InvokeAsync(() => bar.Find("button.chat-model").Click());
        Assert.Equal(["Default (recommended)", "Opus", "Haiku"], MenuItems(bar, "Model").Select(i => i.QuerySelector(".choice-name")!.TextContent.Trim()));
        await bar.InvokeAsync(() => MenuItems(bar, "Model")[1].Click());
        JsonObject set = await Received(agent, "session/set_config_option");
        Assert.Equal(("model", "opus"), ((string?)set["params"]!["configId"], (string?)set["params"]!["value"]));
        bar.WaitForAssertion(() => Assert.Contains("Opus", bar.Find("button.chat-model").TextContent), Wait);

        // the mode button: the mode option's values
        Assert.Contains("Manual", bar.Find("button.chat-mode").TextContent);
        await bar.InvokeAsync(() => bar.Find("button.chat-mode").Click());
        Assert.Equal(["Manual", "Accept edits", "Plan", "Auto"], MenuItems(bar, "Mode").Select(i => i.QuerySelector(".choice-name")!.TextContent.Trim()));
        await bar.InvokeAsync(() => bar.Find(".menu-backdrop").Click());   // closes the menu, choosing nothing

        // a config_option_update redraws them: a value the agent adds shows, and its current value is shown
        JsonArray options = FakeAcpAgent.Options("opus", "plan");
        options[1]!["options"]!.AsArray().Add(new JsonObject { ["value"] = "bypassPermissions", ["name"] = "Bypass permissions" });
        await agent.SendUpdateAsync(new JsonObject { ["sessionUpdate"] = "config_option_update", ["configOptions"] = options });
        bar.WaitForAssertion(() => Assert.Contains("Plan", bar.Find("button.chat-mode").TextContent), Wait);
        await bar.InvokeAsync(() => bar.Find("button.chat-mode").Click());
        Assert.Equal(["Manual", "Accept edits", "Plan", "Auto", "Bypass permissions"], MenuItems(bar, "Mode").Select(i => i.QuerySelector(".choice-name")!.TextContent.Trim()));

        // the model button's tooltip says the context used of its size, and the cost
        await agent.SendUpdateAsync(new JsonObject { ["sessionUpdate"] = "usage_update", ["used"] = 5000, ["size"] = 200000, ["cost"] = new JsonObject { ["amount"] = 0.25, ["currency"] = "USD" } });
        bar.WaitForAssertion(() => Assert.Contains("5,000 of 200,000", bar.Find("button.chat-model").GetAttribute("title")), Wait);
        Assert.Contains("0.25 USD", bar.Find("button.chat-model").GetAttribute("title"));
    }

    private static async Task<JsonObject> Received(FakeAcpAgent agent, string method)
    {
        DateTime until = DateTime.UtcNow + Wait;
        while (DateTime.UtcNow < until)
        {
            if (agent.Received.LastOrDefault(m => (string?)m["method"] == method) is { } m) return m;
            await Task.Delay(20);
        }
        throw new TimeoutException($"The agent never got {method}.");
    }

    /// <summary>A PNG's first bytes: enough to be a picture by name and type.</summary>
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52];

    [Fact(DisplayName = "An image is sent only when the agent accepts images")]
    public async Task ImageOnlyWhenAccepted()
    {
        // an agent that takes no images: the input says why it refuses a pasted picture, and a prompt carrying one is not sent
        await using FakeAcpAgent blind = new("reply") { Image = false };
        await using ChatSession chat = new(blind) { SettingsPath = ChatSettingsFile };
        await chat.SendAsync("hello", repo.Path).WaitAsync(Wait);   // the agent is running: its capabilities are known
        await using (BunitContext ctx = NewContext(chat))
        {
            IRenderedComponent<ChatInput> input = ctx.Render<ChatInput>(p => p.Add(c => c.Root, repo.Path));
            await input.InvokeAsync(() => input.Instance.PastedFile("shot.png", Convert.ToBase64String(Png)));
            Assert.Contains("does not accept images", input.Find(".chat-attach-why").TextContent);
            Assert.Empty(input.FindAll(".chat-chip"));
        }
        PromptAttachment picture = PromptAttachment.FromBytes("shot.png", Png);
        Assert.Contains("does not accept images", chat.Refusal(picture, repo.Path));
        await chat.SendAsync("look at this", repo.Path, [picture]).WaitAsync(Wait);
        Assert.Contains("shot.png", chat.Turns[^1].Error);
        Assert.Single(blind.Received, m => (string?)m["method"] == "session/prompt");   // only the first prompt went out

        // an agent that takes images: the picture is an image block beside the text
        await using FakeAcpAgent seeing = new("reply") { Image = true };
        await using ChatSession other = new(seeing) { SettingsPath = ChatSettingsFile };
        await other.SendAsync("hello", repo.Path).WaitAsync(Wait);
        Assert.Null(other.Refusal(picture, repo.Path));
        await using (BunitContext ctx = NewContext(other))
        {
            IRenderedComponent<ChatInput> input = ctx.Render<ChatInput>(p => p.Add(c => c.Root, repo.Path));
            await input.InvokeAsync(() => input.Instance.PastedFile("shot.png", Convert.ToBase64String(Png)));
            Assert.Contains("shot.png", input.Find(".chat-chip").TextContent);
            Assert.Empty(input.FindAll(".chat-attach-why"));
        }
        await other.SendAsync("look at this", repo.Path, [picture]).WaitAsync(Wait);
        Assert.Null(other.Turns[^1].Error);
        JsonArray content = seeing.Received.Last(m => (string?)m["method"] == "session/prompt")["params"]!["prompt"]!.AsArray();
        Assert.Equal(["text", "image"], content.Select(c => (string?)c!["type"]));
        Assert.Equal("image/png", (string?)content[1]!["mimeType"]);
        Assert.Equal(Convert.ToBase64String(Png), (string?)content[1]!["data"]);
    }

    [Fact(DisplayName = "Turn into note writes a note on the active pane's item, stamped as the agent's")]
    public async Task TurnIntoNoteOnActivePanesItem()
    {
        int item = repo.CreateItem("The item open in the active pane");
        int examined = repo.CreateItem("An item open in the examine panel");
        BoardStorageSettings storage = new(Path.Combine(temp, "data"), StorageProviders.Builtin);
        ChatStore store = new(storage) { Secrets = () => [] };
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store) { SettingsPath = ChatSettingsFile };
        await chat.SendAsync("summarise it", repo.Path).WaitAsync(Wait);
        await using BunitContext ctx = NewContext(chat);
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        string me = ctx.Services.GetRequiredService<Workspace>().Me;
        ui.Panes.Navigate(ui.Panes.Active, $"item/{item}");
        ui.Examine((repo.Path, examined));   // the active pane's item comes first
        IRenderedComponent<ChatStream> column = ctx.Render<ChatStream>(p => p.Add(c => c.Turns, chat.Turns).Add(c => c.Root, repo.Path));

        await column.InvokeAsync(() => column.Find(".bubble.reply").Click());
        Assert.Equal(["Turn into note", "Turn into decision", "Copy"], column.FindAll("[role=menu] [role=menuitem]").Select(i => i.TextContent.Trim()));
        await column.InvokeAsync(() => column.FindAll("[role=menu] [role=menuitem]")[0].Click());

        string reply = string.Concat(FakeAcpAgent.ReplyChunks("summarise it"));
        Note note;
        using (OpenSpecStoreApi.InRepo(repo.Path)) note = Assert.Single(NotesApi.GetAll(), n => n.WorkItemId == item);
        Assert.Contains(reply.Trim(), note.Body);
        Assert.Equal(me, note.By);                          // the owner made it
        Assert.Equal(ChatSession.AgentName, note.AgentBy);  // the words are the agent's, unreviewed
        Assert.True(note.AgentUnreviewed);
        Assert.False(note.IsDecision);
        WorkItemEvent added = Assert.Single(repo.Events(item), e => e.Kind == "note-added");
        Assert.Equal($"chat:{chat.Id}#p1", added.Via);     // the ordinary note-added, linked to the chat and prompt
        Assert.Contains(ui.Toasts, t => t.Text.Contains($"#wi{item}") && t.ActionLabel == "Undo");
        column.Render(p => p.Add(c => c.Turns, chat.Turns));
        Assert.Equal($"→ #n{note.Id}", column.Find(".bubble-note").TextContent.Trim());
        JsonObject line = File.ReadAllLines(Path.Combine(store.Folder(repo.Path), chat.Id + ".jsonl")).Select(l => JsonNode.Parse(l)!.AsObject()).Single(l => (string?)l["k"] == "note");
        Assert.Equal((1, $"n{note.Id}", item), ((int)line["reply"]!, (string?)line["noteId"], (int)line["item"]!));

        // Undo takes it back
        await column.InvokeAsync(() => ui.Toasts.Single(t => t.ActionLabel == "Undo").OnAction!());
        using (OpenSpecStoreApi.InRepo(repo.Path)) Assert.Null(NotesApi.Get(note.Id));
        column.Render(p => p.Add(c => c.Turns, chat.Turns));
        Assert.Empty(column.FindAll(".bubble-note"));

        // with no item in the active pane, the examined item takes it; as a decision
        ui.Panes.Navigate(ui.Panes.Active, "board");
        await column.InvokeAsync(() => column.Find(".bubble.reply").Click());
        await column.InvokeAsync(() => column.FindAll("[role=menu] [role=menuitem]")[1].Click());
        using (OpenSpecStoreApi.InRepo(repo.Path)) Assert.True(Assert.Single(NotesApi.GetAll(), n => n.WorkItemId == examined).IsDecision);
    }

    // Workspace.Me (who "Turn into note" stamps as the owner) is git's user.name in the open repository, else the system user: it must not depend on what another test opened.
    // The two rows run one after the other in this class: each opens a repository, and each must still find none open when it starts.
    [Theory(DisplayName = "A test starts with no repository open, whatever the tests before it opened")]
    [InlineData(1)]
    [InlineData(2)]
    public void NoRepositoryOpenAtStart(int row)
    {
        Assert.Null(GitHistory.GitHistoryApi.RepoRoot);
        Assert.Null(GitHistory.GitHistoryApi.UserName());   // so Me is the system user's name: git is not asked in some other test's folder
        GitHistory.GitHistoryApi.Configure(repo.Path);   // what Workspace.Open does; the next row, and every other class, must not see it
    }

    [Fact(DisplayName = "A board tool switched off in Settings is not passed to the session")]
    public async Task BoardToolOffInSettings()
    {
        int item = repo.CreateItem("Demo item for the allowlist");
        BoardBridge bridge = new();
        await using FakeAcpAgent agent = new("board") { BoardItem = item };
        await using ChatSession chat = new(agent, bridge) { SettingsPath = ChatSettingsFile };
        await using BunitContext ctx = NewContext(chat, bridge);
        IRenderedComponent<ChatSettingsPopover> settings = ctx.Render<ChatSettingsPopover>(p => p.Add(c => c.Root, repo.Path));

        // a checkbox per board tool, all on by default
        IElement[] boxes = [.. settings.FindAll("input[type=checkbox][data-tool]")];
        Assert.Equal(bridge.ToolNames, boxes.Select(b => b.GetAttribute("data-tool")));
        Assert.Contains("board_note", bridge.ToolNames);
        Assert.All(boxes, b => Assert.True(b.HasAttribute("checked")));
        await settings.InvokeAsync(() => settings.Find("input[data-tool='board_note']").Change(false));
        Assert.Equal(["board_note"], ChatSettings.LoadFile(ChatSettingsFile).For(repo.Path).BoardToolsOff);   // kept per project on this computer

        await chat.SendAsync("A note the settings switched off", repo.Path).WaitAsync(Wait);

        JsonObject list = agent.McpAnswers.Single(a => a.Method == "tools/list").Answer;
        string[] listed = [.. list["result"]!["result"]!["tools"]!.AsArray().Select(t => (string)t!["name"]!)];
        Assert.DoesNotContain("board_note", listed);
        Assert.Contains("board_get", listed);
        Assert.Contains("board_note", (string?)agent.McpAnswers.Single(a => a.Method == "tools/call").Answer["result"]!["error"]!["message"]);
        Assert.DoesNotContain(repo.Events(item), e => e.Kind == "note-added");
    }
}
