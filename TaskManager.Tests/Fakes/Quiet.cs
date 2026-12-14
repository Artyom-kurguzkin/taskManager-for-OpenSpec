using TaskManager.AppState;

namespace TaskManager.Tests.Fakes;

/// <summary>What a test waits on to know that the work a change set going has run, in place of a pause: the board writers' queues, until no command is queued or running.</summary>
public static class Quiet
{
    /// <summary>Ends when every writer of the test's state has run what was queued, and what those commands queued in turn.</summary>
    public static async Task WritersAsync()
    {
        Task idle;
        do { idle = BoardWriter.Idle(); await idle; }
        while (!BoardWriter.Idle().IsCompleted);
    }
}
