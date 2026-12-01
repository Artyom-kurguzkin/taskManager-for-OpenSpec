using Markdig.Renderers.Html;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace TaskManager.Helpers;

/// <summary>One heading of a markdown text, for the side menu's Outline: its level (1-4), its plain text and the id it carries in the rendered page.</summary>
public sealed record OutlineEntry(int Level, string Text, string Id);

public static class MarkdownOutline
{
    /// <summary>The deepest heading the outline lists.</summary>
    public const int MaxLevel = 4;

    /// <summary>
    /// The headings of <paramref name="markdown"/> in order, read with the pipeline that renders it, so each id is the one the rendered heading carries
    /// (<see cref="Ui.Pipeline"/> gives headings their ids). A line that only looks like a heading, in a code block, is not one.
    /// </summary>
    public static IReadOnlyList<OutlineEntry> Of(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return [];
        List<OutlineEntry> found = [];
        foreach (HeadingBlock h in Markdig.Markdown.Parse(markdown, Ui.Pipeline).Descendants<HeadingBlock>())
        {
            if (h.Level > MaxLevel || h.GetAttributes().Id is not { Length: > 0 } id) continue;
            string text = h.Inline is null ? "" : string.Concat(h.Inline.Descendants().Select(i => Plain(i))).Trim();
            if (text.Length > 0) found.Add(new OutlineEntry(h.Level, text, id));
        }
        return found;
    }

    private static string Plain(MarkdownObject i) => i switch
    {
        LiteralInline l => l.Content.ToString(),
        CodeInline c => c.Content,
        LineBreakInline => " ",
        _ => "",
    };
}
