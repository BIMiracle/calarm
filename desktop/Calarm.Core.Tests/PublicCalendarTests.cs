using System.Net;
using System.Text;
using Calarm.Core;
using Xunit;

namespace Calarm.Core.Tests;

public sealed class PublicCalendarTests : IDisposable
{
    private readonly string directory=Path.Combine(Path.GetTempPath(),"calarm-public-calendar-"+Guid.NewGuid());
    private LocalStore Store()=>new(Path.Combine(directory,"cache.sqlite3"));
    private static ApiClient Client(CalendarHandler handler,Session? session=null,Action<Session?>? save=null)
        =>new(new Uri("https://calendar.invalid/calarm-api/"),session,save??(_=>{}),handler);

    [Fact] public async Task GuestDownloadsOfficialHolidaysAndMakeupDaysWithoutAnAccount()
    {
        var handler=new CalendarHandler();using var api=Client(handler);var store=Store();using var sync=new SyncEngine(api,store);
        sync.SelectMonth(new(2026,10,1));await sync.SyncAsync();
        Assert.True(sync.Online);Assert.Null(api.Session);Assert.Equal(0,store.Cursor);Assert.Empty(store.Devices());Assert.Empty(store.Outbox());
        var calendar=new CalendarCache(Store());
        Assert.Equal("holiday",calendar.Day(new(2026,10,1)).DayKind);Assert.True(calendar.Day(new(2026,10,1)).IsRestDay);
        Assert.Equal("workday",calendar.Day(new(2026,10,10)).DayKind);Assert.False(calendar.Day(new(2026,10,10)).IsRestDay);
        Assert.True(calendar.Day(new(2026,10,10)).DataKnown);Assert.Equal("寒露",calendar.Day(new(2026,10,8)).SolarTerm);
        Assert.False(calendar.Day(new(2027,6,1)).DataKnown);
        Assert.Contains(handler.Paths,p=>p.EndsWith("/v1/holidays/2026"));
    }

    [Fact] public async Task GuestRetainsValidCalendarCacheWhenNetworkFailsOrYearIsUnknown()
    {
        var handler=new CalendarHandler();using var api=Client(handler);var store=Store();using var sync=new SyncEngine(api,store);
        sync.SelectMonth(new(2026,10,1));await sync.SyncAsync();
        handler.Offline=true;sync.Request(true);await sync.SyncAsync();
        Assert.False(sync.Online);Assert.Contains("本机日历缓存",sync.Status);
        Assert.True(new CalendarCache(Store()).Day(new(2026,10,1)).DataKnown);
        handler.Offline=false;handler.Known=false;sync.Request(true);await sync.SyncAsync();
        Assert.True(sync.Online);Assert.False(new CalendarCache(Store()).Day(new(2026,10,10)).IsRestDay);
        Assert.True(new CalendarCache(Store()).Day(new(2026,10,10)).DataKnown);
        Assert.Equal("official-v1",Assert.Single(store.Holidays()).Version);
    }

    [Fact] public async Task GuestRefreshReplacesAnExistingHolidaySnapshot()
    {
        var handler=new CalendarHandler();using var api=Client(handler);var store=Store();using var sync=new SyncEngine(api,store);
        sync.SelectMonth(new(2026,10,1));await sync.SyncAsync();
        handler.Version="official-v2";handler.MakeupIsOffDay=true;sync.Request(true);await sync.SyncAsync();
        Assert.True(sync.Online);Assert.Equal("official-v2",Assert.Single(store.Holidays()).Version);
        Assert.True(new CalendarCache(Store()).Day(new(2026,10,10)).IsRestDay);
    }

    [Fact] public async Task PublicReadDoesNotRefreshOrTransmitAnExpiredSession()
    {
        var handler=new CalendarHandler();var saved=false;
        var session=new Session("private-access","private-refresh",0,"user","name","device");
        using var api=Client(handler,session,_=>saved=true);
        Assert.True((await api.GetPublicAsync<HolidayYear>("v1/holidays/2026")).Known);
        Assert.Same(session,api.Session);Assert.False(saved);Assert.Single(handler.Paths);
    }

    private sealed class CalendarHandler : HttpMessageHandler
    {
        public bool Offline,MakeupIsOffDay;
        public bool Known=true;
        public string Version="official-v1";
        public List<string> Paths {get;}=[];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)
        {
            Assert.Null(request.Headers.Authorization);Assert.Equal(HttpMethod.Get,request.Method);
            var path=request.RequestUri!.AbsolutePath;Paths.Add(path);
            if(Offline)throw new HttpRequestException("test network is offline");
            string payload;
            if(path.EndsWith("/v1/calendar"))
                payload=Wire.Json(new CalendarResponse([
                    new(){Date=new(2026,10,8),LunarLabel="廿八",SolarTerm="寒露",DataKnown=Known,Source="public-calendar"}
                ],DateTimeOffset.UtcNow.ToUnixTimeSeconds(),null));
            else if(path.Contains("/v1/holidays/"))
            {
                var year=int.Parse(path.Split('/')[^1]);
                payload=Wire.Json(new HolidayYear{Known=Known&&year==2026,Year=year,Version=Version,Source="official-test-source",
                    Days=Known&&year==2026?[new(new(2026,10,1),"国庆节",true),new(new(2026,10,10),"国庆节",MakeupIsOffDay)]:[]});
            }
            else throw new InvalidOperationException("Guest must not request a private endpoint: "+path);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(payload,Encoding.UTF8,"application/json")});
        }
    }
    public void Dispose(){Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();if(Directory.Exists(directory))Directory.Delete(directory,true);}
}
