using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Radzen;
using TaskManager.AppState;
using TaskManager.Components.Pages;
using TaskManager.Tests.Fakes;

namespace TaskManager.Tests;

/// <summary>#wi215 1.42: the pop-out and back icons of the work item's header lead the row, before the item's number, instead of sitting at its right end.</summary>
public sealed class ArrangingTheWorkItemHeaderTests : IDisposable
{
    private readonly DemoRepo main = new();
    private readonly string settingsFile = Path.Combine(Path.GetTempPath(), "rtm-header-" + Guid.NewGuid().ToString("N")[..8] + ".json");
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    public void Dispose()
    {
        main.Dispose();
        try { File.Delete(settingsFile); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    [Fact(DisplayName = "The pop-out and back icons come before the item's number in the header")]
    public async Task IconsLeadTheHeader()
    {
        int item = main.CreateItem("Header icons");
        await using BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<UiService>();
        ctx.Services.AddRadzenComponents();
        ctx.Services.AddSingleton(new SettingsStore(settingsFile));
        ctx.Services.AddSingleton<Workspace>();
        Workspace workspace = ctx.Services.GetRequiredService<Workspace>();
        Assert.True(workspace.Open(main.Path).Success);
        Assert.True(workspace.Opened.Wait(Wait), "opening did not finish on the pool");
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo($"item/{item}");

        IRenderedComponent<WorkItemPage> page = ctx.Render<WorkItemPage>(p => p.Add(c => c.Id, item));
        page.WaitForElement(".head h2.num", Wait);

        string[] order = page.FindAll(".head > *").Select(e => e.LocalName == "h2" ? "number" : e.GetAttribute("aria-label") ?? e.ClassName ?? "").ToArray();
        int number = Array.IndexOf(order, "number");
        Assert.True(number > 0, "the number is not the first thing in the header");
        Assert.Equal(new[] { "Separate window", "Back" }, order[..number]);
    }
}
