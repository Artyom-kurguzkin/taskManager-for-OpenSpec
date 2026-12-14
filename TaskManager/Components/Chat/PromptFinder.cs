using System.Globalization;
using TaskManager.Agents;

namespace TaskManager.Components.Chat;

/// <summary>
/// What the chat's column shows of the chat (#wi247 C6, plan 2.7), shared by the panel, the prompt strip and the overlay: the prompts selected, the event types and the words. With nothing
/// selected every prompt is searched. One per window, kept by its <see cref="ChatSession"/> (<see cref="ChatSession.Finder"/>); the event types are kept per computer by the overlay.
/// #wi263: a stored chat is no longer a view here: picking one makes it the chat (<see cref="ChatSession.AdoptAsync"/>).
/// </summary>
public sealed class PromptFinder
{
    /// <summary>The event types of plan 2.2, as the overlay names them: the bubble of an event, a tool call, a reply.</summary>
    public static readonly (string Key, string Label)[] Kinds =
    [
        (EventPart.Created, "created a task"), (EventPart.NoteBubble, "logged a note"), (EventPart.Decision, "logged a decision"),
        (EventPart.Board, "other board events"), ("tool", "edited a file or used a tool"), ("reply", "replies"),
    ];

    public bool Open { get; set; }
    /// <summary>The event types kept on this computer were read (once per window).</summary>
    public bool Primed { get; set; }
    /// <summary>The selected prompts, by their place in the chat shown.</summary>
    public HashSet<int> Selected { get; } = [];
    /// <summary>The event types shown; empty: every part.</summary>
    public HashSet<string> Shown { get; } = [];
    public string Words { get; set; } = "";
    /// <summary>#wi263: the prompts (their <c>n</c>, from 1) the chat index found <see cref="Words"/> in, stemmed, in replies, tool calls and events too; null while none was asked or answered. Shown in union with the in-memory test.</summary>
    public IReadOnlySet<int>? Hits { get; set; }   // ponytail: n is the prompt's number in its chat file, the turn's place from 1 while the chat is one file

    /// <summary>Something changed: the panel draws again.</summary>
    public event Action? Changed;
    public void Raise() => Changed?.Invoke();

    /// <summary>Another chat is shown: the selection and the words belonged to the one before, so they are cleared; the event types stay (they are kept per computer).</summary>
    public void Reset() { Selected.Clear(); Words = ""; Hits = null; }

    /// <summary>
    /// What the column draws from <paramref name="turns"/>: the selected prompts (all when none is), those whose prompt or replies hold every word, and in each only the parts of the
    /// event types chosen (a turn with none of them is left out). Nothing chosen: the turns themselves, untouched.
    /// </summary>
    public IReadOnlyList<ChatSession.Turn> Filter(IReadOnlyList<ChatSession.Turn> turns) => Active ? [.. Matches(turns).Select(m => m.Turn)] : turns;

    /// <summary>Whether a selection, words or event types narrow the column.</summary>
    public bool Active => Selected.Count > 0 || Words.Trim().Length > 0 || Shown.Count > 0;

    /// <summary>Where prompt <paramref name="i"/> of <paramref name="turns"/> is among the turns the column draws, or null when it does not draw it.</summary>
    public int? ShownAt(IReadOnlyList<ChatSession.Turn> turns, int i)
    {
        int at = 0;
        foreach ((int index, _) in Matches(turns)) { if (index == i) return at; at++; }
        return null;
    }

    private List<(int Index, ChatSession.Turn Turn)> Matches(IReadOnlyList<ChatSession.Turn> turns)
    {
        string[] words = Words.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        List<(int, ChatSession.Turn)> shown = [];
        for (int i = 0; i < turns.Count; i++)
        {
            ChatSession.Turn t = turns[i];
            if (Selected.Count > 0 && !Selected.Contains(i)) continue;
            string text = t.Prompt + "\n" + string.Join("\n", t.Parts.OfType<ReplyPart>().Select(r => r.Text));
            if (Hits?.Contains(i + 1) != true && !words.All(w => text.Contains(w, StringComparison.CurrentCultureIgnoreCase))) continue;   // the index's hits (stemmed, tool and event text too) or the in-memory test
            if (Shown.Count == 0) { shown.Add((i, t)); continue; }
            ChatPart[] parts = [.. t.Parts.Where(p => p is PermissionPart { Waiting: true } || KindOf(p) is { } k && Shown.Contains(k))];   // a question waiting is always shown
            if (parts.Length == 0) continue;
            shown.Add((i, new ChatSession.Turn(t.Prompt) { At = t.At, Parts = parts, Error = t.Error, Waiting = t.Waiting, StopReason = t.StopReason }));
        }
        return shown;
    }

    /// <summary>The event type of a part; null for the plan and permissions, which no type shows.</summary>
    public static string? KindOf(ChatPart p) => p switch
    {
        EventPart e => e.Bubble,
        ToolPart or RunPart => "tool",
        ReplyPart => "reply",
        _ => null,
    };

    /// <summary>A prompt's or a chat's time as the strip and the overlay say it: "Mon 10:02" this week, "2 Nov 10:02" before.</summary>
    public static string When(DateTime at) =>
        at.ToString(DateTime.Now.Date - at.Date < TimeSpan.FromDays(6) ? "ddd HH:mm" : "d MMM HH:mm", CultureInfo.InvariantCulture);

    /// <summary>A prompt's first 200 characters, on one line.</summary>
    public static string Head(string prompt)
    {
        string one = string.Join(" ", prompt.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return one.Length <= 200 ? one : one[..200] + "…";
    }
}
