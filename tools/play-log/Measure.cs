using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace PlayLog;

/// <summary>The times between frames or server ticks since the last line of the table.</summary>
public sealed class Times
{
    readonly List<double> all = new(4096);

    public void Add(double ms) => all.Add(ms);

    /// <summary>How many per second, how many per second in the slowest hundredth, the longest, and how many took over 50 and 100 ms. Starts again.</summary>
    public (double PerSecond, double Low, double Worst, int Over50, int Over100) Take()
    {
        if (all.Count == 0) return default;
        all.Sort();
        int slowest = Math.Max(1, all.Count / 100);
        var result = (all.Count * 1000 / all.Sum(), slowest * 1000 / all.Skip(all.Count - slowest).Sum(), all[^1], all.Count(t => t > 50), all.Count(t => t > 100));
        all.Clear();
        return result;
    }
}

public static class Text
{
    /// <summary>One line of the table. Always with a dot in numbers, whatever the language of Windows is.</summary>
    public static string Line(params object[] cells) => string.Join(",", cells.Select(c => c switch
    {
        double d => Math.Round(d, 2).ToString(CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => (c + "").Replace(',', ';').Replace('\n', ' ').Replace('\r', ' '),
    }));

    /// <summary>The player's folder often has a name in it.</summary>
    public static string WithoutHome(string text, string home) =>
        home.Length < 2 ? text : text.Replace(home, "~", StringComparison.OrdinalIgnoreCase).Replace(home.Replace('\\', '/'), "~", StringComparison.OrdinalIgnoreCase);
}
