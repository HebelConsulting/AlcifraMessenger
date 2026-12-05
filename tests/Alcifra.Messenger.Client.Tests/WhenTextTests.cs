using System.Globalization;
using Alcifra.Messenger.Client.Display;

namespace Alcifra.Messenger.Client.Tests;

// The ladder both surfaces share (owner decision 2026-12-05): time alone today, the weekday within six days, the date
// when older, the year across New Year — in the user's own zone and language. Fixed local moments and the invariant
// culture, so the assertions hold on any machine and any day.
public sealed class WhenTextTests
{
    private static readonly CultureInfo Language = CultureInfo.InvariantCulture;

    // Local wall-clock moments (DateTimeKind.Local picks up the machine's offset; ConvertTime to the local zone is then
    // the identity, so the assertions do not depend on which zone the test runs in).
    private static DateTimeOffset At(int year, int month, int day, int hour, int minute) =>
        new(new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Local));

    private static readonly DateTimeOffset Now = At(2026, 12, 5, 12, 0);   // a Saturday

    [Fact]
    public void The_same_calendar_day_is_the_time_alone() =>
        Assert.Equal("09:15", WhenText.Of(At(2026, 12, 5, 9, 15), Now, Language));

    [Fact]
    public void Within_six_days_the_weekday_leads() =>
        Assert.Equal("Thu 09:15", WhenText.Of(At(2026, 12, 3, 9, 15), Now, Language));   // two days back

    [Fact]
    public void Six_days_back_still_has_the_weekday() =>
        Assert.Equal("Sun 09:15", WhenText.Of(At(2026, 11, 29, 9, 15), Now, Language));

    [Fact]
    public void Older_than_six_days_in_the_same_year_is_the_date_without_a_year() =>
        Assert.Equal("November 20 09:15", WhenText.Of(At(2026, 11, 20, 9, 15), Now, Language));

    [Fact]
    public void Another_year_shows_the_year_too() =>
        Assert.Equal("12/03/2025 09:15", WhenText.Of(At(2025, 12, 3, 9, 15), Now, Language));
}
