using TaskManager.AppState;

namespace TaskManager.Agents;

/// <summary>
/// The chats of one window (#wi255 1.2): every chat pane has its own <see cref="ChatSession"/>, so the panes are independent (their own agent, turns, project and prompts
/// filter). The first chat pane takes the window's own chat (the one that outlives its pane); every further one gets a new chat from <paramref name="make"/>. A pane that closes, or stops
/// being a chat, gives its chat up: a made one is ended (its agent too), the window's waits for the next chat pane.
/// #wi280 D: a chat has one live session, whoever shows it. The feed of a work item keeps its feed-chat's session here (<see cref="ForFeed"/>), looked up by the item or by the chat's id
/// (<see cref="Find"/>); a chat pane shows the same session when it is given it (<see cref="Attach"/>), and the feed hears every session (<see cref="All"/>, <see cref="Changed"/>), whichever pane holds it.
/// </summary>
public sealed class ChatSessions(ChatSession window, Func<ChatSession>? make) : IAsyncDisposable
{
    private readonly Dictionary<int, ChatSession> held = [];   // by Pane.Id
    private readonly Dictionary<int, ChatSession> feeds = [];  // by work item: the live feed-chat (#wi280 D)
    private readonly Dictionary<string, ChatSession> threads = [];  // by chat id: the live session of a thread of an item's feed (#wi280 H)
    private readonly object gate = new();

    /// <summary>The set of sessions changed: a session was made for a pane or a feed, or given up. The feed listens to the sessions that name its item again.</summary>
    public event Action? Changed;

    /// <summary>The chat of a chat pane: the one it was given, else the window's when no open pane holds it, else a new one.</summary>
    public ChatSession For(Pane pane)
    {
        ChatSession chat;
        lock (gate)
        {
            if (held.TryGetValue(pane.Id, out ChatSession? have)) return have;
            chat = !held.ContainsValue(window) && !feeds.ContainsValue(window) ? window : make?.Invoke() ?? window;
            held[pane.Id] = chat;
        }
        Changed?.Invoke();
        return chat;
    }

    /// <summary>
    /// #wi280 D: shows <paramref name="chat"/> in <paramref name="pane"/> (the pane opened on a chat the feed already runs): the pane and the feed share the one session. The session the pane had before is given
    /// up as <see cref="Keep"/> does when nothing else holds it.
    /// </summary>
    public void Attach(Pane pane, ChatSession chat)
    {
        ChatSession? before;
        lock (gate) { held.TryGetValue(pane.Id, out before); held[pane.Id] = chat; }
        if (before is not null && before != chat) Release(before);
        Changed?.Invoke();
    }

    /// <summary>
    /// #wi280 D: the live session of work item <paramref name="item"/>'s feed-chat: the one a pane or an earlier ask of the feed made for it, else a new one that names the item (its first prompt then starts a chat of the item's feed).
    /// One per item: the feed and a pane showing the chat share it.
    /// </summary>
    public ChatSession ForFeed(int item)
    {
        ChatSession chat;
        lock (gate)
        {
            if (feeds.TryGetValue(item, out ChatSession? have)) return have;
            ChatSession? shown = held.Values.Distinct().FirstOrDefault(c => c.FeedItem == item && c.Feed is { Thread: null });   // a pane's chat that already is the item's (a thread's is not)
            if (shown is not null) { feeds[item] = shown; return shown; }
            chat = make?.Invoke() ?? window;   // without a maker (a window that cannot make chats) the window's own is the only one
            chat.FeedItem = item;
            feeds[item] = chat;
        }
        Changed?.Invoke();
        return chat;
    }

    /// <summary>
    /// #wi280 H: the live session of the thread whose chat has id <paramref name="chatId"/>, a thread of work item <paramref name="item"/>'s feed: the one a pane already shows for it, else the one an earlier ask in it made, else a new one
    /// (empty until its chat is adopted: <see cref="ChatSession.AdoptAsync"/>). One per thread: the feed's Ask in every view of the item, and a thread pane, share it.
    /// </summary>
    public ChatSession ForThread(int item, string chatId)
    {
        ChatSession chat;
        lock (gate)
        {
            if (threads.TryGetValue(chatId, out ChatSession? have)) return have;
            ChatSession? shown = held.Values.Distinct().FirstOrDefault(c => c.Id == chatId);   // a pane's chat that already is the thread's
            if (shown is not null) { threads[chatId] = shown; return shown; }
            chat = make?.Invoke() ?? window;
            chat.FeedItem = item;
            threads[chatId] = chat;
        }
        Changed?.Invoke();
        return chat;
    }

    /// <summary>Every live session of the window now (the panes', the feeds' and the threads'), each once.</summary>
    public IReadOnlyList<ChatSession> All()
    {
        lock (gate) return [.. held.Values.Concat(feeds.Values).Concat(threads.Values).Distinct()];
    }

    /// <summary>
    /// #wi255 1.34: the work items of project <paramref name="root"/> whose chat waits on the owner now (a permission to answer, a plan to approve): the one place the board's cards, the list's rows and the calendar's rows read it from.
    /// An item is not listed once the request is answered or its chat has ended.
    /// </summary>
    public IReadOnlySet<int> WaitingItems(string root) =>
        All().Where(c => c.FeedItem is not null && c.WaitsForOwner && c.BelongsTo(root) && c.Project is not null).Select(c => c.FeedItem!.Value).ToHashSet();

    /// <summary>The live session whose chat has this id, or null: the one session a feed and a pane both show.</summary>
    public ChatSession? Find(string chatId) => All().FirstOrDefault(c => c.Id == chatId);

    /// <summary>The live sessions of work item <paramref name="item"/>'s feed (its feed-chat and its threads), whichever pane holds them.</summary>
    public IReadOnlyList<ChatSession> Live(int item) => [.. All().Where(c => c.FeedItem == item)];

    /// <summary>
    /// #wi280 H: makes <paramref name="session"/> (the live session of work item <paramref name="item"/>'s feed-chat, or of the thread whose chat is <paramref name="thread"/>) continue the chat the item already has after an app restart
    /// (decision #n1127: one feed-chat per item): its newest feed-chat (a chat of the item that is no thread's, not another computer's), or the thread's own chat. Adopted lazily: no agent starts until the first send, which resumes the
    /// agent's session when it can, else starts a new session in the same chat file and tells it where the feed is again. Nothing when the session has its chat already (an earlier ask or run, a pane that adopted it) or the item has none.
    /// Read on the pool, not on the window's thread.
    /// </summary>
    public static async Task ContinueAsync(ChatSession session, ChatStore store, string root, int item, string? thread)
    {
        if (session.Started) return;
        StoredChat? stored = null;
        IReadOnlyList<ChatSession.Turn> turns = [];
        await Task.Run(() =>
        {
            string? id = thread ?? ChatIndex.Chats(root, store, item, 500).Where(c => c.Item == item && c.Thread is null && !c.ReadOnly).OrderByDescending(c => c.Created).FirstOrDefault()?.Id;
            if (id is null || store.Load(root, id) is not { } chat) return;
            stored = chat;
            using (OpenSpecStore.OpenSpecStoreApi.InRepo(root)) turns = StoredTurns.From(chat, n => NotesCache.Snapshot().Notes.FirstOrDefault(x => x.Id == n)?.IsDecision == true);
        });
        if (stored is not null && !session.Started) await session.AdoptAsync(stored, root, turns, lazy: true);
    }

    /// <summary>#wi280 H: how the chat files of this window name their agent (a thread the feed starts names it the same, so the chat adopted later is not another agent's).</summary>
    public string AgentLabel => window.AgentLabel;

    /// <summary>The panes now: the chats of the panes no longer there (or no longer chats) are given up.</summary>
    public void Keep(IEnumerable<Pane> panes)
    {
        HashSet<int> open = [.. panes.Where(p => p.IsChat).Select(p => p.Id)];
        List<ChatSession> gone = [];
        lock (gate)
            foreach (int id in held.Keys.Where(id => !open.Contains(id)).ToList())
            {
                gone.Add(held[id]);
                held.Remove(id);
            }
        foreach (ChatSession chat in gone) Release(chat);
        if (gone.Count > 0) Changed?.Invoke();
    }

    /// <summary>A chat nothing holds any more (no pane, no feed) is ended, its agent too; the window's own waits for the next chat pane.</summary>
    private void Release(ChatSession chat)
    {
        bool ended;
        lock (gate) ended = chat != window && !held.ContainsValue(chat) && !feeds.ContainsValue(chat) && !threads.ContainsValue(chat);
        if (ended) _ = chat.DisposeAsync().AsTask();
    }

    public async ValueTask DisposeAsync()
    {
        List<ChatSession> made;
        lock (gate) { made = [.. held.Values.Concat(feeds.Values).Concat(threads.Values).Where(c => c != window).Distinct()]; held.Clear(); feeds.Clear(); threads.Clear(); }
        foreach (ChatSession chat in made) await chat.DisposeAsync();
    }
}
