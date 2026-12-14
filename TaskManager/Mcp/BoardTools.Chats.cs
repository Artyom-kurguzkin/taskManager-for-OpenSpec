using System.ComponentModel;
using System.Globalization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using TaskManager.AppState;

namespace TaskManager.Mcp;

/// <summary>#wi263: the project's past agent chats over MCP, read from the chat index (<see cref="ChatIndex"/>): words find turns, a chat id returns its turns as text, an item lists the chats that touched it. A read: no agent, no write.</summary>
public sealed partial class BoardTools
{
    /// <summary>How much text one call returns of a chat's turns; whole turns, and <c>next</c> says where to read on.</summary>
    internal const int ChatTextCap = 20_000;

    [McpServerTool(Name = "board_chats", ReadOnly = true, UseStructuredContent = true)]
    [Description("Search and read the project's past agent chats (kept on this computer, never synced): words find turns best first; chat returns one chat's turns; item lists the chats that touched a work item. Read only.")]
    public Task<ChatsResult> BoardChats(
        [Description("Words to find in the chats' prompts, replies, tool calls and board events (stemmed, the last a prefix): answers hits, best first.")] string? query = null,
        [Description("A chat id (as the hits and the chats list give it): answers its turns as text from `from`, up to 20,000 characters; `next` is the turn to pass as `from` for the rest. With `query`, searches this chat only.")] string? chat = null,
        [Description("A work item number: answers the chats whose board events or notes touched it.")] int? item = null,
        [Description("With `chat`: the first turn to return (default 1).")] int? from = null,
        [Description("How many hits (at most 50) or chats (at most 100) to answer; default 20.")] int limit = 20,
        [Description(RepoHelp)] string? repo = null) =>
        Run(repo, root =>
        {
            if (!ChatIndex.Kept(root) || ChatIndex.Rows(root, limit: 1).Count == 0 && !Directory.Exists(Caches.S.Chats?.Folder(root) ?? "")) throw new McpException("No chat index for this repository yet: open it in the app once.");
            if (query is { } words && words.Trim().Length > 0)
                return new ChatsResult(Hits: [.. ChatIndex.SearchChats(root, words, chat, Math.Clamp(limit, 1, 50)).Select(h => new ChatHitRow(h.Chat, h.Turn, h.Kind, Stamp(h.At), h.Snippet, Math.Round(h.Rank, 3)))]);
            if (chat is { Length: > 0 } id)
            {
                int start = Math.Max(1, from ?? 1);
                IReadOnlyList<ChatTurnRow> rows = ChatIndex.ChatTurns(root, id, start);
                if (rows.Count == 0 && ChatIndex.Rows(root, limit: 200).All(c => c.Id != id)) throw new McpException($"There is no chat {id} in this project: board_chats without arguments lists the chats, and `query` finds turns.");
                List<ChatTurnText> turns = [];
                int length = 0;
                int? next = null;
                foreach (IGrouping<int, ChatTurnRow> turn in rows.GroupBy(r => r.Turn))
                {
                    int size = turn.Sum(r => r.Text.Length);
                    if (turns.Count > 0 && length + size > ChatTextCap) { next = turn.Key; break; }   // whole turns: cut before the one that would pass the cap (the first turn always comes, however long)
                    length += size;
                    turns.AddRange(turn.Select(row => new ChatTurnText(row.Turn, row.Kind, Stamp(row.At), row.Text)));
                }
                return new ChatsResult(Turns: turns, Next: next);
            }
            return new ChatsResult(Chats: [.. ChatIndex.Rows(root, item, Math.Clamp(limit, 1, 100)).Select(c => new ChatListRow(c.Id, Stamp(c.Created) ?? "", c.Computer, c.Agent, c.Prompts, c.FirstPrompt is { Length: > 200 } p ? p[..200] + "…" : c.FirstPrompt, c.Items, c.No > 0 ? "c" + c.No.ToString(CultureInfo.InvariantCulture) : null, c.Name, c.Item, c.Thread, Stamp(c.LastActive)))]);
        });

    private static string? Stamp(DateTime? at) => at?.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
}
