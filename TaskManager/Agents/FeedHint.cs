using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Notes;
using OpenSpecStore;
using WorkItems;

namespace TaskManager.Agents;

/// <summary>Where a chat sits in the feed of a work item (#wi280): its item, the title the hint names it by (null: read from the board), and, for a thread, its name and the feed entry (<c>n&lt;id&gt;</c> or <c>e&lt;id&gt;</c>) it starts from.</summary>
public sealed record FeedLink(int Item, string? Title = null, string? Thread = null, string? Anchor = null);

/// <summary>
/// #wi280 C, decision #n1129: the line the app puts before the owner's prompt in a chat of a work item's feed. It is a pointer, never the feed's text: which item, how to read it with the board tools,
/// and the cut-off time of a thread. The first prompt gets <see cref="First"/>; a later one gets <see cref="Newer"/> only when the feed has entries it has not seen. All the wording is here.
/// </summary>
public static partial class FeedHint
{
    /// <summary>The time as the hint and <c>board_get since/until</c> spell it: ISO, to the second, this computer's time.</summary>
    public static string Stamp(DateTime at) => at.ToString("s", CultureInfo.InvariantCulture);

    /// <summary>The first prompt of a feed-chat; of a thread (<paramref name="until"/> the anchor's time, or null when the entry is not found: <paramref name="anchor"/> is named instead) it also says where the feed stops for it.</summary>
    public static string First(int item, string title, bool thread, string? anchor, DateTime? until)
    {
        string text = $"You are working in work item #wi{item} ({title}). Its feed is your context: read it with board_get id={item} (format detailed)";
        if (!thread || (anchor is null && until is null)) return text + ".";   // a thread of no entry ("New thread") has the whole feed
        return until is { } at ? $"{text}, up to {Stamp(at)}: use until={Stamp(at)}; ignore what came after." : $"{text}, up to the entry {anchor}; ignore what came after it.";
    }

    /// <summary>A later prompt, when the feed has entries newer than <paramref name="since"/>, the last prompt's time.</summary>
    public static string Newer(int item, DateTime since) => $"The feed of #wi{item} has new entries since {Stamp(since)}: read them with board_get id={item} since={Stamp(since)}.";

    /// <summary>
    /// The line for the next prompt of the chat <paramref name="chatId"/> of <paramref name="feed"/> in the project at <paramref name="repo"/>, or null (<paramref name="last"/> is the previous prompt's time, null before the first).
    /// Never throws: a board that cannot be read gives the pointer without the time or title it could not find, or no line for a later prompt.
    /// </summary>
    public static string? For(string repo, string chatId, FeedLink feed, DateTime? last, Func<string, DateTime?>? chatRowTime = null)
    {
        try
        {
            using (OpenSpecStoreApi.InRepo(repo))
            {
                if (last is not { } since)
                {
                    string title = feed.Title ?? WorkItemsApi.Get(feed.Item)?.Title ?? "";
                    bool thread = feed.Anchor is not null || feed.Thread is not null;
                    return First(feed.Item, title, thread, feed.Anchor, thread ? AnchorTime(feed.Item, feed.Anchor, chatRowTime) : null);
                }
                if (feed.Anchor is not null || feed.Thread is not null) return null;   // a thread is the feed up to its entry: what came after is to be ignored, so it is never told of newer entries
                return HasNewer(feed.Item, chatId, since) ? Newer(feed.Item, since) : null;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { ChatStore.Log.LogWarning(e, "The feed hint of #wi{Item} could not be made", feed.Item); return null; }
    }

    /// <summary>When the feed entry <paramref name="anchor"/> (a note <c>n12</c>, an event <c>e40</c> or a chat's row <c>k&lt;chat&gt;:&lt;line&gt;</c>, whose time <paramref name="chatRowTime"/> reads) of the item was written; null when it is not there.</summary>
    private static DateTime? AnchorTime(int item, string? anchor, Func<string, DateTime?>? chatRowTime)
    {
        if (anchor is not { Length: > 1 }) return null;
        if (anchor[0] == 'k') return chatRowTime?.Invoke(anchor);   // #wi280 H: a row of a chat (an ask a thread starts from): its line's time
        if (anchor[0] == 'n' && int.TryParse(anchor.AsSpan(1), out int note)) return NotesApi.Get(note) is { } n && n.WorkItemId == item ? n.Created : null;
        return WorkItemsApi.GetEvents(item).FirstOrDefault(e => e.Id == anchor)?.At;
    }

    /// <summary>Whether the item's feed has an entry after <paramref name="since"/> that this chat did not write itself (its agent's board events carry <c>via</c> = <c>chat:&lt;id&gt;#p&lt;n&gt;</c>, and so does the note-added event of a note it wrote).</summary>
    private static bool HasNewer(int item, string chatId, DateTime since)
    {
        string via = "chat:" + chatId + "#";
        IReadOnlyList<WorkItems.PublicDTOs.WorkItemEvent> events = WorkItemsApi.GetEvents(item);
        bool Own(WorkItems.PublicDTOs.WorkItemEvent e) => e.Via is { } v && v.StartsWith(via, StringComparison.Ordinal);
        HashSet<int> ownNotes = [.. events.Where(e => Own(e) && e.Kind == "note-added" && NoteNo().Match(e.Text) .Success).Select(e => int.Parse(NoteNo().Match(e.Text).Groups[1].Value, CultureInfo.InvariantCulture))];
        return events.Any(e => e.At > since && !Own(e) && e.Kind is not ("note-added" or "note-edited"))
            || NotesApi.GetForWorkItem(item).Any(n => n.Created > since && !ownNotes.Contains(n.Id));
    }

    [GeneratedRegex(@"^n(\d+):")] private static partial Regex NoteNo();
}
