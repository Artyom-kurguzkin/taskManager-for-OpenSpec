using TaskManager.AppState;

namespace TaskManager.Agents;

/// <summary>
/// The chats of one window's chat panes (#wi255 1.2): every chat pane has its own <see cref="ChatSession"/>, so the panes are independent (their own agent, turns, project and prompts
/// filter). The first chat pane takes the window's own chat (the one that outlives its pane); every further one gets a new chat from <paramref name="make"/>. A pane that closes, or stops
/// being a chat, gives its chat up: a made one is ended (its agent too), the window's waits for the next chat pane.
/// </summary>
public sealed class ChatSessions(ChatSession window, Func<ChatSession>? make) : IAsyncDisposable
{
    private readonly Dictionary<int, ChatSession> held = [];   // by Pane.Id
    private readonly object gate = new();

    /// <summary>The chat of a chat pane: the one it was given, else the window's when no open pane holds it, else a new one.</summary>
    public ChatSession For(Pane pane)
    {
        lock (gate)
        {
            if (held.TryGetValue(pane.Id, out ChatSession? chat)) return chat;
            chat = !held.ContainsValue(window) ? window : make?.Invoke() ?? window;
            held[pane.Id] = chat;
            return chat;
        }
    }

    /// <summary>The panes now: the chats of the panes no longer there (or no longer chats) are given up.</summary>
    public void Keep(IEnumerable<Pane> panes)
    {
        HashSet<int> open = [.. panes.Where(p => p.IsChat).Select(p => p.Id)];
        List<ChatSession> ended = [];
        lock (gate)
            foreach (int id in held.Keys.Where(id => !open.Contains(id)).ToList())
            {
                ChatSession chat = held[id];
                held.Remove(id);
                if (chat != window && !held.ContainsValue(chat)) ended.Add(chat);
            }
        foreach (ChatSession chat in ended) _ = chat.DisposeAsync().AsTask();
    }

    public async ValueTask DisposeAsync()
    {
        List<ChatSession> made;
        lock (gate) { made = [.. held.Values.Where(c => c != window).Distinct()]; held.Clear(); }
        foreach (ChatSession chat in made) await chat.DisposeAsync();
    }
}
