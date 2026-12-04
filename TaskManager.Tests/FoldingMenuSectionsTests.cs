using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Radzen;
using TaskManager.AppState;
using TaskManager.Components.Layout;
using TaskManager.Helpers;
using TaskManager.Tests.Fakes;

namespace TaskManager.Tests;

/// <summary>#wi215 1.5: every foldable section of the side menu starts folded; a section the user opens stays open, saved in the user settings.</summary>
public sealed class FoldingMenuSectionsTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private readonly DemoRepo repo = new();
    private readonly string settingsFile = Path.Combine(Path.GetTempPath(), "rtm-fold-settings-" + Guid.NewGuid().ToString("N")[..8] + ".json");

    public void Dispose()
    {
        repo.Dispose();
        try { File.Delete(settingsFile); } catch (IOException) { }
    }

    private BunitContext NewContext()
    {
        BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<UiService>();
        ctx.Services.AddRadzenComponents();
        ctx.Services.AddSingleton(new SettingsStore(settingsFile));
        ctx.Services.AddSingleton<Workspace>();
        Assert.True(ctx.Services.GetRequiredService<Workspace>().Open(repo.Path).Success);
        return ctx;
    }

    private static WorklogActions Actions() => new(() => { }, () => { }, () => { }, () => { }, () => { }, () => { });

    /// <summary>The side menu on a work item, expanded, with a worklog of two days and an outline of two headings.</summary>
    private static IRenderedComponent<SideNav> OnAnItem(BunitContext ctx)
    {
        int id = 1;
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo($"item/{id}");
        WorklogActions actions = Actions();
        ui.OpenWorklog(actions);
        ui.SetWorklogDays([new WorklogDay(new DateTime(2026, 12, 3), "3 Dec", 2), new WorklogDay(new DateTime(2026, 12, 4), "4 Dec", 1)], actions);
        ui.SetOutline(new object(), null, [new OutlineEntry(2, "Why", "why"), new OutlineEntry(2, "What", "what")]);
        ui.SetMenuExpanded(true);
        return ctx.Render<SideNav>();
    }

    [Fact(DisplayName = "On a fresh settings file the board menu's Organise, Filters and Hidden sections start folded")]
    public void BoardSectionsStartFolded()
    {
        repo.CreateItem("one");
        using BunitContext ctx = NewContext();
        ctx.Services.GetRequiredService<UiService>().SetMenuExpanded(true);
        IRenderedComponent<SideNav> nav = ctx.Render<SideNav>();

        nav.WaitForAssertion(() => Assert.Equal(["organise", "filters", "hidden"], nav.FindAll(".nav-sec-h").Select(h => h.GetAttribute("data-sec"))), Wait);
        Assert.All(nav.FindAll(".nav-sec-h"), h => Assert.Equal("false", h.GetAttribute("aria-expanded")));
        Assert.All(nav.FindAll(".nav-sec-body"), b => Assert.True(b.HasAttribute("hidden")));
    }

    [Fact(DisplayName = "On a work item the side menu's Days and Outline sections start folded")]
    public void ItemSectionsStartFolded()
    {
        repo.CreateItem("one");
        using BunitContext ctx = NewContext();
        IRenderedComponent<SideNav> nav = OnAnItem(ctx);

        nav.WaitForAssertion(() => Assert.Equal("false", nav.Find(".nav-sec-h[data-sec=days]").GetAttribute("aria-expanded")), Wait);
        Assert.Equal("false", nav.Find(".nav-sec-h[data-sec=outline]").GetAttribute("aria-expanded"));
        Assert.Empty(nav.FindAll(".nav-day"));   // a folded section draws nothing under its header
        Assert.Empty(nav.FindAll(".nav-out"));
        Assert.Single(nav.FindAll(".nav-add"));   // the Worklog block's Add entry is not in a fold
    }

    [Fact(DisplayName = "A side menu section the user opens is saved in the user settings and is open again next time")]
    public async Task OpenedSectionIsSaved()
    {
        repo.CreateItem("one");
        using (BunitContext ctx = NewContext())
        {
            IRenderedComponent<SideNav> nav = OnAnItem(ctx);
            await nav.InvokeAsync(() => nav.Find(".nav-sec-h[data-sec=days]").Click());
            nav.WaitForAssertion(() => Assert.Equal(2, nav.FindAll(".nav-day").Count), Wait);
            Assert.Empty(nav.FindAll(".nav-out"));   // only the section clicked opens
            ctx.Services.GetRequiredService<SettingsStore>().Flush();   // the app's debounced write, now
        }

        Assert.True(new SettingsStore(settingsFile).MenuSectionOpen("days"));
        using BunitContext again = NewContext();
        IRenderedComponent<SideNav> next = OnAnItem(again);
        next.WaitForAssertion(() => Assert.Equal("true", next.Find(".nav-sec-h[data-sec=days]").GetAttribute("aria-expanded")), Wait);
        Assert.Equal(2, next.FindAll(".nav-day").Count);
        Assert.Equal("false", next.Find(".nav-sec-h[data-sec=outline]").GetAttribute("aria-expanded"));
    }

    [Fact(DisplayName = "With Days folded the Description jump button is still shown")]
    public void DescriptionJumpStaysWithDaysFolded()
    {
        repo.CreateItem("one");
        using BunitContext ctx = NewContext();
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo("item/1");
        WorklogActions actions = Actions();
        ui.OpenWorklog(actions);
        ui.SetWorklogDays([new WorklogDay(new DateTime(2026, 12, 4), "4 Dec", 1), new WorklogDay(DateTime.MinValue, "Description", 0, WorklogDay.DescriptionEntry)], actions);
        ui.SetMenuExpanded(true);
        IRenderedComponent<SideNav> nav = ctx.Render<SideNav>();

        nav.WaitForAssertion(() => Assert.Equal("false", nav.Find(".nav-sec-h[data-sec=days]").GetAttribute("aria-expanded")), Wait);
        Assert.Equal("Description", nav.Find(".nav-day-description").TextContent);   // outside the fold
        Assert.Empty(nav.FindAll(".nav-day:not(.nav-day-description)"));   // the days themselves stay folded
    }

    // #wi255 1.3: a second side menu on the right. A section header is dragged from one menu to the other (HTML5 drag and drop); the side of each section is saved in the user settings.

    /// <summary>The right menu, beside the left one rendered by the test.</summary>
    private static IRenderedComponent<SideNav> RightMenu(BunitContext ctx) => ctx.Render<SideNav>(p => p.Add(n => n.Right, true));

    private static string[] Sections(IRenderedComponent<SideNav> nav) => [.. nav.FindAll(".nav-sec-h").Select(h => h.GetAttribute("data-sec") ?? "")];

    [Fact(DisplayName = "A section header dragged to the right menu moves there, is saved, and comes back on the right next time")]
    public async Task SectionDraggedToTheRightMenu()
    {
        repo.CreateItem("one");
        using (BunitContext ctx = NewContext())
        {
            IRenderedComponent<SideNav> left = OnAnItem(ctx);
            IRenderedComponent<SideNav> right = RightMenu(ctx);
            left.WaitForAssertion(() => Assert.Equal(["days", "outline"], Sections(left)), Wait);
            Assert.Empty(right.FindAll("nav"));   // no section on the right: the right menu is hidden
            Assert.Equal("true", left.Find(".nav-sec-h[data-sec=days]").GetAttribute("draggable"));

            await left.InvokeAsync(() => left.Find(".nav-sec-h[data-sec=days]").DragStart());
            right.WaitForAssertion(() => Assert.NotNull(right.Find("nav.side-right")), Wait);   // while a section is dragged, the right menu is there to drop on
            await right.InvokeAsync(() => right.Find("nav.side-right").Drop());

            left.WaitForAssertion(() => Assert.Equal(["outline"], Sections(left)), Wait);
            right.WaitForAssertion(() => Assert.Equal(["days"], Sections(right)), Wait);
            await right.InvokeAsync(() => right.Find(".nav-sec-h[data-sec=days]").Click());   // it folds and opens on the right as on the left
            right.WaitForAssertion(() => Assert.Equal(2, right.FindAll(".nav-day").Count), Wait);
            Assert.Empty(left.FindAll(".nav-day"));
            ctx.Services.GetRequiredService<SettingsStore>().Flush();
        }

        Assert.True(new SettingsStore(settingsFile).MenuSectionOnRight("days"));
        using BunitContext again = NewContext();
        IRenderedComponent<SideNav> left2 = OnAnItem(again);
        IRenderedComponent<SideNav> right2 = RightMenu(again);
        right2.WaitForAssertion(() => Assert.Equal(["days"], Sections(right2)), Wait);
        Assert.Equal(["outline"], Sections(left2));

        // and back: dropped on the left menu, the section leaves the right one, which hides with nothing left in it
        await right2.InvokeAsync(() => right2.Find(".nav-sec-h[data-sec=days]").DragStart());
        await left2.InvokeAsync(() => left2.Find("nav.side").Drop());
        left2.WaitForAssertion(() => Assert.Equal(["days", "outline"], Sections(left2)), Wait);
        right2.WaitForAssertion(() => Assert.Empty(right2.FindAll("nav")), Wait);
        Assert.False(again.Services.GetRequiredService<SettingsStore>().MenuSectionOnRight("days"));
    }

    [Fact(DisplayName = "The board's Filters section dragged to the right menu is drawn there and not on the left")]
    public async Task BoardSectionDraggedToTheRight()
    {
        repo.CreateItem("one");
        using BunitContext ctx = NewContext();
        ctx.Services.GetRequiredService<UiService>().SetMenuExpanded(true);
        IRenderedComponent<SideNav> left = ctx.Render<SideNav>();
        IRenderedComponent<SideNav> right = RightMenu(ctx);
        left.WaitForAssertion(() => Assert.Equal(["organise", "filters", "hidden"], Sections(left)), Wait);

        await left.InvokeAsync(() => left.Find(".nav-sec-h[data-sec=filters]").DragStart());
        await right.InvokeAsync(() => right.Find("nav.side-right").Drop());

        left.WaitForAssertion(() => Assert.Equal(["organise", "hidden"], Sections(left)), Wait);
        right.WaitForAssertion(() => Assert.Equal(["filters"], Sections(right)), Wait);
        await right.InvokeAsync(() => right.Find(".nav-sec-h[data-sec=filters]").Click());
        right.WaitForAssertion(() => Assert.False(right.Find("#sec-filters-body").HasAttribute("hidden")), Wait);

        // the right menu shows its sections also while the left one is the icon rail
        await left.InvokeAsync(() => ctx.Services.GetRequiredService<UiService>().ToggleMenuExpanded());
        left.WaitForAssertion(() => Assert.Empty(Sections(left)), Wait);
        Assert.Equal(["filters"], Sections(right));
    }

    [Fact(DisplayName = "A drag that ends without a drop leaves the sections where they were and hides the empty right menu")]
    public async Task DragWithoutDrop()
    {
        repo.CreateItem("one");
        using BunitContext ctx = NewContext();
        IRenderedComponent<SideNav> left = OnAnItem(ctx);
        IRenderedComponent<SideNav> right = RightMenu(ctx);
        left.WaitForAssertion(() => Assert.Equal(["days", "outline"], Sections(left)), Wait);
        await left.InvokeAsync(() => left.Find(".nav-sec-h[data-sec=outline]").DragStart());
        right.WaitForAssertion(() => Assert.NotNull(right.Find("nav.side-right")), Wait);
        await left.InvokeAsync(() => left.Find(".nav-sec-h[data-sec=outline]").DragEnd());
        right.WaitForAssertion(() => Assert.Empty(right.FindAll("nav")), Wait);
        Assert.Equal(["days", "outline"], Sections(left));
    }
}
