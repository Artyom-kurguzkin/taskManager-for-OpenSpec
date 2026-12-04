using Notes;
using OpenSpecStore;
using TaskManager.Tests.Fakes;
using WorkItems;
using WorkItems.PublicDTOs;

namespace TaskManager.Tests;

/// <summary>
/// #wi250 (owner, 3 Dec): a note promoted to a subtask (tasks.md gets "&lt;title&gt; #nN"), then renamed, left the subtask on the old title.
/// The rename rewrites the subtask lines that refer to the note, so the file other computers sync and agents read says the same as the note.
/// </summary>
public sealed class RenamingAPromotedNoteTests : IDisposable
{
    private readonly DemoRepo repo = new();
    private readonly IDisposable inRepo;
    private readonly int item;

    public RenamingAPromotedNoteTests()
    {
        item = repo.CreateItem("Item with notes");
        inRepo = OpenSpecStoreApi.InRepo(repo.Path);
    }

    public void Dispose() { inRepo.Dispose(); repo.Dispose(); }

    private int PromotedNote(string title)
    {
        (bool ok, string why, int id) = NotesApi.Create(item, "me");
        Assert.True(ok, why);
        Assert.True(NotesApi.SetTitle(id, title).Success);
        Assert.True(NotesApi.ConvertToSubtask(id).Success);
        return id;
    }

    private string[] Subtasks() => [.. WorkItemsApi.Get(item)!.Subtasks.Select(s => s.Text)];

    [Fact(DisplayName = "Renaming a note in the note page renames the subtask made from it")]
    public void SetTitleRenamesTheSubtask()
    {
        int note = PromotedNote("old name");
        int other = PromotedNote("another one");

        Assert.True(NotesApi.SetTitle(note, "new name").Success);

        Assert.Equal([$"new name #n{note}", $"another one #n{other}"], Subtasks());
    }

    [Fact(DisplayName = "Saving a note's editor with a new title renames the subtask made from it and keeps its tick")]
    public void SaveEditRenamesTheSubtask()
    {
        int note = PromotedNote("old name");
        Assert.True(WorkItemsApi.SetSubtaskDone(item, WorkItemsApi.Get(item)!.Subtasks[0].Number, true).Success);

        Assert.True(NotesApi.SaveEdit(note, "some text\n", "new name").Success);

        Assert.Equal([$"new name #n{note}"], Subtasks());
        Assert.True(WorkItemsApi.Get(item)!.Subtasks[0].Done);
    }

    [Fact(DisplayName = "Renaming a note nobody promoted, or promoted to nothing, leaves the subtasks alone")]
    public void OtherSubtasksStay()
    {
        Assert.True(WorkItemsApi.AddSubtask(item, "a plain step").Success);
        int promoted = PromotedNote("keep me");
        (bool ok, string why, int plain) = NotesApi.Create(item, "me");
        Assert.True(ok, why);

        Assert.True(NotesApi.SetTitle(plain, "just a note").Success);

        Assert.Equal(["a plain step", $"keep me #n{promoted}"], Subtasks());
    }

    [Fact(DisplayName = "Editing a subtask's text keeps the agent stamp on its line and its tick")]
    public void EditingKeepsTheAgentStamp()
    {
        Assert.True(WorkItemsApi.AddSubtask(item, "first wording", "Claude").Success);
        string number = WorkItemsApi.Get(item)!.Subtasks[0].Number;
        Assert.True(WorkItemsApi.SetSubtaskDone(item, number, true).Success);

        Assert.True(WorkItemsApi.SetSubtaskText(item, number, "second wording").Success);

        Subtask edited = WorkItemsApi.Get(item)!.Subtasks[0];
        Assert.Equal(("second wording", "Claude", true), (edited.Text, edited.Agent, edited.Done));
    }

    [Fact(DisplayName = "Renaming a promoted note keeps the agent stamp of its subtask")]
    public void RenameKeepsTheAgentStamp()
    {
        int note = PromotedNote("old name");
        string number = WorkItemsApi.Get(item)!.Subtasks[0].Number;
        Assert.True(WorkItemsApi.SetSubtaskText(item, number, $"old name #n{note}", "Claude").Success);

        Assert.True(NotesApi.SaveEdit(note, "some text\n", "new name").Success);

        Subtask renamed = WorkItemsApi.Get(item)!.Subtasks[0];
        Assert.Equal(($"new name #n{note}", "Claude"), (renamed.Text, renamed.Agent));
    }

    [Fact(DisplayName = "Saving a note's editor with the default title and a new text names the subtask after the new first line")]
    public void DefaultTitleTakesTheNewBody()
    {
        int note = PromotedNote("old name");
        Assert.True(NotesApi.SaveBody(note, "the old text\n").Success);
        Assert.Equal("the old text\n", NotesApi.Get(note)!.Body);   // the page has shown it

        Assert.True(NotesApi.SaveEdit(note, "fresh first line\nmore\n", "New note").Success);

        Assert.Equal([$"fresh first line #n{note}"], Subtasks());
    }

    [Fact(DisplayName = "Saving a note's editor with the default title and no text leaves the subtask alone")]
    public void DefaultTitleWithAnEmptyBodyLeavesTheSubtask()
    {
        int note = PromotedNote("old name");

        Assert.True(NotesApi.SaveEdit(note, "", "New note").Success);

        Assert.Equal([$"old name #n{note}"], Subtasks());
    }
}
