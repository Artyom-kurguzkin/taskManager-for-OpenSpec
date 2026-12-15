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
/// #wi247 C7: the chat's input pane, bottom bar and Settings page, and turning a reply into a note. Rendered with bUnit against the scripted fake agent;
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

    private BunitContext NewContext(ChatSession chat, BoardBridge? bridge = null, TimeProvider? clock = null)
    {
        BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        if (clock is not null) ctx.Services.AddSingleton<TimeProvider>(clock);   // the tray's close delay runs on it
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
        Assert.Contains("default", bar.Find("button.chat-model").TextContent);   // this agent's "Default (recommended)" names no model: its id shows
        await bar.InvokeAsync(() => bar.Find("button.chat-model").Click());
        Assert.Equal(["default", "Opus", "Haiku"], MenuItems(bar, "Model").Select(i => i.QuerySelector(".choice-name")!.TextContent.Trim()));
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
        bar.WaitForAssertion(() => Assert.Contains("5,000 of 200,000", bar.Find("button.chat-model").GetAttribute("data-hint")), Wait);
        Assert.Contains("0.25 USD", bar.Find("button.chat-model").GetAttribute("data-hint"));
    }

    [Fact(DisplayName = "Model and mode can be picked before the first prompt, on the session opened ahead, and the first prompt runs with the pick")]
    public async Task PickBeforeTheFirstPrompt()
    {
        await using FakeAcpAgent agent = new("reply") { StartHold = new TaskCompletionSource() };
        await using ChatSession chat = new(agent) { SettingsPath = ChatSettingsFile };
        await using BunitContext ctx = NewContext(chat);
        IRenderedComponent<ChatBottomBar> bar = ctx.Render<ChatBottomBar>(p => p.Add(c => c.Root, repo.Path));

        // while the agent starts, the status line says so and the buttons say they are not available yet
        Task opened = chat.OpenAsync(repo.Path);
        bar.WaitForAssertion(() => Assert.Equal(ChatSession.Connecting + "…", bar.Find(".chat-sandbox").TextContent.Trim()), Wait);
        Assert.Equal("model…", bar.Find("button.chat-model").TextContent.Trim());
        Assert.Contains("not available yet", bar.Find("button.chat-model").GetAttribute("data-hint"));
        agent.StartHold.SetResult();
        await opened.WaitAsync(Wait);

        // nothing sent, and model and mode list the agent's values
        bar.WaitForAssertion(() => Assert.False(bar.Find("button.chat-model").HasAttribute("disabled")), Wait);
        Assert.Empty(bar.FindAll(".chat-sandbox"));
        Assert.Empty(chat.Turns);
        await bar.InvokeAsync(() => bar.Find("button.chat-model").Click());
        await bar.InvokeAsync(() => MenuItems(bar, "Model").First(i => i.TextContent.Contains("Haiku")).Click());
        await bar.InvokeAsync(() => bar.Find("button.chat-mode").Click());
        await bar.InvokeAsync(() => MenuItems(bar, "Mode").First(i => i.TextContent.Contains("Plan")).Click());
        bar.WaitForAssertion(() => Assert.Contains("Haiku", bar.Find("button.chat-model").TextContent), Wait);

        await chat.SendAsync("hello", repo.Path).WaitAsync(Wait);

        // the first prompt went on the same session, after the picks: one agent, one initialize, one session/new
        Assert.Null(chat.Turns[0].Error);
        string[] said = [.. agent.Received.Select(m => (string?)m["method"]).OfType<string>()];
        Assert.Equal(["initialize", "session/new", "session/set_config_option", "session/set_config_option", "session/prompt"], said);
        Assert.Equal([("model", "haiku"), ("mode", "plan")], agent.Received.Where(m => (string?)m["method"] == "session/set_config_option").Select(m => ((string?)m["params"]!["configId"], (string?)m["params"]!["value"])));
        Assert.Single(agent.ConnectionsClosed);
        Assert.Contains("Haiku", bar.Find("button.chat-model").TextContent);   // the bar still shows the pick
        Assert.False(chat.CanOpen(repo.Path));   // the chat's session is kept: nothing more to open
    }

    [Fact(DisplayName = "A session that could not be opened ahead says why in the bar, and sending still starts the agent")]
    public async Task OpenAheadFailureLeavesSendWorking()
    {
        await using FakeAcpAgent agent = new("reply") { StartFails = new InvalidOperationException("The sandbox is not available: sbx is not installed.") };
        await using ChatSession chat = new(agent) { SettingsPath = ChatSettingsFile };
        await using BunitContext ctx = NewContext(chat);
        IRenderedComponent<ChatBottomBar> bar = ctx.Render<ChatBottomBar>(p => p.Add(c => c.Root, repo.Path));

        await chat.OpenAsync(repo.Path).WaitAsync(Wait);   // never throws

        bar.WaitForAssertion(() => Assert.Equal("The sandbox is not available: sbx is not installed.", bar.Find(".chat-sandbox.problem").TextContent.Trim()), Wait);
        Assert.True(bar.Find("button.chat-model").HasAttribute("disabled"));
        Assert.Contains("not available", bar.Find("button.chat-model").GetAttribute("data-hint"));
        Assert.False(chat.CanOpen(repo.Path));   // not tried again on its own
        Assert.Empty(agent.ConnectionsClosed);

        agent.StartFails = null;   // the owner fixed it; the first send tries again
        await chat.SendAsync("hello", repo.Path).WaitAsync(Wait);

        Assert.Null(chat.Turns[0].Error);
        Assert.Equal(string.Concat(FakeAcpAgent.ReplyChunks("hello")), chat.Turns[0].Reply);
        bar.WaitForAssertion(() => Assert.Empty(bar.FindAll(".chat-sandbox")), Wait);   // the line gave way to the turn
        Assert.False(bar.Find("button.chat-model").HasAttribute("disabled"));
    }

    /// <summary>The model option as @agentclientprotocol/claude-agent-acp 0.113.0 sent it in session/new (captured; the default value is named "Default (recommended)", its description is the model).</summary>
    private const string RealModelOption = """
        {"id":"model","name":"Model","description":"AI model to use","category":"model","type":"select","currentValue":"default","options":[
         {"value":"default","name":"Default (recommended)","description":"Opus 5.5"},
         {"value":"opus","name":"Opus 5.5","description":"For complex work and everyday tasks"},
         {"value":"claude-fable-5-2","name":"Fable 5.2","description":"For your toughest challenges"},
         {"value":"sonnet","name":"Sonnet 5.5","description":"Most efficient for simpler tasks"},
         {"value":"haiku","name":"Haiku 5.5","description":"Fastest for quick answers"}]}
        """;

    [Fact(DisplayName = "A generic Default (recommended) model is shown as the model the agent says it is, in the bar and in the list")]
    public async Task DefaultModelIsNamed()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent) { SettingsPath = ChatSettingsFile };
        await using BunitContext ctx = NewContext(chat);
        IRenderedComponent<ChatBottomBar> bar = ctx.Render<ChatBottomBar>(p => p.Add(c => c.Root, repo.Path));
        await chat.SendAsync("hello", repo.Path).WaitAsync(Wait);
        bar.WaitForAssertion(() => Assert.False(bar.Find("button.chat-model").HasAttribute("disabled")), Wait);

        await agent.SendUpdateAsync(new JsonObject { ["sessionUpdate"] = "config_option_update", ["configOptions"] = new JsonArray(JsonNode.Parse(RealModelOption)) });
        bar.WaitForAssertion(() => Assert.Equal("Opus 5.5 (default)", bar.Find("button.chat-model").TextContent.Trim()), Wait);
        await bar.InvokeAsync(() => bar.Find("button.chat-model").Click());
        Assert.Equal(["Opus 5.5 (default)", "Opus 5.5", "Fable 5.2", "Sonnet 5.5", "Haiku 5.5"], MenuItems(bar, "Model").Select(i => i.QuerySelector(".choice-name")!.TextContent.Trim()));
        Assert.DoesNotContain("recommended", bar.Markup);
    }

    /// <summary>
    /// The model option claude-agent-acp 0.113.0 sent in session/new on the first session of a new sandbox (captured 2 Dec 2026 inside sbx): the default names only the family, "Sonnet",
    /// and the turn then reported usage_update _meta "_claude/model": "claude-sonnet-5-5".
    /// </summary>
    private const string FirstRunModelOption = """
        {"id":"model","name":"Model","description":"AI model to use","category":"model","type":"select","currentValue":"default","options":[
         {"value":"default","name":"Default (recommended)","description":"Sonnet"},
         {"value":"sonnet","name":"Sonnet 5.5","description":"Sonnet 5.5 · Efficient for routine tasks"},
         {"value":"fable","name":"Fable 5.2","description":"Fable 5.2 · Most capable for your hardest and longest-running tasks"},
         {"value":"opus","name":"Opus 5.5","description":"Opus 5.5 · Best for everyday, complex tasks"},
         {"value":"haiku","name":"Haiku 5.5","description":"Haiku 5.5 · Fastest for quick answers"}]}
        """;

    /// <summary>
    /// The same adapter on a later session of that sandbox (captured the same day, first entries of fourteen): the default's description is "Sonnet 5.5",
    /// while a turn on it reported "_claude/model": "claude-opus-5-5".
    /// </summary>
    private const string LaterModelOption = """
        {"id":"model","name":"Model","description":"AI model to use","category":"model","type":"select","currentValue":"default","options":[
         {"value":"default","name":"Default (recommended)","description":"Sonnet 5.5"},
         {"value":"opus","name":"Opus 5.5","description":"For complex work and everyday tasks"},
         {"value":"fable","name":"Fable 5.2","description":"For your toughest challenges"},
         {"value":"sonnet","name":"Sonnet 5.5","description":"Most efficient for simpler tasks"},
         {"value":"haiku","name":"Haiku 5.5","description":"Fastest for quick answers"},
         {"value":"claude-haiku-4-5-20251001","name":"Haiku 4.5","description":"Fastest for quick answers"},
         {"value":"claude-sonnet-5","name":"Sonnet 5","description":"Efficient for routine tasks"},
         {"value":"claude-opus-5","name":"Opus 5","description":"Best for everyday, complex tasks"}]}
        """;

    [Fact(DisplayName = "The default model is shown by the model the agent's data names, before any prompt and once a turn says which model ran")]
    public async Task DefaultModelNamedFromTheAgentsData()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent) { SettingsPath = ChatSettingsFile };
        await using BunitContext ctx = NewContext(chat);
        IRenderedComponent<ChatBottomBar> bar = ctx.Render<ChatBottomBar>(p => p.Add(c => c.Root, repo.Path));
        await chat.OpenAsync(repo.Path).WaitAsync(Wait);
        string Shown() => bar.Find("button.chat-model").TextContent.Trim();
        async Task Options(string option) => await agent.SendUpdateAsync(new JsonObject { ["sessionUpdate"] = "config_option_update", ["configOptions"] = new JsonArray(JsonNode.Parse(option)) });
        async Task Ran(string model) => await agent.SendUpdateAsync(new JsonObject { ["sessionUpdate"] = "usage_update", ["used"] = 100, ["size"] = 1000, ["_meta"] = new JsonObject { ["_claude/model"] = model } });

        // the captured first run: the family alone names the first model of that family the agent lists; the turn's model agrees
        await Options(FirstRunModelOption);
        bar.WaitForAssertion(() => Assert.Equal("Sonnet 5.5 (default)", Shown()), Wait);
        await bar.InvokeAsync(() => bar.Find("button.chat-model").Click());
        Assert.Equal("Sonnet 5.5 (default)", MenuItems(bar, "Model")[0].QuerySelector(".choice-name")!.TextContent.Trim());
        await bar.InvokeAsync(() => bar.Find(".menu-backdrop").Click());
        await Ran("claude-sonnet-5-5");
        bar.WaitForAssertion(() => Assert.Equal("Sonnet 5.5 (default)", Shown()), Wait);
        await chat.DisposeAsync();

        // the captured later session: the description says Sonnet 5.5 until a turn says it ran Opus 5.5; what ran wins
        await using ChatSession later = new(agent) { SettingsPath = ChatSettingsFile };
        await using BunitContext ctx2 = NewContext(later);
        bar = ctx2.Render<ChatBottomBar>(p => p.Add(c => c.Root, repo.Path));
        await later.OpenAsync(repo.Path).WaitAsync(Wait);
        await Options(LaterModelOption);
        bar.WaitForAssertion(() => Assert.Equal("Sonnet 5.5 (default)", Shown()), Wait);
        await Ran("claude-opus-5-5");
        bar.WaitForAssertion(() => Assert.Equal("Opus 5.5 (default)", Shown()), Wait);
        await Ran("claude-haiku-4-5-20251001");   // a dated id is the choice it is
        bar.WaitForAssertion(() => Assert.Equal("Haiku 4.5 (default)", Shown()), Wait);
        await Ran("claude-nova-1");               // a model that is not among the choices: shown as the agent named it
        bar.WaitForAssertion(() => Assert.Equal("claude-nova-1 (default)", Shown()), Wait);
        await later.DisposeAsync();

        // descriptions in other shapes, before any turn: a choice named anywhere in it (the longest), a model the list lacks, or none at all
        foreach ((string description, string shown) in new[]
        {
            ("Opus 5.5 · Best for everyday, complex tasks", "Opus 5.5 (default)"),
            ("Opus 5.5 with 1M context", "Opus 5.5 (default)"),
            ("Use the default model (currently Opus 5.5)", "Opus 5.5 (default)"),
            ("Opus 6", "Opus 6 (default)"),
            ("Use the default model", "default"),
        })
        {
            await using ChatSession one = new(agent) { SettingsPath = ChatSettingsFile };
            await using BunitContext c3 = NewContext(one);
            bar = c3.Render<ChatBottomBar>(p => p.Add(c => c.Root, repo.Path));
            await one.OpenAsync(repo.Path).WaitAsync(Wait);
            JsonObject option = JsonNode.Parse(LaterModelOption)!.AsObject();
            option["options"]![0]!["description"] = description;
            await Options(option.ToJsonString());
            bar.WaitForAssertion(() => Assert.Equal(shown, Shown()), Wait);
        }
    }

    [Fact(DisplayName = "The model list's keys come from the models' names: picking another model, which marks it current, changes no entry's key")]
    public async Task ModelKeysDoNotFollowTheCurrentChoice()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent) { SettingsPath = ChatSettingsFile };
        await using BunitContext ctx = NewContext(chat);
        IRenderedComponent<ChatBottomBar> bar = ctx.Render<ChatBottomBar>(p => p.Add(c => c.Root, repo.Path));
        await chat.OpenAsync(repo.Path).WaitAsync(Wait);
        async Task Options(string current)
        {
            JsonObject option = JsonNode.Parse(LaterModelOption)!.AsObject();
            option["currentValue"] = current;
            await agent.SendUpdateAsync(new JsonObject { ["sessionUpdate"] = "config_option_update", ["configOptions"] = new JsonArray(option) });
        }
        async Task<Dictionary<string, string?>> Keys()
        {
            await bar.InvokeAsync(() => bar.Find("button.chat-model").Click());
            Dictionary<string, string?> keys = MenuItems(bar, "Model").ToDictionary(i => i.QuerySelector(".choice-name")!.TextContent.Trim(), i => i.GetAttribute("data-key"));
            await bar.InvokeAsync(() => bar.Find(".menu-backdrop").Click());
            return keys;
        }

        await Options("default");
        bar.WaitForAssertion(() => Assert.Equal("Sonnet 5.5 (default)", bar.Find("button.chat-model").TextContent.Trim()), Wait);
        Dictionary<string, string?> before = await Keys();
        Assert.All(before, k => Assert.False(string.IsNullOrEmpty(k.Value), $"{k.Key} has no key"));   // #wi284: letters where they can, a digit only where a number alone tells models apart

        // seen in the running app (14 Dec): with Opus 5 current, its " (current)" was read as a word, and "o" picked Opus 5.5
        await Options("claude-opus-5");
        bar.WaitForAssertion(() => Assert.Equal("Opus 5", bar.Find("button.chat-model").TextContent.Trim()), Wait);
        Assert.Equal(before, await Keys());
    }

    [Fact(DisplayName = "The bar has no separator text to dangle at a wrapped line, and a menu backdrop stands only while its menu is shown")]
    public async Task BarHasNoSeparatorTextAndNoStrayBackdrop()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent) { SettingsPath = ChatSettingsFile };
        await using BunitContext ctx = NewContext(chat);
        IRenderedComponent<ChatBottomBar> bar = ctx.Render<ChatBottomBar>(p => p.Add(c => c.Root, repo.Path));

        // every item after the first is a wrapper, disabled or not: a bare button clips the bar drawn on its left with its own overflow (model and mode lost theirs while disabled)
        void Wrapped()
        {
            IElement[] items = [.. bar.Find(".chat-bar").Children];
            Assert.Equal(4, items.Length);   // #wi255: attachments | model | mode, and #wi280 K: worktree; Settings is the label under them
            Assert.All(items.Skip(1), e => Assert.False(e.ClassList.Contains("chat-bar-btn"), e.OuterHtml));
        }
        Wrapped();
        await chat.SendAsync("hello", repo.Path).WaitAsync(Wait);
        bar.WaitForAssertion(() => Assert.False(bar.Find("button.chat-model").HasAttribute("disabled")), Wait);
        Wrapped();

        // the bars between items are the stylesheet's (one on the left of each item, clipped where a line starts), never a "|" in the markup that could end a line
        Assert.DoesNotContain("|", bar.Find(".chat-bar").TextContent);
        Assert.Empty(bar.FindAll(".chat-bar-sep"));

        // a backdrop swallows the next click, so it exists exactly while a menu or the Settings popover is open: none at rest, one while open, none once closed
        void Check(int backdrops) { Assert.Equal(backdrops, bar.FindAll(".menu-backdrop").Count); Assert.Equal(backdrops, bar.FindAll(".menu-pop").Count); }
        Check(0);
        await bar.InvokeAsync(() => bar.Find("button.chat-model").Click());
        Check(1);
        await bar.InvokeAsync(() => bar.Find(".menu-backdrop").Click());
        Check(0);
        Assert.Empty(MenuItems(bar, "Model"));
        await bar.InvokeAsync(() => bar.Find("button.chat-mode").Click());
        await bar.InvokeAsync(() => MenuItems(bar, "Mode")[0].Click());   // a pick closes it too
        Check(0);
        await bar.InvokeAsync(() => bar.Find("button.chat-settings-btn").Click());   // #wi255 1.16: Settings is a page in a pane, no popover over the bar
        Check(0);
    }

    [Fact(DisplayName = "The bottom bar is a small Settings label whose options slide up on hover")]
    public async Task SettingsLabelSlidesTheOptionsUp()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent) { SettingsPath = ChatSettingsFile };
        await using BunitContext ctx = NewContext(chat);
        IRenderedComponent<ChatBottomBar> bar = ctx.Render<ChatBottomBar>(p => p.Add(c => c.Root, repo.Path));

        // the dock: a tray of options (attachments, model, mode) above a foot that holds the Settings label (and the sandbox line); the label is not one of the tray's options
        IElement dock = bar.Find(".chat-bar-dock");
        IElement tray = dock.QuerySelector(".chat-bar-tray")!;
        IElement foot = dock.QuerySelector(".chat-bar-foot")!;
        Assert.NotNull(tray);
        Assert.NotNull(foot);
        Assert.Same(tray, dock.Children[0]);   // the tray sits above the label, so it slides up out of it
        Assert.NotNull(tray.QuerySelector("button.chat-attach"));
        Assert.NotNull(tray.QuerySelector("button.chat-model"));
        Assert.NotNull(tray.QuerySelector("button.chat-mode"));
        Assert.Null(tray.QuerySelector("button.chat-settings-btn"));
        Assert.Equal("Settings", foot.QuerySelector("button.chat-settings-btn")!.TextContent.Trim());

        // #wi255 1.16: the label opens the chat settings as a page in a pane (a pane is a page), beside the tracked one; no popover
        Panes panes = ctx.Services.GetRequiredService<UiService>().Panes;
        await bar.InvokeAsync(() => bar.Find("button.chat-settings-btn").Click());
        Assert.Empty(bar.FindAll(".chat-settings-pop"));
        Assert.Equal(2, panes.All.Count);
        Assert.Equal(Panes.ChatSettingsPath, panes.Active.Path);
        await bar.InvokeAsync(() => bar.Find("button.chat-settings-btn").Click());   // open already: the label goes to it
        Assert.Equal(2, panes.All.Count);

        // what the page saves shows in the bar at once: the unsandboxed word
        Assert.Empty(bar.FindAll(".chat-unsandboxed"));
        IRenderedComponent<TaskManager.Components.Pages.ChatSettingsPage> page = ctx.Render<TaskManager.Components.Pages.ChatSettingsPage>();
        Assert.NotNull(page.Find(".chat-settings-page .chat-settings .chat-set-unsandboxed"));
        new ChatSettings { Unsandboxed = true }.Save(ChatSettingsFile);
        bar.WaitForAssertion(() => Assert.Equal("unsandboxed", bar.Find(".chat-unsandboxed").TextContent.Trim()), Wait);

        // the slide is CSS alone: the tray is collapsed at rest, opened by hovering the dock (or focus inside it, or a menu of it being open), with a transition
        string css = ChatCss();
        Assert.Matches(@"\.chat-bar-tray\s*\{[^}]*max-height:\s*0[^}]*transition:", css);
        Assert.Matches(@"\.chat-bar-dock\.open\s+\.chat-bar-tray", css);   // #wi255 1.17: the pointer opens it (ChatBottomBar), with a margin and a close delay
        Assert.Matches(@"\.chat-bar-dock:focus-within\s+\.chat-bar-tray", css);
    }

    [Fact(DisplayName = "The Settings tray opens on the pointer with its first option focused, Left/Right and Tab move, Enter picks, and it closes a moment after the pointer left")]
    public async Task TrayByKeyboard()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent) { SettingsPath = ChatSettingsFile };
        FakeClock clock = new();   // the tray's close delay passes when the test says
        await using BunitContext ctx = NewContext(chat, clock: clock);
        int attached = 0;
        IRenderedComponent<ChatBottomBar> bar = ctx.Render<ChatBottomBar>(p => p.Add(c => c.Root, repo.Path).Add(c => c.OnAttach, () => attached++));
        await chat.SendAsync("hello", repo.Path).WaitAsync(Wait);
        bar.WaitForAssertion(() => Assert.False(bar.Find("button.chat-model").HasAttribute("disabled")), Wait);

        string Focused() => bar.FindAll(".chat-bar [tabindex='0']").Single().ClassList.First(c => c is "chat-attach" or "chat-model" or "chat-mode" or "chat-worktree");
        async Task Key(string key, bool shift = false) =>
            await bar.InvokeAsync(() => bar.Find(".chat-bar [tabindex='0']").KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = key, ShiftKey = shift }));

        Assert.Equal("horizontal", bar.Find(".chat-bar[role=toolbar]").GetAttribute("aria-orientation"));
        await bar.InvokeAsync(() => bar.Find(".chat-bar-dock").TriggerEventAsync("onmouseenter", new Microsoft.AspNetCore.Components.Web.MouseEventArgs()));
        Assert.Contains("open", bar.Find(".chat-bar-dock").ClassList);
        Assert.Equal("chat-attach", Focused());
        Assert.Contains(ctx.JSInterop.Invocations, i => i.Identifier == "rtm.focusFirst");   // the window's focus goes there (not taken from a text field)
        await Key("ArrowRight");
        Assert.Equal("chat-model", Focused());
        await Key("ArrowRight");
        Assert.Equal("chat-mode", Focused());
        await Key("ArrowRight");
        Assert.Equal("chat-attach", Focused());   // wraps: the worktree switch is disabled once a prompt was sent (#wi280), and the keyboard passes it by
        await Key("ArrowDown");
        Assert.Equal("chat-attach", Focused());   // a row: Up/Down do not move
        await Key("Tab", shift: true);
        Assert.Equal("chat-mode", Focused());
        await Key("Tab");
        Assert.Equal("chat-attach", Focused());
        await Key("Enter");
        Assert.Equal(1, attached);

        // leaving by a pixel and coming back keeps it; leaving for good closes it after the delay
        Task left = bar.InvokeAsync(() => bar.Find(".chat-bar-dock").TriggerEventAsync("onmouseleave", new Microsoft.AspNetCore.Components.Web.MouseEventArgs()));   // the close waits for its delay
        Assert.Contains("open", bar.Find(".chat-bar-dock").ClassList);
        await bar.InvokeAsync(() => bar.Find(".chat-bar-dock").TriggerEventAsync("onmouseenter", new Microsoft.AspNetCore.Components.Web.MouseEventArgs()));
        await left;   // the pointer came back: that close is given up
        clock.Advance(ChatBottomBar.CloseDelay * 2);   // well past the delay it would have run on
        Assert.Contains("open", bar.Find(".chat-bar-dock").ClassList);
        left = bar.InvokeAsync(() => bar.Find(".chat-bar-dock").TriggerEventAsync("onmouseleave", new Microsoft.AspNetCore.Components.Web.MouseEventArgs()));
        Assert.Contains("open", bar.Find(".chat-bar-dock").ClassList);   // not before the delay
        clock.Advance(ChatBottomBar.CloseDelay);
        await left;
        bar.WaitForAssertion(() => Assert.DoesNotContain("open", bar.Find(".chat-bar-dock").ClassList), Wait);
        Assert.Matches(@"\.chat-bar-dock\.open::before\s*\{[^}]*inset:", ChatCss());   // the generous pointer area
    }

    [Fact(DisplayName = "The Settings tray's buttons can be reached by Tab, and the focus the keyboard put in the tray is not taken back when the pointer leaves it")]
    public async Task TheTrayIsForTheKeyboardToo()
    {
        Assert.DoesNotMatch(@"\.chat-bar-tray\s*\{[^}]*visibility:\s*hidden", ChatCss());   // hidden buttons cannot take the focus: Tab would pass them by
        foreach (bool keyboard in new[] { false, true })
        {
            await using FakeAcpAgent agent = new("reply");
            await using ChatSession chat = new(agent) { SettingsPath = ChatSettingsFile };
            FakeClock clock = new();
            await using BunitContext ctx = NewContext(chat, clock: clock);
            IRenderedComponent<ChatBottomBar> bar = ctx.Render<ChatBottomBar>(p => p.Add(c => c.Root, repo.Path));
            await chat.SendAsync("hello", repo.Path).WaitAsync(Wait);
            bar.WaitForAssertion(() => Assert.False(bar.Find("button.chat-model").HasAttribute("disabled")), Wait);
            await bar.InvokeAsync(() => bar.Find(".chat-bar-dock").TriggerEventAsync("onmouseenter", new Microsoft.AspNetCore.Components.Web.MouseEventArgs()));   // the pointer opens it and the first option gets the focus, gently
            if (keyboard)
                await bar.InvokeAsync(() => bar.Find(".chat-bar [tabindex='0']").KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "ArrowRight" }));   // from here the focus is the keyboard's

            Task left = bar.InvokeAsync(() => bar.Find(".chat-bar-dock").TriggerEventAsync("onmouseleave", new Microsoft.AspNetCore.Components.Web.MouseEventArgs()));
            clock.Advance(ChatBottomBar.CloseDelay);
            await left;   // the close has run to its end
            bar.WaitForAssertion(() => Assert.DoesNotContain("open", bar.Find(".chat-bar-dock").ClassList), Wait);

            int back = ctx.JSInterop.Invocations.Count(i => i.Identifier == "rtm.focusBack");
            Assert.Equal(keyboard ? 0 : 1, back);   // the pointer's own gentle focus goes back to where it came from; the keyboard's stays where the keyboard put it
        }
    }

    [Fact(DisplayName = "The Settings tray keeps the drawn order attachments, model, mode for Left/Right when the model option goes and comes back after the mode")]
    public async Task TrayOrderAfterTheModelCameBack()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent) { SettingsPath = ChatSettingsFile };
        await using BunitContext ctx = NewContext(chat);
        IRenderedComponent<ChatBottomBar> bar = ctx.Render<ChatBottomBar>(p => p.Add(c => c.Root, repo.Path));
        await chat.SendAsync("hello", repo.Path).WaitAsync(Wait);
        bar.WaitForAssertion(() => Assert.False(bar.Find("button.chat-model").HasAttribute("disabled")), Wait);

        // the agent drops the model option and sends it again: the model button is a new one, made after the mode's
        JsonArray all = FakeAcpAgent.Options();
        await agent.SendUpdateAsync(new JsonObject { ["sessionUpdate"] = "config_option_update", ["configOptions"] = new JsonArray(all[1]!.DeepClone()) });
        bar.WaitForAssertion(() => Assert.True(bar.Find("button.chat-model").HasAttribute("disabled")), Wait);
        await agent.SendUpdateAsync(new JsonObject { ["sessionUpdate"] = "config_option_update", ["configOptions"] = all });
        bar.WaitForAssertion(() => Assert.False(bar.Find("button.chat-model").HasAttribute("disabled")), Wait);

        string Focused() => bar.FindAll(".chat-bar [tabindex='0']").Single().ClassList.First(c => c is "chat-attach" or "chat-model" or "chat-mode" or "chat-worktree");
        await bar.InvokeAsync(() => bar.Find(".chat-bar-dock").TriggerEventAsync("onmouseenter", new Microsoft.AspNetCore.Components.Web.MouseEventArgs()));
        Assert.Equal("chat-attach", Focused());
        foreach (string next in new[] { "chat-model", "chat-mode", "chat-attach" })   // the worktree switch is disabled once a prompt was sent (#wi280): passed by
        {
            await bar.InvokeAsync(() => bar.Find(".chat-bar [tabindex='0']").KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "ArrowRight" }));
            Assert.Equal(next, Focused());
        }
    }

    private static string ChatCss()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "TaskManager", "wwwroot", "css", "chat.css"))) dir = Path.GetDirectoryName(dir);
        return File.ReadAllText(Path.Combine(dir!, "TaskManager", "wwwroot", "css", "chat.css"));
    }

    private static Task<JsonObject> Received(FakeAcpAgent agent, string method) => agent.ReceivedAsync(method);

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

        await column.InvokeAsync(() => column.Find(".bubble.reply").DoubleClick());
        Assert.Equal(["Turn into note", "Turn into decision", "New chat from this", "Copy"], column.FindAll("[role=menu] [role=menuitem]").Select(i => i.TextContent.Trim()));
        await column.InvokeAsync(() => column.FindAll("[role=menu] [role=menuitem]")[0].ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs()));   // the handler ends with its toast: the note is written by the project's writer, on the pool (#wi254 C3), and the click waits for it

        string reply = string.Concat(FakeAcpAgent.ReplyChunks("summarise it"));
        Assert.Contains(ui.Toasts, t => t.ActionLabel == "Undo");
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
        await BoardWriter.Idle();   // the undo is a command of the project's writer: its queue is empty once it ran
        using (OpenSpecStoreApi.InRepo(repo.Path)) Assert.Null(NotesApi.Get(note.Id));
        await BoardWriter.For(repo.Path).Do("after the undo", () => (true, "")).WaitAsync(Wait);   // the writer runs in order: the undo's whole command (the bubble's link too) is done
        column.Render(p => p.Add(c => c.Turns, chat.Turns));
        Assert.Empty(column.FindAll(".bubble-note"));

        // with no item in the active pane, the examined item takes it; as a decision
        ui.Panes.Navigate(ui.Panes.Active, "board");
        await column.InvokeAsync(() => column.Find(".bubble.reply").DoubleClick());
        await column.InvokeAsync(() => column.FindAll("[role=menu] [role=menuitem]")[1].ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs()));   // the handler ends once the writer wrote the note
        using (OpenSpecStoreApi.InRepo(repo.Path)) Assert.Contains(NotesApi.GetAll(), n => n.WorkItemId == examined);
        using (OpenSpecStoreApi.InRepo(repo.Path)) Assert.True(Assert.Single(NotesApi.GetAll(), n => n.WorkItemId == examined).IsDecision);
    }

    [Fact(DisplayName = "Turn into note does not wait on the window's thread for the item folder's write lock another process holds; the note is written once it is free")]
    public async Task TurnIntoNoteDoesNotWaitOnTheWindow()
    {
        int item = repo.CreateItem("The item open in the active pane");
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent) { SettingsPath = ChatSettingsFile };
        await chat.SendAsync("summarise it", repo.Path).WaitAsync(Wait);
        await using BunitContext ctx = NewContext(chat);
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        ui.Panes.Navigate(ui.Panes.Active, $"item/{item}");
        IRenderedComponent<ChatStream> column = ctx.Render<ChatStream>(p => p.Add(c => c.Turns, chat.Turns).Add(c => c.Root, repo.Path));
        await column.InvokeAsync(() => column.Find(".bubble.reply").DoubleClick());
        IElement turn = column.FindAll("[role=menu] [role=menuitem]")[0];
        string folder;
        using (OpenSpecStoreApi.InRepo(repo.Path)) folder = Path.GetFileName(WorkItems.WorkItemsApi.Get(item)!.Path);
        string lockFile = OpenSpecStore.FolderLock.PathOf(repo.Path, folder);
        Directory.CreateDirectory(Path.GetDirectoryName(lockFile)!);
        FileStream held = new(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);   // another process writes in the item's folder

        Task<Task> dispatched = Task.Factory.StartNew(() => column.InvokeAsync(() => turn.Click()), CancellationToken.None, TaskCreationOptions.None, TaskScheduler.Default);
        bool returned = await Task.WhenAny(dispatched, Task.Delay(TimeSpan.FromSeconds(3))) == dispatched;
        held.Dispose();
        await (await dispatched).WaitAsync(Wait);

        Assert.True(returned, "Turn into note waited for the folder's write lock on the window's thread");
        await BoardWriter.Idle();   // the click's command waited behind the lock: its queue is empty once the note is written
        using (OpenSpecStoreApi.InRepo(repo.Path)) Assert.Contains(NotesApi.GetAll(), n => n.WorkItemId == item);
    }

    // Workspace.Me (who "Turn into note" stamps as the owner) is git's user.name in the open repository, else the system user: it must not depend on what another test opened.
    // The two rows run one after the other in this class: each opens a repository, and each must still find none open when it starts.
    [Theory(DisplayName = "A test starts with no repository open, whatever the tests before it opened")]
    [InlineData(1)]
    [InlineData(2)]
    public void NoRepositoryOpenAtStart(int row)
    {
        Assert.True(GitHistory.GitHistoryApi.RepoRoot is null, $"row {row} found a repository open");
        Assert.Null(GitHistory.GitHistoryApi.UserName());   // so Me is the system user's name: git is not asked in some other test's folder
        GitHistory.GitHistoryApi.Configure(repo.Path);   // what Workspace.Open does; the next row, and every other class, must not see it
    }

    [Fact(DisplayName = "Settings puts the chat's own sandbox name in the value column with its full name as the title, and before the chat has one says each chat has its own")]
    public async Task SandboxNameInTheValueColumn()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent) { SettingsPath = ChatSettingsFile };
        await using BunitContext ctx = NewContext(chat);

        IRenderedComponent<ChatSettingsForm> before = ctx.Render<ChatSettingsForm>(p => p.Add(c => c.Root, repo.Path));
        IElement none = before.FindAll(".chat-set-row").Single(r => r.QuerySelector("span")!.TextContent.Trim() == "Sandbox").Children[1];
        Assert.Equal("Each chat has a sandbox of its own, made when its input opens.", none.TextContent);

        await chat.SendAsync("hello", repo.Path).WaitAsync(Wait);
        IRenderedComponent<ChatSettingsForm> settings = ctx.Render<ChatSettingsForm>(p => p.Add(c => c.Root, repo.Path));

        IElement row = settings.FindAll(".chat-set-row").Single(r => r.QuerySelector("span")!.TextContent.Trim() == "Sandbox");
        IElement name = row.Children[1];   // the second cell, as the agent command's input is
        Assert.Contains("chat-set-name", name.ClassList);
        Assert.Equal(TaskManager.Agents.Sandbox.SandboxLauncher.SandboxName(repo.Path, chat.SandboxKey), name.GetAttribute("data-hint"));   // cut with an ellipsis on screen, whole in the tooltip
        Assert.Equal(name.GetAttribute("data-hint"), name.TextContent);
        Assert.Equal("Run agents without a sandbox", settings.Find(".chat-set-unsandboxed").ParentElement!.TextContent.Trim());   // short enough to stay one line
    }

    [Fact(DisplayName = "A board tool switched off in Settings is not passed to the session")]
    public async Task BoardToolOffInSettings()
    {
        int item = repo.CreateItem("Demo item for the allowlist");
        BoardBridge bridge = new();
        await using FakeAcpAgent agent = new("board") { BoardItem = item };
        await using ChatSession chat = new(agent, bridge) { SettingsPath = ChatSettingsFile };
        await using BunitContext ctx = NewContext(chat, bridge);
        IRenderedComponent<ChatSettingsForm> settings = ctx.Render<ChatSettingsForm>(p => p.Add(c => c.Root, repo.Path));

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
