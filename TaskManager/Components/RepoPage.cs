using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using OpenSpecStore;
using TaskManager.AppState;
using TaskManager.BackgroundJobs;
using TaskManager.Helpers;

namespace TaskManager.Components;

/// <summary>
/// A page over the open repository. It reloads its data whenever the workspace changes (an edit here, or one from
/// outside), and runs module commands through the project's board writer (<see cref="RunInBackground"/>), which shows a failure as a toast.
/// </summary>
public abstract class RepoPage : RtmComponent, IDisposable
{
    [Inject] protected Workspace Workspace { get; set; } = default!;
    [Inject] protected UiService Popups { get; set; } = default!;
    [Inject] protected NavigationManager Nav { get; set; } = default!;
    [Inject] private IServiceProvider PageServices { get; set; } = default!;

    /// <summary>The clock the page's timers run on: the system's, unless a <see cref="TimeProvider"/> is registered (a test moves time by hand with one).</summary>
    protected TimeProvider Time => Ui.ClockOf(PageServices);

    protected override void OnInitialized() => Workspace.Changed += OnWorkspaceChanged;

    /// <summary>How many times <see cref="Load"/> has run: tests and the perf probe check that a navigation or a change reads once.</summary>
    public int Loads { get; private set; }

    private void LoadNow() { using IDisposable? scope = WindowScope(); lock (gate) loadedStamp = Stamp(); Loads++; Load(); }

    // What the repositories held when the page last read: a trailing reload that would read the same is skipped.
    private (string?, long, string) loadedStamp;

    /// <summary>
    /// What a read depends on: the store's version, and how far the start's load has come (headers in, git ready), which writes nothing to the store. Git becoming ready changes what the page
    /// shows (the commit filter, the uncommitted marks), so a change that only carries it must not look like the echo of what the page already read.
    /// </summary>
    private (string?, long, string) Stamp() => (OpenSpecStoreApi.RepoRoot, OpenSpecStoreApi.TotalVersion + TaskManager.AppState.Caches.Landings,   // a cache's background update that landed (#wi247 1.42) is news too
        string.Join('|', Workspace.Projects.Select(p => (Workspace.IsLoading(p) ? "L" : "") + (Workspace.IsGitReady(p) ? "G" : ""))));

    /// <summary>
    /// What the page's data depends on among its parameters (the item id, the document path). Blazor calls OnParametersSet again whenever the
    /// parent renders, whether or not a parameter changed; while this key stays the same the page does not read again: a change in the data
    /// reaches it through <see cref="Workspace.Changed"/>. Null (the default) reads on every call.
    /// </summary>
    protected virtual object? LoadKey => null;

    private object? loadedKey;
    private bool loaded;

    protected override void OnParametersSet()
    {
        object? key = LoadKey;
        if (loaded && key is not null && key.Equals(loadedKey)) return;
        (loaded, loadedKey) = (true, key);
        LoadNow();
    }

    /// <summary>Reads everything the page shows. Called on first render, when the page's <see cref="LoadKey"/> changes and on a workspace change; the repository is read here, never in the markup.</summary>
    protected abstract void Load();

    // Changed events that arrive close together (a write and the file watcher's echo, a command that writes twice) are one reload. The first is
    // read at once, so an edit shows without waiting; the ones inside the window after it become one more reload when the window ends.
    private const int CoalesceMs = 50;
    private readonly object gate = new();
    private ITimer? window;
    private bool windowOpen, dirty, disposed;

    // The store's stamp when this page's own background write finished, once the page showed that write's result itself: the Changed it raises is the page's own echo.
    private (string?, long, string)? ownStamp;

    protected virtual void OnWorkspaceChanged()
    {
        lock (gate)
        {
            if (disposed) return;
            if (ownStamp is { } own)   // one echo only: a later change, from outside or the same page, reads as usual
            {
                ownStamp = null;
                using (WindowScope()) if (Stamp() == own) { loadedStamp = own; return; }
            }
            if (windowOpen) { dirty = true; return; }
            windowOpen = true;
            window = Time.CreateTimer(_ => WindowEnded(), null, TimeSpan.FromMilliseconds(CoalesceMs), Timeout.InfiniteTimeSpan);
        }
        Reload();
    }

    /// <summary>
    /// The coalescing window's timer ended. It can be the timer's callback that is already running when the page closes (the window and its services go first): nothing here may throw into the timer,
    /// so a page that is disposed does nothing and any other failure is logged at Warning.
    /// </summary>
    internal void WindowEnded()
    {
        try
        {
            lock (gate) if (disposed) return;
            using IDisposable? scope = WindowScope();   // the stamp is of this window's project, like the one taken when the page read
            lock (gate)
            {
                if (disposed) return;
                // Nothing was written since the page read (the echo of its own write): another reload would only re-render an identical tree.
                if (!dirty || Stamp() == loadedStamp) { dirty = false; windowOpen = false; window?.Dispose(); window = null; return; }
                dirty = false;
                window?.Change(TimeSpan.FromMilliseconds(CoalesceMs), Timeout.InfiniteTimeSpan);
            }
            Reload();
        }
        catch (Exception e)
        {
            AppLog.Logger(GetType().Name).LogWarning(e, "The page's reload window ended with an error; the page was closed or its window is gone");
        }
    }

    private void Reload() => _ = InvokeAsync(() =>
    {
        if (disposed) return;
        LoadNow();
        StateHasChanged();
    });

    /// <summary>What a log line names when the call gives no target: the page's work item or note (<c>#wi123</c>, <c>#n7</c>), or nothing.</summary>
    protected virtual string? LogTarget => null;

    private static readonly Regex ModuleCall = new(@"\b[A-Z]\w*Api\.(\w+)\(", RegexOptions.Compiled);

    /// <summary>
    /// The action of a command: the module call in the expression the page passed (<c>WorkItemsApi.SetStatus(...)</c> gives SetStatus), else the name of the method that ran it.
    /// A command that is no change, only a refresh of what the page shows (<c>(true, "")</c>), is no action: null.
    /// </summary>
    internal static string? ActionOf(string? expression, string? member) =>
        expression is not null && expression.TrimStart().StartsWith("(true", StringComparison.Ordinal) ? null
        : ModuleCall.Match(expression ?? "") is { Success: true } m ? m.Groups[1].Value : member;

    /// <summary>
    /// One Information line for a user action that changed something: <c>ui &lt;page&gt; &lt;action&gt; &lt;#wiN | target&gt;</c>. Every command of a page passes here when it succeeds
    /// (<see cref="RunInBackground"/>); a page that writes some other way calls it itself.
    /// </summary>
    protected void LogAction(string? action, string? target = null)
    {
        if (action is null) return;
        string name = GetType().Name, page = name.Length > 4 && name.EndsWith("Page", StringComparison.Ordinal) ? name[..^4] : name;
        UiLog.Action(page, action, target ?? LogTarget);
    }

    /// <summary>
    /// Runs a module command in the board writer of <paramref name="root"/> (the page's project by default): the page draws at once (after <paramref name="show"/>, which puts the command's expected
    /// result into what the page shows), and the file write, its lock wait and the refresh of every page follow without holding the window (#wi254 C3: no page command runs on the window's thread).
    /// A failed command puts the page right by reading and shows a toast. With <paramref name="show"/> the page's own echo of the write is skipped: it already shows the result. Pass the command as a
    /// call (<c>() =&gt; Api.Do(...)</c>), not its result. A success logs the action and refreshes every page; <paramref name="target"/> names what it changed (the page's own item by default).
    /// </summary>
    protected async Task<bool> RunInBackground(Func<(bool Success, string Message)> command, Action? show = null, string? target = null, [CallerArgumentExpression(nameof(command))] string? what = null, [CallerMemberName] string? member = null, string? root = null)
    {
        using Activity? trace = AppLog.Start("ui.command", GetType().Name);   // the write and the scan that follow are its children: one trace id
        if (show is not null) { ownWrites++; ownWritesRunning++; show(); StateHasChanged(); }   // a pool read already under way is older than this write: it is dropped when it lands
        (bool ok, string message) = await WriteThenReadDropped(root ?? OpenSpecStoreApi.RepoRoot, ActionOf(what, member) ?? member ?? "command", command, show is not null);
        trace?.SetTag("result", ok ? "ok" : "refused: " + message);
        if (ok) { if (show is null) Workspace.Notify(); LogAction(ActionOf(what, member), target); Popups.Saved(); return true; }   // nothing shown ahead: the pages read it now, as Run did, not after the writes' quiet time
        AppLog.Logger(GetType().Name).LogWarning("A command was refused: {Message}", message);
        if (show is not null) Refresh();   // what was shown ahead of the write is put right by what is written
        Popups.Toast(message, ToastKind.Warning);
        return false;
    }

    /// <summary>Runs the write in the project's board writer; when it showed its result ahead and was the last such write running, a pool read dropped meanwhile is made again (on the window's thread, where this continues).</summary>
    private async Task<(bool Success, string Message)> WriteThenReadDropped(string? root, string name, Func<(bool Success, string Message)> command, bool shown)
    {
        try
        {
            if (root is null) return (false, "No project is open.");
            (bool ok, string message) = await Workspace.Writer(root).Do(name, command, shown ? NoteOwnWrite : null);
            return (ok, message);
        }
        finally
        {
            if (shown && --ownWritesRunning == 0 && readDropped && !disposed) { readDropped = false; Refresh(); }
        }
    }

    /// <summary>Notes that the page showed the result of the write that has just finished itself: the Changed it raises (after the writes' quiet time, see <see cref="Workspace.NotifyWritten()"/>) is this page's own echo and reads nothing. Runs on the pool, after the write.</summary>
    protected void NoteOwnWrite()
    {
        using (WindowScope()) { (string?, long, string) stamp = Stamp(); lock (gate) ownStamp = stamp; }
    }

    private long poolReads;

    // The page's own writes that showed their result ahead (RunInBackground with a show): how many began, and how many are still running. Window's thread only.
    private long ownWrites;
    private int ownWritesRunning;
    private bool readDropped;

    /// <summary>
    /// Reads what the page shows from files on the thread pool and shows it when it is read (on the window's thread, drawn then): the window never waits on the disk. The page draws what it has meanwhile
    /// (its header, the last read). A newer call makes the one before it moot: its result is dropped, whenever it arrives. So is a read that began before one of the page's own writes, or while one ran
    /// (#wi247 1.41): it may hold the text from before the write, which the page already shows; the page reads again once its writes are done. The read runs in the repository of this call, whatever tab
    /// the window is on. A read that fails is logged and handed to <paramref name="failed"/> (the page says it could not read, instead of "Loading…"). Call it from <see cref="Load"/>.
    /// </summary>
    protected void ReadOnPool<T>(Func<T> read, Action<T> show, Action<Exception>? failed = null)
    {
        long mine = Interlocked.Increment(ref poolReads);
        string? root = OpenSpecStoreApi.RepoRoot;
        long writesBefore = ownWrites;
        bool writing = ownWritesRunning > 0;
        _ = Ui.BackgroundOf(PageServices)(() =>   // carries the caller's ambient state: the window's scope, the test's module state
        {
            T result = default!;
            Exception? error = null;
            try { result = root is null ? read() : Workspace.In(root, read); }
            catch (Exception e)
            {
                AppLog.Logger(GetType().Name).LogWarning(e, "A read on the pool failed; the page keeps what it shows");
                if (failed is null) return;
                error = e;
            }
            try
            {
                _ = InvokeAsync(() =>
                {
                    if (disposed || mine != Interlocked.Read(ref poolReads)) return;
                    if (error is null && (writing || ownWrites != writesBefore))   // older than the page's own write: what it read may be from before it
                    {
                        if (ownWritesRunning > 0) readDropped = true;   // read again when the writes are done
                        else Refresh();
                        return;
                    }
                    using (WindowScope()) { if (error is null) show(result); else failed!(error); }
                    StateHasChanged();
                });
            }
            catch (ObjectDisposedException) { }   // the window closed while the read ran
        });
    }

    private readonly HashSet<object> readsByKey = [];   // window's thread only

    /// <summary>
    /// <see cref="ReadOnPool{T}"/> for a read a page asks from inside <see cref="Load"/> while it draws what it holds (#wi254 2.19: the Completed column, the analytics' worklogs): one read per
    /// <paramref name="key"/> at a time (asked again while it runs, nothing more starts), never made moot by another read, and <paramref name="show"/> runs on the window's thread when it is done. A read
    /// that fails is logged and handed to <paramref name="failed"/>. In the repository of this call. Call it on the window's thread.
    /// </summary>
    protected void ReadOnPoolOnce<T>(object key, Func<T> read, Action<T> show, Action<Exception>? failed = null)
    {
        if (!readsByKey.Add(key)) return;
        string? root = OpenSpecStoreApi.RepoRoot;
        _ = Ui.BackgroundOf(PageServices)(() =>
        {
            T result = default!;
            Exception? error = null;
            try { result = root is null ? read() : Workspace.In(root, read); }
            catch (Exception e)
            {
                AppLog.Logger(GetType().Name).LogWarning(e, "A read on the pool failed; the page keeps what it shows");
                error = e;
            }
            try
            {
                _ = InvokeAsync(() =>
                {
                    readsByKey.Remove(key);
                    if (disposed) return;
                    using (WindowScope()) { if (error is null) show(result); else failed?.Invoke(error); }
                    StateHasChanged();
                });
            }
            catch (ObjectDisposedException) { }   // the window closed while the read ran
        });
    }

    /// <summary>Reads again and draws: for a page whose background command made more than <c>show</c> projected (its own echo was skipped).</summary>
    protected void Refresh() { LoadNow(); StateHasChanged(); }

    /// <summary>Like <see cref="RunInBackground"/>, for a command that saves or removes an attachment file: the connected storage's sync follows even when no board file moved.</summary>
    protected async Task<bool> RunAttachment(Func<(bool Success, string Message)> command, string? target = null, [CallerArgumentExpression(nameof(command))] string? what = null, [CallerMemberName] string? member = null)
    {
        bool ok = await RunInBackground(command, null, target, what, member);
        if (ok) Workspace.AttachmentsChanged();
        return ok;
    }

    /// <summary>Runs a command in the board writer of the page's project, for a page that shows its result itself (no toast, no log line, no refresh beyond the writer's own).</summary>
    protected Task<CommandResult> InWriter(string name, Func<(bool Success, string Message)> command, Action? written = null) =>
        OpenSpecStoreApi.RepoRoot is string root ? Workspace.Writer(root).Do(name, command, written) : Task.FromResult(new CommandResult(false, "No project is open.", 0, null));

    /// <summary>Like <see cref="RunInBackground"/>, behind the busy panel saying <paramref name="busy"/> (a slow step: the OpenSpec CLI archiving an item).</summary>
    protected Task<bool> RunBusy(string busy, Func<(bool Success, string Message)> command, string? target = null, [CallerArgumentExpression(nameof(command))] string? what = null, [CallerMemberName] string? member = null, string? root = null) =>
        Popups.BusyAsync(busy, () => RunInBackground(command, null, target, what, member, root));

    public virtual void Dispose()
    {
        Workspace.Changed -= OnWorkspaceChanged;
        lock (gate) { disposed = true; window?.Dispose(); window = null; }
    }
}
