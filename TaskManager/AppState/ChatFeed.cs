using System.Globalization;
using System.Text.Json.Nodes;
using TaskManager.Agents;

namespace TaskManager.AppState;

/// <summary>
/// One row of a work item's feed that a chat gave (#wi280 D): an ask, an injected line, a reply, a command, a permission waiting for its answer, or the row of a thread. <see cref="Group"/> is the feed filter that shows it
/// (Asks, Replies, Commands, Threads). <paramref name="Order"/> is its place among the chat rows (the order they were written in); the feed breaks ties of time with it. <paramref name="Live"/> and <paramref name="Pending"/>:
/// the running session a row streams from, and its permission to answer. <paramref name="Anchor"/>: of a thread's row, the feed entry it starts from. <paramref name="Turn"/> is the number of the prompt its turn answers (the <c>#p&lt;n&gt;</c> of a board event's <c>via</c>); an ask and its replies and commands share it.
/// </summary>
public sealed record ChatFeedRow(string Chat, string Label, string Name, string? Thread, string Key, string Kind, DateTime At, long Order, string Text,
    string? Title = null, string? ToolKind = null, string? Status = null, string? Output = null, IReadOnlyList<string>? Paths = null, ChatSession? Live = null, PermissionPart? Pending = null, int? Exit = null, string? Where = null, int Turn = 0, string? Anchor = null)
{
    public const string Ask = "ask", Injected = "injected", Reply = "reply", Command = "command", Permission = "permission", ThreadRow = "thread", Run = "run";

    /// <summary>The feed filter that shows the row: asks (the owner's prompts and the lines the app injected), replies, commands (tool calls and permissions waiting) or threads.</summary>
    public string Group => Kind switch { Ask or Injected => "asks", Reply => "replies", Command or Permission or Run => "commands", _ => "threads" };

    /// <summary>The owner wrote it (an ask, or a line the app injected for them); the agent wrote the rest.</summary>
    public bool ByOwner => Group == "asks" || Kind == Run;   // a command the owner ran from the feed (chunk I) is theirs, not the agent's
}

/// <summary>
/// The chat rows of a work item's feed (#wi280 D, decision #n1126): the indexed lines of every chat whose head names the item (its feed-chat and its threads), read from the chat index, never by opening a chat file
/// (where no index is kept, as in the tests, from the files); and, for a chat whose turn is running, that turn's rows as they stream, from its live session. Nothing of a chat is written to <c>openspec/</c>.
/// </summary>
public static class ChatFeed
{
    /// <summary>How many chats of an item are read (newest first); far more than an item has.</summary>
    private const int MostChats = 500;

    /// <summary>
    /// The item's stored chat rows, oldest first (the feed sorts them among its notes and events by <see cref="ChatFeedRow.At"/>). <paramref name="live"/>: the sessions whose turn may be running; a running turn's lines
    /// are left out here (the index learns of a turn when it ends): <see cref="Streaming"/> gives them from the session.
    /// </summary>
    public static IReadOnlyList<ChatFeedRow> Rows(string root, ChatStore store, int item, IReadOnlyCollection<ChatSession>? live = null)
    {
        Dictionary<string, int> running = [];   // chat -> the number of its running turn: those lines are the session's
        foreach ((ChatSession _, ChatSession.Turn turn) in Running(live, item))
            if (turn.ChatId is { } chatId) running[chatId] = turn.No;
        List<ChatFeedRow> rows = [];
        long order = 0;
        bool kept = ChatIndex.Kept(root);
        foreach (ChatSummary chat in ChatIndex.Chats(root, store, item, MostChats).Where(c => c.Item == item).OrderBy(c => c.Created).ThenBy(c => c.Id, StringComparer.Ordinal))
        {
            if (chat.Thread is not null) rows.Add(new ChatFeedRow(chat.Id, chat.Label, chat.Name ?? chat.Label, chat.Thread, "t" + chat.Id, ChatFeedRow.ThreadRow, chat.Created, order++, chat.Name ?? chat.Thread, Anchor: chat.Anchor));
            int skip = running.GetValueOrDefault(chat.Id, -1);
            List<ChatFeedRow> chatRows = [];
            Dictionary<string, int> tools = [];   // a tool call written when it appeared and again when it finished is one row, at the first line's place
            foreach (ChatTurnRow line in kept ? ChatIndex.ChatTurns(root, chat.Id, 0) : FromFile(root, store, chat.Id))
            {
                if (line.Turn == skip) continue;
                DateTime at = line.At ?? chat.Created;
                switch (line.Kind)
                {
                    case "prompt":
                        chatRows.Add(new ChatFeedRow(chat.Id, chat.Label, chat.Name ?? "", chat.Thread, $"k{chat.Id}:{line.Seq}", Injected(line) ? ChatFeedRow.Injected : ChatFeedRow.Ask, at, order++, line.Text, Turn: line.Turn));
                        break;
                    case "reply":
                        if (line.Text.Trim().Length > 0) chatRows.Add(new ChatFeedRow(chat.Id, chat.Label, chat.Name ?? "", chat.Thread, $"k{chat.Id}:{line.Seq}", ChatFeedRow.Reply, at, order++, line.Text, Turn: line.Turn));
                        break;
                    case "tool":
                        ChatFeedRow tool = ToolRow(chat, line, order);
                        if (Id(line) is { Length: > 0 } id && tools.TryGetValue(id, out int at0))
                            chatRows[at0] = chatRows[at0] with { Title = tool.Title ?? chatRows[at0].Title, ToolKind = tool.ToolKind ?? chatRows[at0].ToolKind, Status = tool.Status ?? chatRows[at0].Status, Output = tool.Output ?? chatRows[at0].Output, Paths = tool.Paths is { Count: > 0 } ? tool.Paths : chatRows[at0].Paths };
                        else
                        {
                            if (Id(line) is { Length: > 0 } fresh) tools[fresh] = chatRows.Count;
                            chatRows.Add(tool);
                            order++;
                        }
                        break;
                    case "run":   // #wi280 I: a command the owner ran from the feed
                        chatRows.Add(RunRow(chat, line, order++));
                        break;
                    case "perm":
                        chatRows.Add(new ChatFeedRow(chat.Id, chat.Label, chat.Name ?? "", chat.Thread, $"k{chat.Id}:{line.Seq}", ChatFeedRow.Permission, at, order++, line.Text, Turn: line.Turn));
                        break;
                }
            }
            // a stored turn is over: a command it left pending or running (a chat file written before a turn's end settled them) shows as ended
            for (int i = 0; i < chatRows.Count; i++)
                if (chatRows[i] is { Kind: ChatFeedRow.Command, Status: null or "pending" or "in_progress" } open) chatRows[i] = open with { Status = ChatSession.ToolEnded };
            rows.AddRange(chatRows);
        }
        return rows;
    }

    /// <summary>When the line a chat row's key (<c>k&lt;chat&gt;:&lt;line&gt;</c>, the anchor of a thread started from an ask or a reply) names was written; null for any other key or a line not found. Read from the chat index, from the chat's file where none is kept.</summary>
    public static DateTime? TimeOf(string root, ChatStore store, string key)
    {
        int colon = key.LastIndexOf(':');
        if (key.Length < 4 || key[0] != 'k' || colon < 2 || !long.TryParse(key.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out long seq)) return null;
        string chat = key[1..colon];
        try { return (ChatIndex.Kept(root) ? ChatIndex.ChatTurns(root, chat, 0) : FromFile(root, store, chat)).FirstOrDefault(l => l.Seq == seq)?.At; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { return null; }
    }

    /// <summary>The turns running now in the sessions of <paramref name="item"/>'s feed (a session's last turn while it runs).</summary>
    private static IEnumerable<(ChatSession Session, ChatSession.Turn Turn)> Running(IReadOnlyCollection<ChatSession>? live, int item)
    {
        foreach (ChatSession s in live ?? [])
            if (s.FeedItem == item && s.Running && s.Turns is { Count: > 0 } turns && turns[^1] is { } turn) yield return (s, turn);
    }

    /// <summary>The rows of the turns running now in <paramref name="live"/>'s sessions of work item <paramref name="item"/>, as they stand: the ask, each reply, command and waiting permission, in the order they happened.</summary>
    public static IReadOnlyList<ChatFeedRow> Streaming(IReadOnlyCollection<ChatSession> live, int item)
    {
        List<ChatFeedRow> rows = [];
        long order = 0;
        foreach ((ChatSession session, ChatSession.Turn turn) in Running(live, item)) rows.AddRange(StreamingRows(session, turn, ref order));
        foreach (ChatSession session in live)   // #wi280 I: the commands the owner is running from the item's feed, with the output so far
            if (session.FeedItem == item)
                foreach (FeedRun run in session.LiveRuns)
                {
                    JsonObject? head = session.StoredLog?.Head;
                    int no = head?["no"] is JsonValue nv && nv.TryGetValue(out int n) && n > 0 ? n : 0;
                    rows.Add(new ChatFeedRow(session.Id, no > 0 ? "c" + no.ToString(CultureInfo.InvariantCulture) : "", (string?)head?["name"] ?? "", (string?)head?["thread"], $"k{session.Id}:run{run.Id}", ChatFeedRow.Run, run.At, order++, run.Command,
                        run.Command, "run", run.Status, run.Output.Length > 0 ? run.Output : null, Live: session, Exit: run.Exit, Where: run.Where));
                }
        return rows;
    }

    // ── what a stored line holds ──

    private static bool Injected(ChatTurnRow line) => Extras(line)?["inj"] is JsonValue v && v.TryGetValue(out bool injected) && injected;

    private static string? Id(ChatTurnRow line) => (string?)Extras(line)?["id"];

    private static JsonObject? Extras(ChatTurnRow line)
    {
        if (line.Data is not { Length: > 0 } data) return null;
        try { return JsonNode.Parse(data) as JsonObject; }
        catch (System.Text.Json.JsonException) { return null; }
    }

    /// <summary>A command from a tool line: its title (the command), kind and status as the line says them, its output (the index keeps its first 512 characters) and the files it names.</summary>
    private static ChatFeedRow ToolRow(ChatSummary chat, ChatTurnRow line, long order)
    {
        JsonObject? extras = Extras(line);
        string? output = null;
        if (line.OutHash is not null && extras?["hl"] is JsonValue hl && hl.TryGetValue(out int head) && line.Text.Length > head + 1) output = line.Text[(head + 1)..];
        IReadOnlyList<string> paths = [.. (extras?["paths"] as JsonArray ?? []).Select(p => (string?)p).OfType<string>()];
        string title = (string?)extras?["title"] ?? (extras is null ? line.Text : "");
        return new ChatFeedRow(chat.Id, chat.Label, chat.Name ?? "", chat.Thread, $"k{chat.Id}:{line.Seq}", ChatFeedRow.Command, line.At ?? chat.Created, order, title,
            title, (string?)extras?["kind"], (string?)extras?["status"], output, paths, Turn: line.Turn);
    }

    /// <summary>A command the owner ran (a <c>run</c> line): the command, where it ran, its exit code and its output as the line holds it.</summary>
    private static ChatFeedRow RunRow(ChatSummary chat, ChatTurnRow line, long order)
    {
        JsonObject? extras = Extras(line);
        string? output = null;
        if (line.OutHash is not null && extras?["hl"] is JsonValue hl && hl.TryGetValue(out int head) && line.Text.Length > head + 1) output = line.Text[(head + 1)..];
        int? exit = extras?["exit"] is JsonValue ev && ev.TryGetValue(out int code) ? code : null;
        string title = (string?)extras?["title"] ?? "";
        return new ChatFeedRow(chat.Id, chat.Label, chat.Name ?? "", chat.Thread, $"k{chat.Id}:{line.Seq}", ChatFeedRow.Run, line.At ?? chat.Created, order, title, title, "run", exit is null or 0 ? "completed" : "failed", output, Exit: exit, Where: (string?)extras?["where"]);
    }

    /// <summary>Where no index is kept, the chat's lines read from its file, as the index would hold them.</summary>
    private static IEnumerable<ChatTurnRow> FromFile(string root, ChatStore store, string chat)
    {
        if (store.Load(root, chat) is not { } stored) yield break;
        DateTime? promptAt = null;
        long seq = 0;   // the line's place in the file stands in for the byte offset an index keeps
        foreach (StoredLine line in stored.Lines)
        {
            seq++;
            JsonObject o = line.Json;
            DateTime? at = DateTime.TryParse((string?)o["at"], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime parsed) ? parsed : promptAt;
            switch (line.Kind)
            {
                case "prompt":
                    promptAt = at;
                    yield return new ChatTurnRow(chat, line.N, seq, "prompt", at, null, null, (string?)o["text"] ?? "", null, o["injected"] is JsonValue inj && inj.TryGetValue(out bool injected) && injected ? new JsonObject { ["inj"] = true }.ToJsonString() : null);
                    break;
                case "reply":
                    yield return new ChatTurnRow(chat, line.N, seq, "reply", at, null, null, (string?)o["text"] ?? "", null);
                    break;
                case "tool":
                    string head = string.Join(" · ", new[] { (string?)o["title"], (string?)o["kind"] }.Where(p => !string.IsNullOrEmpty(p)));
                    string? output = (string?)o["out"];
                    yield return new ChatTurnRow(chat, line.N, seq, "tool", at, null, null, output is null ? head : head + "\n" + output, output is null ? null : 1, new JsonObject
                    {
                        ["id"] = (string?)o["id"], ["title"] = (string?)o["title"], ["kind"] = (string?)o["kind"], ["status"] = (string?)o["status"], ["hl"] = head.Length,
                        ["paths"] = new JsonArray([.. (o["paths"] as JsonArray ?? []).Select(p => (string?)p).OfType<string>().Select(p => (JsonNode)p)]),
                    }.ToJsonString());
                    break;
                case "run":
                    string runOut = (string?)o["out"] ?? "";
                    yield return new ChatTurnRow(chat, line.N, seq, "run", at, null, null, runOut.Length > 0 ? (string?)o["cmd"] + "\n" + runOut : (string?)o["cmd"] ?? "", runOut.Length > 0 ? 1 : null, new JsonObject
                    {
                        ["id"] = (string?)o["id"], ["title"] = (string?)o["cmd"], ["kind"] = "run", ["hl"] = ((string?)o["cmd"] ?? "").Length, ["where"] = (string?)o["where"], ["exit"] = o["exit"]?.DeepClone(),
                    }.ToJsonString());
                    break;
                case "perm" when (string?)o["answer"] is not { Length: > 0 }:
                    yield return new ChatTurnRow(chat, line.N, seq, "perm", at, null, null, (string?)o["title"] ?? "", null);
                    break;
            }
        }
    }

    // ── a running turn ──

    /// <summary>The rows of a running turn, from its session: the ask, then each reply, command and permission still waiting, in the order they happened. Their keys hold the part's place, so a chunk changes a row, never replaces it.</summary>
    private static IEnumerable<ChatFeedRow> StreamingRows(ChatSession session, ChatSession.Turn turn, ref long order)
    {
        string chat = turn.ChatId ?? session.Id;
        JsonObject? head = session.StoredLog?.Head;
        int no = head?["no"] is JsonValue nv && nv.TryGetValue(out int n) && n > 0 ? n : 0;
        string label = no > 0 ? "c" + no.ToString(CultureInfo.InvariantCulture) : "", name = (string?)head?["name"] ?? "", prefix = $"k{chat}:L{turn.No}";
        string? thread = (string?)head?["thread"];
        List<ChatFeedRow> rows = [];
        if (turn.Injected is { } hint) rows.Add(new ChatFeedRow(chat, label, name, thread, prefix + "i", ChatFeedRow.Injected, turn.InjectedAt ?? turn.At, order++, hint, Live: session, Turn: turn.No));   // #wi280 C: the line the app put before the prompt (the index has it when the turn ends)
        rows.Add(new ChatFeedRow(chat, label, name, thread, prefix, ChatFeedRow.Ask, turn.At, order++, turn.Prompt, Live: session, Turn: turn.No));
        int i = 0;
        foreach (ChatPart part in turn.Parts)
        {
            i++;
            switch (part)
            {
                case ReplyPart { Text.Length: > 0 } reply:
                    rows.Add(new ChatFeedRow(chat, label, name, thread, $"{prefix}.{i}", ChatFeedRow.Reply, reply.At, order++, reply.Text, Live: session, Turn: turn.No));
                    break;
                case ToolPart tool:
                    rows.Add(new ChatFeedRow(chat, label, name, thread, $"{prefix}.{i}", ChatFeedRow.Command, tool.At, order++, tool.Title ?? tool.Kind ?? "A tool", tool.Title, tool.Tool ?? tool.Kind, tool.Status, tool.Output, tool.Paths, session, Turn: turn.No));
                    break;
                case PermissionPart { Waiting: true } ask:
                    rows.Add(new ChatFeedRow(chat, label, name, thread, $"{prefix}.{i}", ChatFeedRow.Permission, ask.At, order++, ask.Title ?? "use a tool", Live: session, Pending: ask, Turn: turn.No));
                    break;
            }
        }
        return rows;
    }
}
