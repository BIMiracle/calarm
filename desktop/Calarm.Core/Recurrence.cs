using System.Globalization;

namespace Calarm.Core;

public static class Recurrence
{
    public static string LocalIanaTimezone => TimeZoneInfo.TryConvertWindowsIdToIanaId(TimeZoneInfo.Local.Id, out var iana) ? iana : TimeZoneInfo.Local.Id;
    public static int Weekday(DateOnly date) => ((int)date.DayOfWeek + 6) % 7 + 1;
    public static bool Matches(Reminder r, DateOnly date, bool isRest)
    {
        if (r.DeletedAt != null || date < r.StartDate || (r.EndDate is { } end && date > end) || r.ExcludedDates.Contains(date)) return false;
        if ((r.SkipMode == SkipMode.RestDays && isRest) || (r.SkipMode == SkipMode.WorkDays && !isRest)) return false;
        return r.Frequency switch
        {
            Frequency.Once => date == r.StartDate,
            Frequency.Daily => true,
            Frequency.Weekly => r.Weekdays.Contains((uint)Weekday(date)),
            Frequency.Monthly => r.MonthDay == date.Day,
            Frequency.Yearly => date.Month == r.StartDate.Month && date.Day == r.StartDate.Day,
            _ => false
        };
    }
    public static string OccurrenceTitle(Reminder r, DateOnly date)
    {
        var years = date.Year - r.StartDate.Year;
        return r.Frequency == Frequency.Yearly && years > 0 && r.Title.EndsWith("纪念日", StringComparison.Ordinal)
            ? $"{r.Title} · {years} 周年" : r.Title;
    }
    public static long? DueAt(Reminder r, DateOnly date)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(r.Timezone);
        var time = TimeOnly.ParseExact(r.Time, "HH:mm", CultureInfo.InvariantCulture);
        var local = DateTime.SpecifyKind(date.ToDateTime(time), DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local)) return null;
        if (zone.IsAmbiguousTime(local)) return new DateTimeOffset(local, zone.GetAmbiguousTimeOffsets(local).Max()).ToUnixTimeSeconds();
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, zone)).ToUnixTimeSeconds();
    }
    public static string OccurrenceId(Reminder r, DateOnly date) => Wire.ShortHash($"{r.Id}|{date:yyyy-MM-dd}|{r.Time}|{r.Timezone}");
    public static DateOnly GridStart(DateOnly month)
    {
        var first = new DateOnly(month.Year, month.Month, 1);
        return first.AddDays(-(Weekday(first) - 1));
    }
    public static void Validate(Reminder r)
    {
        if (!Guid.TryParse(r.Id, out _) || string.IsNullOrWhiteSpace(r.Title) || r.Title.Length > 120) throw new ArgumentException("请输入 1–120 个字符的标题");
        if (r.StartDate.Year is < 1901 or > 2100 || (r.EndDate is { } end && (end < r.StartDate || end.Year > 2100))) throw new ArgumentException("请检查开始和结束日期");
        if (!TimeOnly.TryParseExact(r.Time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) throw new ArgumentException("时间格式应为 HH:mm");
        _ = TimeZoneInfo.FindSystemTimeZoneById(r.Timezone);
        if (r.Frequency == Frequency.Weekly && (r.Weekdays.Count == 0 || r.Weekdays.Any(d => d is < 1 or > 7))) throw new ArgumentException("请选择重复的星期");
        if (r.Frequency == Frequency.Monthly && (r.MonthDay is null or < 1 or > 31)) throw new ArgumentException("每月日期应为 1–31 日");
        if (r.Routing.Mode == RouteMode.Primary && r.Routing.PrimaryDeviceId == null) throw new ArgumentException("请选择主设备");
        var targets = r.Routing.Targets.ToList();
        if (targets.Count is < 1 or > 32 || targets.Any(d => !Guid.TryParse(d, out _)) || targets.Distinct().Count() != targets.Count) throw new ArgumentException("请选择设备，主设备和备用设备不能重复");
        if (r.Routing.AckTimeoutSeconds is < 10 or > 86400) throw new ArgumentException("响应时限应为 10–86400 秒");
    }
    public static string Summary(Reminder r) => (r.Frequency switch
    {
        Frequency.Once => "单次", Frequency.Daily => "每天",
        Frequency.Weekly => "每周" + string.Join("、", r.Weekdays.Order().Select(d => "一二三四五六日"[(int)d - 1])),
        Frequency.Monthly => $"每月 {r.MonthDay} 日",
        Frequency.Yearly => $"每年 {r.StartDate:M月d日} · 始于 {r.StartDate.Year} 年", _ => ""
    }) + (r.SkipMode switch { SkipMode.RestDays => " · 跳过休息日", SkipMode.WorkDays => " · 跳过工作日", _ => "" });
}
