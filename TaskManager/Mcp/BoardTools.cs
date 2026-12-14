using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using TaskManager.Helpers;
using System.Globalization;
using System.Text.RegularExpressions;
using Features;
using Features.PublicDTOs;
using GitHistory;
using GitHistory.PublicDTOs;
using LinkedTestRuns;
using LinkedTestRuns.PublicDTOs;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Notes;
using Notes.PublicDTOs;
using OpenSpecStore;
using WorkItems;
using WorkItems.PublicDTOs;
using TaskManager.AppState;

namespace TaskManager.Mcp;

/// <summary>
/// The board as ten tools over the module facades, split by what they do: <c>BoardTools.Read.cs</c> (list, get, features), <c>BoardTools.Write.cs</c> (update, note, log), <c>BoardTools.Attachments.cs</c> (attachment, attach), <c>BoardTools.Chats.cs</c> (chats, #wi263) and here validate with the plumbing.
/// Every call resolves its repository and runs as one command of that repository's board writer (#wi254 C3: one queue per repository, shared with the pages, so a call never interleaves with
/// a page's write or another call; a call never sees a half-applied command), in that repository (a scope of this call, nothing process-wide changes) and, when it wrote, tells the host.
/// </summary>
[McpServerToolType]
public sealed partial class BoardTools(BoardHost? host = null)
{
    private readonly BoardHost host = host ?? new();

    // ponytail: 2 s between looks at the files (the watcher lags 300 ms and can drop events in a server that runs for hours); shorter costs a listing per call, longer shows an outside edit late
    private static readonly TimeSpan VerifyAfter = TimeSpan.FromSeconds(2);

    private const string RepoHelp = "Any path inside the repository or a worktree of it (default: RTM_REPO, else the working directory).";
    private const string AgentHelp = "Required: your own name as the agent making this write (for example Claude wi12); never a person's (a git user.name, commit author or saved contributor is refused); letters, digits, spaces, dots, dashes, underscores.";
    private const string FormatHelp = "concise (default) or detailed.";
    private const string RevisionHelp = "The revision from board_get; refused if the item changed since.";


    [McpServerTool(Name = "board_validate", ReadOnly = true, UseStructuredContent = true)]
    [Description("Run the OpenSpec validator on one item, or on every open item without `id` (slow), plus the app's warnings; run it before you stop.")]
    public Task<ValidateResult> BoardValidate(
        [Description("The work item number; leave out for all open items.")] int? id = null,
        [Description("concise (default) or detailed (the validator's full output).")] string? format = null,
        [Description(RepoHelp)] string? repo = null) =>
        Run(repo, _ =>
        {
            bool detailed = IsDetailed(format);
            IReadOnlyList<WorkItem> items = id is int one ? [Item(one)] : [.. WorkItemsApi.GetAll().Where(i => !i.Archived).OrderBy(i => i.Id)];
            List<ValidationRow> rows = [];
            List<string> warnings = [.. WorkItemsApi.GetWarnings()];
            foreach (WorkItem item in items)
            {
                (bool valid, string output) = WorkItemsApi.Validate(item.Id);
                rows.Add(new ValidationRow(item.Id, item.Folder, valid, detailed || !valid ? output : null));
                warnings.AddRange(LinkedTestRunsApi.MissingLinks((item.Tests ?? []).Select(t => (t.Suite, t.Test))).Select(w => $"#wi{item.Id}: {w}"));
            }
            return new ValidateResult(rows.All(r => r.Valid), rows, warnings);
        });

    // ── Plumbing ──

    private async Task<T> Run<T>(string? repo, Func<string, T> body, [CallerMemberName] string tool = "")
    {
        using Activity? call = AppLog.Start("tool", tool);   // the whole call, the wait for the writer included; a write's scan afterwards is its child
        ILogger log = AppLog.For<BoardTools>();
        string root = ResolveRoot(repo, host.DefaultToWorkingDirectory);
        // Decision 3 (#wi254): a board another app instance owns is read-only here: a write tool is refused naming the holder, before anything is queued; the reads go on.
        if (tool is not (nameof(BoardGet) or nameof(BoardList) or nameof(BoardFeatures) or nameof(BoardValidate) or nameof(BoardAttachment) or nameof(BoardChats)) && WriterLock.Refusal(root) is string refused)
        {
            log.LogWarning("Tool {Tool} refused: {Message}", tool, refused);
            throw new McpException(refused);
        }
        BoardWriter writer = BoardWriter.For(root);
        // The 2 s rule: an outside edit is looked for by a Reconcile command queued ahead of this call when the last one is older (not inline, and no duplicate repair per call: #wi254 C3). A reconcile
        // that found the board's shape changed from outside queues the duplicate repair (#wi254 C4); waiting for the reconcile first puts this call behind that repair in the queue, so the call reads repaired numbers.
        if (writer.ReconcileIfOlder(VerifyAfter) is { } reconcile)
        {
            log.LogDebug("Tool {Tool}: a reconcile was queued ahead of it", tool);
            await reconcile.ConfigureAwait(false);
        }
        T result = default!;
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? thrown = null;
        bool wrote = false;
        // The call's own repository history and actor: nothing process-wide changes, so the app that hosts this server keeps its active project and signs its edits as the user. The writer puts the
        // call in its repository (a guest unless the app has it open: never added to the tabs).
        using (IDisposable history = GitHistoryApi.InRepo(root), actor = WorkItemsApi.ActingAs("Board tools"), via = WorkItemsApi.Via(BoardMcp.ViaOf(BoardMcp.Session.Value)))
        using (IDisposable seen = OpenSpecStoreApi.AsCaller())   // what this call read is its own: the window keeps what it read, so an edit made there on an older read still finds that the file changed
        {
            await writer.Do("tool " + tool, () =>
            {
                long version = OpenSpecStoreApi.Version;
                try { result = body(root); call?.SetTag("result", "ok"); }
                catch (McpException e) { call?.SetTag("result", "refused"); log.LogWarning("Tool {Tool} refused: {Message}", tool, e.Message); thrown = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e); }
                catch (Exception e) { call?.SetTag("result", "failed"); log.LogError(e, "Tool {Tool} failed", tool); thrown = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e); }
                finally { wrote = OpenSpecStoreApi.Version != version; call?.SetTag("wrote", wrote); }
                return (thrown is null, thrown?.SourceException.Message ?? "");
            }).ConfigureAwait(false);
        }
        // In the app's process the store's watcher ignores the app's own writes, and an agent's write is one: the window is told here (the writer told the workspace too; one burst), before the answer goes out.
        if (wrote) host.AfterWrite?.Invoke();
        thrown?.Throw();
        return result;
    }

    /// <summary>
    /// The repository root for a path inside it: the nearest folder, walking up, that holds openspec/; a path inside a git worktree is the base checkout's board (#wi254 C7, decision #n971:
    /// one board, one writer, one index per repository; a worktree's own openspec/ is never read or written by the tools). See <see cref="OpenSpecStoreApi.FindRepoRoot"/>.
    /// </summary>
    internal static string ResolveRoot(string? repo, bool defaultToWorkingDirectory = true)
    {
        string? env = Environment.GetEnvironmentVariable("RTM_REPO");
        (string start, string source) = !string.IsNullOrWhiteSpace(repo) ? (repo.Trim(), "the `repo` argument")
            : BoardMcp.CallerRepo.Value is { Length: > 0 } caller ? (caller, "the client's working directory")
            : !defaultToWorkingDirectory ? throw new McpException("Pass `repo` (any path inside the repository): this server serves every repository, so it has no default one.")
            : !string.IsNullOrWhiteSpace(env) ? (env.Trim(), "the RTM_REPO environment variable")
            : (Directory.GetCurrentDirectory(), "the server's working directory");
        return OpenSpecStoreApi.FindRepoRoot(start)
            ?? throw new McpException($"No repository found: neither {Path.GetFullPath(start)} (from {source}) nor any folder above it has an openspec/ folder. Pass `repo` as a path inside a repository that uses OpenSpec.");
    }

    /// <summary>The events the commands of this call write carry the agent's name. The actor belongs to this call alone (an AsyncLocal scope): <see cref="Run{T}"/>'s own scope, which this one is inside, puts the previous one back when the call ends.</summary>
    private static void ActAs(string who) => WorkItemsApi.ActingAs(who);

    /// <summary>Writes the draft as a note of the item by <paramref name="who"/> through the Notes module (which composes, checks and signs it).</summary>
    private static NoteResult WriteNote(int id, string who, NoteDraft draft) =>
        Written(NotesApi.Write(id, who, draft, hashes => [.. GitHistoryApi.Commits([.. hashes]).Select(c => c.Hash)]));

    private static NoteResult Written(WrittenNote w) =>
        w.Success ? new NoteResult(w.NoteId, w.WorkItemId, w.Path, w.Warnings, w.SubtasksCreated, w.Revision, w.Kind) : throw new McpException(w.Message);

    /// <summary>Test links as given, each with its suite corrected when only one class in the latest results has that display name; warnings for the rest.</summary>
    private static List<TestInput> CheckTests(IEnumerable<TestInput> tests, List<string> warnings)
    {
        TestInput[] given = [.. tests];
        IReadOnlyList<CheckedTest> checks = LinkedTestRunsApi.CheckLinks(given.Select(t => (t.Suite, t.Test)));
        warnings.AddRange(checks.Select(c => c.Warning).OfType<string>());
        return [.. given.Select((t, i) => t with { Suite = checks[i].Suite })];
    }

    /// <summary>The item's notes and events as one feed, newest first (the Notes module's, the one the item page draws); concise keeps the newest 20.</summary>
    private static (IReadOnlyList<WorklogRow> Rows, int Total) Worklog(int id, bool detailed, bool include = true, DateTime? since = null, int? limit = null, DateTime? until = null)
    {
        IReadOnlyList<WorklogEntry> feed = NotesApi.GetWorklog(id);
        if (!include) return ([], feed.Count);
        List<WorklogRow> rows = [.. feed.Where(f => (since is null || f.At >= since) && (until is null || f.At <= until)).Select(f => f.Note is { } n
            ? new WorklogRow(Stamp(f.At), n.By, "note", n.Title, n.Id, detailed ? n.Body : null)   // a note edited on a later day is at that edit (#wi215 1.37)
            : new WorklogRow(Stamp(f.At), f.By, f.Kind, f.Text))];
        int? cap = limit ?? (detailed ? null : 20);
        return (cap is int n2 ? rows.Take(n2).ToList() : rows, feed.Count);
    }

    private const int ConciseDescription = 600;
    private static readonly string[] SectionNames = ["header", "description", "subtasks", "notes", "worklog", "specs", "tests", "links"];

    /// <summary>The sections board_get was asked for (null = all). Header is always there; an unknown name is refused with the valid ones.</summary>
    private static HashSet<string>? Sections(string[]? sections)
    {
        if (sections is not { Length: > 0 }) return null;
        HashSet<string> wanted = new(StringComparer.OrdinalIgnoreCase) { "header" };
        foreach (string s in sections)
        {
            string name = (s ?? "").Trim();
            if (!SectionNames.Contains(name, StringComparer.OrdinalIgnoreCase)) throw new McpException($"Unknown section \"{s}\": use {string.Join(", ", SectionNames)}.");
            wanted.Add(name);
        }
        return wanted;
    }

    private static DateTime? Since(string? since, string name = "since")
    {
        if (string.IsNullOrWhiteSpace(since)) return null;
        return DateTime.TryParse(since.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out DateTime at)
            ? at
            : throw new McpException($"`{name}` must be an ISO date or date-time like 2026-11-09 or 2026-11-09T14:30, not \"{since}\".");
    }

    private static string Stamp(DateTime at) => at.ToString("s", CultureInfo.InvariantCulture);

    /// <summary>The name a write is signed with: the `agent` argument, required (the tools are used by agents only), checked, and never a person's (<see cref="NotAgent"/>).</summary>
    private static string AgentName(string? agent)
    {
        string name = Signed(agent);
        Refuse(WorkItemsApi.CheckAgentName(name));
        return name;
    }

    /// <summary>The `agent` argument trimmed; refused when it is missing or blank, or names a person.</summary>
    private static string Signed(string? agent)
    {
        string name = (agent ?? "").Trim();
        if (name.Length == 0) throw new McpException("This call must be signed with the agent's name: pass `agent`, your own name as the agent making the write (for example \"Claude wi12\"). The board tools are used by agents only, so every write names its agent. Nothing was written.");
        Refuse(NotAgent(name));
        return name;
    }

    /// <summary>
    /// #wi217: why <paramref name="name"/> is a person known to the app, or null when it is not one. A person is the repository's git user.name, a commit author
    /// (<see cref="GitHistoryApi.IsPerson"/>) or a name the owner saved as a contributor on any item of the board (<see cref="WorkItemsApi.SavedContributorOn"/>). An agent never signs as a person, and is never renamed.
    /// </summary>
    private static string? NotAgent(string name)
    {
        string? why = WorkItemsApi.SavedContributorOn(name) is int item ? $"a contributor saved on #wi{item}"
            : GitHistoryApi.IsPerson(name) ? "the repository's git user.name or one of its commit authors"
            : null;
        return why is null ? null : $"\"{name}\" is a person ({why}), and an agent never signs as a person. Sign with your own name as the agent (for example \"Claude wi12\"). Nothing was written.";
    }

    private static void Refuse(string? problem)
    {
        if (problem is not null) throw new McpException(problem);
    }

    private static bool IsDetailed(string? format) => format?.Trim().ToLowerInvariant() switch
    {
        null or "" or "concise" => false,
        "detailed" => true,
        _ => throw new McpException($"Unknown format \"{format}\": use concise or detailed."),
    };

    private static WorkItem Item(int id) =>
        WorkItemsApi.Get(id) ?? throw new McpException($"There is no work item #wi{id}. Use board_list to find the id.");

    private static DateOnly? Day(string? text, string name)
    {
        if (string.IsNullOrEmpty(text)) return null;
        return DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly day) ? day : throw new McpException($"`{name}` must be a day like 2026-11-09 (or an empty string to clear it), not \"{text}\".");
    }

    private static string RevisionOf(WorkItem item) => item.Revision;

    private static ListRow Row(WorkItem i, bool detailed) => detailed
        ? new ListRow(i.Id, i.Title, i.Status, WorkItemsApi.FeatureOf(i), i.Label, RevisionOf(i), i.Priority, i.Contributors, i.DependsOn, i.Plan, i.Folder, i.AgentBy, i.Archived)
        : new ListRow(i.Id, i.Title, i.Status, WorkItemsApi.FeatureOf(i), i.Label, RevisionOf(i));

    private static CommitRow Commit(CommitInfo c, bool mentions) => new(c.Hash, c.Subject, c.Author, c.Date.ToString("s", CultureInfo.InvariantCulture), mentions);

    private static DependencyRow Dependency(int id) =>
        WorkItemsApi.Get(id) is { } d ? new DependencyRow(d.Id, d.Title, d.Status, WorkItemsApi.IsResolved(d)) : new DependencyRow(id, "(no such item)", "", true);

    private static TestRow TestOutcome(TestLink t)
    {
        TestOutcome o = LinkedTestRunsApi.OutcomeOf(t.Suite, t.Test);
        return new TestRow(t.Suite, t.Test, o.Outcome, o.Mark, t.Note);
    }
}
