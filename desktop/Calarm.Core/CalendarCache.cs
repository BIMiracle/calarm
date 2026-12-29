namespace Calarm.Core;

public sealed record CalendarEntry(CalendarDay Day, IReadOnlyList<Reminder> Reminders)
{
    // Only consider occurrences already filtered for this day. A regular
    // reminder earlier in the day must not mask a birthday or anniversary.
    public Reminder? SpecialOccasion => Reminders.FirstOrDefault(r =>
        r.Frequency == Frequency.Yearly &&
        (r.Title.Contains("纪念日", StringComparison.Ordinal) || r.Title.Contains("生日", StringComparison.Ordinal)));
}

public sealed class CalendarCache(LocalStore store, LocalStore? personal = null)
{
    public IEnumerable<LocalReminder> Reminders()
    {
        var reminders = store.Reminders();
        return personal is null || personal == store ? reminders : reminders.Concat(personal.Reminders());
    }

    // Both calendar surfaces use the same six weeks and a single batch of cache reads.
    public IReadOnlyList<CalendarEntry> Month(DateOnly month)
    {
        var first = Recurrence.GridStart(month);
        var cached = store.CachedDays(first, first.AddDays(41));
        var years = store.Holidays();
        var reminders = Reminders().Select(x => x.Reminder).OrderBy(r => r.Time).ToArray();
        return Enumerable.Range(0, 42).Select(i =>
        {
            var date = first.AddDays(i);
            var day = Resolve(date, cached.GetValueOrDefault(date), years);
            return new CalendarEntry(day, reminders.Where(r => Recurrence.Matches(r, date, day.IsRestDay)).ToArray());
        }).ToArray();
    }

    public CalendarDay Day(DateOnly date) => Resolve(date, store.CachedDay(date), store.Holidays());

    private static CalendarDay Resolve(DateOnly date, CalendarDay? cached, List<HolidayYear> years)
    {
        if (cached is null)
        {
            var solar = Lunar.Solar.FromYmdHms(date.Year, date.Month, date.Day, 12, 0, 0);
            var lunar = solar.Lunar;
            cached = new CalendarDay { Date=date, LunarLabel=lunar.DayInChinese, SolarTerm=lunar.JieQi,
                Festival=lunar.Festivals.Concat(solar.Festivals).FirstOrDefault()??"" };
        }
        var snapshot = years.FirstOrDefault(y=>y.Year==date.Year);
        var exceptional = years.OrderByDescending(y=>y.Year).Where(y=>y.Year==date.Year||y.Year==date.Year+1)
            .SelectMany(y=>y.Days.Select(d=>(Year:y,Day:d))).FirstOrDefault(x=>x.Day.Date==date);
        if(exceptional.Day is {} d)
        {
            cached.IsRestDay=d.IsOffDay;cached.DayKind=d.IsOffDay?"holiday":"workday";
            cached.HolidayName=d.Name;cached.DataKnown=true;cached.Source=exceptional.Year.Source;
        }
        else if(snapshot is not null)
        {
            cached.IsRestDay=Recurrence.Weekday(date)>=6;cached.DayKind=cached.IsRestDay?"weekend":"weekday";
            cached.HolidayName="";cached.DataKnown=true;cached.Source=snapshot.Source;
        }
        else if(!cached.DataKnown)
        {
            cached.IsRestDay=Recurrence.Weekday(date)>=6;cached.DayKind=cached.IsRestDay?"weekend":"weekday";
            cached.Source="weekend-fallback";
        }
        return cached;
    }
}
