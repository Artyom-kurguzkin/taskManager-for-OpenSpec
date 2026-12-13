using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using OpenSpecStore;
using TaskManager.Agents.Acp;
using TaskManager.AppState;
using TaskManager.BackgroundJobs;
using TaskManager.Helpers;
using WorkItems;

namespace TaskManager.Agents;

/// <summary>A file a prompt carries, kept by reference only (never its bytes).</summary>
public sealed record ChatAttachment(string Name, string Type, long Size, string Sha256);

/// <summary>What a context-usage update said at the end of a turn.</summary>
/// <summary>What a context-usage update said: tokens used of the context's size, and the cost so far in <paramref name="Currency"/> when the agent gives it.</summary>
public sealed record ChatUsage(long? Used, long? Size, decimal? Cost, string? Currency = null);

/// <summary>One stored line, read back. <paramref name="Say"/> and <paramref name="NotSynced"/> are set on <c>event</c> lines only: the event's text in the logs on this computer now, or its copy marked as not synced yet.</summary>
public sealed record StoredLine(string Kind, int N, JsonObject Json, string? Say = null, bool NotSynced = false);

/// <summary>One line of the chats list. <paramref name="ReadOnly"/>: another computer ran it. <paramref name="Items"/>: the work items its events and notes touch (the list's chips).</summary>
public sealed record ChatSummary(string Id, DateTime Created, string Computer, bool ReadOnly, string? Agent, string? FirstPrompt, int Prompts, IReadOnlyList<int> Items, string? SessionId = null);

public sealed record StoredChat(ChatSummary Summary, IReadOnlyList<StoredLine> Lines);

/// <summary>
/// The chats of this computer (#wi247 C5, plan 2.5): one append-only <c>chats/&lt;chatId&gt;.jsonl</c> per chat under the app's data folder (never the repository), one object per line of the kinds
/// <c>chat prompt reply tool event perm note end</c>. Every value is redacted (<see cref="ChatRedactor"/>) before it is written. A chat is written only by the computer that ran it and never leaves it: the sync does not carry chats
/// (a file another computer's older version sent here is still listed and loaded read-only). A store call never throws: a file that cannot be written is logged.
/// </summary>
public sealed class ChatStore
{
    private readonly BoardStorageSettings settings;

    public ChatStore(BoardStorageSettings settings)
    {
        this.settings = settings;
        StorageSecrets = root => new[] { "accessKey", "secretKey" }.Select(key => settings.ComputerValue(root, key)).OfType<string>();
        Caches.S.Chats = this;   // #wi263: the board writer's IndexChats finds the chats folder through it
    }

    /// <summary>A tool's output is kept up to this many characters per line.</summary>
    public const int ToolOutputLimit = 2048;
    /// <summary>A chat file that has reached this size stops recording tool output (one line says so).</summary>
    public const long FileCap = 5L * 1024 * 1024;
    /// <summary>Chats older than this move to the chats' trash (<see cref="Prune"/>): the chat settings' retention in days (#wi247 C7), 90 by default.</summary>
    public TimeSpan Retention { get; set; } = TimeSpan.FromDays(ChatSettings.DefaultRetentionDays);

    /// <summary>The stop reason as the ACP schema spells it: what an <c>end</c> line holds. A plain mapping, so a renamed enum member cannot change what is written.</summary>
    public static string StopReasonName(StopReason reason) => reason switch
    {
        StopReason.EndTurn => "end_turn",
        StopReason.MaxTokens => "max_tokens",
        StopReason.MaxTurnRequests => "max_turn_requests",
        StopReason.Refusal => "refusal",
        StopReason.Cancelled => "cancelled",
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, "A stop reason this version does not know"),
    };

    internal static readonly ILogger Log = AppLog.Logger("Chat");

    public Func<DateTime> Now { get; init; } = () => DateTime.Now;
    /// <summary>Literal values never to be kept: the board token. Read at every write, so a token created later is covered.</summary>
    public Func<IEnumerable<string>> Secrets { get; init; } = () => [Paths.Token()];
    /// <summary>The connected storage's own secrets for the project (access key id and secret key, as this computer keeps them for it): never to be kept either. Read at every write, the way the sync reads them to open the storage.</summary>
    public Func<string, IEnumerable<string>> StorageSecrets { get; init; }
    /// <summary>Whether the item (its number) exists in the project and is not archived. Default: the project's board.</summary>
    public Func<string, int, bool> ItemIsOpen { get; set; } = (root, item) => { using (OpenSpecStoreApi.InRepo(root)) return WorkItemsApi.Get(item) is { Archived: false }; };
    /// <summary>An event's current <c>say</c> in the item's log on this computer, or null when the log does not have it. Default: the project's logs.</summary>
    public Func<string, int, string, string?> EventSay { get; init; } = (root, item, id) => { using (OpenSpecStoreApi.InRepo(root)) return WorkItemsApi.EventSay(item, id); };

    internal ChatRedactor RedactorFor(string root) => new(() => Secrets().Concat(StorageSecrets(root)));

    public string Folder(string root) => settings.ChatsFolder(root);
    internal string Computer => settings.DeviceId();

    /// <summary>Begins a chat for the project at <paramref name="root"/>: makes its file and writes the <c>chat</c> line. Also the moment old chats are pruned.</summary>
    /// <param name="from">#wi263: the chat (its id) this one continues on this computer, when it was another computer's (Continue here).</param>
    public ChatLog Start(string root, string agent, string? agentVersion, string? sessionId, string? from = null)
    {
        Prune(root);
        string folder = Folder(root), computer = Computer;
        DateTime at = Now();
        string id, path;
        try
        {
            Directory.CreateDirectory(folder);
            while (true)
            {
                id = at.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + computer[..Math.Min(4, computer.Length)];
                path = Path.Combine(folder, id + ".jsonl");
                if (!File.Exists(path)) break;
                at = at.AddSeconds(1);   // two chats in one second: the later takes the next
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.LogWarning(e, "A chat file could not be made in {Folder}", folder); id = "unsaved"; path = ""; }
        JsonObject head = new()
        {
            ["k"] = "chat", ["id"] = id, ["repo"] = Path.GetFileName(Path.TrimEndingDirectorySeparator(settings.ProjectFolder(root))),
            ["agent"] = agentVersion is null ? agent : agent + " " + agentVersion, ["created"] = at.ToString("o", CultureInfo.InvariantCulture),
            ["computer"] = computer, ["sessionId"] = sessionId,
        };
        if (from is not null) head["from"] = from;
        ChatLog log = new(this, root, id, path, head);
        log.Write(head.DeepClone().AsObject());
        return log;
    }

    /// <summary>#wi263: the writer of a stored chat this computer ran, to go on with it (its next prompt's <c>n</c> follows the last); null when the file cannot be read.</summary>
    public ChatLog? Open(string root, string id)
    {
        string file = Path.Combine(Folder(root), Path.GetFileName(id) + ".jsonl");
        if (Read(file) is not { } lines) return null;
        JsonObject head = lines.LastOrDefault(l => (string?)l["k"] == "chat")?.DeepClone().AsObject() ?? new JsonObject { ["k"] = "chat", ["id"] = id, ["computer"] = Computer };
        ChatLog log = new(this, root, id, file, head);
        log.Resume(lines.Where(l => (string?)l["k"] == "prompt").Select(l => l["n"] is JsonValue v && v.TryGetValue(out int n) ? n : 0).DefaultIfEmpty(0).Max(),
            lines.Count(l => (string?)l["k"] == "reply"), new System.IO.FileInfo(file).Length);
        return log;
    }

    // ── reading ──

    /// <summary>The project's stored chats, newest first, with the ones another computer ran (read-only here).</summary>
    public IReadOnlyList<ChatSummary> List(string root)
    {
        string folder = Folder(root);
        if (!Directory.Exists(folder)) return [];
        List<ChatSummary> chats = [];
        foreach (string file in Directory.EnumerateFiles(folder, "*.jsonl"))
            if (Read(file) is { } lines) chats.Add(Summarize(file, lines));
        return [.. chats.OrderByDescending(c => c.Created).ThenByDescending(c => c.Id, StringComparer.Ordinal)];
    }

    /// <summary>One chat with each <c>event</c> line resolved against the logs on this computer; null when there is no such chat.</summary>
    public StoredChat? Load(string root, string id)
    {
        string file = Path.Combine(Folder(root), Path.GetFileName(id) + ".jsonl");   // a name only: an id never walks out of the folder
        if (Read(file) is not { } lines) return null;
        List<StoredLine> stored = [];
        foreach (JsonObject line in lines)
        {
            string kind = (string?)line["k"] ?? "";
            int number = line["n"] is JsonValue v && v.TryGetValue(out int i) ? i : 0;
            if (kind != "event") { stored.Add(new StoredLine(kind, number, line)); continue; }
            string? current = null;
            if (line["item"] is JsonValue iv && iv.TryGetValue(out int item) && (string?)line["eventId"] is { Length: > 0 } eventId)
                try { current = EventSay(root, item, eventId); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.LogWarning(e, "An event log could not be read for chat {Chat}", id); }
            stored.Add(new StoredLine(kind, number, line, current ?? (string?)line["say"], NotSynced: current is null));
        }
        return new StoredChat(Summarize(file, lines), stored);
    }

    private ChatSummary Summarize(string file, List<JsonObject> lines)
    {
        string id = Path.GetFileNameWithoutExtension(file);
        JsonObject head = lines.LastOrDefault(l => (string?)l["k"] == "chat") ?? [];   // the last: a chat begun before its agent's session was known says it again once it is (ChatLog.Session)
        string computer = (string?)head["computer"] ?? "";
        DateTime created = DateTime.TryParse((string?)head["created"], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime c) ? c : IdTime(id) ?? DateTime.MinValue;
        int[] items = [.. lines.Where(l => (string?)l["k"] is "event" or "note" && l["item"] is JsonValue).Select(l => (int)l["item"]!).Distinct().Order()];
        JsonObject? first = lines.FirstOrDefault(l => (string?)l["k"] == "prompt");
        return new ChatSummary(id, created, computer, computer != Computer, (string?)head["agent"], (string?)first?["text"], lines.Count(l => (string?)l["k"] == "prompt"), items, (string?)head["sessionId"]);
    }

    /// <summary>The lines of a chat file; a line that does not read (the last one, cut off) is skipped. Null when the file cannot be read.</summary>
    private static List<JsonObject>? Read(string file)
    {
        try
        {
            using StreamReader reader = new(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), Encoding.UTF8);
            List<JsonObject> lines = [];
            while (reader.ReadLine() is { } text)
                try { if (JsonNode.Parse(text) is JsonObject o && o["k"] is not null) lines.Add(o); }
                catch (JsonException) { }
            return lines;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private static DateTime? IdTime(string id) =>
        id.Length >= 15 && DateTime.TryParseExact(id[..15], "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime t) ? t : null;

    // ── pruning ──

    /// <summary>
    /// Moves the chats older than <see cref="Retention"/> (by the time in their id) into the chats' trash (<see cref="BoardStorageSettings.ChatsStateFolder"/>'s <c>trash/&lt;stamp&gt;</c>),
    /// except one whose events or notes touch an item that is not archived. It also deletes the trash's folders that are older than <see cref="BoardSyncService.TrashDays"/> days (by the stamp in their name;
    /// a folder whose name is not a stamp stays): the chats are not synced, so nothing else empties that trash. Answers how many chats moved.
    /// </summary>
    public int Prune(string root)
    {
        string folder = Folder(root);
        if (!Directory.Exists(folder)) return 0;
        DateTime now = Now();
        EmptyTrash(Path.Combine(settings.ChatsStateFolder(root), "trash"), now);
        string trash = Path.Combine(settings.ChatsStateFolder(root), "trash", now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
        int moved = 0;
        List<string> ids = [];
        foreach (string file in Directory.EnumerateFiles(folder, "*.jsonl").ToList())
        {
            if (IdTime(Path.GetFileNameWithoutExtension(file)) is not { } made || now - made <= Retention) continue;
            try
            {
                if (Read(file) is not { } lines || Summarize(file, lines).Items.Any(item => ItemIsOpen(root, item))) continue;
                Directory.CreateDirectory(trash);
                File.Move(file, Path.Combine(trash, Path.GetFileName(file)), overwrite: true);
                moved++;
                ids.Add(Path.GetFileNameWithoutExtension(file));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.LogWarning(e, "Chat {File} could not be pruned", file); }
        }
        if (ids.Count > 0) Index(root, removed: ids);
        return moved;
    }

    private static void EmptyTrash(string trash, DateTime now)
    {
        if (!Directory.Exists(trash)) return;
        DateTime limit = now.AddDays(-BoardSyncService.TrashDays);
        try
        {
            foreach (string dir in Directory.EnumerateDirectories(trash))
            {
                if (!DateTime.TryParseExact(Path.GetFileName(dir), "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime made) || made >= limit) continue;
                try { Directory.Delete(dir, recursive: true); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.LogWarning(e, "The chats' trash folder {Folder} could not be deleted", dir); }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.LogWarning(e, "The chats' trash {Trash} could not be listed", trash); }
    }

    /// <summary>#wi263: the chat index follows the files: a chat written here or moved to the trash is handed to the project's board writer (<see cref="BoardWriter.IndexChats"/>). Never throws.</summary>
    internal static void Index(string root, IReadOnlyCollection<string>? changed = null, IReadOnlyCollection<string>? removed = null)
    {
        try { _ = BoardWriter.For(root).IndexChats(changed, removed); }
        catch (Exception e) { Log.LogWarning(e, "The chats of {Root} could not be queued for indexing", root); }
    }
}

/// <summary>
/// The writer of one chat. Each call appends one redacted line (kinds and fields of plan 2.5) and returns; <c>n</c> is the number of the prompt the line belongs to. Safe from any thread.
/// </summary>
public sealed class ChatLog
{
    private readonly ChatStore store;
    private readonly string root, path;
    private readonly JsonObject head;   // the chat line as last written
    private readonly object gate = new();
    private long size;
    private int n, replies;
    private bool capSaid;

    internal ChatLog(ChatStore store, string root, string id, string path, JsonObject head) { this.store = store; this.root = root; Id = id; this.path = path; this.head = head; }

    public string Id { get; }

    internal void Resume(int prompts, int replies, long size) { lock (gate) { n = prompts; this.replies = replies; this.size = size; } }

    /// <summary>
    /// The agent's session the chat's prompts go to. A chat is begun when its first prompt is sent, before the agent is reached, so its <c>chat</c> line may not know the session
    /// or the agent's name yet: when they differ from it, the <c>chat</c> line is written again, whole, with them (the file stays append-only; a reader takes the last).
    /// </summary>
    /// <param name="seeded">#wi263: the session is a new one that got <c>Turns</c> of the chat's <c>Of</c> turns as context (the agent no longer had the old session).</param>
    public void Session(string agent, string? agentVersion, string sessionId, (int Turns, int Of)? seeded = null)
    {
        string name = agentVersion is null ? agent : agent + " " + agentVersion;
        JsonObject again;
        lock (gate)
        {
            if (seeded is null && (string?)head["sessionId"] == sessionId && (string?)head["agent"] == name) return;
            (head["agent"], head["sessionId"]) = (name, sessionId);
            if (seeded is { } s) head["seeded"] = new JsonObject { ["turns"] = s.Turns, ["of"] = s.Of };
            again = head.DeepClone().AsObject();
        }
        Write(again);
    }

    /// <summary>Begins the next prompt; answers its <c>n</c> (from 1 in each chat file), the prompt number a board event's <c>via</c> names.</summary>
    public int Prompt(string text, IEnumerable<ChatAttachment>? attachments = null)
    {
        int number;
        lock (gate) number = ++n;
        JsonArray att = [.. (attachments ?? []).Select(a => (JsonNode)new JsonObject { ["name"] = a.Name, ["type"] = a.Type, ["size"] = a.Size, ["sha256"] = a.Sha256 })];
        Write(new JsonObject { ["k"] = "prompt", ["n"] = number, ["at"] = store.Now().ToString("o", CultureInfo.InvariantCulture), ["text"] = text, ["att"] = att });
        return number;
    }

    /// <summary>One agent message, its chunks already joined. Answers its number among the chat's replies (what a <c>note</c> line points at).</summary>
    public int Reply(string text)
    {
        int index;
        lock (gate) index = ++replies;
        Write(new JsonObject { ["k"] = "reply", ["n"] = n, ["text"] = text });
        return index;
    }

    public void Tool(string id, string? title, string? kind, string? status, IEnumerable<string> paths, string? output)
    {
        JsonObject line = new() { ["k"] = "tool", ["n"] = n, ["id"] = id, ["title"] = title, ["kind"] = kind, ["status"] = status, ["paths"] = new JsonArray([.. paths.Select(p => (JsonNode)p)]) };
        lock (gate)
        {
            if (size >= ChatStore.FileCap)
            {
                if (!capSaid) { capSaid = true; WriteLocked(new JsonObject { ["k"] = "tool", ["n"] = n, ["id"] = "", ["title"] = "Tool output is no longer recorded: this chat file passed 5 MB", ["status"] = "capped" }); }
            }
            else if (output is not null) line["out"] = output.Length > ChatStore.ToolOutputLimit ? output[..ChatStore.ToolOutputLimit] + "…" : output;
            WriteLocked(line);
        }
    }

    /// <summary>A board event the agent caused: the item, the event's id and kind, and its <c>say</c> as a copy (so the list reads without the logs).</summary>
    public void Event(int item, string eventId, string kind, string say) =>
        Write(new JsonObject { ["k"] = "event", ["n"] = n, ["item"] = item, ["eventId"] = eventId, ["kind"] = kind, ["say"] = say });

    public void Perm(string? title, IEnumerable<string> options, string? answer) =>
        Write(new JsonObject { ["k"] = "perm", ["n"] = n, ["title"] = title, ["options"] = new JsonArray([.. options.Select(o => (JsonNode)o)]), ["answer"] = answer });

    /// <summary>
    /// A reply turned into a note on <paramref name="item"/>: <paramref name="reply"/> is the number <see cref="Reply"/> answered; the reply's text stays in the chat.
    /// <paramref name="undone"/>: the owner took the note back (Undo); the file is append-only, so a second line says so.
    /// </summary>
    public void Note(int reply, string noteId, int item, bool undone = false)
    {
        JsonObject line = new() { ["k"] = "note", ["n"] = n, ["reply"] = reply, ["noteId"] = noteId, ["item"] = item };
        if (undone) line["undone"] = true;
        Write(line);
    }

    public void End(string stopReason, ChatUsage? usage, string? error = null)
    {
        JsonObject line = new() { ["k"] = "end", ["n"] = n, ["stopReason"] = stopReason };
        if (usage is not null) line["usage"] = new JsonObject { ["used"] = usage.Used, ["size"] = usage.Size, ["cost"] = usage.Cost };
        if (error is not null) line["error"] = error;
        Write(line);
        if (path.Length > 0) ChatStore.Index(root, changed: [Id]);   // the turn ended: its lines go into the chat index
    }

    internal void Write(JsonObject line) { lock (gate) WriteLocked(line); }

    private void WriteLocked(JsonObject line)
    {
        if (path.Length == 0) return;   // the file could not be made
        try
        {
            store.RedactorFor(root).RedactAll(line);
            byte[] bytes = Encoding.UTF8.GetBytes(line.ToJsonString(JsonOptions) + "\n");
            using FileStream file = new(path, FileMode.Append, FileAccess.Write, FileShare.Read);
            file.Write(bytes);
            size += bytes.Length;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { ChatStore.Log.LogWarning(e, "Chat {Chat} could not be written", Id); }
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
}
