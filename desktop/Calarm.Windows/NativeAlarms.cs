using System.Security;
using Calarm.Core;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace Calarm.Windows;

public sealed class NativeAlarms
{
    private readonly ToastNotifier notifier=ToastNotificationManager.CreateToastNotifier();
    public string Status {get;private set;}="";
    private static string Tag(Delivery d)=>d.Id[..16];
    private static string Group(Delivery d)=>d.Id[16..32];
    private static string Escape(string value)=>SecurityElement.Escape(value)??"";
    internal static XmlDocument Payload(Delivery d)
    {
        var args=$"delivery={d.Id}";
        var doc=new XmlDocument();doc.LoadXml($"""
          <toast scenario="alarm" duration="long" launch="action=view&amp;{args}">
            <visual><binding template="ToastGeneric"><text>{Escape(d.Title)}</text><text>Calarm · {DateTimeOffset.FromUnixTimeSeconds(d.DueAt).ToLocalTime():HH:mm}</text></binding></visual>
            <audio src="ms-winsoundevent:Notification.Looping.Alarm" loop="true"/>
            <actions>
              <input id="snooze" type="selection" defaultInput="10"><selection id="5" content="5 分钟"/><selection id="10" content="10 分钟"/><selection id="15" content="15 分钟"/><selection id="30" content="30 分钟"/></input>
              <action content="稍后提醒" arguments="action=snooze&amp;{args}" activationType="background" hint-inputId="snooze"/>
              <action content="关闭" arguments="action=close&amp;{args}" activationType="background"/>
            </actions>
          </toast>
          """);return doc;
    }
    public void Reconcile(ReminderWorkspace workspace,long now)
    {
        var desired=workspace.Plan(now);
        var wanted=desired.ToDictionary(item=>item.Delivery.Id,item=>item.Delivery);
        var scheduled=notifier.GetScheduledToastNotifications();var existing=scheduled.ToDictionary(n=>n.Tag+n.Group);
        foreach(var n in scheduled)
            if(!wanted.TryGetValue(n.Tag+n.Group,out var d)||n.DeliveryTime.ToUnixTimeSeconds()!=d.DueAt)
            {
                notifier.RemoveFromSchedule(n);
                existing.Remove(n.Tag+n.Group);
            }
        foreach(var store in workspace.AlarmStores)
        foreach(var previous in store.NotificationLog().Where(n=>n.State is "scheduled" or "shown"))
            if(!wanted.ContainsKey(previous.Delivery.Id))
            {
                ToastNotificationManager.History.Remove(Tag(previous.Delivery),Group(previous.Delivery));
                store.MarkNotification(previous.Delivery,previous.Delivery.ExpiresAt<=now?"missed":"cancelled");
            }
        foreach(var (store,d) in desired)
        {
            var record=store.Notification(d.Id);
            if(d.DueAt>now+1)
            {
                if(existing.TryGetValue(d.Id,out var old))
                {
                    if(old.DeliveryTime.ToUnixTimeSeconds()==d.DueAt&&record?.Delivery.Title==d.Title)continue;
                    notifier.RemoveFromSchedule(old);
                }
                var n=new ScheduledToastNotification(Payload(d),DateTimeOffset.FromUnixTimeSeconds(d.DueAt)) {Tag=Tag(d),Group=Group(d),ExpirationTime=DateTimeOffset.FromUnixTimeSeconds(d.ExpiresAt)};
                notifier.AddToSchedule(n);store.MarkNotification(d,"scheduled");
            }
            else if(record is null)
            {
                var toast=new ToastNotification(Payload(d)){Tag=Tag(d),Group=Group(d),ExpirationTime=DateTimeOffset.FromUnixTimeSeconds(d.ExpiresAt)};
                notifier.Show(toast);store.MarkNotification(d,"shown");
            }
            else if(record.State=="scheduled")store.MarkNotification(d,"shown");
        }
        Status=notifier.Setting==NotificationSetting.Enabled?$"已排程 {notifier.GetScheduledToastNotifications().Count} 个系统提醒":"Windows 已关闭此应用的通知，请在系统设置中启用";
    }
    public void Remove(Delivery d)
    {
        foreach(var n in notifier.GetScheduledToastNotifications().Where(n=>n.Tag==Tag(d)&&n.Group==Group(d)))notifier.RemoveFromSchedule(n);
        ToastNotificationManager.History.Remove(Tag(d),Group(d));
    }
    public void ClearAccountHistory(LocalStore store)
    {
        if(store.LocalOnly)return;
        var active=store.NotificationLog().Where(n=>n.State is "scheduled" or "shown").Select(n=>n.Delivery).ToList();
        var ids=active.Select(d=>d.Id).ToHashSet();
        foreach(var n in notifier.GetScheduledToastNotifications())
            if(ids.Contains(n.Tag+n.Group))notifier.RemoveFromSchedule(n);
        foreach(var d in active)ToastNotificationManager.History.Remove(Tag(d),Group(d));
    }
}
