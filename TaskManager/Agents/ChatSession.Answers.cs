using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Notes;
using Notes.PublicDTOs;
using OpenSpecStore;
using TaskManager.Agents.Acp;
using TaskManager.Helpers;
using TaskManager.Mcp;
using WorkItems;

namespace TaskManager.Agents;

// #wi247 C7: what the input pane, the bottom bar and the Settings page need from a chat: the agent's config options (model, mode), usage and slash commands; attachments by what
// the agent accepts; the project's chat settings (board tool allowlist, auto-answer) applied to the session; and a reply turned into a note.
public sealed partial class ChatSession
{
    /// <summary>The chat settings file (chat-settings.json): read at each board call and permission, so a change in Settings applies at once. Null: the defaults (tests).</summary>
    public string? SettingsPath { get; init; }

    /// <summary>The settings now (the defaults without a file).</summary>
    public ChatSettings Settings() => SettingsPath is null ? new ChatSettings() : ChatSettings.Load(SettingsPath);

    /// <summary>The agent's session config options (session/new, then each config_option_update): the bottom bar's model and mode lists. Empty while no agent runs.</summary>
    public IReadOnlyList<ConfigOption> ConfigOptions { get; private set; } = [];

    /// <summary>The last usage_update: context used of its size, and the cost so far.</summary>
    public ChatUsage? Usage { get; private set; }

    /// <summary>The agent's slash commands (available_commands_update): what <c>/</c> completes in the input.</summary>
    public IReadOnlyList<SlashCommand> Commands { get; private set; } = [];

    /// <summary>What the running agent takes in a prompt (initialize's promptCapabilities), or null before it started.</summary>
    public PromptCapabilities? Accepts { get; private set; }

    private string? sessionCwd;          // the session's repository: whose project settings apply
    private bool unsandboxedStart;       // the agent was started on the host: auto-answer never applies to it

    private static bool Flag(JsonNode? node) => node is JsonValue v && v.TryGetValue(out bool b) && b;

    // ── the session's state: config options, mode, usage, commands ──

    /// <summary>A session/update that is the session's state rather than a turn's: kept and shown. True when it was one.</summary>
    private bool OnSessionState(SessionUpdate u)
    {
        if (u.Kind is not ("config_option_update" or "current_mode_update" or "usage_update" or "available_commands_update")) return false;
        if (sessionId is not null && u.SessionId != sessionId) return true;   // another session's (there is none): ignored
        switch (u.Kind)
        {
            case "config_option_update" when u.Raw["configOptions"] is JsonArray options:
                SetOptions(options);
                break;
            case "current_mode_update" when (string?)u.Raw["currentModeId"] is { } mode:
                ConfigOptions = [.. ConfigOptions.Select(o => o.Category == "mode" ? o with { Current = mode } : o)];
                break;
            case "usage_update":
                if ((string?)u.Raw["_meta"]?["_claude/model"] is { Length: > 0 } ran && ran != modelInUse && RunsDefault() && lastOptions is { } sent)
                {   // the model the default ran with, said by the agent: the default choice is named after it
                    modelInUse = ran;
                    SetOptions(sent);
                }
                Usage = new ChatUsage(Number(u.Raw["used"]), Number(u.Raw["size"]), u.Raw["cost"]?["amount"] is JsonValue a && a.TryGetValue(out decimal amount) ? amount : null, (string?)u.Raw["cost"]?["currency"]);
                break;
            case "available_commands_update" when u.Raw["availableCommands"] is JsonArray commands:
                Commands = [.. commands.OfType<JsonObject>().Where(c => (string?)c["name"] is { Length: > 0 })
                    .Select(c => new SlashCommand((string)c["name"]!, (string?)c["description"], (string?)c["input"]?["hint"]))];
                break;
        }
        Raise();
        return true;
    }

    /// <summary>The session's model is the agent's default choice (so the model a turn ran with is what that default stands for).</summary>
    /// <summary>The model the chat runs, as its choice is named (the board signs an agent that gives a person's name as <c>agent [model]</c>, #wi217); null when the agent lists no model.</summary>
    private string? ModelChosen() => ConfigOptions.FirstOrDefault(o => o.Category == "model" || o.Id == "model") is { } m ? m.Choices.FirstOrDefault(c => c.Value == m.Current)?.Name ?? m.Current : null;

    /// <summary><see cref="ModelChosen"/> when it names a model (not the agent's unnamed default), without " (default)": what an agent's commits are signed with.</summary>
    private string? KnownModel() => ModelChosen() is { } m && !m.StartsWith("Default", StringComparison.OrdinalIgnoreCase) && m.Replace(" (default)", "").Trim() is { Length: > 0 } name ? name : null;

    /// <summary>Keeps the model in the chat settings (#wi217 1.9): the next agent starts with it, so its first commit is already by <c>agent [model]</c>.</summary>
    private void Remember(string model)
    {
        if (SettingsPath is not { } path || Settings().Model == model) return;
        try { (ChatSettings.LoadFile(path) with { Model = model }).Save(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { AppLog.Logger("Chat").LogWarning(e, "The chat's model was not saved in {Path}", path); }
    }

    private bool RunsDefault() => ConfigOptions.FirstOrDefault(o => o.Category == "model" || o.Id == "model") is { } model
        && model.Choices.FirstOrDefault(c => c.Value == model.Current) is { } current && (IsDefault(current) || current.Name.EndsWith(" (default)", StringComparison.Ordinal));

    private static long? Number(JsonNode? node) => node is JsonValue v && v.TryGetValue(out long n) ? n : null;

    private JsonArray? lastOptions;   // the options as the agent last sent them: named again when the model in use becomes known
    private string? modelInUse;       // the model the agent says it ran the default with (usage_update's _meta "_claude/model"), or null

    /// <summary>The agent's options as it sent them (select options; a grouped list is read flat). Never a list of our own.</summary>
    private void SetOptions(JsonArray options)
    {
        static IEnumerable<ConfigChoice> Choices(JsonArray? list) => (list ?? []).OfType<JsonObject>().SelectMany(c => c["options"] is JsonArray group
            ? Choices(group)
            : (string?)c["value"] is { } value ? [new ConfigChoice(value, (string?)c["name"] ?? value, (string?)c["description"])] : []);
        lastOptions = options;
        ConfigOptions = [.. options.OfType<JsonObject>().Where(o => (string?)o["id"] is { Length: > 0 })
            .Select(o => new ConfigOption((string)o["id"]!, (string?)o["name"] ?? (string)o["id"]!, (string?)o["category"], o["currentValue"] is JsonValue v ? v.ToString() : null, [.. NameDefault(Choices(o["options"] as JsonArray).ToList(), (string?)o["category"] == "model" || (string)o["id"]! == "model", modelInUse)]))];
        if (KnownModel() is { } model) Remember(model);   // the model in use, once the agent says it: the next start has it
    }

    /// <summary>
    /// A model choice the agent calls "Default (recommended)" says nothing about the model: it is shown as the model the agent's data names (<see cref="ModelOf"/>) plus " (default)",
    /// else as its own value. Nothing of ours: only what the agent sent.
    /// </summary>
    private static IEnumerable<ConfigChoice> NameDefault(List<ConfigChoice> choices, bool isModel, string? inUse) => !isModel ? choices : choices.Select(c =>
    {
        if (!IsDefault(c)) return c;
        string? model = ModelOf([.. choices.Where(o => o != c)], c.Description, inUse);
        return c with { Name = model is null ? c.Value : $"{model} (default)" };
    });

    private static bool IsDefault(ConfigChoice c) => c.Name.StartsWith("Default", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The model a default choice stands for, from the agent's own data: the model it said it ran (<paramref name="inUse"/>, e.g. "claude-sonnet-5-5", shown as the choice it is,
    /// else as sent); else the choice its description names (the longest choice name in it: "Opus 5.5", "Opus 5.5 · ...", "Opus 5.5 with 1M context", "Use the default model (currently Opus 5.5)");
    /// else, for a family alone ("Sonnet"), the first choice of that family as the agent lists them; else the description itself when it reads as a model name ("Opus 6"). Null when nothing names one.
    /// </summary>
    internal static string? ModelOf(IReadOnlyList<ConfigChoice> others, string? description, string? inUse)
    {
        if (inUse is { Length: > 0 })
        {
            string id = Key(inUse);
            return others.FirstOrDefault(o => Key(o.Value) == id || Key(o.Name) == id)?.Name
                ?? others.FirstOrDefault(o => id.StartsWith(Key(o.Name) + " ", StringComparison.Ordinal))?.Name   // a dated id: "claude-haiku-4-5-20251001" is Haiku 4.5
                ?? inUse;
        }
        if (description?.Split(" · ")[0].Trim() is not { Length: > 0 } said) return null;
        ConfigChoice? named = others.Where(o => o.Name.Length > 0 && Regex.IsMatch(said, @"(?<![\w.])" + Regex.Escape(o.Name) + @"(?![\w.])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            .OrderByDescending(o => o.Name.Length).FirstOrDefault();
        named ??= others.FirstOrDefault(o => o.Name.StartsWith(said + " ", StringComparison.OrdinalIgnoreCase));
        return named?.Name ?? (ModelName.IsMatch(said) ? said : null);
    }

    /// <summary>Text that reads as a model's name: one to three capitalised words or numbers ("Opus 6", "Claude Sonnet 5.5"); "Use the default model" does not.</summary>
    private static readonly Regex ModelName = new(@"^[A-Z][A-Za-z0-9.\-]*( [A-Z0-9][A-Za-z0-9.\-]*){0,2}$", RegexOptions.CultureInvariant);

    /// <summary>A model's id or name compared loosely: lower case, without "claude-", with dots, dashes and underscores as spaces ("claude-sonnet-5-5" and "Sonnet 5.5" are both "sonnet 5 5").</summary>
    private static string Key(string s) => Regex.Replace(Regex.Replace(s.Trim().ToLowerInvariant(), "^claude[-_ ]", ""), @"[\s._\-]+", " ").Trim();

    /// <summary>
    /// The owner picked <paramref name="value"/> for the option <paramref name="configId"/>: session/set_config_option, and the options the agent answers with are shown.
    /// Nothing without a session, or for a value the agent did not offer. Throws the agent's error.
    /// </summary>
    public async Task SetConfigOptionAsync(string configId, string value)
    {
        if (connection is not { } agent || sessionId is not { } session) return;
        if (ConfigOptions.FirstOrDefault(o => o.Id == configId) is not { } option || option.Choices.All(c => c.Value != value)) throw new ArgumentException($"The agent does not offer {value} for {configId}.");
        JsonObject? answer = await agent.SetConfigOptionAsync(session, configId, value, CancellationToken.None);
        if (answer?["configOptions"] is JsonArray options) SetOptions(options);
        else ConfigOptions = [.. ConfigOptions.Select(o => o.Id == configId ? o with { Current = value } : o)];
        if (KnownModel() is { } model && sessionCwd is { } cwd) await SetIdentityAsync(cwd, model);   // #wi217 1.10: the next prompt's commits are by the model now chosen
        Raise();
    }

    // ── attachments ──

    /// <summary>
    /// Why the running agent cannot take <paramref name="attachment"/> (said by the attach button), or null when it can or it is not known yet (no agent: the prompt checks it when sent).
    /// A file inside <paramref name="root"/> is always linked, which needs no capability.
    /// </summary>
    public string? Refusal(PromptAttachment attachment, string root) => Accepts is { } caps ? KindOf(attachment, root, caps).Why : null;

    /// <summary>
    /// How an attachment goes (plan 2.6): an image as an <c>image</c> block if the agent takes images; a file inside the repository as a <c>resource_link</c> (its path as the session
    /// sees it: <see cref="Sandbox.SandboxLauncher"/> maps it inside); any other file embedded as a <c>resource</c> only if the agent takes embedded context. Else why not.
    /// </summary>
    private static (string? Kind, string? Why) KindOf(PromptAttachment a, string root, PromptCapabilities caps)
    {
        string tooBig = $"it is larger than {PromptAttachment.SentLimit / 1024 / 1024} MB.";
        if (a.IsImage && caps.Image) return a.Size > PromptAttachment.SentLimit ? (null, tooBig) : ("image", null);
        if (a.Path is { } path && Inside(path, root)) return ("resource_link", null);
        if (caps.EmbeddedContext) return a.Size > PromptAttachment.SentLimit ? (null, tooBig) : ("resource", null);
        return (null, a.IsImage
            ? "the agent does not accept images" + (a.Path is null ? "." : ", and only files inside the repository can be linked.")
            : "it is outside the repository, and the agent does not accept embedded files (only files inside the repository can be linked).");
    }

    private static bool Inside(string path, string root)
    {
        string full = Path.GetFullPath(path), repo = Path.GetFullPath(root).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        return full.StartsWith(repo, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The block an attachment is sent as, or why it cannot be: read when the prompt goes, with the agent's capabilities known.</summary>
    private (ContentBlock? Block, string? Why) BlockOf(PromptAttachment a, string cwd)
    {
        (string? kind, string? why) = KindOf(a, cwd, Accepts ?? new PromptCapabilities(false, false));
        switch (kind)
        {
            case "image": return (ContentBlock.Image(Convert.ToBase64String(a.Read()), a.MimeType), null);
            case "resource_link": return (ContentBlock.Link(a.Path!, a.Name, a.MimeType, a.Size), null);
            case "resource":
                byte[] bytes = a.Read();
                string? text = null;
                try { if (!bytes.Contains((byte)0)) text = new UTF8Encoding(false, true).GetString(bytes); }
                catch (DecoderFallbackException) { }   // not text: sent as bytes
                return (ContentBlock.Embedded(a.Name, a.MimeType, a.Path, text, text is null ? Convert.ToBase64String(bytes) : null), null);
            default: return (null, why);
        }
    }

    private sealed class AttachmentRefusedException(string message) : Exception(message);

    // ── the project's settings applied to the session ──

    /// <summary>The board tools the project's settings allow (null: all of them).</summary>
    private IReadOnlySet<string>? AllowedTools(BoardBridge bridge, string cwd)
    {
        IReadOnlyList<string> off = Settings().For(cwd).BoardToolsOff;
        return off.Count == 0 ? null : bridge.ToolNames.Except(off).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Auto-answer (plan 2.3): the agent's allow_once option for a file edit or a command, when the project's setting is on and the agent runs in the sandbox. Null otherwise: any other
    /// kind, a request without a kind or without an allow_once option, an agent started unsandboxed or the unsandboxed switch on now, are all asked.
    /// </summary>
    private PermissionOption? AutoAllow(PermissionPart ask)
    {
        if (ask.ToolKind is not ("edit" or "execute") || unsandboxedStart || sessionCwd is null) return null;
        ChatSettings s = Settings();
        if (s.Unsandboxed || !s.For(sessionCwd).AutoAnswer) return null;
        return ask.Options.FirstOrDefault(o => o.Kind == "allow_once");
    }

    // ── a reply turned into a note ──

    /// <summary>The chat's last-touched item: the item of its newest board event, or null.</summary>
    public int? LastTouchedItem => Turns.SelectMany(t => t.Parts).OfType<EventPart>().LastOrDefault()?.Item;

    /// <summary>
    /// "Turn into note" (plan 2.4): the reply's markdown as a note (a decision with <paramref name="decision"/>) on <paramref name="item"/>, titled by its first line. <paramref name="owner"/> makes it;
    /// it is stamped as the agent's and unreviewed (agentBy, agentAt). Its note-added carries the chat and the prompt as <c>via</c>; the bubble shows the note and the chat file gets a <c>note</c> line.
    /// </summary>
    public (bool Success, string Message, int NoteId) TurnIntoNote(ReplyPart reply, int item, bool decision, string root, string owner)
    {
        Turn? turn = TurnOf(p => ReferenceEquals(p, reply)) ?? TurnOf(p => p == reply);
        (bool made, string why, int id) = NoteFromChat(reply.Text, TitleOf(reply.Text), item, decision ? NoteKinds.Decision : null, root, owner, ViaOf(turn), AgentName, log);
        if (!made) return (false, why, 0);
        if (turn is not null)
        {
            Edit(turn, parts => { int at = parts.FindIndex(p => p is ReplyPart r && (ReferenceEquals(r, reply) || r == reply)); if (at >= 0) parts[at] = reply with { Note = id }; });
            turn.Log?.Note(reply.Index ?? 0, $"n{id}", item);
        }
        return (true, $"#n{id}", id);
    }

    /// <summary>
    /// A note made of chat text on <paramref name="item"/> (#wi280 F, and "Turn into note" of a reply): <paramref name="owner"/> makes it, of <paramref name="kind"/> (null: a plain note; a decision, bug or question);
    /// its note-added event carries <paramref name="via"/> (<c>chat:&lt;id&gt;#p&lt;n&gt;</c>). With <paramref name="agent"/> it is stamped as that agent's and unreviewed (agentBy, agentAt), as a reply's is.
    /// </summary>
    public static (bool Success, string Message, int NoteId) NoteFromChat(string text, string title, int item, string? kind, string root, string owner, string? via, string? agent = null, ILogger? warn = null)
    {
        using (OpenSpecStoreApi.InRepo(root))
        using (WorkItemsApi.ActingAs(owner))
        using (WorkItemsApi.Via(via))
        {
            (bool made, string why, int id) = NotesApi.Create(item, owner, DateTime.Now, kind);
            if (!made) return (false, why, 0);
            (bool saved, string notSaved, _) = NotesApi.SaveEdit(id, text, title);
            if (!saved) { NotesApi.Delete(id); return (false, notSaved, 0); }
            if (agent is not null)
            {
                (bool stamped, string notStamped) = NotesApi.StampAgent(id, agent);
                if (!stamped) warn?.LogWarning("Note n{Note} made from chat text could not be stamped as the agent's: {Why}", id, notStamped);
            }
            return (true, $"#n{id}", id);
        }
    }

    /// <summary>Undo of <see cref="TurnIntoNote"/>: the note is deleted, the bubble loses its link, and the chat file says so (it is append-only).</summary>
    public (bool Success, string Message) UndoNote(int noteId, string root)
    {
        Turn? turn = TurnOf(p => p is ReplyPart { Note: { } n } && n == noteId);
        (bool ok, string message) result;
        int? item;
        using (OpenSpecStoreApi.InRepo(root))
        using (WorkItemsApi.Via(ViaOf(turn)))
        {
            item = NotesApi.Get(noteId)?.WorkItemId;
            result = NotesApi.Delete(noteId);
        }
        if (result.ok && turn is not null)
        {
            ReplyPart? was = null;
            Edit(turn, parts => { int at = parts.FindIndex(p => p is ReplyPart { Note: { } n } && n == noteId); if (at >= 0) { was = (ReplyPart)parts[at]; parts[at] = was with { Note = null }; } });
            if (was is not null && item is int i) turn.Log?.Note(was.Index ?? 0, $"n{noteId}", i, undone: true);
        }
        return result;
    }

    private Turn? TurnOf(Func<ChatPart, bool> match) { lock (turns) return turns.FirstOrDefault(t => t.Parts.Any(match)); }

    private static string? ViaOf(Turn? turn) => turn is { ChatId: { } chat, No: > 0 } ? BoardMcp.ViaOf((chat, turn.No)) : null;

    /// <summary>A note's title from a reply: its first line that says something, without heading marks or emphasis, at most 80 characters.</summary>
    internal static string TitleOf(string text)
    {
        string line = text.Split('\n').Select(l => l.Trim().TrimStart('#', '>', '-', '*', ' ').Replace("**", "").Replace("__", "").Replace("`", "").Trim()).FirstOrDefault(l => l.Length > 0) ?? "From the chat";
        return line.Length > 80 ? line[..80].TrimEnd() + "…" : line;
    }
}

/// <summary>One value of a config option, as the agent names it.</summary>
public sealed record ConfigChoice(string Value, string Name, string? Description = null);

/// <summary>A session config option (ACP v1, select): its id, name, category (<c>model</c>, <c>mode</c>, ...), current value and its values.</summary>
public sealed record ConfigOption(string Id, string Name, string? Category, string? Current, IReadOnlyList<ConfigChoice> Choices);

/// <summary>A slash command the agent offers: typed as <c>/name</c> at the start of a prompt.</summary>
public sealed record SlashCommand(string Name, string? Description, string? Hint = null);

/// <summary>initialize's promptCapabilities: whether the agent takes image blocks and embedded resources.</summary>
public sealed record PromptCapabilities(bool Image, bool EmbeddedContext);
