namespace TaskManager.Helpers;

/// <summary>How busy a work item has been (#wi215): its feed entries per day, drawn as a small inline SVG line.</summary>
public static class Velocity
{
    /// <summary>The entries on each of the last <paramref name="days"/> days up to <paramref name="today"/>, oldest day first; entries before or after are not counted.</summary>
    public static int[] PerDay(IEnumerable<DateTime> at, DateOnly today, int days = 14)
    {
        int[] counts = new int[days];
        foreach (DateTime t in at)
        {
            int back = today.DayNumber - DateOnly.FromDateTime(t).DayNumber;
            if (back >= 0 && back < days) counts[days - 1 - back]++;
        }
        return counts;
    }

    /// <summary>How many of the work items are active (#wi282): not in Backlog and not Completed (archived).</summary>
    public static int Active(IEnumerable<WorkItems.PublicDTOs.WorkItem> items) =>
        items.Count(i => !i.Archived && i.Status is not ("Backlog" or "Completed"));

    /// <summary>The polyline's points for <paramref name="counts"/> in a <paramref name="width"/> x <paramref name="height"/> box: one point a day, the busiest day at the top.</summary>
    public static string Points(int[] counts, double width = 84, double height = 18)
    {
        int max = Math.Max(1, counts.Max());
        double step = counts.Length > 1 ? width / (counts.Length - 1) : 0;
        return string.Join(' ', counts.Select((c, i) => FormattableString.Invariant($"{i * step:0.#},{height - 1 - c * (height - 2) / max:0.#}")));
    }
}
