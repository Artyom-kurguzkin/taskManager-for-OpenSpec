using System.Text.RegularExpressions;
using Notes.PublicDTOs;
using WorkItems;

namespace Notes;

/// <summary>
/// #wi260: the files a work item names as its attachments (each note's attachments entries, and the links of its description into the attachments folder's wi&lt;item&gt;/),
/// and the one rule for serving one: it must be named by the item and lie inside &lt;attachments folder&gt;/wi&lt;item&gt;/, no link (junction, symlink) on the way.
/// </summary>
internal static partial class ItemAttachments
{
    private static StringComparison Cmp => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    [GeneratedRegex(@"\]\(\s*(?<t><[^>\r\n]*>|[^\s)]+)")]
    private static partial Regex LinkTarget();

    private static string RelDir(string root) => Path.GetRelativePath(root, Commands.AttachmentsRoot(root)).Replace('\\', '/');

    /// <summary>The repository-relative files of the description's links that lie in the attachments folder's wi&lt;item&gt;/, in order, once each.</summary>
    internal static IReadOnlyList<string> OfDescription(string root, int workItemId)
    {
        string prefix = $"{RelDir(root)}/wi{workItemId}/";
        List<string> found = [];
        foreach (Match m in LinkTarget().Matches(WorkItemsApi.GetDescription(workItemId)))
        {
            string t = m.Groups["t"].Value;
            if (t.StartsWith('<')) t = t[1..^1];
            try { t = Uri.UnescapeDataString(t); } catch (UriFormatException) { }
            if (t.StartsWith(prefix, Cmp) && !found.Contains(t, StringComparer.OrdinalIgnoreCase)) found.Add(t);
        }
        return found;
    }

    /// <summary>Every attachment the item names: (entry, note id or null for the description). A note's entry may be an http(s) link.</summary>
    internal static IReadOnlyList<(string Entry, int? Note)> Of(string root, int workItemId) =>
        [.. NotesApi.GetForWorkItem(workItemId).OrderBy(n => n.Id).SelectMany(n => n.Attachments.Select(a => (a, (int?)n.Id))), .. OfDescription(root, workItemId).Select(d => (d, (int?)null))];

    /// <summary>
    /// The file <paramref name="path"/> names (repository-relative, absolute under the repository, or a bare file name the item's attachments name once) when it is one of the item's
    /// attachments and lies inside &lt;attachments folder&gt;/wi&lt;item&gt;/; else why not.
    /// </summary>
    internal static AttachmentFile Resolve(string root, int workItemId, string path)
    {
        string given = (path ?? "").Trim();
        AttachmentFile No(string why) => new(false, why, "", "");
        List<string> files = [.. Of(root, workItemId).Select(a => a.Entry).Where(e => !Uri.TryCreate(e, UriKind.Absolute, out Uri? u) || u.Scheme is not ("http" or "https"))];
        string Listed() => files.Count == 0 ? "it has none" : "its attachments are " + string.Join(", ", files);
        if (given.Length == 0) return No($"Pass `path`: the attachment's path as board_get (detailed) lists it; {Listed()}.");
        string rel = given.Replace('\\', '/');
        if (Path.IsPathRooted(given))
        {
            string full = Path.GetFullPath(given), r = Path.GetFullPath(root).TrimEnd('\\', '/');
            rel = full.StartsWith(r + Path.DirectorySeparatorChar, Cmp) ? Path.GetRelativePath(r, full).Replace('\\', '/') : given;
        }
        if (!rel.Contains('/'))
        {
            string[] named = [.. files.Where(f => f[(f.LastIndexOf('/') + 1)..].Equals(rel, Cmp)).Distinct(StringComparer.OrdinalIgnoreCase)];
            if (named.Length > 1) return No($"\"{given}\" names {named.Length} attachments of #wi{workItemId}: pass the path, one of {string.Join(", ", named)}.");
            if (named.Length == 1) rel = named[0];
        }
        string? entry = files.FirstOrDefault(f => f.Equals(rel, Cmp));
        string area = Path.Combine(Commands.AttachmentsRoot(root), $"wi{workItemId}") + Path.DirectorySeparatorChar;
        string file = entry is null ? "" : Path.GetFullPath(Path.Combine(root, entry.Replace('/', Path.DirectorySeparatorChar)));
        if (entry is null || entry.Split('/').Contains("..") || !file.StartsWith(area, Cmp))
            return No($"\"{given}\" is not an attachment of #wi{workItemId}: only the files its notes and description attach, under {RelDir(root)}/wi{workItemId}/, are served; {Listed()}.");
        if (AttachmentsFolder.LinkOnTheWay(Path.GetFullPath(root).TrimEnd('\\', '/'), entry) is string link) return No($"{link} is a link (a junction or symlink): it is not followed.");
        if (!File.Exists(file)) return No($"{entry} is an attachment of #wi{workItemId}, but the file is not on this computer (another computer's attachments arrive with the attachments sync).");
        return new(true, "", entry, file);
    }
}
