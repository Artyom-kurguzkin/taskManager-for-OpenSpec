namespace GitHistory.PublicDTOs;

/// <summary>
/// A file an open git merge left unmerged in the index, with the three versions git knows: the common ancestor (<paramref name="Base"/>, null when the file did not exist there: added by both),
/// the version of the branch merged into (<paramref name="Ours"/>) and the one merged in (<paramref name="Theirs"/>); a side that deleted the file has null. <paramref name="TheirsIsNewer"/>:
/// the commit of the merged-in side has the later committer date.
/// </summary>
public sealed record UnmergedFile(string Path, string? Base, string? Ours, string? Theirs, bool TheirsIsNewer);
