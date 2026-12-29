using Calarm.Core;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace Calarm.Windows;

// A non-interactive diagnostics command used by ops/verify-notifications.ps1.
// Its unique tag/group ensures that it never alters the user's reminders.
internal static class NotificationProbe
{
    public static void Run(string mode)
    {
        Directory.CreateDirectory(Preferences.Root);var notifier=ToastNotificationManager.CreateToastNotifier();
        const string tag="calarm-probe",group="diagnostics";
        var old=notifier.GetScheduledToastNotifications().Where(n=>n.Tag==tag&&n.Group==group).ToList();
        if(mode=="add")
        {
            foreach(var n in old)notifier.RemoveFromSchedule(n);
            var due=DateTimeOffset.Now.AddMinutes(30).ToUnixTimeSeconds();
            var doc=NativeAlarms.Payload(new Delivery(Wire.ShortHash("calarm-native-probe"),"diagnostics","diagnostics","Calarm 通知排程验证",due,due+300,0,"initial"));
            notifier.AddToSchedule(new ScheduledToastNotification(doc,DateTimeOffset.FromUnixTimeSeconds(due)){Tag=tag,Group=group,ExpirationTime=DateTimeOffset.FromUnixTimeSeconds(due+300)});
            var count=notifier.GetScheduledToastNotifications().Count(n=>n.Tag==tag&&n.Group==group);
            File.WriteAllText(Path.Combine(Preferences.Root,"notification-probe-add.json"),Wire.Json(new{passed=count==1,scheduled=count,setting=notifier.Setting.ToString(),process=Environment.ProcessId}));
        }
        else if(mode=="verify")
        {
            foreach(var n in old)notifier.RemoveFromSchedule(n);
            File.WriteAllText(Path.Combine(Preferences.Root,"notification-probe-verify.json"),Wire.Json(new{passed=old.Count==1,persistedAcrossProcessExit=old.Count==1,removed=old.Count,process=Environment.ProcessId}));
        }
        else throw new ArgumentException("Expected add or verify");
    }
}
