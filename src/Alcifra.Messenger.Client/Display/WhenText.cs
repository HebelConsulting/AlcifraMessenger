using System.Globalization;

namespace Alcifra.Messenger.Client.Display;

/// <summary>
/// When something happened, the ladder every surface shares (owner decision 2026-12-05): the time alone on the same
/// calendar day, the weekday and time within six days, the date and time when older — and the year too once it is
/// another year. Rendered in the user's own zone and language.
/// </summary>
public static class WhenText
{
    /// <param name="when">The moment (a receipt's read-at, a message's sent-at).</param>
    /// <param name="now">Now, so the test and the screen agree on what "today" is.</param>
    /// <param name="culture">The user's language; null for the process culture.</param>
    public static string Of(DateTimeOffset when, DateTimeOffset now, CultureInfo? culture = null)
    {
        var zone = TimeZoneInfo.Local;
        var local = TimeZoneInfo.ConvertTime(when, zone);
        var today = TimeZoneInfo.ConvertTime(now, zone).Date;
        var language = culture ?? CultureInfo.CurrentCulture;
        var days = (today - local.Date).Days;
        var time = local.ToString("t", language);
        return days switch
        {
            0 => time,
            <= 6 => $"{local.ToString("ddd", language)} {time}",
            // Older, same year: the month and day in the language's own form ("3. Dezember"), no year — a yearless date
            // has no numeric pattern .NET offers per culture, so the month is named, as the conventions do.
            _ when local.Year == today.Year => $"{local.ToString("M", language)} {time}",
            _ => $"{local.ToString("d", language)} {time}",
        };
    }
}
