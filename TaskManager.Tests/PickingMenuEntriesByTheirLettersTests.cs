using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Radzen;
using TaskManager.AppState;
using TaskManager.Components.Layout;
using TaskManager.Components.Shared;
using TaskManager.Helpers;
using TaskManager.Tests.Fakes;

namespace TaskManager.Tests;

/// <summary>
/// #wi215 1.41 (owner, 9 Dec, #n1115): every popup list shows a key on each entry, worked out from what the entry says (Settings [s], Change [ch], carbon [ca]): the shortest
/// prefix no other entry shares; typed letters accumulate until they name one entry; entries that begin with the same words ("Make it a note", "Make it a bug") are told apart by
/// the first word that differs. Lists whose typing is a filter keep it.
/// </summary>
public sealed class PickingMenuEntriesByTheirLettersTests : IDisposable
{
    private readonly DemoRepo repo = new();
    private readonly string settingsFile = Path.Combine(Path.GetTempPath(), "rtm-menuletters-settings-" + Guid.NewGuid().ToString("N")[..8] + ".json");

    public void Dispose()
    {
        repo.Dispose();
        try { File.Delete(settingsFile); } catch (IOException) { }
    }

    private sealed record Entry(string Text, string? Letter = null, bool Disabled = false);

    /// <summary>A bare MenuList over entries made of the texts; the picked texts are written to <paramref name="picked"/>.</summary>
    private static IRenderedComponent<MenuList> List(BunitContext ctx, List<string> picked, IEnumerable<Entry> entries, TimeProvider? clock = null, bool autoKeys = true, Action? escaped = null)
    {
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        RenderFragment items = b =>
        {
            foreach (Entry e in entries)
            {
                string text = e.Text;
                b.OpenComponent<MenuItem>(0);
                if (e.Letter is not null) b.AddAttribute(1, "Letter", e.Letter);
                if (e.Disabled) b.AddAttribute(2, "Disabled", true);
                b.AddAttribute(3, "OnClick", EventCallback.Factory.Create(ctx, () => picked.Add(text)));
                b.AddAttribute(4, "ChildContent", (RenderFragment)(c => c.AddContent(0, text)));
                b.CloseComponent();
            }
        };
        return ctx.Render<MenuList>(p => p.Add(x => x.ChildContent, items).Add(x => x.AutoKeys, autoKeys).Add(x => x.Clock, clock).Add(x => x.OnEscape, EventCallback.Factory.Create(ctx, () => escaped?.Invoke())));
    }

    private static Dictionary<string, string?> Keys(IRenderedComponent<MenuList> list) =>
        list.FindAll("[role=menuitem]").ToDictionary(i => i.TextContent.Trim(), i => i.GetAttribute("data-key"));

    private static async Task Type(IRenderedComponent<MenuList> list, string letters, bool ctrl = false)
    {
        foreach (char c in letters) await list.InvokeAsync(() => list.Find(".menu-list").KeyDown(new KeyboardEventArgs { Key = c.ToString(), CtrlKey = ctrl }));
    }

    [Fact(DisplayName = "Each entry's key is the shortest start of its text that no other entry shares: Settings s, Change ch, carbon ca")]
    public void KeysAreTheShortestUniquePrefixes()
    {
        using BunitContext ctx = new();
        IRenderedComponent<MenuList> list = List(ctx, [], [new("Settings"), new("Change"), new("carbon")]);
        Assert.Equal(new Dictionary<string, string?> { ["Settings"] = "s", ["Change"] = "ch", ["carbon"] = "ca" }, Keys(list));
        Assert.All(list.FindAll("[role=menuitem]"), i => Assert.Equal(i.GetAttribute("data-key"), i.GetAttribute("aria-keyshortcuts")));
    }

    [Fact(DisplayName = "Typing a key picks the entry only when what was typed names one entry; while it starts several the list waits and the others dim")]
    public async Task TypedLettersAccumulate()
    {
        using BunitContext ctx = new();
        List<string> picked = [];
        IRenderedComponent<MenuList> list = List(ctx, picked, [new("Settings"), new("Change"), new("carbon")]);
        await Type(list, "c");
        Assert.Empty(picked);                                                                        // c starts Change and carbon: wait
        Assert.Contains("key-miss", list.FindAll("[role=menuitem]").Single(i => i.TextContent.Trim() == "Settings").ClassList);   // Settings no longer fits
        Assert.DoesNotContain("key-miss", list.FindAll("[role=menuitem]").Single(i => i.TextContent.Trim() == "Change").ClassList);
        await Type(list, "h");
        Assert.Equal(["Change"], picked);
        await Type(list, "ca");
        Assert.Equal(["Change", "carbon"], picked);
        await Type(list, "s");
        Assert.Equal(["Change", "carbon", "Settings"], picked);
        await Type(list, "S");
        Assert.Equal("Settings", picked[^1]);                                                         // any case
    }

    [Fact(DisplayName = "A letter that fits no entry starting from what was typed starts over from that letter")]
    public async Task MismatchRestartsTheTyping()
    {
        using BunitContext ctx = new();
        List<string> picked = [];
        IRenderedComponent<MenuList> list = List(ctx, picked, [new("Settings"), new("Change"), new("carbon")]);
        await Type(list, "cs");
        Assert.Equal(["Settings"], picked);        // c waited, s fits nothing after c, so it counts from s alone
        await Type(list, "ccca");
        Assert.Equal(["Settings", "carbon"], picked);
        await Type(list, "xh");
        Assert.Equal(["Settings", "carbon"], picked);   // x fits nothing; h alone is no entry's start
    }

    private sealed class HandClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);
        private readonly List<HandTimer> timers = [];
        public override DateTimeOffset GetUtcNow() => now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            HandTimer t = new(callback, state, now + dueTime, timers);
            timers.Add(t);
            return t;
        }

        public void Advance(TimeSpan by)
        {
            now += by;
            foreach (HandTimer t in timers.Where(t => t.Due <= now).ToList()) { timers.Remove(t); t.Callback(t.State); }
        }

        private sealed class HandTimer(TimerCallback callback, object? state, DateTimeOffset due, List<HandTimer> all) : ITimer
        {
            public TimerCallback Callback => callback;
            public object? State => state;
            public DateTimeOffset Due => due;
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() => all.Remove(this);
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    [Fact(DisplayName = "What was typed is forgotten after a second without typing, and when Esc is pressed")]
    public async Task TypingIsForgottenAfterASecond()
    {
        using BunitContext ctx = new();
        List<string> picked = [];
        int escapes = 0;
        HandClock clock = new();
        IRenderedComponent<MenuList> list = List(ctx, picked, [new("Settings"), new("Change"), new("carbon")], clock, escaped: () => escapes++);
        await Type(list, "c");
        await list.InvokeAsync(() => clock.Advance(TimeSpan.FromMilliseconds(1100)));
        await Type(list, "h");
        Assert.Empty(picked);                                                     // the c is gone: h alone starts no entry
        Assert.DoesNotContain(list.FindAll("[role=menuitem]"), i => i.ClassList.Contains("key-miss"));   // and nothing is dimmed

        await Type(list, "c");
        await list.InvokeAsync(() => clock.Advance(TimeSpan.FromMilliseconds(400)));
        await Type(list, "h");
        Assert.Equal(["Change"], picked);                                         // within the second the letters add up

        await Type(list, "c");
        await list.InvokeAsync(() => list.Find(".menu-list").KeyDown(new KeyboardEventArgs { Key = "Escape" }));
        Assert.Equal(1, escapes);
        await Type(list, "h");
        Assert.Equal(["Change"], picked);                                         // Esc cleared the c
    }

    [Fact(DisplayName = "Entries that begin with the same words are told apart by the first word that differs: Make it a note n, decision d, bug b")]
    public async Task SharedLeadingWordsAreSkipped()
    {
        using BunitContext ctx = new();
        List<string> picked = [];
        IRenderedComponent<MenuList> list = List(ctx, picked, [new("Edit"), new("Make it a note"), new("Make it a decision"), new("Make it a bug"), new("Make it a subtask")]);
        Assert.Equal(new Dictionary<string, string?>
        {
            ["Edit"] = "e", ["Make it a note"] = "n", ["Make it a decision"] = "d", ["Make it a bug"] = "b", ["Make it a subtask"] = "s",
        }, Keys(list));
        await Type(list, "b");
        Assert.Equal(["Make it a bug"], picked);

        picked.Clear();
        list = List(ctx, picked, [new("Open in new pane"), new("Open in new window"), new("Open another repository"), new("Open")]);
        Assert.Equal(new Dictionary<string, string?>
        {
            ["Open in new pane"] = "p", ["Open in new window"] = "w", ["Open another repository"] = "a", ["Open"] = "o",
        }, Keys(list));
    }

    [Fact(DisplayName = "Entries with the same text get no key; one that is the start of another keeps a key that the longer one's key continues")]
    public void EntriesNoKeyCanTellApartGetNone()
    {
        using BunitContext ctx = new();
        IRenderedComponent<MenuList> list = List(ctx, [], [new("Note"), new("Notes"), new("Todo"), new("Todo")]);
        IElement[] rows = [.. list.FindAll("[role=menuitem]")];
        Assert.Equal("n", rows[0].GetAttribute("data-key"));      // Note is the start of Notes: its key is the start that only Notes also shares
        Assert.Equal("notes", rows[1].GetAttribute("data-key"));
        Assert.Null(rows[2].GetAttribute("data-key"));      // two Todo: nothing tells them apart
        Assert.Null(rows[3].GetAttribute("data-key"));
    }

    private static readonly string[] Models = ["Opus 5", "Opus 5.5", "Sonnet 5", "Sonnet 5.5", "Fable 5"];

    [Fact(DisplayName = "A model list like Opus 5, Opus 5.5, Sonnet 5, Sonnet 5.5, Fable 5 gives every entry a key, and every key picks its own entry")]
    public async Task EveryModelHasAKey()
    {
        using BunitContext ctx = new();
        List<string> picked = [];
        HandClock clock = new();
        IRenderedComponent<MenuList> list = List(ctx, picked, Models.Select(m => new Entry(m)), clock);
        Dictionary<string, string?> keys = Keys(list);
        Assert.All(Models, m => Assert.False(string.IsNullOrEmpty(keys[m]), m + " has no key"));
        Assert.Equal(5, keys.Values.Distinct().Count());
        Assert.Equal("f", keys["Fable 5"]);
        Assert.Equal("o", keys["Opus 5"]);      // #wi284: letters where they tell the entries apart
        Assert.Equal("s", keys["Sonnet 5"]);

        foreach (string model in Models.Where(m => m != "Opus 5" && m != "Sonnet 5"))
        {
            picked.Clear();
            await Type(list, keys[model]!);
            Assert.Equal([model], picked);   // no longer key continues these: picked the moment the key is typed
        }
        foreach (string model in new[] { "Opus 5", "Sonnet 5" })
        {
            picked.Clear();
            await Type(list, keys[model]!);
            Assert.Empty(picked);   // the key of the other model continues it: it waits
            await list.InvokeAsync(() => clock.Advance(TimeSpan.FromMilliseconds(1100)));
            Assert.Equal([model], picked);   // and is picked when the typing pauses
        }
    }

    [Fact(DisplayName = "Keys avoid digits: letters when they tell the entries apart, a digit only when nothing else does")]
    public void KeysAvoidDigits()
    {
        using BunitContext ctx = new();
        IRenderedComponent<MenuList> list = List(ctx, [], [new("Opus 5"), new("Sonnet 5"), new("Sonnet 6 mini")]);
        Assert.Equal(new Dictionary<string, string?> { ["Opus 5"] = "o", ["Sonnet 5"] = "s", ["Sonnet 6 mini"] = "m" }, Keys(list));   // the letters tell them apart: no digit
        string?[] keys = MenuKeys.Compute([new("Release 2", null, true), new("Release 3", null, true), new("Share", null, true)]);
        Assert.All(keys, k => Assert.False(string.IsNullOrEmpty(k)));   // the numbers alone tell the releases apart: they get keys with them
        Assert.Equal(3, keys.Distinct().Count());
        Assert.Equal("s", keys[2]);   // the others keep their letters
    }

    [Fact(DisplayName = "More typing after a key that a longer key continues picks the longer entry, not the shorter one")]
    public async Task TypingOnPicksTheLongerEntry()
    {
        using BunitContext ctx = new();
        List<string> picked = [];
        HandClock clock = new();
        IRenderedComponent<MenuList> list = List(ctx, picked, Models.Select(m => new Entry(m)), clock);
        string shorter = Keys(list)["Opus 5"]!, longer = Keys(list)["Opus 5.5"]!;
        Assert.StartsWith(shorter, longer);
        await Type(list, longer);
        await list.InvokeAsync(() => clock.Advance(TimeSpan.FromMilliseconds(1100)));
        Assert.Equal(["Opus 5.5"], picked);
    }

    [Fact(DisplayName = "An entry's own letter wins, and no other entry's key starts with it")]
    public async Task ExplicitLettersWin()
    {
        using BunitContext ctx = new();
        List<string> picked = [];
        IRenderedComponent<MenuList> list = List(ctx, picked, [new("Subtask", "s"), new("Sort"), new("Link test", "t", Disabled: true), new("Open"), new("Quit"), new("Today")]);
        Assert.Equal(new Dictionary<string, string?>
        {
            ["Subtask"] = "s", ["Sort"] = null, ["Link test"] = "t", ["Open"] = "o", ["Quit"] = "q", ["Today"] = null,   // s and t are taken: nothing may start with them
        }, Keys(list));
        await Type(list, "s");
        Assert.Equal(["Subtask"], picked);
        await Type(list, "t");
        Assert.Equal(["Subtask"], picked);      // a disabled entry never picks
        await Type(list, "q");
        Assert.Equal(["Subtask", "Quit"], picked);
    }

    [Fact(DisplayName = "A disabled entry has no key, and its key is free for the others")]
    public void DisabledEntriesHaveNoKey()
    {
        using BunitContext ctx = new();
        IRenderedComponent<MenuList> list = List(ctx, [], [new("Rename"), new("Remove", Disabled: true), new("Quit")]);
        Assert.Equal(new Dictionary<string, string?> { ["Rename"] = "ren", ["Remove"] = null, ["Quit"] = "q" }, Keys(list));   // Remove still counts for what Rename must not be taken for
    }

    [Fact(DisplayName = "With a modifier held the letters are some other chord, and a list with keys off shows none of its own")]
    public async Task ChordsAndKeysOff()
    {
        using BunitContext ctx = new();
        List<string> picked = [];
        IRenderedComponent<MenuList> list = List(ctx, picked, [new("Settings"), new("Change")]);
        await Type(list, "s", ctrl: true);
        Assert.Empty(picked);

        picked.Clear();
        list = List(ctx, picked, [new("Settings"), new("Change", "x")], autoKeys: false);
        Assert.Equal(new Dictionary<string, string?> { ["Settings"] = null, ["Change"] = "x" }, Keys(list));
        await Type(list, "s");
        Assert.Empty(picked);
        await Type(list, "x");
        Assert.Equal(["Change"], picked);
    }

    [Fact(DisplayName = "A list with a filter box has no keys from the entries' text, and typing in the box picks nothing")]
    public async Task FilterListsKeepTheirTyping()
    {
        using BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        List<string> picked = [];
        IRenderedComponent<PickerMenu<string>> picker = ctx.Render<PickerMenu<string>>(p => p
            .Add(x => x.Label, "Link a plan").Add(x => x.OpenAtOnce, true).Add(x => x.Items, ["alpha.md", "beta.md"]).Add(x => x.Text, f => [f])
            .Add(x => x.ItemTemplate, f => b => b.AddContent(0, f)).Add(x => x.OnPick, EventCallback.Factory.Create<string>(ctx, f => picked.Add(f))));
        Assert.Equal(2, picker.FindAll(".menu-pop [role=menuitem]").Count);
        Assert.All(picker.FindAll(".menu-pop [role=menuitem]"), i => Assert.Null(i.GetAttribute("data-key")));
        await picker.InvokeAsync(() => picker.Find(".menu-filter").KeyDown(new KeyboardEventArgs { Key = "a" }));
        await picker.InvokeAsync(() => picker.Find(".menu-pop").KeyDown(new KeyboardEventArgs { Key = "b" }));
        Assert.Empty(picked);
    }

    private IRenderedComponent<SideNav> Nav(BunitContext ctx)
    {
        repo.CreateItem("one");
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<UiService>();
        ctx.Services.AddRadzenComponents();
        ctx.Services.AddSingleton(new SettingsStore(settingsFile));
        ctx.Services.AddSingleton<Workspace>();
        Assert.True(ctx.Services.GetRequiredService<Workspace>().Open(repo.Path).Success);
        return ctx.Render<SideNav>();
    }

    [Fact(DisplayName = "The board, list or calendar menu shows b, l, c, a on its rows and a letter picks the view")]
    public async Task ViewMenuHasKeys()
    {
        using BunitContext ctx = new();
        IRenderedComponent<SideNav> nav = Nav(ctx);
        await nav.InvokeAsync(() => nav.Find("button[aria-label=Layout]").Click());
        Assert.Equal(["b", "l", "c", "a"], nav.FindAll(".menu-pop [role=menuitem]").Select(i => i.GetAttribute("data-key")));
        await nav.InvokeAsync(() => nav.Find(".menu-pop [role=menuitem][tabindex='0']").KeyDown(new KeyboardEventArgs { Key = "l" }));
        Assert.Empty(nav.FindAll(".menu-pop [role=menuitem]"));
        Assert.Contains("List", nav.Find("button[aria-label=Layout]").TextContent);   // the list view is on
    }

    [Fact(DisplayName = "The popup of Enter on a work item keys its three choices h, p and w, the project chooser o, tw and th")]
    public async Task OtherPopupsHaveKeys()
    {
        using BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<UiService>();
        IRenderedComponent<OpenItemMenu> open = ctx.Render<OpenItemMenu>();
        Assert.Equal(["h", "p", "w"], open.FindAll(".menu-pop [role=menuitem]").Select(i => i.GetAttribute("data-key")));

        UiService ui = ctx.Services.GetRequiredService<UiService>();
        IRenderedComponent<Overlays> overlays = ctx.Render<Overlays>();
        (string, string)[] projects = [("C:/p/one", "one"), ("C:/p/two", "two"), ("C:/p/three", "three")];
        Task<string?> chosen = ui.Choose("New work item in…", "", projects);
        overlays.WaitForElement(".dialog .choices [role=option]");
        Assert.Equal(["o", "tw", "th"], overlays.FindAll(".dialog .choices [role=option]").Select(i => i.GetAttribute("data-key")));
        await overlays.InvokeAsync(() => overlays.Find(".dialog .choices").KeyDown(new KeyboardEventArgs { Key = "t" }));
        Assert.False(chosen.IsCompleted);                                    // t starts two
        await overlays.InvokeAsync(() => overlays.Find(".dialog .choices").KeyDown(new KeyboardEventArgs { Key = "w" }));
        Assert.Equal("C:/p/two", await chosen.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact(DisplayName = "A select-style dropdown is a popup menu: its options show keys and a typed key picks one")]
    public async Task DropdownIsAMenu()
    {
        using BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddRadzenComponents();
        List<string> chosen = [];
        IRenderedComponent<Dropdown> dd = ctx.Render<Dropdown>(p => p.Add(x => x.Label, "sort by").Add(x => x.Value, "date")
            .Add(x => x.Options, [("date", "Date"), ("title", "Title"), ("tag", "Tag")]).Add(x => x.ValueChanged, EventCallback.Factory.Create<string>(ctx, v => chosen.Add(v))));
        Assert.Contains("Date", dd.Find("button.dd").TextContent);                       // the trigger shows the current option
        await dd.InvokeAsync(() => dd.Find("button.dd").Click());
        Assert.Equal(["d", "ti", "ta"], dd.FindAll(".menu-pop [role=menuitem]").Select(i => i.GetAttribute("data-key")));
        Assert.Contains("cur", dd.FindAll(".menu-pop [role=menuitem]")[0].ClassList);   // the current option is marked
        await dd.InvokeAsync(() => dd.Find(".menu-pop").KeyDown(new KeyboardEventArgs { Key = "t" }));
        Assert.Empty(chosen);
        await dd.InvokeAsync(() => dd.Find(".menu-pop").KeyDown(new KeyboardEventArgs { Key = "a" }));
        Assert.Equal(["tag"], chosen);
        Assert.Empty(dd.FindAll(".menu-pop"));                                          // and the popup closes
    }

    [Fact(DisplayName = "No popup list is drawn outside the shared menu, and the stylesheet draws the key on every kind of row and dims the rows that no longer fit")]
    public void EveryPopupIsTheSharedMenu()
    {
        string root = RepoDir();
        string[] razor = [.. Directory.EnumerateFiles(Path.Combine(root, "TaskManager", "Components"), "*.razor", SearchOption.AllDirectories)];
        Assert.DoesNotContain(razor, f => File.ReadAllText(f).Contains("<RadzenDropDown") || File.ReadAllText(f).Contains("<select"));
        string css = File.ReadAllText(Path.Combine(root, "TaskManager", "wwwroot", "css", "app.css"));
        Assert.Matches(@"\.choice\[data-key\]::after\s*\{[^}]*content:\s*""\[""\s*attr\(data-key\)", css);   // the project chooser's rows
        Assert.Matches(@"\.key-miss\b[^{]*\{[^}]*opacity", css);                                              // the rows the typed letters rule out
    }

    private static string RepoDir()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "TaskManager", "wwwroot", "css", "app.css"))) dir = Path.GetDirectoryName(dir);
        return dir!;
    }
}
