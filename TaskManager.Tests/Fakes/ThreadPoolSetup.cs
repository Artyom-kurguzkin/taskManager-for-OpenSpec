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
        ThreadPool.SetMinThreads(Math.Max(workers, 64), Math.Max(io, 64));
    }
}
