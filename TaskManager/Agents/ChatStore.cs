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

/// <summary>
/// One line of the chats list. <paramref name="ReadOnly"/>: another computer ran it. <paramref name="Items"/>: the work items its events and notes touch (the list's chips).
/// #wi280 B: <paramref name="No"/> is the chat's number (shown as <see cref="Label"/>, 0 when none could be given) and <paramref name="Name"/> its name; <paramref name="Item"/> the work item whose feed it belongs to,
/// <paramref name="Thread"/> the thread's name and <paramref name="Anchor"/> the feed entry the thread starts from (each null for a chat without one); <paramref name="LastActive"/> when its file was last written.
/// #wi280: <paramref name="Sandbox"/> the key of the chat's own sandbox, kept in its file's head (null: a chat of before sandboxes were the chat's; it gets a key at its next use); <paramref name="Worktree"/> its first prompt ran in the item's worktree.
/// </summary>
public sealed record ChatSummary(string Id, DateTime Created, string Computer, bool ReadOnly, string? Agent, string? FirstPrompt, int Prompts, IReadOnlyList<int> Items, string? SessionId = null,
    int No = 0, string? Name = null, int? Item = null, string? Thread = null, string? Anchor = null, DateTime? LastActive = null, string? Sandbox = null, bool Worktree = false)
{
    /// <summary>The number as the chats list shows it: <c>c41</c>; empty when the chat has none.</summary>
    public string Label => No > 0 ? "c" + No.ToString(CultureInfo.InvariantCulture) : "";
}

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

    /// <summary>#wi280: a chat's file was removed (moved to the trash) with the key of its own sandbox in its head: the project and the key. The app removes that sandbox (<see cref="Sandbox.SandboxLauncher.RemoveChat"/>); nothing else does.</summary>
    public event Action<string, string>? SandboxUnused;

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

    /// <summary>The title of a work item of the project (for a feed-chat's default name), or null when there is no such item. Default: the project's board.</summary>
    public Func<string, int, string?> ItemTitle { get; set; } = (root, item) => { using (OpenSpecStoreApi.InRepo(root)) return WorkItemsApi.Get(item)?.Title; };

    internal ChatRedactor RedactorFor(string root) => new(() => Secrets().Concat(StorageSecrets(root)));

    public string Folder(string root) => settings.ChatsFolder(root);
    internal string Computer => settings.DeviceId();

    /// <summary>
    /// Begins a chat for the project at <paramref name="root"/>: makes its file and writes the <c>chat</c> line. Also the moment old chats are pruned. The chat gets the next number (<see cref="ChatNumbers"/>) and a name:
    /// <paramref name="name"/> when given, else <c>chat-&lt;no&gt;</c>, or, for a chat of a work item's feed (<paramref name="item"/>), the item's title and <c>-feed</c> (and <c>-feed-&lt;thread&gt;</c> with a <paramref name="thread"/>). A chat is never named by its first prompt.
    /// </summary>
    /// <param name="from">#wi263: the chat (its id) this one continues on this computer, when it was another computer's (Continue here).</param>
    /// <param name="item">#wi280 B: the work item whose feed this chat is in; null for a chat of its own.</param>
    /// <param name="itemTitle">The item's title for the default name; null: found through <see cref="ItemTitle"/>.</param>
    /// <param name="thread">The thread's name, for a chat that branches from the feed (see <see cref="StartThread"/>, which names it); null for the feed-chat.</param>
    /// <param name="anchor">The id of the feed entry the thread starts from.</param>
    /// <param name="sandbox">#wi280: the key of the chat's sandbox (<see cref="Sandbox.SandboxLauncher.NewChatKey"/>), kept in the head so the chat continued after a restart uses the same sandbox.</param>
    public ChatLog Start(string root, string agent, string? agentVersion, string? sessionId, string? from = null, int? item = null, string? itemTitle = null, string? thread = null, string? anchor = null, string? name = null, string? sandbox = null)
    {
        Prune(root);
        string folder = Folder(root), computer = Computer;
        DateTime at = Now();
        string id, path;
        int no = 0;
        try
        {
            Directory.CreateDirectory(folder);
            while (true)
            {
                id = at.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + computer[..Math.Min(4, computer.Length)];
                path = Path.Combine(folder, id + ".jsonl");
                try { new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete).Dispose(); break; }   // the file claims the id: two windows in one second do not share one
                catch (IOException) when (File.Exists(path)) { at = at.AddSeconds(1); }   // two chats in one second: the later takes the next
            }
            no = ChatNumbers.Allocate(folder, id);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.LogWarning(e, "A chat file could not be made in {Folder}", folder); id = "unsaved"; path = ""; }
        JsonObject head = new()
        {
            ["k"] = "chat", ["id"] = id, ["repo"] = Path.GetFileName(Path.TrimEndingDirectorySeparator(settings.ProjectFolder(root))),
            ["agent"] = agentVersion is null ? agent : agent + " " + agentVersion, ["created"] = at.ToString("o", CultureInfo.InvariantCulture),
            ["computer"] = computer, ["sessionId"] = sessionId,
            ["no"] = no > 0 ? no : null, ["name"] = name ?? DefaultName(root, no, item, itemTitle, thread), ["item"] = item, ["thread"] = thread, ["anchor"] = anchor, ["sandbox"] = sandbox,
        };
        if (from is not null) head["from"] = from;
        ChatLog log = new(this, root, id, path, head);
        log.Write(head.DeepClone().AsObject());
        return log;
    }

    /// <summary>
    /// #wi280 B: begins a chat that branches from the feed of work item <paramref name="item"/> at the feed entry <paramref name="anchor"/> (chunks D and H call it). Its thread is <paramref name="thread"/>, or the next default,
    /// <c>thread-2</c>, <c>thread-3</c> and so on (the item's feed-chat being the first), so its name is <c>&lt;item title&gt;-feed-thread-2</c> until the owner renames it.
    /// </summary>
    public ChatLog StartThread(string root, string agent, string? agentVersion, string? sessionId, int item, string? anchor, string? thread = null, string? itemTitle = null, string? from = null, string? sandbox = null) =>
        Start(root, agent, agentVersion, sessionId, from, item, itemTitle, thread ?? NextThreadName(root, item), anchor, sandbox: sandbox);

    /// <summary>The default name of the next thread of <paramref name="item"/>: <c>thread-2</c> when it has none yet, then <c>thread-3</c>, never one a thread of it already has.</summary>
    public string NextThreadName(string root, int item)
    {
        HashSet<string> taken = [.. List(root).Where(c => c.Item == item && c.Thread is not null).Select(c => c.Thread!)];
        int n = taken.Count + 2;
        while (taken.Contains("thread-" + n.ToString(CultureInfo.InvariantCulture))) n++;
        return "thread-" + n.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>The name a chat of <paramref name="no"/> gets when nobody gave it one: <c>chat-&lt;no&gt;</c>; the feed-chat of an item is <c>&lt;title&gt;-feed</c>, its thread <c>&lt;title&gt;-feed-&lt;thread&gt;</c>.</summary>
    private string DefaultName(string root, int no, int? item, string? itemTitle, string? thread)
    {
        if (item is not { } wi) return FallbackName(no);
        string? title = itemTitle;
        if (title is null)
            try { title = ItemTitle(root, wi); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { Log.LogWarning(e, "The title of #wi{Item} could not be read for a chat's name", wi); }
        string feed = (string.IsNullOrWhiteSpace(title) ? "wi" + wi.ToString(CultureInfo.InvariantCulture) : title.Trim()) + "-feed";
        return thread is null ? feed : feed + "-" + thread;
    }

    /// <summary>The name of a chat that was never given one (a chat of before names, a free chat): <c>chat-&lt;no&gt;</c>.</summary>
    internal static string FallbackName(int no) => no > 0 ? "chat-" + no.ToString(CultureInfo.InvariantCulture) : "chat";

    /// <summary>
    /// #wi280 B: renames a stored chat that is not open here: appends a <c>name</c> line to its file (the latest name wins). False when there is no such chat or another computer ran it.
    /// A chat that is open renames itself through <see cref="ChatLog.Rename"/>.
    /// </summary>
    public bool Rename(string root, string id, string name)
    {
        if (Open(root, id) is not { } log || (string?)log.Head["computer"] is { } ran && ran != Computer) return false;
        log.Rename(name);
        return true;
    }

    /// <summary>#wi263: the writer of a stored chat this computer ran, to go on with it (its next prompt's <c>n</c> follows the last); null when the file cannot be read.</summary>
    public ChatLog? Open(string root, string id)
    {
        string file = Path.Combine(Folder(root), Path.GetFileName(id) + ".jsonl");
        if (Read(file) is not { } lines) return null;
        JsonObject head = lines.LastOrDefault(l => (string?)l["k"] == "chat")?.DeepClone().AsObject() ?? new JsonObject { ["k"] = "chat", ["id"] = id, ["computer"] = Computer };
        if (NameOf(lines) is { } named) head["name"] = named;   // a chat renamed since its head was written goes on under the new name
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
        Dictionary<string, int> numbers = ChatNumbers.All(folder);   // the chats of before are numbered here, oldest first, the first time
        List<ChatSummary> chats = [];
        foreach (string file in Directory.EnumerateFiles(folder, "*.jsonl"))
            if (Read(file) is { } lines) chats.Add(Summarize(file, lines, numbers));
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
        return new StoredChat(Summarize(file, lines, ChatNumbers.All(Folder(root))), stored);
    }

    private ChatSummary Summarize(string file, List<JsonObject> lines, Dictionary<string, int> numbers)
    {
        string id = Path.GetFileNameWithoutExtension(file);
        JsonObject head = lines.LastOrDefault(l => (string?)l["k"] == "chat") ?? [];   // the last: a chat begun before its agent's session was known says it again once it is (ChatLog.Session)
        string computer = (string?)head["computer"] ?? "";
        DateTime created = DateTime.TryParse((string?)head["created"], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime c) ? c : IdTime(id) ?? DateTime.MinValue;
        int[] items = [.. lines.Where(l => (string?)l["k"] is "event" or "note" && l["item"] is JsonValue).Select(l => (int)l["item"]!).Distinct().Order()];
        JsonObject? first = lines.FirstOrDefault(l => (string?)l["k"] == "prompt" && !Injected(l));   // #wi280 C: an injected line is not the owner's prompt
        int no = head["no"] is JsonValue nv && nv.TryGetValue(out int n) && n > 0 ? n : numbers.GetValueOrDefault(id);
        DateTime? last = null;
        try { last = File.GetLastWriteTime(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return new ChatSummary(id, created, computer, computer != Computer, (string?)head["agent"], (string?)first?["text"], lines.Count(l => (string?)l["k"] == "prompt" && !Injected(l)), items, (string?)head["sessionId"],
            no, NameOf(lines) ?? FallbackName(no), head["item"] is JsonValue iv && iv.TryGetValue(out int wi) ? wi : null, (string?)head["thread"], (string?)head["anchor"], last,
            (string?)head["sandbox"] is { } key && Sandbox.SandboxLauncher.IsChatKey(key) ? key : null, head["worktree"] is JsonValue w && w.TryGetValue(out bool inTree) && inTree);
    }

    /// <summary>#wi280 C: a <c>prompt</c> line the app wrote itself (the feed hint, <see cref="ChatLog.Injected"/>), marked <c>"injected": true</c>.</summary>
    internal static bool Injected(JsonObject line) => line["injected"] is JsonValue v && v.TryGetValue(out bool injected) && injected;

    /// <summary>The chat's name: the latest of its <c>chat</c> lines' names and its <c>name</c> lines, in the file's order; null when it never had one.</summary>
    internal static string? NameOf(IEnumerable<JsonObject> lines)
    {
        string? name = null;
        foreach (JsonObject line in lines)
            if ((string?)line["k"] is "chat" or "name" && (string?)line["name"] is { Length: > 0 } named) name = named;
        return name;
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
    /// Moves the chats whose last write is older than <see cref="Retention"/> (#wi280 B, decision #n1134: a chat lives while it is used, not from its creation) into the chats' trash (<see cref="BoardStorageSettings.ChatsStateFolder"/>'s <c>trash/&lt;stamp&gt;</c>),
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
        List<string> keys = [];
        foreach (string file in Directory.EnumerateFiles(folder, "*.jsonl").ToList())
        {
            try
            {
                if (now - File.GetLastWriteTime(file) <= Retention) continue;   // #wi280 B: the last write counts, not the creation
                if (Read(file) is not { } lines) continue;
                ChatSummary summary = Summarize(file, lines, []);
                if (summary.Items.Any(item => ItemIsOpen(root, item))) continue;
                Directory.CreateDirectory(trash);
                File.Move(file, Path.Combine(trash, Path.GetFileName(file)), overwrite: true);
                moved++;
                ids.Add(Path.GetFileNameWithoutExtension(file));
                if (summary.Sandbox is { } key) keys.Add(key);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.LogWarning(e, "Chat {File} could not be pruned", file); }
        }
        if (ids.Count > 0) Index(root, removed: ids);
        foreach (string key in keys) SandboxUnused?.Invoke(root, key);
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

    /// <summary>The chat line as last written (a copy's worth of reading: the store reads who ran it).</summary>
    internal JsonObject Head => head;

    /// <summary>
    /// #wi280 B: names the chat. The file is append-only, so a <c>name</c> line is added and the latest wins; the head kept here carries the name too, so the chat line written again (<see cref="Session"/>) says the same.
    /// </summary>
    public void Rename(string name)
    {
        name = name.Trim();
        if (name.Length == 0) return;
        lock (gate) head["name"] = name;
        Write(new JsonObject { ["k"] = "name", ["name"] = name, ["at"] = store.Now().ToString("o", CultureInfo.InvariantCulture) });
        if (path.Length > 0) ChatStore.Index(root, changed: [Id]);   // the list shows the new name
    }

    /// <summary>
    /// #wi280: the key of the chat's own sandbox. A chat of before sandboxes were the chat's has none in its head: it gets its new key here (the chat line is written again, whole, as <see cref="Session"/> does; nothing when it is there already).
    /// </summary>
    public void Sandbox(string key, bool worktree = false)
    {
        JsonObject again;
        lock (gate)
        {
            if ((string?)head["sandbox"] == key && (!worktree || head["worktree"] is not null)) return;
            head["sandbox"] = key;
            if (worktree) head["worktree"] = true;   // the first prompt ran in the item's worktree: the chat's worktree switch is fixed to it
            again = head.DeepClone().AsObject();
        }
        Write(again);
    }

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

    /// <summary>
    /// Begins the next prompt; answers its <c>n</c> (from 1 in each chat file), the prompt number a board event's <c>via</c> names. <paramref name="injected"/> (#wi280 D): the app wrote the prompt, not the owner
    /// (the feed hint of chunk C); the line says <c>injected</c> and the feed shows it as its own row, never hidden.
    /// </summary>
    public int Prompt(string text, IEnumerable<ChatAttachment>? attachments = null, bool injected = false)
    {
        int number;
        lock (gate) number = ++n;
        JsonArray att = [.. (attachments ?? []).Select(a => (JsonNode)new JsonObject { ["name"] = a.Name, ["type"] = a.Type, ["size"] = a.Size, ["sha256"] = a.Sha256 })];
        JsonObject line = new() { ["k"] = "prompt", ["n"] = number, ["at"] = store.Now().ToString("o", CultureInfo.InvariantCulture), ["text"] = text, ["att"] = att };
        if (injected) line["injected"] = true;
        Write(line);
        return number;
    }

    /// <summary>The time a line says it happened (<c>at</c>, #wi280 D: the feed places a chat's lines by it): <paramref name="at"/> when the caller knows it (the part's own time), else now.</summary>
    private string Stamp(DateTime? at) => (at ?? store.Now()).ToString("o", CultureInfo.InvariantCulture);

    /// <summary>
    /// #wi280 C: the line the app puts before the owner's next prompt (the feed hint): a <c>prompt</c> line marked <c>"injected": true</c> with its own time and the number of the prompt it precedes
    /// (<see cref="Prompt"/> then takes that number: an injected line is not a prompt of its own). Indexed like a prompt.
    /// </summary>
    public void Injected(string text)
    {
        int number;
        lock (gate) number = n + 1;
        Write(new JsonObject { ["k"] = "prompt", ["n"] = number, ["at"] = Stamp(null), ["text"] = text, ["att"] = new JsonArray(), ["injected"] = true });
    }

    /// <summary>One agent message, its chunks already joined. Answers its number among the chat's replies (what a <c>note</c> line points at). <paramref name="at"/>: when the message began.</summary>
    public int Reply(string text, DateTime? at = null)
    {
        int index;
        lock (gate) index = ++replies;
        Write(new JsonObject { ["k"] = "reply", ["n"] = n, ["at"] = Stamp(at), ["text"] = text });
        return index;
    }

    /// <param name="index">The turn has ended already (a tool's last report came late): the chat index takes the line at once.</param>
    public void Tool(string id, string? title, string? kind, string? status, IEnumerable<string> paths, string? output, DateTime? at = null, bool index = false)
    {
        JsonObject line = new() { ["k"] = "tool", ["n"] = n, ["at"] = Stamp(at), ["id"] = id, ["title"] = title, ["kind"] = kind, ["status"] = status, ["paths"] = new JsonArray([.. paths.Select(p => (JsonNode)p)]) };
        lock (gate)
        {
            if (size >= ChatStore.FileCap)
            {
                if (!capSaid) { capSaid = true; WriteLocked(new JsonObject { ["k"] = "tool", ["n"] = n, ["id"] = "", ["title"] = "Tool output is no longer recorded: this chat file passed 5 MB", ["status"] = "capped" }); }
            }
            else if (output is not null) line["out"] = output.Length > ChatStore.ToolOutputLimit ? output[..ChatStore.ToolOutputLimit] + "…" : output;
            WriteLocked(line);
        }
        if (index && path.Length > 0) ChatStore.Index(root, changed: [Id]);
    }

    /// <summary>
    /// #wi280 I: a command the owner ran from the item's feed (Add entry, Run command): a <c>run</c> line with the command, where it ran, its exit code and its output capped like a tool's. Nothing of an agent's turn
    /// (no harness ran it), so it carries no prompt number (<c>n</c> 0). Written when the command ends; the chat index takes it at once.
    /// </summary>
    public void Run(string id, string command, string where, int? exit, string? output, DateTime? at = null)
    {
        JsonObject line = new() { ["k"] = "run", ["n"] = 0, ["at"] = Stamp(at), ["id"] = id, ["cmd"] = command, ["where"] = where, ["exit"] = exit };
        lock (gate)
        {
            if (output is { Length: > 0 }) line["out"] = output.Length > ChatStore.ToolOutputLimit ? output[..ChatStore.ToolOutputLimit] + "…" : output;
            WriteLocked(line);
        }
        if (path.Length > 0) ChatStore.Index(root, changed: [Id]);
    }

    /// <summary>A board event the agent caused: the item, the event's id and kind, and its <c>say</c> as a copy (so the list reads without the logs).</summary>
    public void Event(int item, string eventId, string kind, string say) =>
        Write(new JsonObject { ["k"] = "event", ["n"] = n, ["item"] = item, ["eventId"] = eventId, ["kind"] = kind, ["say"] = say });

    public void Perm(string? title, IEnumerable<string> options, string? answer, DateTime? at = null) =>
        Write(new JsonObject { ["k"] = "perm", ["n"] = n, ["at"] = Stamp(at), ["title"] = title, ["options"] = new JsonArray([.. options.Select(o => (JsonNode)o)]), ["answer"] = answer });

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
