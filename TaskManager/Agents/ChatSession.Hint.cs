namespace TaskManager.Agents;

// #wi280 C: the feed hint. A chat of a work item's feed (or of a thread of it) puts one line before the owner's prompt, in the content the agent receives (see FeedHint).
public sealed partial class ChatSession
{
    /// <summary>The feed this chat is in: set by whoever opens a chat of an item (the feed, a thread); a stored chat adopted brings its own (<see cref="FeedOfChat"/>). Null: a free chat, which gets no hint.</summary>
    public FeedLink? Feed { get => feed; set { if (feed == value) return; feed = value; Raise(); } }
    private FeedLink? feed;

    private FeedLink? FeedOfChat() => Feed ?? (adopted?.Summary is { Item: int item } s ? new FeedLink(item, null, s.Thread, s.Anchor) : null);

    /// <summary>The line for the prompt about to be sent from <paramref name="cwd"/> and when it was made; (null, null) when the chat is no feed's or the feed has nothing the agent has not been told.</summary>
    private (string? Text, DateTime? At) HintFor(string cwd, Turn? self = null)
    {
        if (FeedOfChat() is not { } feed) return (null, null);
        DateTime? last; lock (turns) last = turns.LastOrDefault(t => t != self && !t.RunsOnly)?.At;
        if (kind == ChatKind.Stored && adopted is not null && pendingSession is null && !resumed) last = null;   // #wi280 H: a stored chat that goes on in a new session (it cannot resume, or has none to) is told where the feed is again, as a first prompt
        string repo = OpenSpecStore.OpenSpecStoreApi.FindRepoRoot(cwd) ?? cwd;
        Func<string, DateTime?>? rowTime = store is null ? null : key => AppState.ChatFeed.TimeOf(repo, store, key);
        return FeedHint.For(repo, Id, feed, last, rowTime) is { } text ? (text, DateTime.Now) : (null, null);
    }

    /// <summary>Begins the chat's file: for a chat of an item's feed its head names the item (and the thread and entry of a thread).</summary>
    private ChatLog StartChat(ChatStore store, string cwd, bool live)
    {
        string? session = live ? sessionId : null;
        FeedLink? feed = FeedOfChat();
        if (feed is null) return store.Start(cwd, AgentLabel, agentVersion, session, from: adopted?.Summary.Id, sandbox: SandboxKey);
        return feed.Anchor is not null
            ? store.StartThread(cwd, AgentLabel, agentVersion, session, feed.Item, feed.Anchor, feed.Thread, feed.Title, adopted?.Summary.Id, SandboxKey)
            : store.Start(cwd, AgentLabel, agentVersion, session, adopted?.Summary.Id, feed.Item, feed.Title, feed.Thread, sandbox: SandboxKey);
    }
}
