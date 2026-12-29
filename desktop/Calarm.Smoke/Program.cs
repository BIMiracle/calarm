using System.Security.Cryptography;
using System.Text;
using Calarm.Core;

if(args.Length<2)throw new ArgumentException("Usage: Calarm.Smoke <https-api-base> <DPAPI-invite-file> [--prepare-ui]");
var uri=new Uri(args[0]);var invite=Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(args[1]),null,DataProtectionScope.CurrentUser));
var username="calarm-qa-"+Guid.NewGuid().ToString("N")[..10];
var password=Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
var device=Guid.NewGuid().ToString();var backup1=Guid.NewGuid().ToString();var backup2=Guid.NewGuid().ToString();
using var primary=new ApiClient(uri,null,_=>{});using var b1=new ApiClient(uri,null,_=>{});using var b2=new ApiClient(uri,null,_=>{});
var session=await primary.AuthenticateAsync(new(username,password,device,"联调主设备（临时）",invite),true);
await b1.AuthenticateAsync(new(username,password,backup1,"联调备用设备 A"),false);await b2.AuthenticateAsync(new(username,password,backup2,"联调备用设备 B"),false);password="";invite="";
var root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Packages","Calarm.Desktop_f8nxpv0fjx888","LocalState");
var path=Path.Combine(root,"accounts",Wire.Hash(uri.AbsoluteUri.TrimEnd('/')+"/|"+username),"cache.sqlite3");
var store=new LocalStore(path);using var sync=new SyncEngine(primary,store);
static void Check(bool ok,string name){if(!ok)throw new InvalidOperationException("FAILED: "+name);Console.WriteLine("PASS "+name);}
var holiday=await primary.GetAsync<HolidayYear>("v1/holidays/2026");store.SaveHolidays(holiday);
Check(holiday.Known&&holiday.Days.Any(d=>d.Date==new DateOnly(2026,10,10)&&!d.IsOffDay)&&holiday.Days.Any(d=>d.Date==new DateOnly(2026,10,1)&&d.IsOffDay),"2026 official rest and makeup data over HTTPS");
var calendar=await primary.GetAsync<CalendarResponse>("v1/calendar?from=2026-10-01&to=2026-11-08");store.SaveCalendar(calendar.Days);
Check(calendar.Days.Single(d=>d.Date==new DateOnly(2026,10,22)).LunarLabel=="十三"&&calendar.Days.Single(d=>d.Date==new DateOnly(2026,10,23)).SolarTerm=="霜降","lunar and solar terms over HTTPS");
var tomorrow=DateOnly.FromDateTime(DateTime.Today.AddDays(1));
Reminder NewRule(string title)=>new(){Title=title,StartDate=tomorrow,Frequency=Frequency.Daily,Timezone="Asia/Shanghai",Time="09:30",Routing=new(){DeviceIds=[device]}};
var r=NewRule("离线创建");store.QueueSave(r);r=store.GetReminder(r.Id)!.Reminder;r.Title="离线修改后同步";store.QueueSave(r);await sync.SyncAsync();
Check(store.PendingCount==0&&store.GetReminder(r.Id)!.Reminder.Version==2,"ordered offline writes, cursor sync and idempotency");
r=store.GetReminder(r.Id)!.Reminder;r.Title="本机离线版本";store.QueueSave(r);
var theirs=Wire.Copy(r);theirs.Title="另一设备的版本";
await b1.SendAsync("PUT","v1/reminders/"+r.Id,Wire.Json(theirs),Guid.NewGuid().ToString(),2);await sync.SyncAsync();
Check(store.GetReminder(r.Id)!.Conflict?.Title==theirs.Title&&store.GetReminder(r.Id)!.Reminder.Title=="本机离线版本","two-device edit conflict preserves both contents");
store.Resolve(r.Id,true);await sync.SyncAsync();Check(store.GetReminder(r.Id)!.Reminder.Version==4&&store.PendingCount==0,"explicit conflict resolution uses current version");
r=store.GetReminder(r.Id)!.Reminder;r.Title="删除前的离线修改";store.QueueSave(r);
await b1.SendAsync("DELETE","v1/reminders/"+r.Id,null,Guid.NewGuid().ToString(),4);await sync.SyncAsync();store.Resolve(r.Id,false);
Check(store.GetReminder(r.Id)!.Reminder.DeletedAt is not null,"remote deletion is not resurrected by an old device");
var due=DateTimeOffset.FromUnixTimeSeconds((DateTimeOffset.UtcNow.ToUnixTimeSeconds()/60+1)*60);
var local=TimeZoneInfo.ConvertTime(due,TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai"));
var alarm=NewRule("联调超时转交");alarm.Frequency=Frequency.Once;alarm.StartDate=DateOnly.FromDateTime(local.DateTime);alarm.Time=local.ToString("HH:mm");
alarm.Routing=new(){Mode=RouteMode.Primary,PrimaryDeviceId=device,BackupDeviceIds=[backup1,backup2],AckTimeoutSeconds=10};
await primary.SendAsync("POST","v1/reminders",Wire.Json(alarm),Guid.NewGuid().ToString());
var independent=Wire.Copy(alarm);independent.Id=Guid.NewGuid().ToString();independent.Title="联调独立设备";independent.Routing=new(){DeviceIds=[device,backup1]};
await primary.SendAsync("POST","v1/reminders",Wire.Json(independent),Guid.NewGuid().ToString());
using var eventsCancel=new CancellationTokenSource(TimeSpan.FromMinutes(2));var received=new List<string>();
var listen=Task.Run(async()=>{try{await b2.ListenAsync(x=>{lock(received)received.Add(x);},eventsCancel.Token);}catch(OperationCanceledException){} });
var wait=due.AddSeconds(12)-DateTimeOffset.UtcNow;if(wait>TimeSpan.Zero)await Task.Delay(wait);
var one=await b1.GetAsync<SyncResponse>("v1/sync?cursor=0");var two=await b2.GetAsync<SyncResponse>("v1/sync?cursor=0");
var occurrence=Recurrence.OccurrenceId(alarm,alarm.StartDate);
var fallback=one.Deliveries.Single(d=>d.OccurrenceId==occurrence);
Check(fallback.Kind=="fallback"&&two.Deliveries.Any(d=>d.OccurrenceId==occurrence&&d.Kind=="fallback"),"primary timeout fans out to all selected backups");
var action=new AlarmAction(Guid.NewGuid().ToString(),fallback.Id,"snooze",10,DateTimeOffset.UtcNow.ToUnixTimeSeconds());
string first;
try {first=await b1.SendAsync("POST",$"v1/occurrences/{occurrence}/actions",Wire.Json(action));}
catch(ApiException e)when(e.Status==422)
{
    using var diagnostic=new HttpClient();diagnostic.DefaultRequestHeaders.UserAgent.ParseAdd("Calarm/1.0");diagnostic.DefaultRequestHeaders.Authorization=new("Bearer",b1.Session!.AccessToken);
    using var response=await diagnostic.PostAsync(new Uri(uri,$"v1/occurrences/{occurrence}/actions"),new StringContent(Wire.Json(action),Encoding.UTF8,"application/json"));
    Console.WriteLine("Action contract error: "+await response.Content.ReadAsStringAsync());throw;
}
var replay=await b1.SendAsync("POST",$"v1/occurrences/{occurrence}/actions",Wire.Json(action));
Check(first==replay,"repeated alarm action has one effect");
one=await b1.GetAsync<SyncResponse>("v1/sync?cursor=0");two=await b2.GetAsync<SyncResponse>("v1/sync?cursor=0");
Check(one.Deliveries.Count(d=>d.OccurrenceId==occurrence)==1&&one.Deliveries.Single(d=>d.OccurrenceId==occurrence).Kind=="snooze"&&!two.Deliveries.Any(d=>d.OccurrenceId==occurrence),"snooze remains on actor and cancels other devices");
var independentOcc=Recurrence.OccurrenceId(independent,independent.StartDate);var p=await primary.GetAsync<SyncResponse>("v1/sync?cursor=0");
var pDelivery=p.Deliveries.Single(d=>d.OccurrenceId==independentOcc);
await primary.SendAsync("POST",$"v1/occurrences/{independentOcc}/actions",Wire.Json(new AlarmAction(Guid.NewGuid().ToString(),pDelivery.Id,"close",null,DateTimeOffset.UtcNow.ToUnixTimeSeconds())));
Check((await b1.GetAsync<SyncResponse>("v1/sync?cursor=0")).Deliveries.Any(d=>d.OccurrenceId==independentOcc),"device-specific acknowledgements remain independent");
eventsCancel.Cancel();try{await listen;}catch(TaskCanceledException){}Check(received.Contains("sync")&&received.Contains("alarm"),"SSE events traverse the existing HTTPS proxy");
foreach(var id in new[]{alarm.Id,independent.Id})await primary.SendAsync("DELETE","v1/reminders/"+id,null,Guid.NewGuid().ToString(),1);
var sample=NewRule("日历联调 · 工作日提醒");sample.Frequency=Frequency.Weekly;sample.Weekdays=[1,4];sample.SkipMode=SkipMode.RestDays;sample.Routing.DeviceIds=[device];store.QueueSave(sample);await sync.SyncAsync();
if(args.Contains("--prepare-ui"))
{
    var sessionFile=Path.Combine(root,"session.dpapi");if(File.Exists(sessionFile))throw new InvalidOperationException("Refusing to replace an existing user session");
    var prefsFile=Path.Combine(root,"preferences.json");var prefs=File.Exists(prefsFile)?Wire.Read<Dictionary<string,string>>(File.ReadAllText(prefsFile)):[];
    prefs["server"]=uri.AbsoluteUri.TrimEnd('/')+"/";prefs["device:"+Wire.Hash(prefs["server"]+"|"+username)]=device;
    File.WriteAllText(prefsFile,Wire.Json(prefs));File.WriteAllBytes(sessionFile,ProtectedData.Protect(Encoding.UTF8.GetBytes(Wire.Json(primary.Session)),Encoding.UTF8.GetBytes(prefs["server"]),DataProtectionScope.CurrentUser));
}
File.WriteAllText(Path.Combine(root,"smoke-result.json"),Wire.Json(new{passed=true,username,userId=session.UserId,deviceId=device,reminderId=sample.Id,createdAt=DateTimeOffset.UtcNow}));
Console.WriteLine("PASS production HTTPS integration complete; temporary QA account: "+username);
