using TaskManager.Agents;

namespace TaskManager.AppState;

/// <summary>One chat as the index lists it (<c>chats</c>): the file's summary and stamp, no file opened.</summary>
/// <summary>#wi280 B: <paramref name="No"/> is the chat's number, <paramref name="Name"/> its name, <paramref name="Item"/> the work item whose feed it is in, <paramref name="Thread"/> and <paramref name="Anchor"/> where a thread starts, <paramref name="LastActive"/> its file's last write.</summary>
public sealed record ChatRow(string Id, DateTime Created, string Computer, string? Agent, string? SessionId, string? FirstPrompt, int Prompts, IReadOnlyList<int> Items,
    int No = 0, string? Name = null, int? Item = null, string? Thread = null, string? Anchor = null, DateTime? LastActive = null);

/// <summary>
/// One indexed line of a chat: the prompt it belongs to (<paramref name="Turn"/>, the prompt's <c>n</c>), its place in the file (<paramref name="Seq"/>, a byte offset), its kind (prompt, reply, event, tool, perm) and text; a tool's <paramref name="OutHash"/> hashes its whole output.
/// #wi280 D: <paramref name="At"/> is the line's own time (its prompt's for a line written before lines had one); <paramref name="Data"/> the line's extras as JSON (a tool's id, title, kind, status, paths and the length of its head in the text; <c>inj</c> on an injected prompt), or null.
/// </summary>
public sealed record ChatTurnRow(string Chat, int Turn, long Seq, string Kind, DateTime? At, string? SessionId, int? Item, string Text, long? OutHash, string? Data = null);

/// <summary>One search hit in the chats: the chat and the turn, the kind of line found, a snippet with the words in [brackets], and its bm25 rank (lower is better).</summary>
public sealed record ChatHit(string Chat, int Turn, string Kind, DateTime? At, string Snippet, double Rank);

/// <summary>
/// #wi263: the one read API of the chat index (<see cref="IndexDb"/>'s chat tables), mirroring <see cref="ItemsCache.Search"/>: the chats list, the search (debounced for the filter box) and one chat's turns, read on a
/// read-only connection of the pool. Where no index is kept (the tests' default) the list falls back to the chat files and the search answers nothing.
/// </summary>
public static class ChatIndex
{
    /// <summary>Whether the repository has a chat index to read (an index folder is set).</summary>
    public static bool Kept(string root) => IndexDb.Of(root) is not null;

    /// <summary>The project's chats, newest first (with <paramref name="item"/>: those whose events or notes touch it, and those of its feed): from the index, else the files. <c>ReadOnly</c>: another computer ran it.</summary>
    public static IReadOnlyList<ChatSummary> Chats(string root, ChatStore store, int? item = null, int limit = 200)
    {
        if (IndexDb.Of(root) is not { } db) return [.. store.List(root).Where(c => item is null || c.Items.Contains(item.Value) || c.Item == item).Take(limit)];
        return [.. db.Chats(item, limit).Select(r => new ChatSummary(r.Id, r.Created, r.Computer, r.Computer != store.Computer, r.Agent, r.FirstPrompt, r.Prompts, r.Items, r.SessionId, r.No, r.Name, r.Item, r.Thread, r.Anchor, r.LastActive))];
    }

    /// <summary>The chats as the index holds them, newest first; empty where no index is kept.</summary>
    public static IReadOnlyList<ChatRow> Rows(string root, int? item = null, int limit = 200) => IndexDb.Of(root)?.Chats(item, limit) ?? [];

    /// <summary>The turns holding every word of <paramref name="query"/> (stemmed, the last a prefix), best first, in <paramref name="chat"/> or in every chat of the project; empty where no index is kept.</summary>
    public static IReadOnlyList<ChatHit> SearchChats(string root, string query, string? chat = null, int limit = 50) => IndexDb.Of(root)?.SearchChats(query, chat, limit) ?? [];

    /// <summary><see cref="SearchChats"/> after a quiet time (<see cref="CacheState.SearchDebounce"/>), on the pool: a newer search of the same chat within it replaces this one, which then answers null.</summary>
    public static async Task<IReadOnlyList<ChatHit>?> SearchChatsAsync(string root, string query, string? chat = null, int limit = 500)
    {
        CacheState s = Caches.S;
        string key = "chats|" + IndexDb.Key(root) + "|" + chat;
        long ticket = s.SearchTickets.AddOrUpdate(key, 1, (_, n) => n + 1);
        if (s.SearchDebounce > TimeSpan.Zero) await Task.Delay(s.SearchDebounce, s.Time).ConfigureAwait(false);
        if (s.SearchTickets.TryGetValue(key, out long now) && now != ticket) return null;
        return await Task.Run(() => SearchChats(root, query, chat, limit)).ConfigureAwait(false);
    }

    /// <summary>One chat's indexed lines, turns <paramref name="fromTurn"/> to <paramref name="toTurn"/>, in the file's order; empty where no index is kept.</summary>
    public static IReadOnlyList<ChatTurnRow> ChatTurns(string root, string chat, int fromTurn = 1, int toTurn = int.MaxValue) => IndexDb.Of(root)?.ChatTurns(chat, fromTurn, toTurn) ?? [];
}
