namespace TaskManager.AppState;

/// <summary>
/// #wi264: the zoom of one region of the window (a pane, the side menu, the right menu), in whole percents; null is 100%. Ctrl +/- go through the browser's own steps, from 50% to 200%.
/// </summary>
public static class ZoomLevels
{
    public static readonly IReadOnlyList<int> Steps = [50, 67, 75, 80, 90, 100, 110, 125, 150, 175, 200];
    public const int Min = 50, Max = 200;

    /// <summary>A level as it is kept: inside 50–200%, and null for 100%.</summary>
    public static int? Clamp(int? level) => level is int z && z != 100 ? Math.Clamp(z, Min, Max) : null;

    /// <summary>The next step up (<paramref name="direction"/> 1) or down (-1) from <paramref name="level"/>, never past the ends; 0 resets to 100% (null).</summary>
    public static int? Step(int? level, int direction)
    {
        int now = level ?? 100;
        if (direction == 0) return null;
        int next = direction > 0 ? Steps.FirstOrDefault(s => s > now, Max) : Steps.LastOrDefault(s => s < now, Min);
        return Clamp(next);
    }

    /// <summary>The CSS value of a level: 1.25 for 125%.</summary>
    public static string Css(int level) => (level / 100.0).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
}
