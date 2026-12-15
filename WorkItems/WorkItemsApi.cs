using WorkItems.PublicDTOs;

namespace WorkItems;

/// <summary>
/// The only public type in this assembly. OpenSpec changes are work items: x-rtm metadata in .openspec.yaml,
/// tasks.md checkboxes as subtasks, archived changes as Completed. Reads come straight from disk; every write
/// goes through OpenSpecStore so outside edits are never overwritten. No DI; delegates to Queries/Commands.
/// </summary>
public static partial class WorkItemsApi
{
    /// <summary>The pinned OpenSpec CLI the app archives with; the agent guide tells agents to validate with the same one.</summary>
    public const string OpenSpecCliVersion = Infrastructure.OpenSpecCli.Version;
    /// <summary>The built-in statuses: the list of a project whose openspec/config.yaml has no <c>x-rtm.statuses</c>. A project's own list is <see cref="GetStatuses"/>.</summary>
    public static readonly IReadOnlyList<string> Statuses = ["Backlog", "Planned", "Confirmed", "In Progress", "Blocked", "In Review", "Completed"];
    /// <summary>The statuses no project is without: they cannot be removed or renamed (Completed also means archived).</summary>
    public static readonly IReadOnlyList<string> FixedStatuses = ["Backlog", "In Progress", "Completed"];
    public static readonly IReadOnlyList<string> Labels = ["bug", "feature", "enhancement"];

    /// <summary>Git commit authors stand in as contributors until the list is edited. The token must change on each commit so the cache refreshes.</summary>
    public static void ConfigureContributors(Func<(string Token, Func<string, IReadOnlyList<string>> AuthorsOf)?>? git, Func<string, bool>? isPerson = null)
    {
        WorkItemsModule.Git = git;
        WorkItemsModule.IsPerson = isPerson;   // #wi217: with it, an agent's name among the saved contributors is not shown (the app passes GitHistoryApi.IsPerson); null = all shown
        WorkItemsModule.GitEpoch++;   // items take their authors again; no folder is parsed again for it
    }

    /// <summary>
    /// How a change gets archived. Default runs <c>openspec archive &lt;folder&gt; --yes</c> in the repo root; pass null to restore it.
    /// When the CLI refuses, the app retries with <c>--no-validate</c>, then with <c>--no-validate --skip-specs</c>, and only if all
    /// three fail returns the first message. This fake is called again on each try.
    /// </summary>
    public static void ConfigureArchiver(Func<string, (bool Success, string Message)>? archive) =>
        WorkItemsModule.Archive = archive is null ? Infrastructure.OpenSpecCli.Archive : (folder, _) => { (bool ok, string message) = archive(folder); return (ok, message, true); };

    /// <summary>
    /// Like <see cref="ConfigureArchiver(Func{string, ValueTuple{bool, string}})"/>, but the fake also receives the try's extra flags (none, then <c>--no-validate</c>, then
    /// <c>--no-validate --skip-specs</c>), and CouldRun false says the CLI never decided (no Node.js, timeout): no retry then.
    /// </summary>
    public static void ConfigureArchiverWithFlags(Func<string, IReadOnlyList<string>, (bool Success, string Message, bool CouldRun)>? archive) =>
        WorkItemsModule.Archive = archive ?? Infrastructure.OpenSpecCli.Archive;

    // ── The board as the host's cache reads it (the module keeps no cache of its own) ──
    /// <summary>
    /// Hands the module the host's cached read of the board (<paramref name="current"/>, refreshed when what it depends on moved) and its look at the last board without refreshing
    /// (<paramref name="lastSeen"/>, null when none was read yet), for <see cref="GetAll"/> and the module's own commands and rules. Null = read the board afresh on every call.
    /// </summary>
    public static void UseBoard(Func<BoardRead>? current, Func<BoardRead?>? lastSeen)
    {
        WorkItemsModule.Board = current;
        WorkItemsModule.LastSeen = lastSeen;
    }

    /// <summary>
    /// Hands the module the host's cache of item descriptions (<paramref name="description"/>, which calls <see cref="ReadDescription"/> when it has to read): <see cref="GetDescription"/> answers from it.
    /// Null = read the proposal on every call.
    /// </summary>
    public static void UseDescriptions(Func<int, string>? description) => WorkItemsModule.Description = description;

    /// <summary>
    /// Hands the module the host's cache of item events (<paramref name="events"/>, which calls <see cref="ReadEvents"/> when it has to read): <see cref="GetEvents"/> answers from it, so an item's events.log
    /// is read again only when it changed. Null = read events.log on every call.
    /// </summary>
    public static void UseEvents(Func<int, IReadOnlyList<WorkItemEvent>>? events) => WorkItemsModule.Events = events;

    /// <summary>The change folders in board order: open changes by folder name, then archived ones.</summary>
    public static IReadOnlyList<(string Dir, bool Archived)> ListFolders() => Queries.ListFolders();

    /// <summary>What the warning of an item starts with while its events.log is held by another program and the item shows as last known.</summary>
    public const string LogHeldWarning = Queries.LogHeldWarning;

    /// <summary>One change folder parsed from disk now (nothing is kept); null when it is being moved or written while read.</summary>
    public static FolderRead? ReadFolder(string dir, bool archived) => Queries.ReadFolder(dir, archived);

    /// <summary>The number each folder shows, in the order given: its stored x-rtm.id, else the next free one after the highest stored.</summary>
    public static IReadOnlyList<int> Number(IReadOnlyList<FolderRead> folders) => Queries.Number(folders);

    /// <summary>What a folder shows as: its number, its commit authors as contributors until the list is edited (<paramref name="git"/>, from <see cref="ContributorSource"/>), and Backlog for a status outside <paramref name="statuses"/>.</summary>
    public static WorkItem Present(FolderRead folder, int id, IReadOnlyList<string> statuses, (string Token, Func<string, IReadOnlyList<string>> AuthorsOf)? git) => Queries.Present(folder, id, statuses, git);

    /// <summary>An item read back from the host's saved index: what the board shows is as saved, and its folder revision (a body, worked out when asked) is attached again, so a write against it is checked as for any item.</summary>
    public static WorkItem Restore(WorkItem saved) => Queries.Restore(saved);

    /// <summary>The commit authors per change folder with the token that changes on each commit (see <see cref="ConfigureContributors"/>); null outside git.</summary>
    public static (string Token, Func<string, IReadOnlyList<string>> AuthorsOf)? ContributorSource() => WorkItemsModule.Git?.Invoke();

    /// <summary>Goes up each time <see cref="ConfigureContributors"/> is called: every item takes its commit authors again.</summary>
    public static int ContributorEpoch => WorkItemsModule.GitEpoch;

    // ── Reads ──
    /// <summary>Visible work items; pass includeHidden to also get the ones "deleted" in the app.</summary>
    /// <summary>The open work items (#wi254 2.16: <see cref="GetEverything"/> adds the archived ones' heads, <see cref="GetArchived"/> reads them whole).</summary>
    public static IReadOnlyList<WorkItem> GetAll(bool includeHidden = false) => Queries.GetAll(includeHidden);
    /// <summary>The open items and the heads of the archived ones: number, folder, path, title, label, priority, dates, hidden, dependencies, merged folders; no subtasks, tests, features or lanes.</summary>
    public static IReadOnlyList<WorkItem> GetEverything(bool includeHidden = true) => Queries.Everything(includeHidden);
    /// <summary>Every archived item whole (subtasks, tests, features; no description or worklog): read on demand, never held by the board.</summary>
    public static IReadOnlyList<WorkItem> GetArchived() => Queries.Archived();
    /// <summary>The head the board keeps of an archived item (see <see cref="BoardRead"/>).</summary>
    public static WorkItem Head(WorkItem item) => Queries.Head(item);
    /// <summary>Hands the module the host's read of an archived item whole from its head (its index database); null = its folder is read.</summary>
    public static void UseWhole(Func<WorkItem, WorkItem?>? whole) => WorkItemsModule.Whole = whole;
    /// <summary>
    /// Hands the module the host's created times of a change folder's notes (#wi254 2.18: from its index database, by note file name, as the frontmatter says; null when it holds none): a folder read
    /// takes a known note's time from there instead of opening the note (after a checkout every file is new and each head was read). Null = the heads are read.
    /// </summary>
    public static void UseNoteTimes(Func<string, IReadOnlyDictionary<string, string?>?>? times) => WorkItemsModule.NoteTimes = times;
    public static WorkItem? Get(int id) => Queries.Get(id);
    public static int NextId() => Queries.NextId();
    public static IReadOnlyList<string> GetWarnings() => Queries.GetWarnings();

    /// <summary>The warnings of the given items (a host's index of every item, hidden too) and of config.yaml: the board's are not read again for them.</summary>
    public static IReadOnlyList<string> GetWarnings(IReadOnlyList<WorkItem> all) => Queries.GetWarnings(all);

    /// <summary>The warnings of the given items with config.yaml's problems as a host read them before (<see cref="GetConfigProblems"/>): no file is read.</summary>
    public static IReadOnlyList<string> GetWarnings(IReadOnlyList<WorkItem> all, IEnumerable<string> configProblems) => Queries.GetWarnings(all, configProblems);

    /// <summary>What is wrong with the project's lanes and statuses in config.yaml (each reads as its default until the file is fixed); none when both are fine.</summary>
    public static IReadOnlyList<string> GetConfigProblems() => [.. Queries.GetConfigProblems()];

    /// <summary>Compare-and-swap guard for agents: succeeds when <paramref name="expected"/> is null/empty or equals the item's current revision.</summary>
    public static (bool Success, string Message) CheckRevision(int id, string? expected)
    {
        WorkItem? item = Queries.Get(id);
        if (item is null) return (false, "That work item no longer exists");
        if (string.IsNullOrEmpty(expected) || expected == item.Revision) return (true, "");
        return (false, $"#wi{id} changed since you read it (revision {item.Revision} now); read it again before writing");
    }

    /// <summary>Gives every change that shares its number with an earlier one the next free number; returns what changed.</summary>
    public static IReadOnlyList<(int OldId, int NewId, string Folder)> ResolveDuplicateIds() => Commands.ResolveDuplicateIds();

    /// <summary>
    /// Decision 7 (#wi254 C5): completes every merge, archive or fold of the open project that wrote its intent in the project's log and never its end while its source folders are still there (a crash
    /// or a kill half-way), begun at least <paramref name="olderThan"/> ago (zero: any, as at start). The same command bodies run again and skip what is done; the end is written. One line per move.
    /// </summary>
    public static IReadOnlyList<string> CompleteUnfinishedMoves(TimeSpan olderThan) => Commands.CompleteMoves(olderThan);
    public static string GetDescription(int id) => WorkItemsModule.Description?.Invoke(id) ?? Queries.GetDescription(id);
    /// <summary>The item's description read from its proposal.md now (nothing kept): what the host's cache of descriptions calls when it has to read.</summary>
    public static string ReadDescription(int id) => Queries.GetDescription(id);

    /// <summary>
    /// A short text that changes when a change folder appears, goes, is renamed or archived, or an item's number moves, and not when an item is merely edited.
    /// The app runs <see cref="ResolveDuplicateIds"/> only when it changed. Built from the cached items, so it costs no disk read of its own.
    /// </summary>
    public static string FolderStamp() => Queries.FolderStamp();
    /// <summary>Sub-categories per board column, from openspec/config.yaml x-rtm.lanes.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> GetLanes() => Queries.GetLanes();

    // ── Colour overrides of the open project ──
    /// <summary>The open project's colour overrides, <c>x-rtm.colours</c> in its openspec/config.yaml: field to value to palette token.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> GetColours() => Queries.GetColours();
    /// <summary>Gives a value of a colour field a palette token (a CSS variable name such as --rose); a null or empty <paramref name="token"/> removes the override.</summary>
    public static (bool Success, string Message) SetColour(string field, string value, string? token) => Commands.SetColour(field, value, token);

    /// <summary>Marks the item as a milestone, or takes the mark off (#wi274).</summary>
    public static (bool Success, string Message) SetMilestone(int id, bool milestone) => Commands.SetMilestone(id, milestone);

    // ── Sprints of the open project ──
    /// <summary>The open project's sprints, <c>x-rtm.sprints</c> in its openspec/config.yaml; null when it has none.</summary>
    public static PublicDTOs.SprintSetting? GetSprints() => Queries.GetSprints();
    /// <summary>Sets the open project's sprints (length 1w, 2w, 3w or month, from the start day); a null, empty or "none" length takes them away.</summary>
    public static (bool Success, string Message) SetSprints(string? length, DateOnly? start) => Commands.SetSprints(length, start);

    // ── Statuses of the open project ──
    /// <summary>The open project's statuses in board order: <c>x-rtm.statuses</c> in its openspec/config.yaml, else <see cref="Statuses"/>; the fixed three are always in it.</summary>
    public static IReadOnlyList<string> GetStatuses() => Queries.GetStatuses();
    /// <summary>Adds a status at the end of the list, or with <paramref name="beforeCompleted"/> just before Completed when the list ends with it. A name the project has already is refused (spelling counts: "completed" is not "Completed").</summary>
    public static (bool Success, string Message) AddStatus(string name, bool beforeCompleted = false) => Commands.AddStatus(name, beforeCompleted);
    /// <summary>Removes a status that is not a fixed one and that no work item (hidden ones included) has.</summary>
    public static (bool Success, string Message) RemoveStatus(string name) => Commands.RemoveStatus(name);
    /// <summary>Moves the work items that have the status to another, then removes it.</summary>
    public static (bool Success, string Message) RemoveStatus(string name, string moveItemsTo) => Commands.RemoveStatusMoving(name, moveItemsTo);
    /// <summary>Renames a status that is not a fixed one: its work items, the project's list (same place) and the lanes of its column take the new name. A name the project has, or an empty one, is refused.</summary>
    public static (bool Success, string Message) RenameStatus(string from, string to) => Commands.RenameStatus(from, to);
    /// <summary>Moves a status one place up (-1) or down (+1) in the project's order.</summary>
    public static (bool Success, string Message) MoveStatus(string name, int by) => Commands.MoveStatus(name, by);
    /// <summary>The project's status changes as its log holds them, oldest first: added, renamed, removed, moved, merged, unmerged (see <see cref="StatusEvent"/>). Every edit above appends one; the board sync carries the log to the other computers.</summary>
    public static IReadOnlyList<StatusEvent> GetStatusEvents() => Commands.StatusEvents();
    /// <summary>
    /// Replays the events other computers wrote (ids not starting with this computer's own) that <paramref name="applied"/> does not name, oldest first, on the project's list. Returns the ids dealt with (the caller remembers them: an event is applied once)
    /// and whether the list changed. A rename moves the work items as it does when made here; a removed status's items go to the first status.
    /// </summary>
    public static (IReadOnlyList<string> Done, bool Changed) ReplayStatusEvents(IReadOnlySet<string> applied) => Commands.ReplayStatusEvents(applied);
    /// <summary>Once per project and computer: writes the list's difference from the built-in one as events when this computer has written none yet, so statuses set before the log existed are carried too. True when it wrote.</summary>
    public static bool SeedStatusEvents() => Commands.SeedStatusEvents();
    /// <summary>Records that the columns (merges or statuses) were folded into one called <paramref name="name"/> standing for <paramref name="statuses"/>; <paramref name="id"/> is the same in every project's log the event is written to.</summary>
    public static void LogStatusMerge(string id, string name, IReadOnlyList<string> columns, IReadOnlyList<string> statuses) => Commands.LogStatusMerge(id, name, columns, statuses);
    /// <summary>Records that the merge called <paramref name="name"/> was taken apart.</summary>
    public static void LogStatusUnmerge(string id, string name) => Commands.LogStatusUnmerge(id, name);
    /// <summary>A fresh id for an event that goes in several projects' logs.</summary>
    public static string NewStatusEventId() => Infrastructure.StatusLog.NewId();
    /// <summary>The merges the events leave when read together (the events of every open project, an id seen twice counts once), in the order they were made.</summary>
    public static IReadOnlyList<(string Name, IReadOnlyList<string> Statuses)> StatusMergesOf(IEnumerable<StatusEvent> events) => Infrastructure.StatusLog.MergesOf(events);
    /// <summary>How many work items of the open project (hidden ones included) have the status.</summary>
    public static int CountWithStatus(string status) => Commands.CountWithStatus(status);

    /// <summary>
    /// The fixed status a name stands for when it is spelled differently (case, spaces, dashes and underscores ignored: "completed", "InProgress", "in progress"), or null for
    /// a name that is a fixed status itself or looks like none.
    /// </summary>
    public static string? LookAlikeOf(string status) =>
        FixedStatuses.FirstOrDefault(f => f != status && Squash(f) == Squash(status));

    private static string Squash(string s) => new([.. s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]);

    // ── Header fields ──
    public static (bool Success, string Message) SetStatus(int id, string status) => Commands.SetStatus(id, status);
    public static (bool Success, string Message) SetPriority(int id, string priority) => Commands.SetPriority(id, priority);
    public static (bool Success, string Message) SetTitle(int id, string title) => Commands.SetTitle(id, title);
    public static (bool Success, string Message) SetContributors(int id, IEnumerable<string> people) => Commands.SetContributors(id, people);
    public static (bool Success, string Message) SetLabel(int id, string? label) => Commands.SetLabel(id, label);
    public static (bool Success, string Message) SetStarted(int id, DateOnly? day) => Commands.SetDate(id, start: true, day);
    /// <summary>Sets the start and the due day together (null = none); one event records the change.</summary>
    public static (bool Success, string Message) SetDates(int id, DateOnly? started, DateOnly? due) => Commands.SetDates(id, started, due);
    public static (bool Success, string Message) SetDue(int id, DateOnly? day) => Commands.SetDate(id, start: false, day);
    /// <summary>Links a plan file by repo-relative path (slashes normalised); null or blank removes the link. Paths outside the repository are refused.</summary>
    public static (bool Success, string Message) SetPlan(int id, string? path)
    {
        path = path?.Replace('\\', '/').Trim();
        if (string.IsNullOrEmpty(path)) return Commands.SetPlan(id, null);
        if (Path.IsPathRooted(path) || path.StartsWith('/') || path.Split('/').Contains("..")) return (false, "A plan is a path inside the repository, like DevResources/plans/name.md");
        return Commands.SetPlan(id, path);
    }
    /// <summary>
    /// Points the plan and the linked documents of every work item, archived ones included, to the path <paramref name="newPath"/> gives for them (null = leave it as it is),
    /// for when a folder of plans moves. Records no event and touches nothing else in the item. Returns how many links changed.
    /// </summary>
    public static int RewritePlanLinks(Func<string, string?> newPath) => Commands.RewritePaths(newPath);
    /// <summary>Puts the item in one feature (null = none); a work item has one feature at most.</summary>
    public static (bool Success, string Message) MoveFeature(int id, string? to) => Commands.MoveFeature(id, to);

    /// <summary>Ids of open (not archived) work items with a delta spec folder for the feature; DeleteFeature deletes those folders too.</summary>
    public static IReadOnlyList<int> FeatureSpecOwners(string path) => Commands.FeatureSpecOwners(path);

    /// <summary>Deletes a feature (see FeaturesApi.DeleteFeature) and its delta spec folders in open changes, and unlinks it from active work items, which become unassigned.</summary>
    public static (bool Success, string Message) DeleteFeature(string path) => Commands.DeleteFeature(path);
    public static (bool Success, string Message, string? NewPath) RenameFeature(string path, string name) => Commands.RenameFeature(path, name);
    public static (bool Success, string Message) SetLinkedCommits(int id, IEnumerable<string> hashes) => Commands.SetLinkedCommits(id, hashes);

    public static (bool Success, string Message) SetLinkedTests(int id, IEnumerable<TestLink> tests) => Commands.SetLinkedTests(id, tests);

    /// <summary>Replaces the item's linked documents (x-rtm.docs): repo-relative paths, slashes normalised, trimmed, distinct. A path outside the repository is refused.</summary>
    public static (bool Success, string Message) SetLinkedDocs(int id, IEnumerable<string> paths) => Commands.SetLinkedDocs(id, paths);

    // ── Events ──
    /// <summary>Who an event is recorded as: the actor's name, trimmed ("someone" when it is null or blank). Null restores the default (nobody configured).</summary>
    public static void ConfigureActor(Func<string?>? actor) => WorkItemsModule.Actor = actor;

    /// <summary>Records the events the code running from here writes as <paramref name="who"/> (an agent's tool call) until the scope is disposed. Only this call is affected: the actor <see cref="ConfigureActor"/> set (the app's user), and the actor of every other call, stay.</summary>
    public static IDisposable ActingAs(string who) => WorkItemsModule.ActingAs(who);

    /// <summary>The board events the code running from here writes carry <paramref name="via"/>, the chat prompt that caused them (<c>chat:&lt;chatId&gt;#p&lt;promptNo&gt;</c>, #wi247), until disposed.</summary>
    public static IDisposable Via(string? via) => Infrastructure.EventLog.UseVia(via);

    /// <summary>
    /// What happened to the item, oldest first, from events.log in its change folder (empty for an unknown item or no log). The app records, with
    /// these kinds and texts: <c>created</c> (the title), <c>status</c> ("Old -> New"), <c>commit-linked</c> / <c>commit-unlinked</c> (the hash),
    /// <c>test-linked</c> / <c>test-unlinked</c> ("Suite / Test"), <c>doc-linked</c> / <c>doc-unlinked</c> (the repo-relative path),
    /// <c>subtask-done</c> / <c>subtask-reopened</c> / <c>subtask-added</c> ("number text"), <c>dependency-added</c> / <c>dependency-removed</c> ("#wiN").
    /// Other kinds can be added with <see cref="LogEvent"/>.
    /// </summary>
    public static IReadOnlyList<WorkItemEvent> GetEvents(int id) => WorkItemsModule.Events?.Invoke(id) ?? ReadEvents(id);

    /// <summary>The item's events read from events.log now (nothing kept): what the host's cache of events calls when it has to read.</summary>
    public static IReadOnlyList<WorkItemEvent> ReadEvents(int id) =>
        Queries.Get(id) is { } item ? EventsAt(item.Path) : [];

    /// <summary>The events of the change folder <paramref name="dir"/> read from its events.log now, as <see cref="ReadEvents"/> lists them (what the host's persisted index keeps, #wi254 C8).</summary>
    public static IReadOnlyList<WorkItemEvent> EventsAt(string dir) =>
        [.. Infrastructure.EventLog.Read(dir).Where(e => e.Kind is not ("agent-stamped" or "imported" or "sync"))];   // the stamp every agent call writes is bookkeeping for replay, not a step of the work: the worklog never listed it; "sync" lines (older versions logged the sync's steps there, #wi251) are technical, not events of the item

    /// <summary>The description (proposal body) of the change folder <paramref name="dir"/> read now; "" when it has no proposal.md (what the host's persisted index keeps and searches, #wi254 C8).</summary>
    public static string DescriptionAt(string dir) =>
        File.Exists(Path.Combine(dir, "proposal.md")) ? BusinessRules.Proposal.Body(OpenSpecStore.OpenSpecStoreApi.ReadText(Path.Combine(dir, "proposal.md"))) : "";

    /// <summary>Appends one event (now, by the configured actor) to the item's events.log. A blank kind is refused.</summary>
    public static (bool Success, string Message) LogEvent(int id, string kind, string text) => Commands.LogEvent(id, kind, text);

    public static (bool Success, string Message) SetDescription(int id, string body) => Commands.SetDescription(id, body);

    // ── Subtasks ──
    public static (bool Success, string Message) SetSubtaskDone(int id, string number, bool done) => Commands.SetSubtaskDone(id, number, done);
    public static (bool Success, string Message) SetSubtaskText(int id, string number, string text) => Commands.SetSubtaskText(id, number, text);
    public static (bool Success, string Message) AddSubtask(int id, string text) => Commands.AddSubtask(id, text);
    /// <summary>Takes the subtask out of tasks.md (the rest of its group is renumbered) and records <c>subtask-removed</c> with its number and text.</summary>
    public static (bool Success, string Message) RemoveSubtask(int id, string number) => Commands.RemoveSubtask(id, number);

    /// <summary>Marks the agent's work on an item as reviewed (x-rtm.reviewedAt = now).</summary>
    public static (bool Success, string Message) MarkReviewed(int id) => Commands.MarkReviewed(id);

    /// <summary>An agent created or changed this item: x-rtm.agentBy = <paramref name="agent"/>, agentAt = now.</summary>
    public static (bool Success, string Message) StampAgent(int id, string agent) => Commands.StampAgent(id, agent);

    /// <summary>Writes the change's delta spec for a capability (specs/&lt;capability&gt;/spec.md); null deletes it. skip_specs is kept in sync.</summary>
    public static (bool Success, string Message) SetDeltaSpec(int id, string capability, string? markdown) => Commands.SetDeltaSpec(id, capability, markdown);

    /// <summary>Runs the pinned OpenSpec CLI, <c>validate &lt;folder&gt; --strict</c>, in the repository root; Message is its output.</summary>
    public static (bool Success, string Message) Validate(int id) => Commands.Validate(id);

    /// <summary>How <see cref="Validate"/> runs the CLI; tests replace it so npx never starts. Null restores the CLI.</summary>
    public static void ConfigureValidator(Func<string, (bool Success, string Message)>? validate) =>
        Commands.Validator = validate ?? Infrastructure.OpenSpecCli.Validate;

    /// <summary>Takes the agent stamp off one subtask.</summary>
    public static (bool Success, string Message) MarkSubtaskReviewed(int id, string number) => Commands.MarkSubtaskReviewed(id, number);
    public static (bool Success, string Message, int NewId) MoveSubtasksToNew(int id, IReadOnlyCollection<string> numbers) => Commands.MoveSubtasksToNew(id, numbers);
    /// <summary>Like MoveSubtasksToNew, but the new item becomes a dependency and the source moves to Blocked until it is archived.</summary>
    public static (bool Success, string Message, int NewId) MoveSubtasksToDependency(int id, IReadOnlyCollection<string> numbers) => Commands.MoveSubtasksToDependency(id, numbers);
    public static (bool Success, string Message) SetDependencies(int id, IEnumerable<int> ids) => Commands.SetDependencies(id, ids);
    /// <summary>Work items that depend on this one (its x-rtm.dependsOn names them).</summary>
    public static IReadOnlyList<WorkItem> GetBlocking(int id) => Queries.GetBlocking(id);

    /// <summary>A dependency stops blocking once it's In Review or Completed (archived).</summary>
    public static bool IsResolved(WorkItem dependency) => dependency.Archived || dependency.Status is "Completed" or "In Review";

    /// <summary>Makes an existing work item a dependency of this one; this one goes to Blocked only if that item is unresolved.</summary>
    public static (bool Success, string Message) AddDependency(int id, int dependencyId) => Commands.AddDependency(id, dependencyId);

    /// <summary>Stops waiting on that item. The status is left as it is (Blocked stays Blocked until changed).</summary>
    public static (bool Success, string Message) RemoveDependency(int id, int dependencyId) =>
        Get(id) is { } item ? Commands.SetDependencies(id, (item.DependsOn ?? []).Where(d => d != dependencyId)) : (false, "That work item no longer exists");

    // ── The rules every caller shares (the app, an agent's tool call) ──
    /// <summary>The priorities a work item can have, the highest first.</summary>
    public static IReadOnlyList<string> Priorities => ItemRules.Priorities;
    /// <summary>The statuses a new item can start in: the project's own, except Blocked, In Review and Completed.</summary>
    public static IReadOnlyList<string> CreationStatuses() => ItemRules.CreationStatuses();
    /// <summary>Why an agent may not move an item to this status (Completed is archiving, the user's; or the project has no such status), or null.</summary>
    public static string? CheckAgentStatus(string status) => ItemRules.CheckAgentStatus(status);
    public static string? CheckLabel(string? label) => ItemRules.CheckLabel(label);
    public static string? CheckPriority(string? priority) => ItemRules.CheckPriority(priority);
    /// <summary>Why the ids cannot be dependencies of the item <paramref name="self"/> (null for a new one): one that does not exist, or itself; null when they can.</summary>
    public static string? CheckDependencies(int? self, IEnumerable<int>? ids) => ItemRules.CheckDependencies(self, ids);
    /// <summary>Why a name cannot be an agent's (letters, digits, spaces, dots, dashes and underscores, at most 40), or null.</summary>
    public static string? CheckAgentName(string name) => ItemRules.CheckAgentName(name);
    /// <summary>#wi217: the first item whose saved contributors (the owner's list) hold the name, an agent saved there by an older version aside, or null: such a name is a person's, and an agent never signs with it.</summary>
    public static int? SavedContributorOn(string name) => Queries.SavedContributorOn(name);
    /// <summary>The feature the item is in (its first; an item has one at most), or null.</summary>
    public static string? FeatureOf(WorkItem item) => ItemRules.FeatureOf(item);
    /// <summary>The item can be started now: not In Progress, not archived, and nothing it waits on is unresolved.</summary>
    public static bool IsReady(WorkItem item) => ItemRules.IsReady(item);
    /// <summary>The linked documents after an edit: the list given (else <paramref name="current"/>) tidied (slashes, blanks, repeats), the ones to remove taken out, the ones to add put at the end.</summary>
    public static IReadOnlyList<string> DocsAfter(IEnumerable<string>? current, IEnumerable<string>? replace, IEnumerable<string>? add, IEnumerable<string>? remove) => ItemRules.DocsAfter(current, replace, add, remove);
    /// <summary>A warning for each document that is neither a file nor a folder of the open repository yet.</summary>
    public static IReadOnlyList<string> MissingDocs(IEnumerable<string> paths) => ItemRules.MissingDocs(paths);
    /// <summary>The delta specs of the item's change folder, by capability; with <paramref name="withText"/> their markdown too.</summary>
    public static IReadOnlyList<DeltaSpecFile> GetDeltaSpecs(WorkItem item, bool withText) => ItemRules.DeltaSpecs(item, withText);
    /// <summary>"cancelled", "duplicate of #wiN" or "superseded by #wiN" as the text for the worklog and the title of the decision note; refused for another text, for the item itself, or an item that does not exist.</summary>
    public static Resolution ParseResolution(string resolution, int id) => ItemRules.ParseResolution(resolution, id);

    /// <summary>
    /// A new item titled "New work item" (or <paramref name="title"/>): the one road both the app's "+" and an agent take. One that starts In Progress is created Planned and then moved,
    /// so it has its start day, its move and its status event like any item that starts work.
    /// </summary>
    public static (bool Success, string Message, int Id) CreateNew(string status = "Backlog", IEnumerable<string>? features = null, IEnumerable<string>? contributors = null, string? folder = null, string? title = null) =>
        NewItems.CreateNew(status, features, contributors, folder, title);

    /// <summary>
    /// Creates an item from an agent's brief: checks it (the Why's 50 to 1000 characters, the starting status, label, priority, dependencies, capabilities, the kebab-case folder that must not exist yet),
    /// writes the change folder (description, plan, dependencies, signed subtasks in tasks.md, delta specs), signs it as <paramref name="who"/> and runs the validator.
    /// </summary>
    public static CreatedWorkItem CreateFromBrief(NewWorkItem brief, string who) => NewItems.FromBrief(brief, who);

    /// <summary>Adds a subtask signed as the agent's (one line, ending in the agent mark), logged like <see cref="AddSubtask(int, string)"/>.</summary>
    public static (bool Success, string Message) AddSubtask(int id, string text, string agent) => Commands.AddSubtask(id, ItemRules.Signed(text, agent));
    /// <summary>Retexts a subtask, signed as the agent's.</summary>
    public static (bool Success, string Message) SetSubtaskText(int id, string number, string text, string agent) => Commands.SetSubtaskText(id, number, ItemRules.Signed(text, agent));
    /// <summary>Removes the subtasks, highest number first (numbers sort as 2.10 after 2.9), so renumbering the rest of a group never shifts one still to remove. One result per number, each done as it is read (stop reading at the first failure and the rest stays).</summary>
    public static IEnumerable<(string Number, bool Success, string Message)> RemoveSubtasks(int id, IEnumerable<string> numbers) =>
        numbers.Distinct().OrderByDescending(ItemRules.SubtaskOrder).Select(n => { (bool ok, string m) = Commands.RemoveSubtask(id, n); return (n, ok, m); });

    /// <summary>
    /// The item's status at the end of each moment given (null where it did not exist yet), read from its events: the last status move before it, else the status it was created with.
    /// An item archived by the CLI with no move to Completed in its log counts as Completed from when it was last modified.
    /// </summary>
    public static IReadOnlyList<string?> StatusAt(WorkItem item, IReadOnlyList<WorkItemEvent> events, IReadOnlyList<DateTime> ends) => ItemRules.StatusAt(item, events, ends);

    /// <summary>The ids of the items that changed from one day to another, both included, by local day (with times: the exact window): some of the times <paramref name="logged"/> gives for it, its creation, or its files' last write falls in it.</summary>
    public static IReadOnlySet<int> ChangedIn(IReadOnlyList<WorkItem> items, Func<WorkItem, IEnumerable<DateTime>> logged, DateOnly from, DateOnly to,
        TimeOnly? fromTime = null, TimeOnly? toTime = null, Func<WorkItem, bool>? hasCreated = null) => ItemRules.ChangedIn(items, logged, from, to, fromTime, toTime, hasCreated);

    /// <summary>The filter group a worklog entry of this event kind answers to: "events", "links", "subtasks" or "edits".</summary>
    public static string EventGroup(string kind) => ItemRules.EventGroup(kind);

    // ── Whole items ──
    public static (bool Success, string Message, int Id) Create(string title, string status = "Backlog", IEnumerable<string>? features = null, IEnumerable<string>? contributors = null, string? folder = null)
        => Commands.Create(title, status, features, contributors, folder);
    /// <summary>Whether a change folder of that name exists, under changes/ or (any date) under changes/archive/.</summary>
    public static bool FolderExists(string name) => Commands.FolderExists(name);
    public static (bool Success, string Message, int Id) Merge(IReadOnlyList<int> ids) => Commands.Merge(ids);
    /// <summary>Merges the items into one that keeps the title and description of <paramref name="into"/> (one of <paramref name="ids"/>); the others' descriptions become notes on it.</summary>
    public static (bool Success, string Message, int Id) Merge(IReadOnlyList<int> ids, int into) => Commands.Merge(ids, into);
    /// <summary>"Delete" without data loss: marks x-rtm.hidden so the board skips it; the change folder stays. The hidden event carries the reason when one is given.</summary>
    public static (bool Success, string Message) Hide(int id, string? reason = null) => Commands.SetHidden(id, true, reason);
    public static (bool Success, string Message) Unhide(int id) => Commands.SetHidden(id, false);

    // ── Lanes (custom sub-categories in board columns) ──
    public static (bool Success, string Message) AddLane(string column, string lane) => Commands.AddLane(column, lane);
    public static (bool Success, string Message) RemoveLane(string column, string lane) => Commands.EditLanes(column, l => l.Remove(lane));
    public static (bool Success, string Message) SetLane(int id, string column, string lane) => Commands.SetLane(id, column, lane);

    // ── The board from its event logs (#wi246): seed, replay, adoption ──
    /// <summary>
    /// Writes one <c>imported</c> event per open item, subtask and note of the open project (and one for the project's features, lanes and folders) for what its files hold and no event says yet,
    /// each with the clock of its log's newest line so any later event wins. Run once per computer after a sync pass that left both sides alike; seeding again writes nothing. Returns how many it wrote.
    /// </summary>
    public static int SeedBoardEvents(ReplayHooks? hooks = null) => Projection.Seed.Run(hooks ?? new());

    /// <summary>
    /// Folds the logs of the open project and makes the files say what they say: fields another computer changed are written (with no new events), fields edited in the files without an event are
    /// written as events of this computer (<c>src: file</c>). Nothing happens before the seed (<paramref name="memory"/>.Seeded). The memory is updated; the host keeps it.
    /// </summary>
    public static BoardReplayResult ReplayBoard(BoardReplayMemory memory, ReplayHooks? hooks = null) => Projection.Replay.Run(memory, hooks ?? new());

    /// <summary>Only the adoption part of <see cref="ReplayBoard"/>: the files edited without an event become events of this computer. Run before a pass, so they go up with it.</summary>
    /// <param name="memory">What this computer remembers between replays.</param>
    /// <param name="hooks">The files the module cannot reach itself.</param>
    /// <param name="folders">Only the items in these change folders (full paths) are looked at, not the project's own fields (what a reconcile found changed, #wi254 2.12); null: every item and the project.</param>
    public static BoardReplayResult AdoptBoardEdits(BoardReplayMemory memory, ReplayHooks? hooks = null, IReadOnlyCollection<string>? folders = null) => Projection.Replay.Run(memory, hooks ?? new(), fromLog: false, folders);

    /// <summary>Until disposed, the commands run from here write their files and no event (a host applying what another computer's events already say).</summary>
    public static IDisposable Quietly() => Infrastructure.EventLog.Mute();
}
