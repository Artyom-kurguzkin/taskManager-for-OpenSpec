using Microsoft.Extensions.Logging;
using TaskManager.Agents.Acp;

namespace TaskManager.Agents;

/// <summary>What the chat is (#wi263 2.2): the live chat; a stored chat adopted, whose next message continues it; or a stored chat read only (another computer's, or another agent's), until Continue here.</summary>
public enum ChatKind { Live, Stored, ReadOnly }

// #wi263 2.2: picking a stored chat makes it the chat. Its turns are the chat's turns and its file is written on; the next message resumes its agent session (session/resume, else session/load),
// or starts a new session whose first prompt carries the chat as context (ChatContext) when the agent no longer has it, never had it (another computer's chat, continued here) or cannot load one.
public sealed partial class ChatSession
{
    private ChatKind kind;
    private StoredChat? adopted;                              // the stored chat adopted, until its first turn here ended
    private Func<IReadOnlyList<Turn>>? reread;
    private string? pendingSession;                           // the stored chat's agent session, to resume at the next message
    private bool resumed;                                     // the session is the stored chat's own (resumed or loaded): no context goes
    private Turn? lineTurn;                                   // the turn whose start the line tells of: the line stays until the turn after it ended

    public ChatKind Kind => kind;

    /// <summary>The line under the chat: what the next message does with a stored chat, or why it is read only. Null for a live chat with nothing to say.</summary>
    public string? ContinueLine { get; private set; }

    /// <summary>
    /// Makes <paramref name="stored"/> the chat: its <paramref name="turns"/> are shown, its project is the chat's. A running turn is cancelled and kept in its chat, as New chat does. A chat this
    /// computer ran with the agent configured here is written on (<see cref="ChatKind.Stored"/>); another computer's or another agent's is read only. A session opened ahead for the project and never prompted is kept for it.
    /// <paramref name="reread"/>: the turns read again when the board's caches land (<see cref="RereadAdopted"/>).
    /// </summary>
    public async Task AdoptAsync(StoredChat stored, string root, IReadOnlyList<Turn> turns, Func<IReadOnlyList<Turn>>? reread = null)
    {
        if (current is not null && turnEnded is { } ended)
        {
            try { await CancelAsync(); }
            catch (Exception e) { log.LogWarning(e, "Cancelling the turn of the chat left behind failed"); }
            await Task.WhenAny(ended.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        }
        if (connection is { } agent && (prompted || !Same(sessionCwd, root))) await CloseAsync(agent);   // a session another chat used, or another project's, is never this chat's
        project = root;
        chat = null;
        adopted = stored;
        this.reread = reread;
        resumed = false;
        (AgentLine, AgentFailed, failedCwd) = (null, false, null);
        lock (recorded) recorded.Clear();
        Usage = null;
        string? otherAgent = stored.Summary.Agent?.Split(' ')[0] is { Length: > 0 } a && a != AgentLabel ? stored.Summary.Agent : null;
        if (stored.Summary.ReadOnly || otherAgent is not null)
        {
            kind = ChatKind.ReadOnly;
            pendingSession = null;
            ContinueLine = stored.Summary.ReadOnly ? $"Read only: this chat ran on {stored.Summary.Computer}." : $"Read only: this chat ran with {otherAgent}; chats here use {AgentLabel}.";
        }
        else
        {
            kind = ChatKind.Stored;
            chat = store?.Open(root, stored.Summary.Id);
            pendingSession = stored.Summary.SessionId;
            if (pendingSession is not null && connection is null)
            {   // ponytail: the agent is started now (initialize only) so the line can say whether it continues the session; the sandbox is ready by then, or the first send waits for it anyway
                try { await StartAgentAsync(root, _ => { }); }
                catch (Exception e) { log.LogWarning("The agent for {Repo} was not started for the adopted chat: {Why}", root, e.Message); }
            }
            if (canContinue == false) pendingSession = null;   // neither session/resume nor session/load: a new session with the chat as context
            ContinueLine = pendingSession is { } s ? $"Stored chat of {When(turns)}. Your next message continues its session {Short(s)} ({stored.Summary.Agent})."
                : $"Stored chat of {When(turns)}. Your next message starts a new session with this chat as context.";
        }
        Show(turns);
        Finder.Reset();
        Raise();
    }

    /// <summary>Continue here, on a read-only chat: the next message starts a new chat on this computer, with the stored chat as context (its file is never written).</summary>
    public void ContinueHere()
    {
        if (kind != ChatKind.ReadOnly || adopted is null) return;
        kind = ChatKind.Stored;
        pendingSession = null;
        ContinueLine = $"Stored chat of {When(Turns)}. Your next message starts a new session with this chat as context.";
        Raise();
    }

    /// <summary>The adopted chat's turns read again (a note written just before may not have been in the notes index); nothing once a turn ran here or while one runs.</summary>
    public void RereadAdopted()
    {
        if (adopted is null || reread is null || current is not null) return;
        Show(reread());
        Raise();
    }

    private void Show(IReadOnlyList<Turn> shown)
    {
        lock (turns)
        {
            turns.Clear();
            turns.AddRange(shown);
            for (int i = 0; i < turns.Count; i++) (turns[i].Log, turns[i].No, turns[i].ChatId) = (chat, i + 1, chat?.Id);   // this computer's file: a reply turned into a note lands in it
        }
    }

    /// <summary>The first turn after the adoption ended: the chat is the live chat, whatever the turn did. The line stays when it tells what this turn started.</summary>
    private void Adopted(Turn turn)
    {
        if (kind == ChatKind.Live) { if (lineTurn is not null && lineTurn != turn) (ContinueLine, lineTurn) = (null, null); return; }
        kind = ChatKind.Live;
        adopted = null;
        reread = null;
        if (lineTurn != turn) (ContinueLine, lineTurn) = (null, null);
    }

    /// <summary>The context block of the first prompt of a new session that continues the stored chat, and the line that says so; null when the session is the chat's own.</summary>
    private (ContentBlock Block, (int Turns, int Of) Seeded)? ContextFor(Turn turn, string cwd, string? lost)
    {
        if (kind != ChatKind.Stored || adopted is not { } a || resumed) return null;
        Turn[] before; lock (turns) before = [.. turns.Where(t => t != turn)];
        (string text, int k, int m) = ChatContext.For(cwd, a.Summary.Id, before, turn.Prompt, Settings().ContextBudget, a.Summary.Computer, a.Summary.Agent, a.Summary.Created);
        ContinueLine = lost is { } s ? $"The agent no longer had session {Short(s)}: a new session started with {k} of {m} turns of this chat as context."
            : a.Summary.ReadOnly ? $"A new chat on this computer, with {k} of {m} turns of the chat of {When(before)} as context."
            : $"A new session started with {k} of {m} turns of this chat as context.";
        lineTurn = turn;
        // ponytail: the uri rides in Path: AcpClient's FileUri hands a "chat:" uri through unchanged (new Uri("chat:x").AbsoluteUri)
        ContentBlock block = Accepts?.EmbeddedContext == true ? ContentBlock.Embedded("chat", "text/markdown", "chat:" + a.Summary.Id, text, null) : ContentBlock.FromText(text);
        return (block, (k, m));
    }

    private static string Short(string sessionId) => sessionId.Length > 8 ? sessionId[..8] + "…" : sessionId;
    private static string When(IReadOnlyList<Turn> turns) => Components.Chat.PromptFinder.When(turns.Count > 0 ? turns[0].At : DateTime.Now);
}
