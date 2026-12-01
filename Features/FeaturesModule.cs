namespace Features;

/// <summary>The module keeps no cache: only the host's cached read, handed in once (see FeaturesApi.UseReader).</summary>
internal static class FeaturesModule
{
    internal static Func<IReadOnlyList<PublicDTOs.Feature>>? Reader;

    /// <summary>The host's writer of the project's events (kind, feature path, new path for a rename): it answers the written event's id, or null (see FeaturesApi.UseEvents).</summary>
    internal static Func<string, string, string?, string?>? Event;

    /// <summary>The id of the event the last add, rename or delete of the code running from here wrote; null when none was written.</summary>
    internal static readonly AsyncLocal<string?> LastEvent = new();

    /// <summary>Tells the host that a feature was added, renamed or removed.</summary>
    internal static void Raise(string kind, string path, string? to = null) => LastEvent.Value = Event?.Invoke(kind, path, to);
}
