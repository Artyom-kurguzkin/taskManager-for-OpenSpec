namespace BoardSync.PublicDTOs;

/// <summary>
/// A kind of change-folder file that the items' event logs decide (#wi246): every computer rebuilds it by replaying the logs, so the sync carries it but never merges it.
/// See <see cref="SyncOptions.Projected"/>.
/// </summary>
public enum ProjectedFile
{
    /// <summary>A change's .openspec.yaml (the x-rtm header fields).</summary>
    Header,
    /// <summary>tasks.md: the subtasks.</summary>
    Tasks,
    /// <summary>notes/n&lt;id&gt;.md.</summary>
    Notes,
    /// <summary>proposal.md: the description.</summary>
    Description,
    /// <summary>specs/&lt;capability&gt;/spec.md: the delta specs.</summary>
    Specs,
}
