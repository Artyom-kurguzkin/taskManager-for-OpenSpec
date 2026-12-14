using System.Runtime.CompilerServices;

namespace TaskManager.Tests.Fakes;

/// <summary>
/// The fake agent talks over anonymous pipes, whose "async" reads hold a thread-pool thread each (Windows anonymous pipes have no overlapped I/O): three per live connection
/// (its stdin loop, the client's stdout loop and its stderr drain). With the test classes running in parallel that starved the pool, and a turn could wait seconds for a thread
/// (#wi247 C7 saw 10 s timeouts). The pool starts with enough threads for every connection the suite holds at once.
/// </summary>
internal static class ThreadPoolSetup
{
    [ModuleInitializer]
    internal static void Init()
    {
        ThreadPool.GetMinThreads(out int workers, out int io);
        ThreadPool.SetMinThreads(Math.Max(workers, 256), Math.Max(io, 256));
        TaskManager.Helpers.Ui.DefaultBackground = RunInline;
    }

    /// <summary>
    /// The pages' background reads (<c>Ui.BackgroundOf</c>) run on the caller's thread in a test: the read is done, and the page drawn from it, before the test looks, with no pool thread to be late. A test of the
    /// window's thread never waiting on the disk registers <see cref="OnThePool"/> in its context instead.
    /// </summary>
    internal static Task RunInline(Action work)
    {
        try { work(); return Task.CompletedTask; }
        catch (Exception e) { return Task.FromException(e); }
    }

    /// <summary>The app's own runner: the thread pool.</summary>
    internal static Task OnThePool(Action work) => Task.Run(work);
}

/// <summary>The thread pool as the app's runner of page reads, with the reads it started remembered: a test waits for them to end (<see cref="IdleAsync"/>) instead of for a time.</summary>
internal sealed class TrackedPool
{
    private readonly List<Task> runs = [];

    public Task Run(Action work)
    {
        Task run = Task.Run(work);
        lock (runs) runs.Add(run);
        return run;
    }

    /// <summary>Ends when every read started so far has ended (what they asked the page to draw is queued on the page by then).</summary>
    public async Task IdleAsync()
    {
        Task[] started;
        lock (runs) { started = [.. runs]; runs.Clear(); }
        await Task.WhenAll(started);
    }
}
