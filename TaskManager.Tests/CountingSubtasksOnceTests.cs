using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Notes;
using Notes.PublicDTOs;
using OpenSpecStore;
using Radzen;
using TaskManager.AppState;
using TaskManager.Components.Pages;
using TaskManager.Tests.Fakes;
using WorkItems;

namespace TaskManager.Tests;

/// <summary>
/// #wi265 1.6 (n1061, owner 6 Dec): the board card said "32/43 subtasks" where the item page's Linked tasks said "32 of 37 done": a bug promoted to a subtask was counted twice on the card
/// (as an open bug and as its subtask). One count, SubtaskTally, for both.
/// </summary>
public sealed class CountingSubtasksOnceTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private const string Me = "Ann Owner";
    private readonly DemoRepo repo = new();
    private readonly string settingsFile = Path.Combine(Path.GetTempPath(), "rtm-tally-settings-" + Guid.NewGuid().ToString("N")[..8] + ".json");

    public void Dispose()
    {
        repo.Dispose();
        try { File.Delete(settingsFile); } catch (IOException) { }
    }

    [Fact(DisplayName = "A card and the item page show the same done of total for an item with a subtask, a plain bug and a bug promoted to a subtask")]
    public async Task CardAndPageCountTheSame()
    {
        int item = repo.CreateItem("Counted");
        using (OpenSpecStoreApi.InRepo(repo.Path))
        {
            int Bug(string body)
            {
                (bool ok, string why, int id) = NotesApi.Create(item, Me);
                Assert.True(ok, why);
                Assert.True(NotesApi.SaveBody(id, body).Success);
                Assert.True(NotesApi.ConvertKind(id, NoteKinds.Bug).Success);
                return id;
            }
            Assert.True(WorkItemsApi.AddSubtask(item, "a plain step").Success);
            Bug("it is late");
            (bool made, string message, string number) = NotesApi.ConvertToSubtask(Bug("it is yellow"));
            Assert.True(made, message);
            Assert.True(WorkItemsApi.SetSubtaskDone(item, number, true).Success);   // 2 subtasks, 1 done, and a plain bug: 1 of 3
        }
        await using BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<UiService>();
        ctx.Services.AddRadzenComponents();
        SettingsStore settings = new(settingsFile);
        settings.Update(s => s with { Name = Me });
        ctx.Services.AddSingleton(settings);
        ctx.Services.AddSingleton<Workspace>();
        Workspace workspace = ctx.Services.GetRequiredService<Workspace>();
        Assert.True(workspace.Open(repo.Path).Success);
        Assert.True(workspace.Opened.Wait(Wait), "opening did not finish on the pool");

        IRenderedComponent<BoardPage> board = ctx.Render<BoardPage>();
        board.WaitForElement($".card[data-id='{item}'] .subs", Wait);
        Assert.Equal("1/3 subtasks", board.Find($".card[data-id='{item}'] .subs").TextContent.Trim());

        IRenderedComponent<WorkItemPage> page = ctx.Render<WorkItemPage>(p => p.Add(c => c.Id, item));
        page.WaitForElement("[data-ctrl-tab]", Wait);
        await page.InvokeAsync(() => page.Find("[data-ctrl-tab] input[value=linked]").Change(true));
        page.WaitForAssertion(() => Assert.Equal("1 of 3 done", page.Find("[data-tile=subtasks] .tile-h .count").TextContent.Trim()), Wait);
    }
}
