namespace GitHistory.PublicDTOs;

/// <summary>One commit as shown in a change log or a linked-commits list. <paramref name="Hash"/> is the short hash; <paramref name="CoAuthors"/> the names in its Co-Authored-By trailers (null: none, or not read).</summary>
public sealed record CommitInfo(string Hash, string Subject, string Author, DateTime Date, IReadOnlyList<string>? CoAuthors = null);
