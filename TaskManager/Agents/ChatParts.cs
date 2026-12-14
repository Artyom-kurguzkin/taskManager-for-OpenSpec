using System.Text.RegularExpressions;
using TaskManager.Agents.Acp;

namespace TaskManager.Agents;

// What one turn holds, in the order it happened (#wi247 C4, plan 2.2): the column draws one bubble per part. Each part is immutable; a change (a chunk, a status, an answer) replaces it in its place.

/// <summary>One thing the agent did or said in a turn. <see cref="At"/>: when it came (#wi255 n991, its bubble says it); a change made with <c>with</c> keeps it.</summary>
public abstract record ChatPart
{
    public DateTime At { get; init; } = DateTime.Now;

    /// <summary>Two parts are equal by what they say, not by when they came (a part found again by its content: Turn into note, the tests).</summary>
    public virtual bool Equals(ChatPart? other) => other is not null && EqualityContract == other.EqualityContract;
    public override int GetHashCode() => EqualityContract.GetHashCode();
}

/// <summary>
/// One agent message: its <c>agent_message_chunk</c> texts joined, and the <c>agent_thought_chunk</c> texts that came with it (shown folded). A tool call, an event, a plan or a permission ends the message.
/// <paramref name="Index"/>: its number among the chat file's replies (<see cref="ChatLog.Reply"/>) once it was written; what a <c>note</c> line points at.
/// </summary>
/// <paramref name="Note"/>: the note it was turned into (#wi247 C7), shown on the bubble as "→ #nN".
public sealed record ReplyPart(string Text, string Thought = "", int? Index = null, int? Note = null) : ChatPart;

/// <summary>
/// A board event the agent's call wrote: the item, the event's id in its log (null for a plain line, as <c>board_log</c> writes), its kind and its <c>say</c> line.
/// <paramref name="Note"/>: the note a <c>note-added</c> event made. <paramref name="Bubble"/>: how it is drawn, one of <see cref="Created"/>, <see cref="NoteBubble"/>, <see cref="Decision"/>, <see cref="Board"/>.
/// <paramref name="NotSynced"/>: (a stored chat, #wi247 C6) the event is not in the logs on this computer yet; <paramref name="Say"/> is the chat's copy.
/// </summary>
public sealed record EventPart(int Item, string? EventId, string Kind, string Say, string Bubble, int? Note = null, bool NotSynced = false) : ChatPart
{
    public const string Created = "created", NoteBubble = "note", Decision = "decision", Board = "board";

    /// <summary>
    /// Whether the column draws it: not the board's own bookkeeping of an agent's write (<c>agent-stamped</c>, the agent added as a contributor), which the bubble of what it wrote
    /// already stands for. Such events are still kept in the chat file; a stored chat is drawn with the same rule.
    /// </summary>
    public bool Shown => !Bookkeeping(Kind, Say);

    public static bool Bookkeeping(string kind, string say) => kind == "agent-stamped" || (kind == "contributor-added" && say == ChatSession.AgentName);

    /// <summary>The bubble of an event: a made item is blue, a note yellow, a decision red, any other board change grey. <paramref name="decisionNote"/>: the note a note-added event made is a decision.</summary>
    public static string BubbleOf(string kind, bool decisionNote = false) => kind switch
    {
        "created" or "made-from-subtask" or "merged-from" => Created,
        "note-added" => decisionNote ? Decision : NoteBubble,
        "decision" => Decision,
        _ => Board,
    };

    /// <summary>The note a <c>note-added</c> event's say names (<c>n12: title</c>), or null.</summary>
    public static int? NoteOf(string kind, string say) =>
        kind == "note-added" && NoteSay.Match(say) is { Success: true } m && int.TryParse(m.Groups[1].Value, out int id) ? id : null;

    private static readonly Regex NoteSay = new(@"^n(\d+):");
}

/// <summary>
/// A tool call the agent made (not a board one): title (for a command, the command line), kind, status, the files it names (host paths) and its diffs. Never written to the board's log.
/// <paramref name="Output"/>: the text its updates carried (#wi255 n991, drawn as code under the command). <paramref name="Tool"/>: the agent's name for the tool (Bash, Edit), when it says it.
/// </summary>
public sealed record ToolPart(string Id, string? Title, string? Kind, string? Status, IReadOnlyList<string> Paths, IReadOnlyList<ToolDiff> Diffs, string? Output = null, string? Tool = null) : ChatPart;

/// <summary>
/// #wi280 H: a command the owner ran from the item's feed (Add entry, Run command), as the chat pane draws it, like a tool call: the command, where it ran, its exit code (null while it runs) and its output (capped like a tool's).
/// No agent ran it. <paramref name="Id"/> names the run within the chat.
/// </summary>
public sealed record RunPart(string Id, string Command, string Where, int? Exit, string? Output = null) : ChatPart;

public sealed record ToolDiff(string Path, string? OldText, string NewText);

/// <summary>The agent's plan: one per turn, replaced whole by each <c>plan</c> update.</summary>
public sealed record PlanPart(IReadOnlyList<PlanEntry> Entries) : ChatPart;

public sealed record PlanEntry(string Content, string Status);

/// <summary>
/// A permission the agent asked for, answered in the column: <paramref name="Options"/> as the agent gave them; <paramref name="Answer"/> the option picked (its id),
/// <see cref="Cancelled"/>, or null while it waits. <paramref name="Id"/> names it within the chat.
/// </summary>
public sealed record PermissionPart(string Id, string? Title, string? ToolCallId, string? ToolKind, IReadOnlyList<PermissionOption> Options, string? Answer = null) : ChatPart
{
    public const string Cancelled = "cancelled";
    public bool Waiting => Answer is null;
}
