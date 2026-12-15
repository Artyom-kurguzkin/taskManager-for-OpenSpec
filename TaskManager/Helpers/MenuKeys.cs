using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.RenderTree;

#pragma warning disable BL0006   // the frames are read to get the text a fragment says: no other way to know it before it is drawn

namespace TaskManager.Helpers;

/// <summary>
/// #wi215 1.41: the keys of a popup list's entries, worked out from what each one says. An entry's text is cut into lowercase letter words (#wi284: digits only as a last resort, below); the leading words it shares
/// with another entry of the list are skipped (never all of them), and what is left, joined, is its candidate. Its key is the shortest start of the candidate that no other
/// candidate starts with and that does not begin with an entry's own Letter, so the keys are prefix-free: typed letters name an entry the moment they equal its key.
/// Settings s, Change ch, carbon ca; Make it a note / decision / bug n, d, b. Entries left with the same words give a skipped word back until they differ.
/// #wi284: keys avoid digits. Only when the letters alone leave an entry without a key that its digits would give one (Opus 5, Opus 5.5 read the same without them) are the keys
/// worked out again with digits as words too (opus5, opus55: o, opus55; Sonnet 5 s, Fable 5 f), so a digit appears only where nothing else tells the entries apart.
/// An entry whose candidate is the start of another's (Note, Notes) takes the shortest start the longer ones are the only others to share (note: n; notes: notes): its key is then the start of the longer one's, so it
/// is picked once the typing pauses (<see cref="Continues"/>), the longer one the moment its whole key is typed. Only entries of equal text, which nothing tells apart, get none.
/// </summary>
public static class MenuKeys
{
    /// <summary>One entry: its visible text, its explicit letter (lowercase; wins), and whether it can be picked.</summary>
    public readonly record struct Entry(string Text, string? Letter, bool Enabled);

    /// <summary>The words of a text, lowercase: runs of letters, and with <paramref name="digits"/> runs of letters and digits. Without, a digit ends a word like a space (#wi284: keys avoid digits).</summary>
    public static List<string> Words(string text, bool digits = false)
    {
        List<string> words = [];
        int start = -1;
        for (int i = 0; i <= text.Length; i++)
        {
            bool part = i < text.Length && (digits ? char.IsLetterOrDigit(text[i]) : char.IsLetter(text[i]));
            if (part && start < 0) start = i;
            else if (!part && start >= 0) { words.Add(text[start..i].ToLowerInvariant()); start = -1; }
        }
        return words;
    }

    /// <summary>The key of each entry (null: none): its Letter as given when it has one, else the computed one, for an enabled entry only. Letters first; digits only when letters leave an entry keyless that digits would not (#wi284).</summary>
    public static string?[] Compute(IReadOnlyList<Entry> entries)
    {
        string?[] letters = Compute(entries, digits: false);
        if (!letters.Any(k => k is null)) return letters;
        string?[] withDigits = Compute(entries, digits: true);
        return Enumerable.Range(0, entries.Count).Any(i => letters[i] is null && withDigits[i] is not null) ? withDigits : letters;
    }

    private static string?[] Compute(IReadOnlyList<Entry> entries, bool digits)
    {
        List<string>[] words = [.. entries.Select(e => Words(e.Text, digits))];
        int[] skip = new int[entries.Count];
        for (int i = 0; i < entries.Count; i++)
            for (int k = 1; k < words[i].Count; k++)
                if (words.Where((w, j) => j != i && w.Count >= k && w.Take(k).SequenceEqual(words[i].Take(k))).Any()) skip[i] = k;
        string Cand(int i) => string.Concat(words[i].Skip(skip[i]));
        // the words two entries are left with can be the same ("Opus 5" and "Sonnet 5" both left with "5"): those entries give a skipped word back, one at a time, until they differ or none is left to give
        for (bool changed = true; changed;)
        {
            changed = false;
            int[] same = [.. Enumerable.Range(0, entries.Count).Where(i => skip[i] > 0 && Enumerable.Range(0, entries.Count).Any(j => j != i && Cand(j) == Cand(i)))];
            foreach (int i in same) { skip[i]--; changed = true; }
        }
        string[] candidate = [.. Enumerable.Range(0, entries.Count).Select(Cand)];
        string[] letters = [.. entries.Where(e => !string.IsNullOrEmpty(e.Letter)).Select(e => e.Letter!.ToLowerInvariant())];
        string?[] keys = new string?[entries.Count];
        for (int i = 0; i < entries.Count; i++)
        {
            if (!string.IsNullOrEmpty(entries[i].Letter)) { keys[i] = entries[i].Letter; continue; }
            if (!entries[i].Enabled || candidate.Where((c, j) => j != i && c == candidate[i]).Any()) continue;   // equal text: nothing tells them apart
            for (int len = 1; len <= candidate[i].Length; len++)
            {
                string p = candidate[i][..len];
                if (letters.Any(l => p.StartsWith(l, StringComparison.Ordinal))) break;   // every longer start begins with that letter too
                // only longer candidates that begin with this whole one may share the start: the entry whose text is the start of another's ("Opus 5" of "Opus 5.5") keeps the shorter key, which the longer one's key continues
                if (candidate.Where((c, j) => j != i && c.StartsWith(p, StringComparison.Ordinal) && !c.StartsWith(candidate[i], StringComparison.Ordinal)).Any()) continue;
                keys[i] = p;
                break;
            }
        }
        return keys;
    }

    /// <summary>True when a longer key starts with <paramref name="typed"/>: more typing may still name another entry, so a key equal to it waits for a pause.</summary>
    public static bool Continues(string typed, IEnumerable<string> keys) =>
        keys.Any(k => k.Length > typed.Length && k.StartsWith(typed, StringComparison.OrdinalIgnoreCase));

    /// <summary>The typed text after one more key: it grows while it still starts some key, else it starts over from that key alone (or from nothing when no key starts with it).</summary>
    public static string Typed(string typed, char key, IEnumerable<string> keys)
    {
        string c = char.ToLowerInvariant(key).ToString(), grown = typed + c;
        string[] all = [.. keys.Select(k => k.ToLowerInvariant())];
        return all.Any(k => k.StartsWith(grown, StringComparison.Ordinal)) ? grown : all.Any(k => k.StartsWith(c, StringComparison.Ordinal)) ? c : "";
    }

    /// <summary>What a fragment says as text: its text and markup (tags dropped), nothing of what components inside it draw.</summary>
    public static string TextOf(RenderFragment? content)
    {
        if (content is null) return "";
        using RenderTreeBuilder builder = new();
        content(builder);
        System.Text.StringBuilder text = new();
        ArrayRange<RenderTreeFrame> frames = builder.GetFrames();
        for (int i = 0; i < frames.Count; i++)
        {
            RenderTreeFrame f = frames.Array[i];
            if (f.FrameType == RenderTreeFrameType.Text) text.Append(f.TextContent).Append(' ');
            else if (f.FrameType == RenderTreeFrameType.Markup) text.Append(System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(f.MarkupContent, "<[^>]*>", " "))).Append(' ');
        }
        return text.ToString();
    }
}
