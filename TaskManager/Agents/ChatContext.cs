using System.Text;
using TaskManager.AppState;

namespace TaskManager.Agents;

/// <summary>
/// #wi263 2.2: a stored chat as context for the first prompt of a new agent session that continues it (the agent no longer had the old session, or never ran it: another computer's chat).
/// Markdown within a budget of tokens (4 characters each): the last three turns always, then the turns the chat index finds the prompt's words in (best first), then the older ones
/// newest first, each whole or not at all; written in the chat's order. A turn is its prompt, its replies, its tool titles and its board events.
/// </summary>
public static class ChatContext
{
    public const int CharsPerToken = 4;

    /// <summary>The context text, and how many of the chat's turns it holds.</summary>
    public static (string Text, int Kept, int Of) For(string root, string chatId, IReadOnlyList<ChatSession.Turn> turns, string prompt, int budgetTokens, string? computer, string? agent, DateTime created)
    {
        string[] texts = [.. turns.Select(TurnText)];
        long left = Math.Max(budgetTokens, 1) * (long)CharsPerToken;
        HashSet<int> kept = [];
        void Take(int i) { if (kept.Add(i)) left -= texts[i].Length; }
        for (int i = Math.Max(0, turns.Count - 3); i < turns.Count; i++) Take(i);   // the last three, whatever they cost
        IEnumerable<int> hits = [];
        try { hits = ChatIndex.SearchChats(root, prompt, chatId).Select(h => h.Turn - 1).Where(i => i >= 0 && i < turns.Count); }   // ponytail: no index, no hits; the older turns still follow
        catch (Exception) { }
        foreach (int i in hits.Concat(Enumerable.Range(0, turns.Count).Reverse()))
            if (!kept.Contains(i) && texts[i].Length <= left) Take(i);
        StringBuilder sb = new();
        sb.Append($"# Earlier chat ({kept.Count} of {turns.Count} turns)\n");
        sb.Append($"Chat {chatId} of {created:yyyy-MM-dd HH:mm}; owner's computer {computer ?? "unknown"}; agent {agent ?? "unknown"}. Turns left out are older and did not match the question.\n");
        foreach (int i in kept.Order()) sb.Append('\n').Append(texts[i]);
        return (sb.ToString(), kept.Count, turns.Count);
    }

    private static string TurnText(ChatSession.Turn t, int i)
    {
        StringBuilder sb = new();
        sb.Append($"## {i + 1}. {t.At:yyyy-MM-dd HH:mm}\n**Owner:** {t.Prompt}\n");
        foreach (ChatPart p in t.Parts)
            switch (p)
            {
                case ReplyPart { Text.Length: > 0 } r: sb.Append($"**Agent:** {r.Text}\n"); break;
                case ToolPart tool when (tool.Title ?? tool.Tool) is { Length: > 0 } title: sb.Append($"- tool: {title}\n"); break;
                case RunPart run: sb.Append($"- ran: {run.Command}\n"); break;
                case EventPart e: sb.Append($"- #wi{e.Item} {e.Kind}: {e.Say}\n"); break;
            }
        if (t.Error is { } error) sb.Append($"- ended: {error}\n");
        return sb.ToString();
    }
}
