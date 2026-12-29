namespace Calarm.Core;

public sealed class AlarmPlanner(LocalStore store,CalendarCache calendar,string device)
{
    public List<Delivery> Desired(long now)
    {
        var rules=store.Reminders().ToDictionary(x=>x.Reminder.Id);
        var desired=new Dictionary<string,Delivery>();
        var restDays=new Dictionary<DateOnly,bool>();
        var lastSync=long.TryParse(store.Setting("lastSync"),out var synced)?synced:0;
        foreach(var local in rules.Values.Where(x=>x.Reminder.DeletedAt is null && x.Reminder.Routing.IsInitialTarget(device)))
        {
            var r=local.Reminder;var zone=TimeZoneInfo.FindSystemTimeZoneById(r.Timezone);
            var today=DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(now),zone).DateTime);
            var serverHorizon=lastSync>0?DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(lastSync),zone).DateTime).AddDays(30):DateOnly.MinValue;
            for(var date=today;date<=today.AddDays(30);date=date.AddDays(1))
            {
                // Within a synchronized horizon, missing deliveries may have
                // been acknowledged on another device. Beyond it, keep rolling
                // offline rules forward while the tray process is running.
                if(!local.Pending&&date<=serverHorizon)continue;
                var rest=false;
                if(r.SkipMode!=SkipMode.None && !restDays.TryGetValue(date,out rest))
                    restDays[date]=rest=calendar.Day(date).IsRestDay;
                if(!Recurrence.Matches(r,date,rest)||Recurrence.DueAt(r,date) is not {} due)continue;
                var occurrence=Recurrence.OccurrenceId(r,date);var id=Delivery.MakeId(occurrence,device,0);
                // Keep an already scheduled alarm visible while its buttons are still usable.
                if(due<=now && (due+300<=now || store.Notification(id)?.State is not ("scheduled" or "shown")))continue;
                desired[id]=new Delivery(id,occurrence,r.Id,Recurrence.OccurrenceTitle(r,date),due,due+300,0,"scheduled");
            }
        }
        foreach(var delivery in store.ServerDeliveries())
        {
            if(!rules.TryGetValue(delivery.ReminderId,out var rule)||rule.Reminder.DeletedAt is not null)continue;
            if(rule.Pending&&delivery.Kind!="snooze")continue;
            if(rule.Reminder.ExcludedDates.Any(date=>Recurrence.OccurrenceId(rule.Reminder,date)==delivery.OccurrenceId))continue;
            desired[delivery.Id]=delivery;
        }
        foreach(var id in desired.Keys.ToArray())
        {
            var d=desired[id];var record=store.Notification(id);
            if(record?.State is "handled" or "missed" || (record?.State=="cancelled"&&d.DueAt<=now)) {desired.Remove(id);continue;}
            if(d.ExpiresAt<=now)
            {store.MarkNotification(d,record?.State=="shown"?"shown":"missed");desired.Remove(id);}
        }
        return desired.Values.OrderBy(d=>d.DueAt).Take(512).ToList();
    }
}
