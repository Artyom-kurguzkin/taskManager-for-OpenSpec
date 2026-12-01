namespace WorkItems.PublicDTOs;

/// <summary>
/// One change to the project's statuses, as the project's own log (the events.log at the top of its changes folder) holds it: <c>added</c> (<paramref name="Name"/>, placed after <paramref name="After"/>), <c>renamed</c> (<paramref name="Name"/> to <paramref name="To"/>),
/// <c>removed</c>, <c>moved</c> (placed after <paramref name="After"/>; none = first), <c>merged</c> (the columns <paramref name="Columns"/> shown as one called <paramref name="Name"/>, standing for <paramref name="Statuses"/>) and <c>unmerged</c>.
/// <paramref name="Id"/> is unique to the event, so the same one read twice is applied once; its start names the computer and repository that wrote it (<see cref="Origin"/>).
/// </summary>
public sealed record StatusEvent(string Id, DateTime At, string Op, string Name, string? To = null, string? After = null, IReadOnlyList<string>? Statuses = null, IReadOnlyList<string>? Columns = null)
{
    /// <summary>The computer and repository that wrote the event (the start of its id).</summary>
    public string Origin => Id.Contains('-') ? Id[..Id.IndexOf('-')] : "";
}
