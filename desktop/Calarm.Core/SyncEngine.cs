namespace Calarm.Core;

public sealed class SyncEngine(ApiClient api,LocalStore store) : IDisposable
{
    private readonly SemaphoreSlim syncGate=new(1,1),signal=new(0,1);
    private readonly CancellationTokenSource stop=new();
    private DateOnly month=DateOnly.FromDateTime(DateTime.Today);
    private bool refreshCalendar=true;
    private DateTimeOffset lastCalendar=DateTimeOffset.MinValue;
    private Task? pump,events;
    public event Action? Changed;
    public string Status {get;private set;}=store.LocalOnly?"仅本机 · 提醒保存在此电脑":"正在连接…";
    public bool Online {get;private set;}
    public void Start()
    {
        if(store.LocalOnly)return;
        pump=PumpAsync(stop.Token);
        if(api.Session is not null)events=EventsAsync(stop.Token);
    }
    public void Request(bool calendar=false) {if(store.LocalOnly)return;if(calendar)refreshCalendar=true;try {if(signal.CurrentCount==0)signal.Release();}catch(ObjectDisposedException) {}}
    public void SelectMonth(DateOnly value) {month=value;Request(true);}
    public async Task SyncAsync(CancellationToken ct=default)
    {
        if(store.LocalOnly || !await syncGate.WaitAsync(0,ct))return;
        try
        {
            if(api.Session is null)
            {
                await RefreshCalendarAsync(ct);
                Online=true;Status="日历已更新 · 提醒仅保存在本机";return;
            }
            var blocked=new HashSet<string>();string? rejected=null;
            foreach(var op in store.Outbox())
            {
                if(blocked.Contains(op.EntityId))continue;
                if(!store.Attempt(op))continue;
                try {var result=await api.SendAsync(op.Method,op.Path,op.Payload,op.Id,op.BaseVersion,ct);store.Complete(op,result);}
                catch(ApiException e) when(e.Status==409 && op.Kind=="reminder" && e.Details is {} remote)
                {store.Conflict(op,Wire.Read<Reminder>(remote.GetRawText()));blocked.Add(op.EntityId);}
                catch(ApiException e) when(e.Status==404 && op.Kind=="action")
                {store.Complete(op,"{}");}
                catch(ApiException e) when(e.Status is 400 or 404 or 422)
                {if(op.Kind=="reminder")store.Reject(op,e.Message);rejected=e.Message;blocked.Add(op.EntityId);}
            }
            SyncResponse response;
            do
            {
                response=await api.GetAsync<SyncResponse>($"v1/sync?cursor={store.Cursor}",ct);
                // Applying a delivery snapshot can involve hundreds of SQLite writes.
                // Keep the sync gate until the transaction finishes, off the XAML thread.
                await Task.Run(() => store.ApplySync(response), ct);
            }while(response.HasMore);
            var cached=store.Holidays().ToDictionary(y=>y.Year);
            foreach(var version in response.HolidayVersions)
                if(!cached.TryGetValue(version.Year,out var year)||year.Version!=version.Version)
                    store.SaveHolidays(await api.GetPublicAsync<HolidayYear>($"v1/holidays/{version.Year}",ct));
            await RefreshCalendarAsync(ct);
            Online=true;Status=rejected is null?(store.PendingCount==0?"已同步":"部分待同步更改需要处理"):"有待同步更改："+rejected;
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested) { }
        catch(Exception e) when(e is HttpRequestException or TaskCanceledException or ApiException)
        {Online=false;Status=e is ApiException?e.Message:api.Session is null?"离线 · 使用本机日历缓存":"离线 · 更改保存在此电脑，联网后自动同步";}
        finally {syncGate.Release();Changed?.Invoke();}
    }
    private async Task RefreshCalendarAsync(CancellationToken ct)
    {
        if(!refreshCalendar&&DateTimeOffset.UtcNow-lastCalendar<=TimeSpan.FromMinutes(15))return;
        var selected=month;var first=Recurrence.GridStart(selected);var last=first.AddDays(41);
        var days=await api.GetPublicAsync<CalendarResponse>($"v1/calendar?from={first:yyyy-MM-dd}&to={last:yyyy-MM-dd}",ct);
        store.SaveCalendar(days.Days);Changed?.Invoke();
        var years=Enumerable.Range(first.Year,last.Year-first.Year+1).ToHashSet();
        var today=DateOnly.FromDateTime(DateTime.Today);
        if(selected.Year!=today.Year||selected.Month!=today.Month)
        {
            first=Recurrence.GridStart(today);last=first.AddDays(69);
            store.SaveCalendar((await api.GetPublicAsync<CalendarResponse>($"v1/calendar?from={first:yyyy-MM-dd}&to={last:yyyy-MM-dd}",ct)).Days);
            years.UnionWith(Enumerable.Range(first.Year,last.Year-first.Year+1));
        }
        // Next year's published arrangement can include dates in December.
        if(selected.Month==12)years.Add(selected.Year+1);
        if(today.Month==12)years.Add(today.Year+1);
        foreach(var year in years.OrderBy(y=>y==selected.Year?0:1).ThenBy(y=>y))
            store.SaveHolidays(await api.GetPublicAsync<HolidayYear>($"v1/holidays/{year}",ct));
        lastCalendar=DateTimeOffset.UtcNow;refreshCalendar=month!=selected;
    }
    private async Task PumpAsync(CancellationToken ct)
    {
        try {while(!ct.IsCancellationRequested){await SyncAsync(ct);await signal.WaitAsync(TimeSpan.FromSeconds(10),ct);}}
        catch(OperationCanceledException)when(ct.IsCancellationRequested) { }
    }
    private async Task EventsAsync(CancellationToken ct)
    {
        while(!ct.IsCancellationRequested)
        {
            try {if(api.Session is not null)await api.ListenAsync(type=>{if(type!="ping")Request(type=="calendar");},ct);}
            catch(Exception e) when(e is HttpRequestException or TaskCanceledException or ApiException or IOException) { }
            try {await Task.Delay(TimeSpan.FromSeconds(3),ct);}catch(OperationCanceledException) {break;}
        }
    }
    public void Dispose(){stop.Cancel();/* In-flight work observes cancellation before the gates are collected. */}
}
