using System.Globalization;

namespace WorkItems.Infrastructure;

/// <summary>
/// A hybrid logical clock, the one thing that orders board events: UTC time to the millisecond, a counter for events in the same millisecond (or after a clock that ran backwards) and the origin that took it.
/// Written <c>2026-12-01T08:31:23.412Z/0000/a1b2c3</c>; as plain text it sorts the same as it compares, which is what a reader of a log relies on.
/// </summary>
internal readonly record struct Hlc(DateTime Time, int Counter, string Origin) : IComparable<Hlc>
{
    private const string TimeFormat = "yyyy-MM-ddTHH:mm:ss.fff'Z'";
    internal const int MaxCounter = 9999;

    /// <summary>A clock further ahead of this computer's than this does not push the next one (a wrong clock must not drag every later event into the future).</summary>
    internal static readonly TimeSpan MaxAhead = TimeSpan.FromHours(24);

    /// <summary>The first clock of <paramref name="origin"/> at <paramref name="nowUtc"/>, or the next after <paramref name="last"/> when that is not older: always strictly greater than <paramref name="last"/>.</summary>
    internal static Hlc Next(DateTime nowUtc, string origin, Hlc? last)
    {
        DateTime now = Truncate(nowUtc);
        if (last is not { } l || now > l.Time) return new Hlc(now, 0, origin);
        return l.Counter < MaxCounter ? new Hlc(l.Time, l.Counter + 1, origin) : new Hlc(l.Time.AddMilliseconds(1), 0, origin);
    }

    /// <summary>The newest of the clocks, leaving out those more than <see cref="MaxAhead"/> ahead of <paramref name="nowUtc"/>; null when none counts.</summary>
    internal static Hlc? Newest(IEnumerable<Hlc> clocks, DateTime nowUtc)
    {
        Hlc? newest = null;
        foreach (Hlc c in clocks)
            if (c.Time - nowUtc <= MaxAhead && (newest is null || c.CompareTo(newest.Value) > 0)) newest = c;
        return newest;
    }

    internal static bool TryParse(string? text, out Hlc clock)
    {
        clock = default;
        string[] parts = (text ?? "").Split('/');
        if (parts.Length != 3 || parts[0].Length != 24 || parts[1].Length != 4 || parts[2].Contains(' ')) return false;
        if (!DateTime.TryParseExact(parts[0], TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTime time)) return false;
        if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int counter)) return false;
        clock = new Hlc(time, counter, parts[2]);
        return true;
    }

    /// <summary>The clock of an event that never had one (a plain line, a status line of #244): the time of its line, counter 0.</summary>
    internal static Hlc FromLine(DateTime lineTime, string origin) => new(Truncate(lineTime.ToUniversalTime()), 0, origin);

    public int CompareTo(Hlc other)
    {
        int c = Time.CompareTo(other.Time);
        if (c != 0) return c;
        c = Counter.CompareTo(other.Counter);
        return c != 0 ? c : string.CompareOrdinal(Origin, other.Origin);
    }

    public override string ToString() => Time.ToString(TimeFormat, CultureInfo.InvariantCulture) + "/" + Counter.ToString("D4", CultureInfo.InvariantCulture) + "/" + Origin;

    private static DateTime Truncate(DateTime utc) => new(utc.Ticks - utc.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);
}
