using System.Globalization;
using System.Text.RegularExpressions;
using OpenSpecStore;
using WorkItems;

namespace TaskManager.Agents;

/// <summary>
/// #wi255 1.33: a plan the agent asked the owner to approve (ExitPlanMode, "Approve Plan") is a markdown text. When the owner approves it, it is written to the project's plans folder as
/// <c>&lt;title-slug&gt;-&lt;yyyy-MM-dd&gt;.md</c> (the slug from its first heading; a file there is never overwritten: <c>-2</c>, <c>-3</c>...) and linked to the item whose chat asked: as the item's plan, or, when it has one
/// already, among its linked documents.
/// </summary>
public static class PlanFiles
{
    /// <summary>
    /// A plan permission's tool call: the ACP kind <c>switch_mode</c> (ExitPlanMode), the tool's own name, or its title. EnterPlanMode is a <c>switch_mode</c> too, but its output is the agent's
    /// instructions for planning, not a plan: it is not one (seen in the running app, 16 Dec).
    /// </summary>
    public static bool IsPlanTool(string? kind, string? tool, string? title) =>
        tool != "EnterPlanMode" && title != "EnterPlanMode"
        && (kind is "switch_mode" or "ExitPlanMode" || tool == "ExitPlanMode" || title is "Approve Plan" or "Ready to code?" or "Exited Plan Mode");

    /// <summary>The plan's title: its first markdown heading without the marks, else its first line that says something; empty when it says nothing.</summary>
    public static string TitleOf(string plan)
    {
        string[] lines = [.. plan.Replace("\r\n", "\n").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0)];
        string? heading = lines.FirstOrDefault(l => Heading.IsMatch(l));
        string line = heading is null ? lines.FirstOrDefault() ?? "" : Heading.Replace(heading, "");
        return line.Replace("**", "").Replace("__", "").Replace("`", "").Trim();
    }

    private static readonly Regex Heading = new(@"^#{1,6}\s+", RegexOptions.CultureInvariant);

    /// <summary>The file name's slug of a title: lower case letters and digits joined by single dashes, at most 60 characters cut at a dash; "plan" when nothing is left.</summary>
    public static string Slug(string title)
    {
        string slug = Regex.Replace(title.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        if (slug.Length > 60)
        {
            slug = slug[..60];
            int dash = slug.LastIndexOf('-');
            slug = (dash > 20 ? slug[..dash] : slug).Trim('-');
        }
        return slug.Length == 0 ? "plan" : slug;
    }

    /// <summary>
    /// Writes <paramref name="plan"/> in <paramref name="plansDir"/> (repo-relative, under <paramref name="root"/>) as <c>&lt;slug&gt;-&lt;day&gt;.md</c>, or <c>-2</c>... when that file exists. Returns the plan's repo-relative path
    /// (forward slashes), or null with why it could not be written.
    /// </summary>
    public static (string? Path, string Why) Write(string root, string plansDir, string plan, DateOnly day)
    {
        string dir = plansDir.Replace('\\', '/').Trim('/');
        if (dir.Length == 0 || dir.Split('/').Contains("..") || Path.IsPathRooted(dir)) return (null, $"The plans folder {plansDir} is not a folder inside the repository.");
        string stem = Slug(TitleOf(plan)) + "-" + day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        try
        {
            Directory.CreateDirectory(Path.Combine(root, dir));
            for (int n = 1; ; n++)
            {
                string name = n == 1 ? stem + ".md" : $"{stem}-{n}.md";
                string full = Path.Combine(root, dir, name);
                try
                {
                    using FileStream file = new(full, FileMode.CreateNew, FileAccess.Write);   // never over an existing file
                    using StreamWriter writer = new(file, new System.Text.UTF8Encoding(false));
                    writer.Write(plan.Replace("\r\n", "\n").TrimEnd('\n') + "\n");
                }
                catch (IOException) when (File.Exists(full)) { continue; }
                return (dir + "/" + name, "");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (null, e.Message); }
    }

    /// <summary>
    /// Links the plan file <paramref name="path"/> to <paramref name="item"/> through the board's own write path: as its plan, or, when the item has one, among its linked documents. The board's events are written
    /// as <paramref name="actor"/>. Returns what was done (<c>plan</c>, <c>docs</c>) or why not.
    /// </summary>
    public static (bool Success, string Message) Link(string root, int item, string path, string actor, string? via = null)
    {
        using (OpenSpecStoreApi.InRepo(root))
        using (WorkItemsApi.ActingAs(actor))
        using (WorkItemsApi.Via(via))
        {
            if (WorkItemsApi.Get(item) is not { } found) return (false, $"#wi{item} was not found.");
            if (found.Plan is null) { (bool ok, string why) = WorkItemsApi.SetPlan(item, path); return (ok, ok ? "plan" : why); }
            (bool linked, string whyNot) = WorkItemsApi.SetLinkedDocs(item, [.. (found.Docs ?? []).Where(d => d != path), path]);
            return (linked, linked ? "docs" : whyNot);
        }
    }
}
