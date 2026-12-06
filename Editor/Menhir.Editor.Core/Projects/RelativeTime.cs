namespace Menhir.Editor.Projects;

/// <summary>"3 hours ago": how long before <c>now</c> something happened, for the Hub's project list.</summary>
public static class RelativeTime
{
    public static string Format(DateTime time, DateTime now)
    {
        TimeSpan age = now - time;
        if (age < TimeSpan.Zero || age.TotalSeconds < 45)
            return "Just now";
        if (age.TotalMinutes < 60)
            return Plural((int)Math.Round(age.TotalMinutes), "minute");
        if (age.TotalHours < 24)
            return Plural((int)Math.Round(age.TotalHours), "hour");
        if (age.TotalDays < 2)
            return "Yesterday";
        if (age.TotalDays < 30)
            return Plural((int)age.TotalDays, "day");
        if (age.TotalDays < 365)
            return Plural((int)(age.TotalDays / 30), "month");
        return Plural((int)(age.TotalDays / 365), "year");
    }

    private static string Plural(int count, string unit) => $"{count} {unit}{(count == 1 ? "" : "s")} ago";
}
