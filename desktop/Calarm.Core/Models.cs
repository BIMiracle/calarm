using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Calarm.Core;

public static class Wire
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };
    public static string Json<T>(T value) => JsonSerializer.Serialize(value, Options);
    public static T Read<T>(string text) => JsonSerializer.Deserialize<T>(text, Options) ?? throw new JsonException("空数据");
    public static T Copy<T>(T value) => Read<T>(Json(value));
    public static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    public static string ShortHash(string value) => Hash(value)[..32];
}
public enum Frequency { Once, Daily, Weekly, Monthly, Yearly }
public enum SkipMode { None, RestDays, WorkDays }
public enum RouteMode { Devices, Primary }
public sealed class Routing
{
    public RouteMode Mode { get; set; } = RouteMode.Devices;
    public List<string> DeviceIds { get; set; } = [];
    public string? PrimaryDeviceId { get; set; }
    public List<string> BackupDeviceIds { get; set; } = [];
    public long AckTimeoutSeconds { get; set; } = 60;
    [JsonIgnore] public IEnumerable<string> Targets => Mode == RouteMode.Devices ? DeviceIds : new[] { PrimaryDeviceId }.OfType<string>().Concat(BackupDeviceIds);
    public bool IsInitialTarget(string id) => Mode == RouteMode.Devices ? DeviceIds.Contains(id) : PrimaryDeviceId == id;
}
public sealed class Reminder
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Title { get; set; } = "";
    public DateOnly StartDate { get; set; } = DateOnly.FromDateTime(DateTime.Today);
    public string Time { get; set; } = "08:00";
    public string Timezone { get; set; } = Recurrence.LocalIanaTimezone;
    public Frequency Frequency { get; set; } = Frequency.Once;
    public List<uint> Weekdays { get; set; } = [];
    public uint? MonthDay { get; set; }
    public DateOnly? EndDate { get; set; }
    public SkipMode SkipMode { get; set; }
    public Routing Routing { get; set; } = new();
    public List<DateOnly> ExcludedDates { get; set; } = [];
    public long Version { get; set; }
    public long? DeletedAt { get; set; }
}
public sealed record Device(string Id, string Name, long LastSeen, long? RevokedAt);
public sealed record Delivery(string Id, string OccurrenceId, string ReminderId, string Title, long DueAt, long ExpiresAt, long Sequence, string Kind)
{
    public static string MakeId(string occurrence, string device, long sequence) => Wire.ShortHash($"{occurrence}|{device}|{sequence}");
}
public sealed class CalendarDay
{
    public DateOnly Date { get; set; }
    public string LunarLabel { get; set; } = "";
    public string Festival { get; set; } = "";
    public string SolarTerm { get; set; } = "";
    public bool IsRestDay { get; set; }
    public string DayKind { get; set; } = "weekday";
    public string HolidayName { get; set; } = "";
    public bool DataKnown { get; set; }
    public string Source { get; set; } = "";
    [JsonIgnore] public string Label => !string.IsNullOrEmpty(SolarTerm) ? SolarTerm : !string.IsNullOrEmpty(Festival) ? Festival.Split(',')[0] : LunarLabel;
}
public sealed record HolidayDay(DateOnly Date, string Name, bool IsOffDay);
public sealed class HolidayYear
{
    public bool Known { get; set; }
    public int Year { get; set; }
    public string Source { get; set; } = "";
    public long UpdatedAt { get; set; }
    public string Version { get; set; } = "";
    public List<HolidayDay> Days { get; set; } = [];
}
public sealed record HolidayVersion(int Year, string Version, long UpdatedAt, string Source);
public sealed record Change(long Cursor, string EntityType, string EntityId, JsonElement Payload);
public sealed class SyncResponse
{
    public long Cursor { get; set; }
    public bool HasMore { get; set; }
    public List<Change> Changes { get; set; } = [];
    public List<Device> Devices { get; set; } = [];
    public List<Delivery> Deliveries { get; set; } = [];
    public List<HolidayVersion> HolidayVersions { get; set; } = [];
    public long ServerTime { get; set; }
}
public sealed record CalendarResponse(List<CalendarDay> Days, long ServerTime, string? Warning);
public sealed record Session(string AccessToken, string RefreshToken, long ExpiresAt, string UserId, string Username, string DeviceId);
public sealed record Credentials(string Username, string Password, string DeviceId, string DeviceName, string? Invite = null);
public sealed record AlarmAction(string Id, string DeliveryId, string Kind, long? SnoozeMinutes = null, long? ActedAt = null);
public sealed record OutboxItem(long Sequence, string Id, string EntityId, string Method, string Path, string Payload, long BaseVersion, string Kind, bool Attempted);
public sealed record LocalReminder(Reminder Reminder, bool Pending, Reminder? Conflict, bool LocalOnly = false);
public sealed record NotificationRecord(Delivery Delivery, string State);
