using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Notes;
using TaskManager.Agents.Acp;
using OpenSpecStore;
using TaskManager.Helpers;
using TaskManager.Mcp;
using WorkItems;

namespace TaskManager.Agents;

/// <summary>
/// One chat with an agent (#wi247): its turns and the connection behind them. One per window (registered in Program.CreateWindow), so closing the panel
/// keeps the chat and a running turn; the app's close disposes it. The first prompt starts the agent (<see cref="IAgentLauncher"/>) and a session;
/// after the agent died the next prompt starts a new one. One prompt at a time. Kept in <see cref="ChatStore"/> when there is one: a chat file per agent session.
/// With a <see cref="BoardBridge"/> and an agent that advertises <c>mcpCapabilities.acp</c>, the board is declared in session/new and served over the same pipe (#wi247 C3):
/// its events carry <c>via</c> = <c>chat:&lt;Id&gt;#p&lt;prompt number&gt;</c>, and only <see cref="BoardTools"/> are listed and run.
/// With both, the via names the chat file and the <c>n</c> of the prompt's line in it, and each event a board call wrote with that via is kept in the file as an <c>event</c> line.
/// A turn is the list of what happened, in order (<see cref="Turn.Parts"/>, #wi247 C4): messages, board events, tool calls, the plan and permissions. A board tool call shows only as
/// the events it wrote; tool calls and file edits stay in the chat (and its file), never in the board's log. The file gets the parts in the same order: a message is written as its
/// own <c>reply</c> line when a tool call, an event, the plan or a permission ends it.
/// </summary>
public sealed partial class ChatSession(IAgentLauncher launcher, BoardBridge? board = null, ChatStore? store = null) : IAsyncDisposable
{
    /// <summary>The agent name the board's events are signed with when a call names none.</summary>
    public const string AgentName = "Claude chat";

    /// <summary>
    /// The chat's id: the <c>chat:&lt;id&gt;</c> of the <c>via</c> its agent's board events carry. With a store, the id of the current chat file once it is made
    /// (a new agent session after the agent died makes a new file, so a new id); before that, and without a store, its own random id.
    /// </summary>
    public string Id { get => chat?.Id ?? adopted?.Summary.Id ?? ownId; init => ownId = value; }
    private readonly string ownId = Guid.NewGuid().ToString("N")[..12];

    /// <summary>
    /// #wi280: the key of this chat's own sandbox (<see cref="Sandbox.SandboxLauncher.SandboxName(string, string)"/>), stable from the moment the session exists, before the first send (the chat file is made then, and keeps it in its head). A stored chat
    /// adopted brings its own, so a chat continued after a restart finds its sandbox; a new chat (after something was sent or adopted) gets a new one, never another chat's.
    /// </summary>
    public string SandboxKey => keyKept ? key : spare ?? key;
    private string key = Sandbox.SandboxLauncher.NewChatKey();   // the chat's own key: a worktree chat's sandbox is made for it, and the key of the spare it took
    private string? spare;       // the spare sandbox a new chat that mounts the repository looks at until its first send takes it (<see cref="SandboxKeyFor"/>)
    private bool keyKept;        // a chat file carries the key (or an adopted chat brought it): it is that chat's, no other may take it
    private string? agentKey;    // the key the running agent was started with
    private bool? chatWorktree;  // whether the chat's first prompt ran in the item's worktree: from then on the worktree switch does not change it

    /// <summary>
    /// #wi280: the key of the sandbox the chat is in or will be in: its own once it is kept, else the project's spare (a new chat that mounts the repository takes it at its first send) looked at now, else the key made for it.
    /// </summary>
    public string SandboxKeyFor(string cwd)
    {
        if (!keyKept) spare = SandboxItem(cwd) is null ? launcher.SpareKey(cwd) : null;
        return SandboxKey;
    }

    /// <summary>The first send (or run) of a new chat: it takes the spare sandbox when it mounts the repository, and keeps its worktree choice. Nothing for a chat that has its key.</summary>
    private void TakeSandbox(string cwd)
    {
        chatWorktree ??= InWorktree(cwd);
        if (keyKept) return;
        if (SandboxItem(cwd) is null && launcher.TakeSpare(cwd) is { } taken) key = taken;
        (spare, keyKept) = (null, true);
    }

    /// <summary>Once the chat's first prompt went: whether it ran in the item's worktree (the worktree switch no longer changes where this chat runs); null before.</summary>
    public bool? FixedWorktree => chatWorktree;

    /// <summary>The chat's file names its sandbox: written in its head when it was not there yet (a chat of before sandboxes were the chat's).</summary>
    private ChatLog Keyed(ChatLog file)
    {
        file.Sandbox(key, chatWorktree is true);
        return file;
    }

    /// <summary>The clock the chat's waits run on (a cancelled turn's 10 s to end); a test moves it by hand.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>The board tools this chat's agent may use (null: all). Read at each call; C7's Settings will set it per project.</summary>
    public IReadOnlySet<string>? BoardTools { get; set; }

    /// <summary>One prompt and what came back. Written from the connection's threads; each property is replaced whole, never mutated in place.</summary>
    public sealed class Turn(string prompt)
    {
        public string Prompt { get; } = prompt;
        /// <summary>#wi280 H: no prompt, only commands the owner ran from the feed before the chat's first prompt: the column draws their bubbles alone, and it is no prompt of the file's numbering.</summary>
        public bool RunsOnly { get; internal init; }
        /// <summary>When the prompt was sent (a stored chat's: its line's <c>at</c>).</summary>
        public DateTime At { get; internal set; } = DateTime.Now;
        /// <summary>The files sent with the prompt, by reference (a stored chat's: its line's <c>att</c>).</summary>
        public IReadOnlyList<ChatAttachment> Attachments { get; internal set; } = [];
        /// <summary>#wi280 C: the line the app put before the prompt (<see cref="FeedHint"/>) and when; null when none. Shown muted, labelled injected, and sent to the agent with the prompt.</summary>
        public string? Injected { get; internal set; }
        public DateTime? InjectedAt { get; internal set; }
        /// <summary>What the turn holds, in the order it happened: one bubble each.</summary>
        public IReadOnlyList<ChatPart> Parts { get; internal set; } = [];
        /// <summary>The reply so far: the turn's messages joined.</summary>
        public string Reply => string.Concat(Parts.OfType<ReplyPart>().Select(p => p.Text));
        public StopReason? StopReason { get; internal set; }
        /// <summary>Why the turn ended without an answer ("The agent stopped: ..."), or null.</summary>
        public string? Error { get; internal set; }
        /// <summary>The turn failed because Claude is not logged in inside the chat's sandbox: the line offers Log in (false when unsandboxed, or any other failure).</summary>
        public bool CanLogIn { get; internal set; }
        /// <summary>The project the turn was sent for: its sandbox is the one to log in to.</summary>
        public string? Repo { get; internal set; }
        /// <summary>A permission request waiting (its bubble answers it; Esc cancels), or null.</summary>
        public string? Waiting { get; internal set; }
        /// <summary>What starting the agent is doing while it takes long ("Building the sandbox image (first time, a few minutes)"), or null: the turn's status line.</summary>
        public string? Status { get; internal set; }
        /// <summary>The chat file the turn was written to, and its prompt's number there (a note made from its reply points at them, #wi247 C7).</summary>
        internal ChatLog? Log { get; set; }
        internal int No { get; set; }
        internal string? ChatId { get; set; }
    }

    private readonly ILogger log = AppLog.Logger("Chat");
    private readonly List<Turn> turns = [];
    private readonly object gate = new();   // a turn's parts: updates, board calls and answers arrive on different threads
    private IAgentConnection? connection;
    private string? sessionId;
    private Turn? current;
    private int currentNo;   // the prompt in flight, from 1 (its n in the chat file; without a store, its place among the turns); 0 between prompts
    private ChatLog? chat;               // the stored chat of the current agent session
    private ChatLog? turnLog;            // the file the turn in flight writes to (kept apart: the agent's end drops chat before the turn has written its end)
    private readonly HashSet<string> recorded = [];   // the board events already shown and kept as event lines
    private readonly HashSet<string> boardCalls = [];  // the tool calls that are board calls: shown as their events, not as tool bubbles
    private readonly Dictionary<string, (Turn Turn, TaskCompletionSource<PermissionOutcome> Answer)> asks = [];   // permissions waiting, by part id
    private string? agentName, agentVersion;

    /// <summary>
    /// #wi280 D: the work item whose feed this chat is in (its chat file's head names it, <see cref="ChatStore.Start"/>); null for a chat of the chat pane's own. The item's feed listens to the chats
    /// that name it, and shows a running turn's rows as they stream. A stored chat adopted keeps the item its file names.
    /// </summary>
    public int? FeedItem { get => FeedOfChat()?.Item; set { if (FeedItem == value) return; Feed = value is int item ? new FeedLink(item) : null; } }   // one source of truth: Feed (item, title, thread, anchor); the hint and the chat file's head read it too

    /// <summary>The chat file this chat writes (null before its first prompt): the feed names a running turn's chat by its head.</summary>
    internal ChatLog? StoredLog => chat;

    public IReadOnlyList<Turn> Turns { get { lock (turns) return [.. turns]; } }
    /// <summary>What the chat panel's column shows (the live chat or a stored one, and its filters): kept here with the chat, so it outlives the panel.</summary>
    public Components.Chat.PromptFinder Finder { get; } = new();
    public bool Running => current is not null;

    /// <summary>Something shown changed (a turn began, a chunk arrived, the turn ended). Raised on any thread.</summary>
    public event Action? Changed;

    /// <summary>
    /// Sends one prompt and completes when its turn ends, however it ends; never throws. Ignored while a turn runs. <paramref name="attachments"/> go as content blocks after the text
    /// (<see cref="BlockOf"/>); one the agent cannot take ends the turn with why, and nothing is sent. The chat file keeps them by reference only.
    /// </summary>
    public async Task SendAsync(string text, string cwd, IReadOnlyList<PromptAttachment>? attachments = null)
    {
        if (current is not null || text.Trim().Length == 0 || kind == ChatKind.ReadOnly) return;
        if (!BelongsTo(cwd)) await NewChatAsync();   // a prompt for another project starts that project's chat: never the old project's session
        if (current is not null) return;
        project ??= cwd;
        TakeSandbox(cwd);
        turnEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        log.LogInformation("Sending a message ({Chars} characters, {Attachments} attachments) in {Repo}", text.Length, attachments?.Count ?? 0, cwd);   // never the text itself
        Turn turn = new(text) { Repo = cwd, Attachments = [.. (attachments ?? []).Select(a => a.Reference)] };
        bool learn = NeedsToLearnCanContinue;   // #wi280 H: a chat adopted lazily decides its hint once it knows whether its agent session continues
        if (!learn) (turn.Injected, turn.InjectedAt) = HintFor(cwd);   // #wi280 C: before the turn is added: it looks at the turns before it
        lock (turns) { turns.Add(turn); currentNo = turns.Count(t => !t.RunsOnly); }
        current = turn;
        Raise();
        if (learn)
        {
            await LearnCanContinueAsync(cwd, turn);
            (turn.Injected, turn.InjectedAt) = HintFor(cwd, turn);
            Raise();
        }
        (AgentLine, AgentFailed, failedCwd) = (null, false, null);   // the bar's line about the agent gives way to the turn's own
        if (store is not null)
        {   // the prompt is kept as it is sent, before the agent is reached (a sandbox start can take long, and the app could close meanwhile); the rest of the turn is appended
            bool live = connection is not null && Same(sessionCwd, cwd);
            turnLog = Keyed(chat ??= StartChat(store, cwd, live));   // #wi263: another computer's chat continued here names it; a stored chat of before sandboxes were the chat's gets its key here
            if (turn.Injected is { } hint) turnLog.Injected(hint);
            currentNo = turnLog.Prompt(text, attachments?.Select(a => a.Reference));
            (turn.Log, turn.No, turn.ChatId) = (turnLog, currentNo, Id);
        }
        try
        {
            turn.Status = Same(openingCwd, cwd) && opening is { IsCompleted: false } ? Connecting : null;   // a send that joins the session being opened ahead
            (IAgentConnection agent, string session) = await ConnectAsync(cwd, status => { turn.Status = status; Raise(); });
            if (!Same(project, cwd)) throw new InvalidOperationException(NotSent);   // another project became the active one while this turn connected
            prompted = true;
            turn.Status = null;
            (ContentBlock Block, (int Turns, int Of) Seeded)? context = ContextFor(turn, cwd, lostSession);   // #wi263: a stored chat whose session the agent no longer has goes as context
            lostSession = null;
            if (turnLog is not null)
            {   // the session this prompt goes to: the chat file is its record (a new session after the agent died keeps the file its prompt was written to), and its head names it
                chat ??= turnLog;
                turnLog.Session(AgentLabel, agentVersion, session, context?.Seeded);
            }
            (turn.Log, turn.No, turn.ChatId) = (turnLog, currentNo, Id);
            Raise();
            List<ContentBlock> content = [ContentBlock.FromText(text)];
            if (context is { } c) content.Insert(0, c.Block);
            if (turn.Injected is { } injected) content.Insert(0, ContentBlock.FromText(injected));   // #wi280 C: a block of the prompt, not a turn of its own
            foreach (PromptAttachment a in attachments ?? [])
            {
                (ContentBlock? block, string? why) = BlockOf(a, cwd);
                content.Add(block ?? throw new AttachmentRefusedException($"{a.Name} was not sent: {why}"));
            }
            turn.StopReason = await agent.PromptAsync(session, content, CancellationToken.None);
        }
        catch (AgentEndedException e) { turn.Error = "The agent stopped: " + e.Message; }
        catch (AttachmentRefusedException e) { turn.Error = e.Message + " Nothing was sent."; }
        catch (AgentErrorException e) when (e.Code == AgentErrorException.AuthRequired)
        {   // Claude is not logged in: say what to do (the login lives in the sandbox, or on this computer when the agent runs there)
            turn.Error = LogInFirst;
            turn.CanLogIn = !unsandboxedStart;
        }
        catch (Exception e)
        {
            log.LogWarning(e, "A chat turn failed");
            turn.Error = e.Message;
        }
        finally
        {
            foreach (string waiting in AsksOf(turn)) Settle(waiting, null);   // the agent ended with a question open: it was not approved
            Edit(turn, Flush);   // the last message
            EndTools(turn);
            turnLog?.End(turn.StopReason is { } reason ? ChatStore.StopReasonName(reason) : "error", turn.StopReason is null ? null : Usage, turn.Error);
            turn.Status = null;
            turn.Waiting = null;
            turnLog = null;
            current = null;
            currentNo = 0;
            Adopted(turn);
            turnEnded?.TrySetResult();
            Raise();
        }
    }

    /// <summary>The tool states that are not an end: never reported, or still waiting or running.</summary>
    private static bool Unfinished(ToolPart t) => t.Status is null or "pending" or "in_progress";

    /// <summary>
    /// #wi280 fix2: the turn is over, so no tool of it is still pending or running: each one the agent did not report as completed or failed is marked ended (a tool call the agent left, a permission it did not get).
    /// The chat file gets the same line, so the feed and a stored chat read it back the same.
    /// </summary>
    private void EndTools(Turn turn)
    {
        List<ToolPart> open = [.. turn.Parts.OfType<ToolPart>().Where(Unfinished)];
        if (open.Count == 0) return;
        Edit(turn, parts =>
        {
            for (int i = 0; i < parts.Count; i++)
                if (parts[i] is ToolPart t && Unfinished(t)) parts[i] = t with { Status = ToolEnded };
        });
        foreach (ToolPart t in open) turnLog?.Tool(t.Id, t.Title, t.Kind, ToolEnded, t.Paths, t.Output, t.At);
    }

    /// <summary>The status of a tool whose turn ended with no report that it completed or failed.</summary>
    public const string ToolEnded = "ended";

    // ── the chat belongs to one project ──

    /// <summary>What a turn says when another project became the active one before its prompt went out.</summary>
    public const string NotSent = "Not sent: another project became the active one.";

    private string? project;              // the project this chat is about: its turns, its session; null for a new chat
    private TaskCompletionSource? turnEnded;   // the running turn's end

    /// <summary>The project this chat belongs to (its first prompt's or its session's), or null for a new, empty chat.</summary>
    public string? Project => project;

    private string? seed;

    /// <summary>#wi255 n990, New chat from this: text for the chat's message box, not sent; the input takes it (<see cref="TakeSeed"/>) when it hears <see cref="Changed"/>.</summary>
    public void Seed(string text) { seed = text; Raise(); }

    /// <summary>The text <see cref="Seed"/> left for the message box, once; null when there is none.</summary>
    public string? TakeSeed() => Interlocked.Exchange(ref seed, null);

    /// <summary>Whether the chat is <paramref name="cwd"/>'s, or a new one that any project may take.</summary>
    public bool BelongsTo(string cwd) => project is null || Same(project, cwd);

    /// <summary>
    /// #wi280: the chat's input closed and nothing was ever sent: an agent opened ahead is closed, and a sandbox made for this chat alone (the item's worktree mode) is removed in the background. The spare of a chat that
    /// mounts the repository is never this chat's: it stays. Never throws.
    /// </summary>
    public async Task DiscardUnusedAsync(string cwd)
    {
        if (keyKept || current is not null || Turns.Count > 0 || prompted) return;
        string used = SandboxKeyFor(cwd);
        if (SandboxItem(cwd) is not null) _ = launcher.RemoveChat(cwd, used);   // first: closing the agent takes its time
        if (connection is { } agent && opening is not { IsCompleted: false }) await CloseAsync(agent);
    }

    /// <summary>
    /// Another project became the active one: the chat starts over, empty, for whichever project comes next. A running turn is cancelled (session/cancel) and given up to
    /// 10 s to end, so its end is written to its own project's chat file; then the old project's agent is closed (which ends a turn that did not answer the cancel).
    /// The old chat stays in the chats list. Never throws.
    /// </summary>
    public async Task NewChatAsync()
    {
        if (keyKept) (key, keyKept) = (Sandbox.SandboxLauncher.NewChatKey(), false);   // a chat that no file names keeps its key: its sandbox may be built already
        (spare, chatWorktree) = (null, null);
        project = null;
        feed = null;   // a new chat is a chat of its own, not the item's feed-chat
        chat = null;   // the next prompt starts its own file: never the old project's, even when its agent was still starting
        (kind, adopted, reread, pendingSession, ContinueLine, lineTurn) = (ChatKind.Live, null, null, null, null, null);
        (AgentLine, AgentFailed, failedCwd) = (null, false, null);
        IAgentConnection? old = connection;
        if (current is not null && turnEnded is { } ended)
        {
            try { await CancelAsync(); }
            catch (Exception e) { log.LogWarning(e, "Cancelling the turn of the chat left behind failed"); }
            await Task.WhenAny(ended.Task, Task.Delay(TimeSpan.FromSeconds(10), Clock));
        }
        await CloseAsync(old);
        lock (turns) turns.Clear();
        lock (recorded) recorded.Clear();
        Usage = null;
        Raise();
    }

    /// <summary>Esc: session/cancel for the running turn; a waiting permission is answered cancelled. The turn then ends with the agent's answer.</summary>
    public async Task CancelAsync()
    {
        if (current is not { } turn || connection is null || sessionId is null) return;
        log.LogInformation("Cancelling the running turn of chat {Chat} (session/cancel; {Asks} permissions waiting)", Id, AsksOf(turn).Length);   // #wi255 1.35: a turn the agent ends as cancelled is traced to who cancelled it
        // the bubbles and the file say cancelled first (the turn's end line comes after them); the agent hears session/cancel before the answer, as the protocol has it
        List<TaskCompletionSource<PermissionOutcome>> open = [.. AsksOf(turn).Select(id => Settle(id, null, tell: false)).OfType<TaskCompletionSource<PermissionOutcome>>()];
        try { await connection.CancelAsync(sessionId); }
        catch (AgentEndedException) { }   // the turn ends with the reason already
        foreach (TaskCompletionSource<PermissionOutcome> answer in open) answer.TrySetResult(PermissionOutcome.Cancelled);
    }

    /// <summary>The owner answered a permission bubble: <paramref name="optionId"/> is one of its options, or null for cancelled. A second answer is ignored.</summary>
    public Task AnswerAsync(PermissionPart part, string? optionId)
    {
        if (optionId is not null && part.Options.All(o => o.OptionId != optionId)) throw new ArgumentException($"The agent did not offer {optionId}.", nameof(optionId));
        if (optionId is not null && IsApproval(part, optionId)) SavePlan(part);   // before the agent is told: the plan is on disk and linked when it starts to work
        Settle(part.Id, optionId);
        return Task.CompletedTask;
    }

    /// <summary>#wi255 1.33: the plans folder of a project (repo-relative); set by the app from its settings, else the config's own, else the default.</summary>
    public Func<string, string>? PlansDir { get; set; }

    /// <summary>The permission is a plan's approval and <paramref name="optionId"/> approves it (an allow option; "No, keep planning" does not).</summary>
    private static bool IsApproval(PermissionPart part, string optionId) =>
        PlanFiles.IsPlanTool(part.ToolKind, null, part.Title) && part.Options.FirstOrDefault(o => o.OptionId == optionId) is { } option && (option.Kind.StartsWith("allow", StringComparison.Ordinal) || option.Name.StartsWith("Yes", StringComparison.Ordinal));

    /// <summary>Where the last approved plan was written (repo-relative), or null.</summary>
    public string? SavedPlan { get; private set; }

    /// <summary>
    /// #wi255 1.33: the owner approved the plan of <paramref name="part"/>: it is written to the project's plans folder and, when the chat is an item's, linked to the item (<see cref="PlanFiles"/>). A failure is logged, never thrown: the answer
    /// still goes to the agent.
    /// </summary>
    private void SavePlan(PermissionPart part)
    {
        try
        {
            Turn? turn = TurnOf(p => p is PermissionPart q && q.Id == part.Id);
            string? plan = turn?.Parts.OfType<ToolPart>().FirstOrDefault(t => t.Id == part.ToolCallId && t.Output is { Length: > 0 })?.Output;
            string? root = turn?.Repo ?? project;
            if (plan is null || root is null) return;
            string dir = PlansDir?.Invoke(root) ?? NotesApi.ProjectPlansDir(root) ?? "DevResources/plans";
            (string? path, string why) = PlanFiles.Write(root, dir, plan, DateOnly.FromDateTime(DateTime.Now));
            if (path is null) { log.LogWarning("The approved plan could not be written: {Why}", why); return; }
            SavedPlan = path;
            if (FeedItem is int item)
            {
                (bool linked, string message) = PlanFiles.Link(root, item, path, AgentName, ViaOf(turn));
                if (!linked) log.LogWarning("The approved plan {Path} could not be linked to #wi{Item}: {Why}", path, item, message);
            }
        }
        catch (Exception e) { log.LogWarning(e, "The approved plan could not be saved"); }
    }

    /// <summary>#wi255 1.34: the agent waits for the owner's answer to a permission (a tool, a plan's approval); false once it is answered, or the turn or the chat ends.</summary>
    public bool WaitsForOwner { get { lock (gate) return asks.Count > 0; } }

    // ── the session opened ahead of the first prompt: the bar lists the model and the mode before anything is sent ──

    /// <summary>What the bar's status line says while the agent is opened ahead.</summary>
    public const string Connecting = "Connecting to the agent";

    /// <summary>The bar's line about the agent: <see cref="Connecting"/> (and what the start says) while a session is opened ahead, or why that failed; null otherwise.</summary>
    public string? AgentLine { get; private set; }
    /// <summary><see cref="AgentLine"/> is why the session could not be opened.</summary>
    public bool AgentFailed { get; private set; }

    private Task<(IAgentConnection, string)>? opening;   // the start in flight (opened ahead or by a send), and its project
    private string? openingCwd;
    private string? failedCwd;   // the project whose session could not be opened ahead: not tried again on its own; the next send tries
    private bool prompted;       // a prompt went to the current session: it is the chat's, never closed as unused
    private string? aheadCwd;    // the project an OpenAsync is under way for
    private bool disposed;

    private static bool Same(string? a, string? b) => a is not null && b is not null && string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether <see cref="OpenAsync"/> has something to do for <paramref name="cwd"/>: no turn runs, no live session or start for it, no prompted session (the chat's own is kept),
    /// and its last open did not fail.
    /// </summary>
    public bool CanOpen(string cwd) => !disposed && current is null && !Same(failedCwd, cwd) && !Same(aheadCwd, cwd)
        && !(opening is { IsCompleted: false } && Same(openingCwd, cwd))
        && !(connection is not null && sessionId is not null && Same(sessionCwd, cwd));

    /// <summary>
    /// Opens the agent's session for <paramref name="cwd"/> ahead of the first prompt (the chat panel shows the project and its launcher is ready): the agent started, initialize
    /// and session/new, whose config options the bar lists. The first send uses this session. Another project's unused session is closed. Never throws: a failure is <see cref="AgentLine"/>.
    /// </summary>
    public async Task OpenAsync(string cwd)
    {
        if (!CanOpen(cwd)) return;
        aheadCwd = cwd;   // before anything is raised: a handler that asks again finds it under way
        try
        {
            if (!BelongsTo(cwd)) await NewChatAsync();   // the chat of another project: this project starts its own
            project ??= cwd;
            (AgentLine, AgentFailed) = (Connecting, false);
            Raise();
            await ConnectAsync(cwd, _ => { });   // the launcher's "Starting the sandbox" is the sandbox's own line, already ready here: the bar keeps saying it connects
            if (!AgentFailed) AgentLine = null;
        }
        catch (Exception e)
        {
            if (current is null)   // else a send joined the start: its turn says why
            {
                log.LogWarning("The agent session for {Repo} was not opened ahead: {Why}", cwd, e.Message);
                (AgentLine, AgentFailed, failedCwd) = (e switch
                {
                    AgentErrorException { Code: AgentErrorException.AuthRequired } => LogInFirst,
                    AgentEndedException => "The agent stopped: " + e.Message,
                    _ => e.Message,
                }, true, cwd);
            }
        }
        finally { aheadCwd = null; }
        Raise();
    }

    /// <summary>What to do when Claude is not logged in: the login lives in the sandbox, or on this computer when the agent runs there.</summary>
    private string LogInFirst => unsandboxedStart ? "Log in to Claude on this computer (run claude auth login in a terminal), then try again." : "Log in to Claude in the sandbox, then try again.";

    /// <summary>
    /// The agent and session for <paramref name="cwd"/>: the live one, the one being opened for it (a send joins the pre-open), or a new one. A session of another project is
    /// closed first: a prompt never goes to a session whose folder is not its project.
    /// </summary>
    private async Task<(IAgentConnection, string)> ConnectAsync(string cwd, Action<string> progress)
    {
        if (opening is { IsCompleted: false } running)
        {
            if (Same(openingCwd, cwd) && agentKey == SandboxKey) return await running;
            try { await running; } catch (Exception) { }   // another project's start: let it end, it is closed below
        }
        if (connection is not null && Same(agentCwd, cwd) && !prompted && (agentInWorktree != InWorktree(cwd) || agentKey != SandboxKey)) await CloseAsync(connection);   // #wi280 K: the worktree switch was flipped after the agent was opened ahead: it starts again where the switch says
        if (connection is not null)
        {
            if (Same(agentCwd, cwd))
            {
                if (sessionId is not null && pendingSession is null) return (connection, sessionId);
                openingCwd = cwd;   // #wi263: the agent started for the project (ahead, or for an adopted chat): its session is opened, or the stored chat's resumed, on it
                return await (opening = StartSessionAsync(cwd, progress));
            }
            await CloseAsync(connection);
        }
        openingCwd = cwd;
        return await (opening = StartSessionAsync(cwd, progress));
    }

    /// <summary>Starts the agent, initialize, session/new: the options it answers with are the bar's. A start that fails leaves no process behind.</summary>
    private async Task<(IAgentConnection, string)> StartSessionAsync(string cwd, Action<string> progress, bool again = false)
    {
        IAgentConnection agent = connection is not null && Same(agentCwd, cwd) ? connection : await StartAgentAsync(cwd, progress);   // #wi263: the agent started for the project already (ahead, or for an adopted chat)
        (IAgentConnection, string) opened;
        try { opened = await OpenSessionAsync(agent, cwd); }
        catch (Exception) { await AbandonAsync(agent); throw; }
        if (KnownModel() is not { } model) return opened;
        Remember(model);
        if (await SetIdentityAsync(cwd, model) || again) return opened;
        if (resumed) pendingSession = resumedSession;   // started again below: the stored chat's session is resumed again on the new agent
        await CloseAsync(agent);   // before the first prompt: started again with the model it runs (it is the saved one now)
        return await StartSessionAsync(cwd, progress, again: true);
    }

    private bool agentInWorktree;   // #wi280 K: the running agent was started in the item's worktree

    /// <summary>#wi280 K: this chat is in an item's feed and the project's "Work in the item's worktree" is on: its agent runs in the item's worktree and sandbox.</summary>
    private bool InWorktree(string cwd) => FeedItem is not null && (chatWorktree ?? Settings().For(cwd).WorkInItemWorktree);   // #wi280: fixed by the first prompt

    /// <summary>
    /// #wi280: the work item whose worktree this chat's sandbox mounts, or null (it mounts the repository): what the running agent was started with once it was prompted, else what the worktree switch says now (a switch
    /// flipped before the first prompt makes the sandbox again with the other mounts).
    /// </summary>
    public int? SandboxItem(string cwd) => (connection is not null && prompted ? agentInWorktree : InWorktree(cwd)) ? FeedItem : null;

    /// <summary>The folder the agent's session works in: the item's worktree for a chat that runs there (<paramref name="cwd"/> stays the project, whose board, chat files and sandbox the chat belongs to).</summary>
    private string AgentCwd(string cwd) => agentInWorktree && FeedItem is int item ? Sandbox.SandboxLauncher.WorktreePath(cwd, item) : cwd;

    private string? agentCwd;   // the project the running agent was started for (its sessions are that project's)

    /// <summary>Starts the agent for <paramref name="cwd"/> and initializes it (no session yet): what it can do is known from here. A start that fails leaves no process behind.</summary>
    private async Task<IAgentConnection> StartAgentAsync(string cwd, Action<string> progress)
    {
        unsandboxedStart = Settings().Unsandboxed;   // as the launcher reads it now: auto-answer never applies to an agent started on the host
        string? started = KnownModel() ?? Settings().Model;   // #wi217 1.9: its commits are by agent [the chosen model, else the one the chat settings kept]
        agentInWorktree = InWorktree(cwd);
        agentKey = SandboxKeyFor(cwd);
        IAgentConnection agent = await launcher.StartAsync(cwd, agentKey, SandboxItem(cwd), started, CancellationToken.None, progress);   // #wi280: the chat's own sandbox, mounting the item's worktree when the chat works there
        identityModel = started;
        if (disposed) { await agent.DisposeAsync(); throw new ObjectDisposedException(nameof(ChatSession)); }   // the app closed while the sandbox was made ready
        agent.Updated += OnUpdate;
        agent.Ended += OnEnded;
        agent.RequestPermission = OnPermission;
        connection = agent;
        agentCwd = cwd;
        try { await InitializeAsync(agent, cwd); }
        catch (Exception) { await AbandonAsync(agent); throw; }
        return agent;
    }

    private async Task AbandonAsync(IAgentConnection agent)
    {
        agent.Ended -= OnEnded;
        if (connection == agent) Drop();
        await agent.DisposeAsync();
    }

    private string? identityModel;   // the model the agent's commit identity names (#wi217 1.9/1.10)

    /// <summary>
    /// #wi217 1.9/1.10, the one place a model's commit identity is set on the running agent, at the session's start and when the owner picks another model: true when the identity names
    /// <paramref name="model"/> now; false when the launcher cannot change it in the running agent (on this computer it is the process environment), the start then starts it again.
    /// </summary>
    private async Task<bool> SetIdentityAsync(string cwd, string model)
    {
        if (model == identityModel) return true;
        if (!await launcher.SetCommitIdentityAsync(cwd, agentKey ?? SandboxKey, model, CancellationToken.None)) return false;
        identityModel = model;
        return true;
    }

    /// <summary>The agent as the chat file names it: the name it sent on initialize, else its configured command's file name (claude-agent-acp), never a bare "agent".</summary>
    public string AgentLabel => agentName is { Length: > 0 } name ? name : Path.GetFileNameWithoutExtension(ChatSettings.Words(Settings().AgentCommand).FirstOrDefault() ?? "") is { Length: > 0 } command ? command : "agent";

    /// <summary>initialize, and the board declared for the sessions to come (<see cref="mcpServers"/>).</summary>
    private async Task InitializeAsync(IAgentConnection agent, string cwd)
    {
        AgentInfo info = await agent.InitializeAsync(CancellationToken.None);
        agentName = (string?)info.Raw["agentInfo"]?["name"];
        agentVersion = (string?)info.Raw["agentInfo"]?["version"];
        canContinue = info.LoadSession || info.Raw["agentCapabilities"]?["sessionCapabilities"]?["resume"] is JsonObject;
        Accepts = new PromptCapabilities(Flag(info.Raw["agentCapabilities"]?["promptCapabilities"]?["image"]), Flag(info.Raw["agentCapabilities"]?["promptCapabilities"]?["embeddedContext"]));
        List<McpServer> servers = [];
        if (board is { } b && info.Raw["agentCapabilities"]?["mcpCapabilities"]?["acp"] is JsonValue acp && acp.TryGetValue(out bool served) && served)
        {   // the board over this pipe (MCP-over-ACP): only to an agent that says it takes it
            servers.Add(McpServer.OverAcp(BoardBridge.ServerName, $"{BoardBridge.ServerName}-{Id}"));
            agent.ServeMcp = async r =>
            {
                Turn? asking = current;
                if (r.Method == "tools/call" && r.ToolCallId is { } call && asking is not null) HideTool(asking, call);   // a board call shows as its events
                BoardSession s = new(cwd, AgentName, Id, currentNo, BoardTools ?? AllowedTools(b, cwd));   // read now: the chat file exists by the time the agent calls a tool, and Settings may have changed
                McpResponse answer = await b.AnswerAsync(r, s);
                if (r.Method == "tools/call" && asking is not null && BoardMcp.ViaOf((s.ChatId, s.PromptNo)) is { } via) ShowEvents(asking, cwd, via, r, answer);
                return answer;
            };
        }
        mcpServers = servers;
    }

    private List<McpServer> mcpServers = [];   // the servers declared to the session: declared again on resume and load
    private string? lostSession;               // #wi263: the stored chat's session the agent no longer had (the first prompt's line says so)
    private bool? canContinue;                 // #wi263: the agent advertises session/resume or session/load (null before any agent was initialized)
    private string? resumedSession;            // the stored chat's session the agent resumed or loaded

    /// <summary>
    /// The session on <paramref name="agent"/>: a stored chat's own, resumed (session/resume) or loaded (session/load, its replay dropped: the file already showed those turns); else the one
    /// opened ahead for the project, else session/new. A session the agent no longer has (-32002) or cannot resume or load leaves the stored chat to go as context (<see cref="ContextFor"/>).
    /// </summary>
    private async Task<(IAgentConnection, string)> OpenSessionAsync(IAgentConnection agent, string cwd)
    {
        if (pendingSession is { } wanted)
        {
            pendingSession = null;
            string? ahead = sessionId;
            sessionId = null;   // a loaded session's replay is nobody's: OnUpdate drops it
            try
            {
                SessionInfo? got = await agent.ResumeSessionAsync(wanted, AgentCwd(cwd), mcpServers, CancellationToken.None) ?? await agent.LoadSessionAsync(wanted, AgentCwd(cwd), mcpServers, CancellationToken.None);
                if (got is not null)
                {
                    sessionCwd = cwd;
                    if (got.Raw?["configOptions"] is JsonArray options) SetOptions(options);
                    resumed = true;
                    resumedSession = got.SessionId;
                    sessionId = got.SessionId;
                    return (agent, sessionId);
                }
            }
            catch (AgentErrorException e)
            {
                log.Log(e.Code == AgentErrorException.NotFound ? LogLevel.Information : LogLevel.Warning, "Session {Session} was not resumed ({Code}): {Why}", Short(wanted), e.Code, e.Message);
                lostSession = wanted;
            }
            sessionId = ahead;
        }
        if (sessionId is not null && Same(sessionCwd, cwd)) return (agent, sessionId);   // the session opened ahead
        SessionInfo made = await agent.NewSessionAsync(AgentCwd(cwd), mcpServers, CancellationToken.None);
        sessionCwd = cwd;
        if (made.Raw?["configOptions"] is JsonArray opts) SetOptions(opts);
        sessionId = made.SessionId;
        return (agent, sessionId);
    }

    // ── board events ──

    /// <summary>
    /// The events a board call wrote, shown in the turn and kept in the chat file: read back from the item's events.log by this prompt's <paramref name="via"/> once the call has answered
    /// (the item is the call's <c>id</c>; #wi248: no tool makes an item any more). A <c>board_log</c> line carries no via: its event is found from the call's answer. Each event once. Never throws: a log that cannot be read is logged.
    /// </summary>
    private void ShowEvents(Turn turn, string cwd, string via, McpRequest call, McpResponse answer)
    {
        static int? ItemOf(JsonNode? node) => node is JsonValue v && v.TryGetValue(out int id) ? id : null;
        if (ItemOf(call.Params?["arguments"]?["id"]) is not { } item) return;
        try
        {
            string repo = OpenSpecStoreApi.FindRepoRoot(cwd) ?? cwd;
            List<EventPart> found = [];
            using (OpenSpecStoreApi.InRepo(repo))
            {
                foreach ((string id, string kind, string say) in WorkItemsApi.EventsVia(item, via))
                {
                    lock (recorded) if (!recorded.Add(id)) continue;
                    int? note = EventPart.NoteOf(kind, say);
                    found.Add(new EventPart(item, id, kind, say, EventPart.BubbleOf(kind, note is int n && NotesApi.Get(n)?.IsDecision == true), note));
                }
            }
            if (found.Count == 0 && (string?)call.Params?["name"] == "board_log" && answer.Result?["content"]?[0]?["text"] is JsonValue text
                && BoardBridge.FindEvent(repo, (string)text!) is { } logged)
                found.Add(new EventPart(item, null, logged.Kind, logged.Text, EventPart.BubbleOf(logged.Kind)));   // a plain line: no id to find it by later
            EventPart? made = found.FirstOrDefault(e => e.Bubble == EventPart.Created);   // making an item writes its proposal as an event too: one bubble, "created a task"
            foreach (EventPart e in found)
            {
                if (e.Shown && (made is null || e == made)) Edit(turn, parts => Add(parts, e));
                turnLog?.Event(e.Item, e.EventId ?? "", e.Kind, e.Say);   // every event of the prompt is kept (the chats list and loading read them all)
            }
        }
        catch (Exception e) { log.LogWarning(e, "The board events of chat {Chat} could not be read from #wi{Item}", Id, item); }
    }

    // ── session/update ──

    private void OnUpdate(SessionUpdate u)
    {
        if (OnSessionState(u)) return;   // the bottom bar's: they come between turns too
        if (u.SessionId != sessionId) return;
        if (current is not { } turn)
        {   // #wi280 fix2: a tool's last report that came after its turn ended settles that tool in the turn it belongs to (an agent may answer the prompt first)
            if (u.Kind == "tool_call_update" && (string?)u.Raw["toolCallId"] is { Length: > 0 } id)
            {
                Turn? last;
                lock (turns) last = turns.Count > 0 && !turns[^1].RunsOnly ? turns[^1] : null;
                if (last is not null && last.Parts.OfType<ToolPart>().Any(t => t.Id == id)) OnTool(last, u.Raw, late: true);
            }
            return;
        }
        switch (u.Kind)
        {
            case "agent_message_chunk" when u.Text is { } text:
                Edit(turn, parts => { if (parts.LastOrDefault() is ReplyPart { Index: null } open) parts[^1] = open with { Text = open.Text + text }; else parts.Add(new ReplyPart(text)); });
                break;
            case "agent_thought_chunk" when u.Text is { } thought:   // folded into the message it comes with
                Edit(turn, parts => { if (parts.LastOrDefault() is ReplyPart { Index: null } open) parts[^1] = open with { Thought = open.Thought + thought }; else parts.Add(new ReplyPart("", thought)); });
                break;
            case "tool_call" or "tool_call_update":
                OnTool(turn, u.Raw);
                break;
            case "plan":
                PlanPart plan = new([.. (u.Raw["entries"] as JsonArray ?? []).OfType<JsonObject>().Select(e => new PlanEntry((string?)e["content"] ?? "", (string?)e["status"] ?? "pending"))]);
                Edit(turn, parts => { int at = parts.FindIndex(p => p is PlanPart); if (at >= 0) parts[at] = plan; else Add(parts, plan); });   // one plan, replaced in its place
                break;
        }
    }

    /// <summary>A board tool's whole name (<c>board_get</c>, or <c>mcp__repo-tasks__board_get</c>): a command line that only mentions one is not a board call.</summary>
    private static readonly Regex BoardTool = new(@"^(?:mcp__.+?__)?board_[a-z]+$", RegexOptions.CultureInvariant);

    /// <summary>A tool call or its update: a bubble in its place, a <c>tool</c> line when it appears and when it finishes. Board calls are left to their events.</summary>
    private void OnTool(Turn turn, JsonObject u, bool late = false)
    {
        if ((string?)u["toolCallId"] is not { Length: > 0 } id) return;
        bool known;
        lock (gate) known = boardCalls.Contains(id);
        if (known) return;
        if (BoardTool.IsMatch((string?)u["title"] ?? "") || BoardTool.IsMatch((string?)u["_meta"]?["claudeCode"]?["toolName"] ?? ""))
        {
            HideTool(turn, id);   // a row shown earlier for this call (as "Terminal") goes; its events stand in
            return;
        }
        ToolPart? before = null, after = null;
        Edit(turn, parts =>
        {
            int at = parts.FindIndex(p => p is ToolPart t && t.Id == id);
            before = at >= 0 ? (ToolPart)parts[at] : null;
            after = Merge(before, id, u);
            if (at >= 0) parts[at] = after; else Add(parts, after);
        });
        if ((late ? chat : turnLog) is { } file && after is { } now && (before is null || (now.Status != before.Status && now.Status is "completed" or "failed")))
            file.Tool(now.Id, now.Title, now.Kind, now.Status, now.Paths, now.Output, now.At, index: late);   // #wi255 1.36: the end keeps the output the call had (an approved plan came only with its request)
    }

    /// <summary>The tool call as this update leaves it: a field the update does not carry keeps its value.</summary>
    private static ToolPart Merge(ToolPart? old, string id, JsonObject u)
    {
        JsonArray? locations = u["locations"] as JsonArray, content = u["content"] as JsonArray;
        List<ToolDiff>? diffs = content is null ? null : [.. content.OfType<JsonObject>().Where(c => (string?)c["type"] == "diff")
            .Select(c => new ToolDiff((string?)c["path"] ?? "", (string?)c["oldText"], (string?)c["newText"] ?? ""))];
        List<string>? paths = locations is null && diffs is null ? null
            : [.. (locations ?? []).OfType<JsonObject>().Select(l => (string?)l["path"]).Concat((diffs ?? []).Select(d => d.Path)).OfType<string>().Where(p => p.Length > 0).Distinct()];
        return new ToolPart(id, (string?)u["title"] ?? old?.Title, (string?)u["kind"] ?? old?.Kind, (string?)u["status"] ?? old?.Status,
            paths is { Count: > 0 } ? paths : old?.Paths ?? [], diffs is { Count: > 0 } ? diffs : old?.Diffs ?? [],
            Output(u) ?? old?.Output, (string?)u["_meta"]?["claudeCode"]?["toolName"] ?? old?.Tool) { At = old?.At ?? DateTime.Now };   // #wi255 n991: its output and the tool's name for the bubble; the time it began
    }

    /// <summary>The text a tool's update carries (its <c>content</c> blocks), for the file; null when none.</summary>
    private static string? Output(JsonObject u)
    {
        string[] texts = [.. (u["content"] as JsonArray ?? []).OfType<JsonObject>().Where(c => (string?)c["type"] == "content").Select(c => (string?)c["content"]?["text"]).OfType<string>()];
        if (texts.Length == 0 && (string?)u["rawInput"]?["plan"] is { Length: > 0 } plan) return plan;   // #wi255 1.33: ExitPlanMode carries the plan in its input when the adapter sends no content
        return texts.Length == 0 ? null : string.Join("\n", texts);
    }

    /// <summary>A tool call turned out to be a board call (its mcp/message named it): its bubble goes, its events stand in for it.</summary>
    private void HideTool(Turn turn, string id)
    {
        lock (gate) boardCalls.Add(id);
        Edit(turn, parts => parts.RemoveAll(p => p is ToolPart t && t.Id == id));
    }

    // ── permissions ──

    /// <summary>A permission request: a bubble with the agent's options, answered by the owner (<see cref="AnswerAsync"/>) or cancelled with the turn. Never approved by default.</summary>
    private Task<PermissionOutcome> OnPermission(PermissionRequest r)
    {
        if (current is not { } turn)
        {
            log.LogWarning("A permission request ({Title}) came while chat {Chat} runs no turn: answered cancelled", r.Title, Id);
            return Task.FromResult(PermissionOutcome.Cancelled);
        }
        PermissionPart part = new(Guid.NewGuid().ToString("N")[..8], r.Title, (string?)r.Raw["toolCall"]?["toolCallId"], (string?)r.Raw["toolCall"]?["kind"], r.Options);
        if (r.Raw["toolCall"] is JsonObject call && PlanFiles.IsPlanTool(part.ToolKind, null, (string?)call["title"] ?? r.Title)) OnTool(turn, call);   // #wi255 1.33: the plan the owner is asked to approve reaches the tool's row even when only the request carries it
        if (AutoAllow(part) is { } allow)
        {   // the project's auto-answer, inside the sandbox: shown and kept as answered, never asked
            Edit(turn, parts => Add(parts, part with { Answer = allow.OptionId }));
            turnLog?.Perm(part.Title, part.Options.Select(o => o.Name), allow.Name + " (auto-answer)", part.At);
            return Task.FromResult(new PermissionOutcome(allow.OptionId));
        }
        TaskCompletionSource<PermissionOutcome> answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate) asks[part.Id] = (turn, answer);
        turn.Waiting = $"The agent asks to: {r.Title ?? "use a tool"}. Esc cancels the turn.";
        Edit(turn, parts => Add(parts, part));
        return answer.Task;
    }

    private string[] AllAsks() { lock (gate) return [.. asks.Keys]; }

    private string[] AsksOf(Turn turn) { lock (gate) return [.. asks.Where(a => a.Value.Turn == turn).Select(a => a.Key)]; }

    /// <summary>
    /// Answers the waiting permission <paramref name="id"/> (null: cancelled): the bubble shows it, the file gets its <c>perm</c> line and the agent is told (unless <paramref name="tell"/> is false:
    /// the caller tells it, with the answer returned). Null when it was answered already.
    /// </summary>
    private TaskCompletionSource<PermissionOutcome>? Settle(string id, string? optionId, bool tell = true)
    {
        (Turn Turn, TaskCompletionSource<PermissionOutcome> Answer) ask;
        lock (gate) if (!asks.Remove(id, out ask)) return null;   // answered already
        PermissionPart? answered = null;
        Edit(ask.Turn, parts =>
        {
            int at = parts.FindIndex(p => p is PermissionPart q && q.Id == id);
            if (at < 0) return;
            answered = (PermissionPart)parts[at] with { Answer = optionId ?? PermissionPart.Cancelled };
            parts[at] = answered;
        });
        if (AsksOf(ask.Turn).Length == 0) ask.Turn.Waiting = null;
        if (answered is not null)
            turnLog?.Perm(answered.Title, answered.Options.Select(o => o.Name), answered.Options.FirstOrDefault(o => o.OptionId == optionId)?.Name ?? PermissionPart.Cancelled, answered.At);
        if (tell) ask.Answer.TrySetResult(optionId is null ? PermissionOutcome.Cancelled : new PermissionOutcome(optionId));
        Raise();
        return ask.Answer;
    }

    // ── the parts ──

    /// <summary>Changes a turn's parts under the lock (the list is replaced whole, so a reader never sees it half changed) and tells the column.</summary>
    private void Edit(Turn turn, Action<List<ChatPart>> change)
    {
        lock (gate)
        {
            List<ChatPart> parts = [.. turn.Parts];
            change(parts);
            turn.Parts = parts;
        }
        Raise();
    }

    /// <summary>A part that is not a message: it ends the message before it.</summary>
    private void Add(List<ChatPart> parts, ChatPart part)
    {
        Flush(parts);
        parts.Add(part);
    }

    /// <summary>The message in progress is done: written as its own <c>reply</c> line, and its bubble keeps the line's number.</summary>
    private void Flush(List<ChatPart> parts)
    {
        if (parts.Count > 0 && parts[^1] is ReplyPart { Index: null, Text.Length: > 0 } open && turnLog is { } file)
            parts[^1] = open with { Index = file.Reply(open.Text, open.At) };
    }

    private void OnEnded(string reason)
    {
        bool unused = !prompted;
        string? cwd = sessionCwd;
        if (Drop() is not { } ended) return;
        if (unused && current is null)
        {   // a session opened ahead died before any prompt: said in the bar, and not opened again on its own (the next send tries)
            (AgentLine, AgentFailed, failedCwd) = ("The agent stopped: " + reason, true, cwd);
            Raise();
        }
        _ = ended.DisposeAsync().AsTask();
    }

    /// <summary>Forgets the agent: the next prompt starts a new agent and session, and a new chat file; the bar lists only what a running agent offers. Returns the agent dropped.</summary>
    private IAgentConnection? Drop()
    {
        IAgentConnection? ended = connection;
        connection = null;
        agentCwd = null;
        agentInWorktree = false;
        sessionId = null;
        chat = null;
        prompted = false;
        (lastOptions, modelInUse) = (null, null);
        ConfigOptions = [];
        Commands = [];
        Accepts = null;
        return ended;
    }

    /// <summary>Closes <paramref name="which"/> when it is still the chat's agent (another project became the active one): its process ends.</summary>
    private async Task CloseAsync(IAgentConnection? which)
    {
        if (which is null || connection != which) return;
        which.Ended -= OnEnded;
        Drop();
        Raise();
        await which.DisposeAsync();
    }

    private void Raise()
    {
        try { Changed?.Invoke(); }
        catch (Exception e) { log.LogError(e, "A chat Changed handler failed"); }
    }

    public async ValueTask DisposeAsync()
    {
        disposed = true;
        foreach (string waiting in AllAsks()) Settle(waiting, null);   // #wi255 1.34: the chat ends: nothing waits on the owner any more
        runsEnd.Cancel();   // #wi280 I: a command run from the feed is stopped with the window   // a start still waiting for the sandbox ends its agent as soon as it has one
        if (connection is not { } agent) return;
        agent.Ended -= OnEnded;
        if (sessionId is { } s && current is not null)
        {
            log.LogInformation("Chat {Chat} is disposed while a turn runs: session/cancel", Id);
            try { await agent.CancelAsync(s); } catch (AgentEndedException) { }
        }
        connection = null;
        await agent.DisposeAsync();
    }
}
