using System.Net;
using System.Text;
using Calarm.Core;
using Xunit;

namespace Calarm.Core.Tests;

public sealed class LocalModeTests : IDisposable
{
    private const string Host = "https://calendar.example.org/api/";
    private readonly string root = Path.Combine(Path.GetTempPath(), "calarm-local-" + Guid.NewGuid());
    private LocalStore Local() => new(Path.Combine(root, "local", "reminders.sqlite3"), localOnly:true);
    private static Session Account() => new("mock-access", "mock-refresh", long.MaxValue, "id", "sample", Guid.NewGuid().ToString());
    private static Reminder Rule() => new()
    {
        Title="相识纪念日", StartDate=new(2020,6,7), Time="10:10", Timezone="Asia/Shanghai", Frequency=Frequency.Yearly
    };
    private static readonly DateOnly Anniversary=new(2028,6,7);
    private static readonly long Due=Recurrence.DueAt(Rule(),Anniversary)!.Value;

    [Fact] public void CleanInstallIsOfflineAndExistingUrlsSurviveUpgradeAndDisconnect()
    {
        var values=new Dictionary<string,string>();
        Assert.Equal(new ServerSettings("http://127.0.0.1:39361/",false),ServerSettings.Read(values));
        values["server"]=Host;
        Assert.Equal(new ServerSettings(Host,true),ServerSettings.Read(values));
        values["serverEnabled"]="false";
        Assert.Equal(new ServerSettings(Host,false),ServerSettings.Read(values));
        values["server"]="not a URL";
        values["serverEnabled"]="true";
        Assert.Equal(new ServerSettings(ServerSettings.Loopback,false),ServerSettings.Read(values));
    }

    [Fact] public async Task OfflineStartupMonthSelectionAndManualRefreshMakeNoRequests()
    {
        var store=Local();
        store.QueueSave(Rule());
        var handler=new Probe();
        using var api=new ApiClient(new Uri(ServerSettings.Loopback),null,_=>{},handler);
        using var sync=new SyncEngine(api,store);
        sync.Start();sync.SelectMonth(Anniversary);sync.Request(true);
        await sync.SyncAsync();
        Assert.Empty(handler.Requests);
        Assert.Contains("仅本机",sync.Status);
        Assert.Equal(0,store.PendingCount);
        Assert.Throws<InvalidOperationException>(()=>store.ApplySync(new SyncResponse()));
    }

    [Fact] public void OfflineCalendarAndAlarmsSurviveRestartAndEditingWithoutAnOutbox()
    {
        var store=Local();
        var rule=Rule();
        store.QueueSave(rule);
        var reopened=Local();
        var current=new ReminderWorkspace(root,reopened,null,null);
        var entry=current.Calendar.Month(Anniversary).Single(x=>x.Day.Date==Anniversary);
        Assert.NotEmpty(entry.Day.LunarLabel);
        Assert.NotNull(entry.SpecialOccasion);
        var local=Assert.Single(reopened.Reminders());
        Assert.Equal(store.LocalDeviceId,reopened.LocalDeviceId);
        Assert.Equal(reopened.LocalDeviceId,Assert.Single(local.Reminder.Routing.DeviceIds));
        Assert.True(local.LocalOnly);Assert.False(local.Pending);
        var alarm=Assert.Single(current.Plan(Due-30));
        Assert.Equal("相识纪念日 · 8 周年",alarm.Delivery.Title);
        Assert.Same(reopened,alarm.Store);
        local.Reminder.Title="朋友生日";reopened.QueueSave(local.Reminder);
        Assert.Equal("朋友生日",Assert.Single(current.Plan(Due-30)).Delivery.Title);
        Assert.Throws<InvalidOperationException>(()=>reopened.QueueSave(local.Reminder));
        reopened.QueueDelete(rule.Id,Anniversary);
        Assert.Empty(current.Plan(Due-30));
        Assert.Single(current.Plan(Recurrence.DueAt(rule,Anniversary.AddYears(1))!.Value-30));
        reopened.QueueDelete(rule.Id);
        Assert.Empty(Local().Reminders());Assert.Empty(reopened.Outbox());
    }

    [Fact] public void LocalAlarmStaysActionableAndCanSnoozeTwiceThenCloseWhileSignedIn()
    {
        var local=Local();local.QueueSave(Rule());
        var workspace=new ReminderWorkspace(root,local,Host,Account());
        var d=Assert.Single(workspace.Plan(Due-20)).Delivery;
        local.MarkNotification(d,"scheduled");
        Assert.Equal(d.Id,Assert.Single(workspace.Plan(Due+10)).Delivery.Id);
        Assert.Same(local,workspace.FindAlarm(d.Id)!.Value.Store);
        local.QueueAction(d,workspace.DeviceId,"snooze",10);
        local.QueueAction(d,workspace.DeviceId,"snooze",10);
        var first=Assert.Single(local.ServerDeliveries());
        Assert.Equal(Delivery.MakeId(d.OccurrenceId,local.LocalDeviceId!,1),first.Id);
        local.QueueAction(first,workspace.DeviceId,"snooze",5);
        var second=Assert.Single(Local().ServerDeliveries());
        Assert.Equal(2,second.Sequence);
        Assert.Contains(workspace.Plan(second.DueAt-5),item=>item.Delivery.Id==second.Id);
        local.QueueAction(second,workspace.DeviceId,"close");
        Assert.Empty(Local().ServerDeliveries());
        Assert.Empty(local.Outbox());Assert.Empty(workspace.Current.Outbox());
    }

    [Fact] public void LoginServerSwitchAndSignOutKeepLocalAndAccountDataSeparate()
    {
        var local=Local();local.QueueSave(Rule());
        var account=Account();
        var loggedIn=new ReminderWorkspace(root,local,Host,account);
        var cloud=Rule();cloud.Title="账号提醒";cloud.Routing.DeviceIds=[account.DeviceId];
        loggedIn.ReminderStore(false).QueueSave(cloud);
        Assert.Equal(2,loggedIn.Calendar.Month(Anniversary).Single(x=>x.Day.Date==Anniversary).Reminders.Count);
        Assert.Equal(2,loggedIn.Plan(Due-30).Count);
        Assert.Same(local,loggedIn.ReminderStore(true));
        Assert.Equal(cloud.Id,Assert.Single(loggedIn.Current.Outbox()).EntityId);
        foreach(var other in new[]{
            new ReminderWorkspace(root,local,Host,null),
            new ReminderWorkspace(root,local,null,null),
            new ReminderWorkspace(root,local,"https://another.example.org/",account),
            new ReminderWorkspace(root,local,Host,account with {Username="other"})
        })
        {
            Assert.True(Assert.Single(other.Calendar.Reminders()).LocalOnly);
            Assert.Same(local,Assert.Single(other.Plan(Due-30)).Store);
            Assert.Empty(other.Current.Outbox());
            if(!other.SignedIn)Assert.Same(local,other.ReminderStore(false));
        }
        var back=new ReminderWorkspace(root,Local(),Host,account);
        Assert.Equal(cloud.Id,Assert.Single(back.Current.Outbox()).EntityId);
        Assert.Empty(back.Local.Outbox());
    }

    [Fact] public async Task ServerCheckUsesOnlyPublicHealthOnTheSuppliedPath()
    {
        var handler=new Probe();
        using var api=new ApiClient(ApiClient.ServerAddress(Host.TrimEnd('/')),null,_=>{},handler);
        await api.CheckServerAsync();
        Assert.Equal(Host+"health",Assert.Single(handler.Requests));
        handler.Response="{\"status\":\"ok\"}";
        await Assert.ThrowsAsync<InvalidOperationException>(()=>api.CheckServerAsync());
        Assert.Equal("http://[::1]:39361/",ApiClient.ServerAddress("http://[::1]:39361").AbsoluteUri);
    }

    [Theory]
    [InlineData("http://example.org/")]
    [InlineData("https://user@example.org")]
    [InlineData("https://example.org/?key=test")]
    [InlineData("https://example.org/#info")]
    [InlineData("file:///calendar")]
    public void InvalidAddressesAreRejectedBeforeConnection(string address)
        => Assert.Throws<ArgumentException>(()=>ApiClient.ServerAddress(address));

    private sealed class Probe : HttpMessageHandler
    {
        public List<string> Requests { get; }=[];
        public string Response { get; set; }="{\"status\":\"ok\",\"serverTime\":123}";
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            Assert.Null(request.Headers.Authorization);
            Requests.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(Response,Encoding.UTF8,"application/json")});
        }
    }
    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if(Directory.Exists(root))Directory.Delete(root,true);
    }
}
