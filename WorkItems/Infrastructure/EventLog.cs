using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OpenSpecStore;
using WorkItems.PublicDTOs;

namespace WorkItems.Infrastructure;

/// <summary>
/// events.log in a change folder: one line per event, <c>yyyy-MM-ddTHH:mm:sszzz | who | kind | text</c> (the time with its offset from UTC; older lines have none and read as this computer's time), and a line a merge carried over from
/// another item ends with <c> | from #wiN</c>. Lines are only ever appended; a line that does not parse is skipped when reading and left alone when writing.
/// </summary>
internal static class EventLog
{
    internal const string FileName = "events.log";
    private const string Separator = " | ";

    internal static string PathIn(string dir) => Path.Combine(dir, FileName);

    internal static IReadOnlyList<WorkItemEvent> Read(string dir) =>
        Lines(OpenSpecStoreApi.ReadText(PathIn(dir))).Select(Parse).OfType<WorkItemEvent>().ToList();

    /// <summary>The time of the newest line of the log, nothing else kept (the board's "updated"); null when there is no log or no line parses.</summary>
    internal static DateTime? Newest(string dir) =>
        OpenSpecStoreApi.ReadUnrecorded(PathIn(dir)) is string text ? Lines(text).Select(Parse).OfType<WorkItemEvent>().Select(e => (DateTime?)e.At).Max() : null;

    internal const string OffsetFormat = "yyyy-MM-ddTHH:mm:sszzz";

    internal static string Format(DateTimeOffset at, string by, string kind, string text) =>
        string.Join(Separator, at.ToString(OffsetFormat, CultureInfo.InvariantCulture), OneLine(by, true), OneLine(kind, true), Escape(text));

    /// <summary>Appends the events (all stamped now, by <paramref name="by"/>) in one write. Never throws: a log that cannot be written is a message, not a failure of what happened.</summary>
    internal static (bool Success, string Message) Append(string dir, string by, IEnumerable<(string Kind, string Text)> events)
    {
        if (IsMuted) return (true, "");
        string[] lines = events.Select(e => Format(Now(), by, e.Kind, e.Text)).ToArray();
        if (lines.Length == 0) return (true, "");
        return Write(dir, text => text + string.Concat(lines.Select(l => l + "\n")));
    }

    /// <summary>Puts raw lines in front of what the log holds (a merged item's own created stays last). The lines are often read from other logs as they are listed: one that cannot be read is a refusal, not an exception (#wi247 1.50).</summary>
    internal static (bool Success, string Message) Prepend(string dir, IEnumerable<string> lines)
    {
        try
        {
            string[] add = lines.ToArray();
            return add.Length == 0 ? (true, "") : Write(dir, text => string.Concat(add.Select(l => l + "\n")) + text);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (false, e.Message); }
    }

    /// <summary>The raw lines of several logs together, oldest first (unreadable ones first, in their order, since they have no time); a merge carries these over, those of a source that is not the main item marked as from it (see <see cref="FromSource"/>).</summary>
    internal static IEnumerable<string> SortedLines(IEnumerable<(string Dir, int? From)> logs) =>
        logs.SelectMany(l => Lines(OpenSpecStoreApi.ReadText(PathIn(l.Dir))).Select(line => l.From is int id ? FromSource(line, id) : line)).OrderBy(l => Parse(l)?.At ?? DateTime.MinValue);

    private static (bool Success, string Message) Write(string dir, Func<string, string> edit)
    {
        try
        {
            if (!Directory.Exists(dir)) return (false, "That work item no longer exists");
            // read again under the folder's lock and append to what is there now: another writer's event is never overwritten and this one is never refused as stale
            return OpenSpecStoreApi.UpdateText(PathIn(dir), text => edit(text.Length > 0 && !text.EndsWith('\n') ? text + "\n" : text));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (false, e.Message); }
    }

    private static IEnumerable<string> Lines(string text) =>
        text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0);

    private static WorkItemEvent? Parse(string line)
    {
        string[] parts = line.Split(Separator, 4);
        if (parts.Length < 4 || parts[2].Length == 0) return null;
        string text = Unescape(parts[3]);
        int? from = null;
        if (FromMarker.Match(text) is { Success: true } m) { from = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture); text = text[..m.Index]; }
        string? via = null, id = null;
        if (text.Length > 0 && text[0] == '{' && BoardEvent.TryObject(text) is { } body && BoardEvent.ReadEnvelope(body) is { } envelope) (text, via, id) = (envelope.Say, envelope.Via, envelope.Id);   // a JSON event shows its human line, so the worklog reads as before
        return TimeOf(parts[0]) is DateTime at ? new WorkItemEvent(at, parts[1], parts[2], text, from, via, id) : null;
    }

    // ---- board events: the JSON envelope (see BoardEvent) ----

    private static readonly AsyncLocal<int> Muted = new();
    private static readonly AsyncLocal<Func<DateTimeOffset>?> Clock = new();

    /// <summary>While muted (a replay writing the files the events already describe) nothing is appended to any log: the writers called from here write their files and no event (no echo).</summary>
    internal static bool IsMuted => Muted.Value > 0;

    /// <summary>Mutes every log write of the code that runs from here until the scope is disposed (this flow only: other calls, other threads and the MCP server write as usual).</summary>
    internal static IDisposable Mute()
    {
        Muted.Value++;
        return new Scope(() => Muted.Value--);
    }

    /// <summary>Test seam: the time events of this flow are stamped with (the line's time and the clock's), until disposed. Default: this moment.</summary>
    internal static IDisposable UseClock(Func<DateTimeOffset> now)
    {
        Func<DateTimeOffset>? before = Clock.Value;
        Clock.Value = now;
        return new Scope(() => Clock.Value = before);
    }

    internal static DateTimeOffset Now() => Clock.Value?.Invoke() ?? DateTimeOffset.Now;

    private static readonly AsyncLocal<string?> Via = new();

    /// <summary>Every JSON event the code running from here writes carries <paramref name="via"/> (the chat prompt that caused it, #wi247) until disposed; this flow only.</summary>
    internal static IDisposable UseVia(string? via)
    {
        string? before = Via.Value;
        Via.Value = via;
        return new Scope(() => Via.Value = before);
    }

    private sealed class Scope(Action end) : IDisposable
    {
        private int open = 1;
        public void Dispose() { if (Interlocked.Exchange(ref open, 0) == 1) end(); }
    }

    /// <summary>How long one editing session lasts: the same computer editing the same thing again within this long after its own last event for it makes one event, not two (<see cref="AppendSessionEvent"/>).</summary>
    internal static readonly TimeSpan SessionWindow = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Appends one event in the JSON format: a new id (<c>origin-random10</c>) and a clock newer than every clock the log holds, taken under the same folder lock as the write, so the app, the MCP server and the CLI never write an older clock into one log.
    /// <paramref name="target"/>: <c>wi:&lt;id&gt;</c>, <c>proj</c>, ...; <paramref name="fields"/>: what it sets; <paramref name="say"/>: the line the worklog shows; <paramref name="causedBy"/>: the id of the event that caused this one (written as <c>cb</c>, omitted when empty). <paramref name="now"/> and <paramref name="origin"/> are for tests (default: this moment, this computer).
    /// Never throws: a log that cannot be written is a message. <c>Event</c> is the event as written.
    /// </summary>
    internal static (bool Success, string Message, BoardEvent? Event) AppendEvent(string dir, string by, string kind, string target, JsonObject fields, string say, DateTimeOffset? now = null, string? origin = null, string? causedBy = null) =>
        PutEvent(dir, by, kind, target, fields, say, now ?? Now(), origin ?? StatusLog.Origin(), null, causedBy);

    /// <summary>
    /// Like <see cref="AppendEvent"/>, but one editing session is one event: it replaces this origin's own latest event of the same kind, by the same <paramref name="by"/>, for the same target and the same field names, when no event of anyone else
    /// for that target and one of those fields came after it and it is not older than <paramref name="window"/> (default <see cref="SessionWindow"/>). The replacement has a new id and a newer clock, and goes to the end of the log; the replaced line is dropped.
    /// <paramref name="say"/> should cover the whole session (the value before the first edit to the last). Otherwise it appends.
    /// </summary>
    internal static (bool Success, string Message, BoardEvent? Event) AppendSessionEvent(string dir, string by, string kind, string target, JsonObject fields, string say, DateTimeOffset? now = null, string? origin = null, TimeSpan? window = null, string? causedBy = null) =>
        PutEvent(dir, by, kind, target, fields, say, now ?? Now(), origin ?? StatusLog.Origin(), window ?? SessionWindow, causedBy);

    /// <summary>
    /// Appends an event with the clock given, not a new one: the seed's <c>imported</c> events take the time of the log's newest line, so any real event made after it wins. The line is appended under the folder lock like any other.
    /// </summary>
    internal static (bool Success, string Message, BoardEvent? Event) AppendAt(string dir, string by, string kind, string target, JsonObject fields, string say, Hlc clock, string? id = null)
    {
        if (IsMuted) return (true, "", null);
        BoardEvent? made = null;
        id ??= clock.Origin + "-" + Guid.NewGuid().ToString("N")[..10];
        string line = Format(new DateTimeOffset(clock.Time, TimeSpan.Zero).ToLocalTime(), by, kind, BoardEvent.Serialize(id, clock, target, fields, say));
        (bool success, string message) = Write(dir, text => { made = ReadLine(line, out _); return text + line + "\n"; });
        return (success, message, success ? made : null);
    }

    private static (bool Success, string Message, BoardEvent? Event) PutEvent(string dir, string by, string kind, string target, JsonObject fields, string say, DateTimeOffset now, string origin, TimeSpan? window, string? causedBy)
    {
        if (IsMuted) return (true, "", null);
        BoardEvent? made = null;
        (bool success, string message) = Write(dir, text =>
        {
            List<string> lines = [.. text.Split('\n')];
            if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);   // what follows the last newline
            List<(int Index, BoardEvent Event)> held = [];
            for (int i = 0; i < lines.Count; i++)
                if (ReadLine(lines[i].TrimEnd('\r'), out _) is { Replayable: true } e) held.Add((i, e));

            DateTime nowUtc = now.UtcDateTime;
            Hlc clock = Hlc.Next(nowUtc, origin, Hlc.Newest(held.Select(h => h.Event.Clock), nowUtc));
            string id = origin + "-" + Guid.NewGuid().ToString("N")[..10];
            string line = Format(now, by, kind, BoardEvent.Serialize(id, clock, target, fields, say, causedBy, Via.Value));

            if (window is { } w && SessionBefore(held, target, kind, by, origin, fields, nowUtc, w) is { } replaced) lines.RemoveAt(replaced);
            lines.Add(line);
            made = ReadLine(line, out _);
            return string.Concat(lines.Select(l => l + "\n"));
        });
        return (success, message, success ? made : null);
    }

    /// <summary>The index of the line this session event replaces: the latest event for the target that sets one of the fields must be this origin's own, of this kind and actor, with the same field names, and within the window.</summary>
    private static int? SessionBefore(List<(int Index, BoardEvent Event)> held, string target, string kind, string by, string origin, JsonObject fields, DateTime nowUtc, TimeSpan window)
    {
        HashSet<string> names = [.. fields.Select(f => f.Key)];
        (int Index, BoardEvent Event)? latest = null;
        foreach ((int Index, BoardEvent Event) h in held)
            if (h.Event.Target == target && h.Event.Source == EventSource.Json && h.Event.Fields.Any(f => names.Contains(f.Key)) && (latest is null || h.Event.Clock.CompareTo(latest.Value.Event.Clock) > 0)) latest = h;
        if (latest is not { } l) return null;
        BoardEvent e = l.Event;
        bool same = e.Clock.Origin == origin && e.By == by && e.Kind == kind && names.SetEquals(e.Fields.Select(f => f.Key));
        return same && nowUtc - e.Clock.Time <= window ? l.Index : null;
    }

    /// <summary>
    /// The events of a log, for replay and for the worklog: JSON lines, status lines of #244 read as events (<see cref="StatusLog.Upcast"/>) and older plain lines (not replayable), sorted by clock (equal clocks keep the file's order), each id once.
    /// Events of an unknown kind or a newer version are in <see cref="BoardEventRead.Unknown"/>, not in <see cref="BoardEventRead.Events"/>; a line that cannot be read is only counted. Nothing is written: such lines stay in the file.
    /// </summary>
    internal static BoardEventRead ReadEvents(string dir) => ReadEventsOf(OpenSpecStoreApi.ReadText(PathIn(dir)));

    /// <summary>The same as <see cref="ReadEvents(string)"/> for the text of a log.</summary>
    internal static BoardEventRead ReadEventsOf(string text)
    {
        List<BoardEvent> events = [], unknown = [];
        int unreadable = 0;
        foreach (string line in Lines(text))
        {
            if (ReadLine(line, out bool corrupt) is not { } e) { if (corrupt) unreadable++; continue; }
            (e.Unknown ? unknown : events).Add(e);
        }
        HashSet<string> seen = [];
        return new BoardEventRead([.. events.OrderBy(e => e.Clock).Where(e => e.Id is null || seen.Add(e.Id))], unknown, unreadable);   // OrderBy is stable
    }

    /// <summary>One line as an event; null for one that cannot be read (<paramref name="corrupt"/> says whether it is broken or only not an event).</summary>
    private static BoardEvent? ReadLine(string line, out bool corrupt)
    {
        corrupt = false;
        string[] parts = line.Split(Separator, 4);
        if (parts.Length < 4 || parts[2].Length == 0 || TimeOf(parts[0]) is not DateTime at) { corrupt = true; return null; }
        string text = Unescape(parts[3]);
        int? from = null;
        if (FromMarker.Match(text) is { Success: true } m) { from = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture); text = text[..m.Index]; }
        string by = parts[1], kind = parts[2];
        if (text.StartsWith("{\"", StringComparison.Ordinal))
        {
            if (BoardEvent.TryObject(text) is not { } body) { corrupt = true; return null; }   // a half-written JSON line
            if (BoardEvent.ReadEnvelope(body) is { } env)
                return new BoardEvent(at, by, kind, env.Say, env.Id, env.Clock, env.Target, env.Fields, env.Version, EventSource.Json, from, line, env.CausedBy, env.Via);
            if (StatusLog.Upcast(kind, body) is { } status)
            {
                string origin = status.Id.Contains('-') ? status.Id[..status.Id.IndexOf('-')] : "";
                return new BoardEvent(at, by, kind, kind + " " + (body["name"]?.ToString() ?? ""), status.Id, Hlc.FromLine(at, origin), "proj", status.Fields, BoardEvent.CurrentVersion, EventSource.StatusLine, from, line);
            }
        }
        return new BoardEvent(at, by, kind, text, null, Hlc.FromLine(at, ""), null, [], BoardEvent.CurrentVersion, EventSource.Plain, from, line);
    }

    /// <summary>The time of a line as this computer's clock shows it: a time with an offset is converted to it, one without (older lines) is taken as it is. Null when it is neither.</summary>
    internal static DateTime? TimeOf(string time) =>
        DateTimeOffset.TryParseExact(time, OffsetFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset withOffset) ? withOffset.LocalDateTime
        : DateTime.TryParseExact(time, "s", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime local) ? local : null;

    private static readonly Regex FromMarker = new(@" \| from #wi(\d+)$");

    /// <summary>The line as a merge carries it into another item: marked as coming from <paramref name="id"/>, unless it already says where it came from (a second merge keeps the first source).</summary>
    internal static string FromSource(string line, int id) => FromMarker.IsMatch(line) ? line : line + Separator + "from #wi" + id;

    /// <summary>A text keeps its line breaks on one line: a backslash is written as two and a break as backslash-n (read back by <see cref="Unescape"/>), so the log stays one event per line.</summary>
    private static string Escape(string text) => text.Replace("\\", "\\\\").Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\\n");

    private static string Unescape(string text) => text.Contains('\\') ? EscapeSequence.Replace(text, m => m.Value == "\\n" ? "\n" : "\\") : text;

    private static readonly Regex EscapeSequence = new(@"\\[\\n]");

    /// <summary>Newlines become spaces; a name or kind can't hold the separator.</summary>
    private static string OneLine(string value, bool field) =>
        (field ? value.Replace(Separator, " / ") : value).Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ');
}
