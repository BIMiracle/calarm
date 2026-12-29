using System.Text.Json;
using System.Text.Json.Nodes;
using Calarm.Core;
using Xunit;

namespace Calarm.Core.Tests;

public sealed class AcceptanceTests : IDisposable
{
    private readonly string dir=Path.Combine(Path.GetTempPath(),"calarm-tests-"+Guid.NewGuid());
    private LocalStore Store()=>new(Path.Combine(dir,"cache.sqlite3"));
    private static Reminder Rule()=>new(){Title="测试",Frequency=Frequency.Daily,StartDate=new(2026,1,1),Timezone="Asia/Shanghai",
        Routing=new(){DeviceIds=["22222222-2222-4222-8222-222222222222"]}};
    private static Change Change(Reminder r,long cursor)=>new(cursor,"reminder",r.Id,JsonSerializer.SerializeToElement(r,Wire.Options));
    [Fact] public void RustAndCSharpShareRecurrenceAndDstFixtures()
    {
        var fixtures=JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"recurrence-fixtures.json")))!;
        foreach(var test in fixtures["cases"]!.AsArray())
        {
            var node=fixtures["base"]!.DeepClone();foreach(var patch in test!["patch"]!.AsObject())node[patch.Key]=patch.Value?.DeepClone();
            var rule=Wire.Read<Reminder>(node.ToJsonString());Recurrence.Validate(rule);
            foreach(var date in test["dates"]!.AsArray())
                Assert.Equal(date!["expected"]!.GetValue<bool>(),Recurrence.Matches(rule,DateOnly.Parse(date["date"]!.GetValue<string>()),date["rest"]!.GetValue<bool>()));
        }
        foreach(var sample in fixtures["dst"]!.AsArray())
        {
            var r=Rule();r.Time=sample!["time"]!.GetValue<string>();r.Timezone=sample["timezone"]!.GetValue<string>();
            var due=Recurrence.DueAt(r,DateOnly.Parse(sample["date"]!.GetValue<string>()));
            Assert.Equal(sample["utc"] is null?(long?)null:DateTimeOffset.Parse(sample["utc"]!.GetValue<string>()).ToUnixTimeSeconds(),due);
        }
        var store=Store();var calendar=new CalendarCache(store);
        foreach(var sample in fixtures["calendar"]!.AsArray())
        {
            var day=calendar.Day(DateOnly.Parse(sample!["date"]!.GetValue<string>()));
            Assert.Equal(sample["lunar"]!.GetValue<string>(),day.LunarLabel);Assert.Equal(sample["term"]!.GetValue<string>(),day.SolarTerm);
        }
        Assert.Equal(new DateOnly(2026,9,28),Recurrence.GridStart(new(2026,10,1)));
    }
    [Fact] public void YearlyAnniversaryKeepsItsStartAndSchedulesOnlyFutureOccurrences()
    {
        var s=Store();var r=Rule();
        r.Frequency=Frequency.Yearly;r.StartDate=new(2020,6,7);r.Title="相识纪念日";
        s.QueueSave(r);
        var saved=Wire.Read<Reminder>(Assert.Single(s.Outbox()).Payload);
        Assert.Contains("\"yearly\"",Wire.Json(saved));
        Assert.Equal(r.StartDate,saved.StartDate);
        Assert.Equal("每年 6月7日 · 始于 2020 年",Recurrence.Summary(saved));
        Assert.Equal(r.Title,Recurrence.OccurrenceTitle(saved,r.StartDate));
        var calendar=new CalendarCache(s);
        var first=r.StartDate.AddYears(1);
        var entry=Assert.Single(calendar.Month(first),d=>d.Day.Date==first);
        Assert.Equal("相识纪念日 · 1 周年",Recurrence.OccurrenceTitle(Assert.Single(entry.Reminders),first));
        var planner=new AlarmPlanner(s,calendar,r.Routing.DeviceIds.Single());
        Assert.Empty(planner.Desired(Recurrence.DueAt(r,first)!.Value+86400));
        var second=first.AddYears(1);
        var due=Recurrence.DueAt(r,second)!.Value;
        var alert=Assert.Single(planner.Desired(due-86400));
        Assert.Equal("相识纪念日 · 2 周年",alert.Title);
        Assert.Equal(due,alert.DueAt);
        Assert.Equal(Recurrence.OccurrenceId(r,second),alert.OccurrenceId);
        Assert.Empty(planner.Desired(due+1));
        s.QueueDelete(r.Id,second);
        Assert.Empty(planner.Desired(due-86400));
        Assert.Equal("相识纪念日 · 3 周年",Assert.Single(planner.Desired(Recurrence.DueAt(r,second.AddYears(1))!.Value-60)).Title);
    }
    [Fact] public void YearlyBirthdayKeepsTheTitleAndUsesTheSelectedMonthAndDay()
    {
        var r=Rule();r.StartDate=new(2000,2,29);r.Title="朋友生日";r.Frequency=Frequency.Yearly;
        var date=new DateOnly(2028,2,29);
        Assert.True(Recurrence.Matches(r,date,true));
        Assert.Equal(r.Title,Recurrence.OccurrenceTitle(r,date));
        r.StartDate=new(2000,3,1);
        Assert.False(Recurrence.Matches(r,date,true));
        Assert.True(Recurrence.Matches(r,date.AddDays(1),true));
        r.DeletedAt=1;
        Assert.False(Recurrence.Matches(r,date.AddDays(1),true));
    }
    [Theory]
    [InlineData("结婚纪念日", true)]
    [InlineData("朋友生日（公历）", true)]
    [InlineData("年检", false)]
    public void SpecialOccasionWinsOverEarlierRemindersOnlyOnMatchingDates(string title, bool special)
    {
        var store = Store();
        var daily = Rule();
        daily.Time = "07:00";
        store.QueueSave(daily);
        var yearly = Rule();
        yearly.Frequency = Frequency.Yearly;
        yearly.Title = title;
        yearly.StartDate = new DateOnly(2020, 6, 7);
        store.QueueSave(yearly);
        var calendar = new CalendarCache(store);
        var date = new DateOnly(2027, 6, 7);
        CalendarEntry Entry(DateOnly day) => calendar.Month(day).Single(d => d.Day.Date == day);
        var day = Entry(date);
        Assert.Equal(daily.Id, day.Reminders[0].Id);
        Assert.Equal(special ? yearly.Id : null, day.SpecialOccasion?.Id);
        Assert.Null(Entry(date.AddDays(1)).SpecialOccasion);
        store.QueueDelete(yearly.Id, date);
        Assert.Null(Entry(date).SpecialOccasion);
        Assert.Equal(special ? yearly.Id : null, Entry(date.AddYears(1)).SpecialOccasion?.Id);
    }

    [Fact] public void RenamingAYearlyReminderChangesItsMarkerWithoutChangingTheCount()
    {
        var store = Store();
        var yearly = Rule();
        yearly.Frequency = Frequency.Yearly;
        store.QueueSave(yearly);
        var calendar = new CalendarCache(store);
        CalendarEntry Entry() => calendar.Month(yearly.StartDate).Single(d => d.Day.Date == yearly.StartDate);
        var before = Entry();
        Assert.Null(before.SpecialOccasion);
        var edit = store.GetReminder(yearly.Id)!.Reminder;
        edit.Title = "相识纪念日";
        store.QueueSave(edit);
        var after = Entry();
        Assert.Equal(before.Reminders.Count, after.Reminders.Count);
        Assert.Equal(yearly.Id, after.SpecialOccasion?.Id);
        store.QueueDelete(yearly.Id);
        Assert.Null(Entry().SpecialOccasion);
    }

    [Fact] public void OfflineEditsReplayInOrderAndOnlyTheAcknowledgedEditIsRemoved()
    {
        var s=Store();var r=Rule();s.QueueSave(r);var a=Assert.Single(s.Outbox());
        r=s.GetReminder(r.Id)!.Reminder;r.Title="第二次编辑";s.QueueSave(r);
        var ops=s.Outbox();Assert.Equal(new long[]{0,1},ops.Select(x=>x.BaseVersion));
        var server=Wire.Read<Reminder>(a.Payload);server.Version=1;s.Complete(a,Wire.Json(server));
        Assert.Equal("第二次编辑",s.GetReminder(r.Id)!.Reminder.Title);Assert.True(s.GetReminder(r.Id)!.Pending);
        var b=Assert.Single(s.Outbox());server=Wire.Read<Reminder>(b.Payload);server.Version=2;s.Complete(b,Wire.Json(server));
        Assert.False(s.GetReminder(r.Id)!.Pending);Assert.Empty(s.Outbox());
        var persisted=Store();Assert.Equal(2,persisted.GetReminder(r.Id)!.Reminder.Version);
        persisted.QueueDelete(r.Id,new DateOnly(2026,10,22));Assert.Contains(new DateOnly(2026,10,22),persisted.GetReminder(r.Id)!.Reminder.ExcludedDates);
        Assert.Equal(2,Assert.Single(persisted.Outbox()).BaseVersion);
    }
    [Fact] public void ConflictPreservesBothVersionsAndRemoteDeleteRequiresANewIdentity()
    {
        var s=Store();var r=Rule();r.Version=1;s.ApplySync(new(){Cursor=1,Changes=[Change(r,1)]});
        r.Title="本机编辑";s.QueueSave(r);var remote=Wire.Copy(r);remote.Title="另一设备编辑";remote.Version=2;
        s.ApplySync(new(){Cursor=2,Changes=[Change(remote,2)]});
        var conflict=s.GetReminder(r.Id)!;Assert.Equal("本机编辑",conflict.Reminder.Title);Assert.Equal("另一设备编辑",conflict.Conflict!.Title);Assert.Empty(s.Outbox());
        s.Resolve(r.Id,true);Assert.Equal(2,Assert.Single(s.Outbox()).BaseVersion);
        remote.Version=3;remote.DeletedAt=123;s.Conflict(Assert.Single(s.Outbox()),remote);s.Resolve(r.Id,true);
        Assert.NotNull(s.GetReminder(r.Id)!.Reminder.DeletedAt);
        var copy=Assert.Single(s.Reminders(),x=>x.Reminder.DeletedAt is null);Assert.NotEqual(r.Id,copy.Reminder.Id);Assert.Equal(0,Assert.Single(s.Outbox()).BaseVersion);
    }
    [Fact] public void UnsentNewReminderCanBeDeletedAndAnAttemptedCreateRetainsItsTombstone()
    {
        var s=Store();var a=Rule();s.QueueSave(a);var snapshot=Assert.Single(s.Outbox());s.QueueDelete(a.Id);Assert.Empty(s.Reminders());Assert.Empty(s.Outbox());Assert.False(s.Attempt(snapshot));
        var b=Rule();s.QueueSave(b);s.Attempt(Assert.Single(s.Outbox()));s.QueueDelete(b.Id);
        Assert.NotNull(s.GetReminder(b.Id)!.Reminder.DeletedAt);Assert.Equal(new[]{"POST","DELETE"},s.Outbox().Select(x=>x.Method));
    }
    [Fact] public void HolidaysOverrideWeekendAndSnoozeUsesClickTimeAcrossOfflineRetries()
    {
        var s=Store();s.SaveHolidays(new(){Known=true,Year=2026,Days=[new(new(2026,10,10),"国庆节",false),new(new(2026,10,1),"国庆节",true)]});
        var cal=new CalendarCache(s);Assert.False(cal.Day(new(2026,10,10)).IsRestDay);Assert.True(cal.Day(new(2026,10,1)).IsRestDay);Assert.False(cal.Day(new(2027,6,1)).DataKnown);
        var r=Rule();s.QueueSave(r);var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var d=new Delivery("test","occ",r.Id,r.Title,now,now+300,0,"scheduled");s.QueueAction(d,r.Routing.DeviceIds[0],"snooze");s.QueueAction(d,r.Routing.DeviceIds[0],"snooze");
        var op=Assert.Single(s.Outbox(),x=>x.Kind=="action");var action=Wire.Read<AlarmAction>(op.Payload);var next=Assert.Single(s.ServerDeliveries());
        Assert.Equal(action.ActedAt+600,next.DueAt);Assert.Equal(1,next.Sequence);Assert.Equal("handled",s.Notification(d.Id)!.State);
    }
    [Fact] public void PlannerDoesNotResurrectAnAcknowledgedDeliveryAndRollsBeyondTheServerHorizon()
    {
        var s=Store();var r=Rule();r.Version=1;var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        r.StartDate=DateOnly.FromDateTime(DateTime.Today.AddDays(1));
        s.ApplySync(new(){Cursor=1,ServerTime=now,Changes=[Change(r,1)]});
        var planner=new AlarmPlanner(s,new(s),r.Routing.DeviceIds[0]);Assert.Empty(planner.Desired(now));
        // After a long offline period, locally evaluated future dates are no
        // longer covered by the server's last 31-day schedule snapshot.
        Assert.NotEmpty(planner.Desired(now+35*86400));
        r=s.GetReminder(r.Id)!.Reminder;r.Title="离线编辑";s.QueueSave(r);var planned=planner.Desired(now);Assert.NotEmpty(planned);
        s.MarkNotification(planned[0],"cancelled");Assert.Contains(planner.Desired(now),d=>d.Id==planned[0].Id);
        s.QueueDelete(r.Id);Assert.Empty(planner.Desired(now));
    }
    [Fact] public void ConcurrentDeletesDoNotCreateANewReminderWhenKeepingTheLocalDeletion()
    {
        var s=Store();var r=Rule();r.Version=1;s.ApplySync(new(){Cursor=1,Changes=[Change(r,1)]});s.QueueDelete(r.Id);
        var remote=Wire.Copy(r);remote.DeletedAt=DateTimeOffset.UtcNow.ToUnixTimeSeconds();remote.Version=2;s.Conflict(Assert.Single(s.Outbox()),remote);s.Resolve(r.Id,true);
        Assert.Empty(s.Outbox());Assert.NotNull(Assert.Single(s.Reminders()).Reminder.DeletedAt);
    }
    [Fact] public void DefinitivelyRejectedOfflineEditsCanBeCorrectedWithoutAnUnsendableVersionChain()
    {
        var s=Store();var r=Rule();r.Version=1;s.ApplySync(new(){Cursor=1,Changes=[Change(r,1)]});
        r.Title="无效设备的离线编辑";s.QueueSave(r);var rejected=Assert.Single(s.Outbox());s.Attempt(rejected);s.Reject(rejected,"目标设备已撤销");
        Assert.Empty(s.Outbox());r=s.GetReminder(r.Id)!.Reminder;r.Title="已重新选择设备";s.QueueSave(r);
        var corrected=Assert.Single(s.Outbox());Assert.Equal(1,corrected.BaseVersion);Assert.Equal(2,s.GetReminder(r.Id)!.Reminder.Version);Assert.Null(s.Setting("rejected:"+r.Id));
    }
    [Fact] public void RejectedNewReminderCanBeCorrectedOrDeletedBeforeItExistsOnTheServer()
    {
        var s=Store();var r=Rule();s.QueueSave(r);var rejected=Assert.Single(s.Outbox());s.Attempt(rejected);s.Reject(rejected,"设备无效");
        r=s.GetReminder(r.Id)!.Reminder;r.Title="重新提交";s.QueueSave(r);var next=Assert.Single(s.Outbox());Assert.Equal("POST",next.Method);Assert.Equal(0,next.BaseVersion);
        s.Attempt(next);s.Reject(next,"设备仍无效");s.QueueDelete(r.Id);Assert.Empty(s.Outbox());Assert.Empty(s.Reminders());
    }
    public void Dispose(){Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();if(Directory.Exists(dir))Directory.Delete(dir,true);}
}
