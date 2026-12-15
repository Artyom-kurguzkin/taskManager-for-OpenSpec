namespace WorkItems.PublicDTOs;

/// <summary>
/// The project's sprints (#wi274, <c>x-rtm.sprints</c> in openspec/config.yaml): <paramref name="Length"/> is one of <see cref="Lengths"/> and <paramref name="Start"/> the first day of a sprint
/// (the others follow every 1, 2 or 3 weeks from it, before it too). A month sprint begins on the 1st of every month, so its start is not used.
/// </summary>
public sealed record SprintSetting(string Length, DateOnly Start)
{
    /// <summary>The sprint lengths, as saved: one, two or three weeks, or a calendar month.</summary>
    public static readonly IReadOnlyList<string> Lengths = ["1w", "2w", "3w", "month"];

    /// <summary>The days of a weekly sprint (7, 14 or 21); 0 for a month.</summary>
    public int Days => Length switch { "1w" => 7, "2w" => 14, "3w" => 21, _ => 0 };
}
