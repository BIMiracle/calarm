using Calarm.Core;

namespace Calarm.Windows;

public sealed class AppServices : IDisposable
{
    public Preferences Preferences {get;}=new();
    public ApiClient Api {get;private set;}
    private readonly LocalStore local;
    public ReminderWorkspace Workspace {get;private set;}
    public LocalStore Store => Workspace.Current;
    public CalendarCache Calendar => Workspace.Calendar;
    public SyncEngine Sync {get;private set;}
    public NativeAlarms Alarms {get;}=new();
    public string DeviceId=>Workspace.DeviceId;
    public event Action? Changed;
    public AppServices()
    {
        local=new(Path.Combine(Preferences.Root,"local","reminders.sqlite3"),localOnly:true);
        var session=Preferences.ServerEnabled?Preferences.LoadSession():null;
        Api=CreateApi(Preferences.Server,session);
        Workspace=new(Preferences.Root,local,Preferences.ServerEnabled?Preferences.Server:null,session);
        Sync=new(Api,Store);Attach();
    }
    private ApiClient CreateApi(string url,Session? session)
    {
        ApiClient? candidate=null;candidate=new(ApiClient.ServerAddress(url),session,value=>{if(ReferenceEquals(Api,candidate))Preferences.SaveSession(value);});return candidate;
    }
    private void Attach()
    {
        var active=Sync;
        active.Changed+=()=>{if(active==Sync)Changed?.Invoke();};
        Api.SessionRevoked+=()=>{if(active==Sync){active.Dispose();Changed?.Invoke();}};
    }
    private void Switch(ApiClient candidate,bool enabled)
    {
        var server=candidate.BaseUri.AbsoluteUri;
        var next=new ReminderWorkspace(Preferences.Root,local,enabled?server:null,candidate.Session);
        if(Workspace.SignedIn)Alarms.ClearAccountHistory(Store);
        Sync.Dispose();
        var previous=Api;
        Api=candidate;
        previous.Dispose();
        Preferences.SetServer(server,enabled);
        Preferences.SaveSession(candidate.Session);
        Workspace=next;
        Sync=new(Api,Store);Attach();Start();Changed?.Invoke();
    }
    public void Start()=>Sync.Start();
    public async Task AuthenticateAsync(string username,string password,string device,string invite,bool register)
    {
        if(!Preferences.ServerEnabled)throw new InvalidOperationException("请先在设置中连接服务器。");
        var candidate=CreateApi(Preferences.Server,null);
        try
        {
            await candidate.AuthenticateAsync(new(username,password,Preferences.Device(username),device,register?invite:null),register);
            Switch(candidate,true);
        }
        catch {if(!ReferenceEquals(Api,candidate))candidate.Dispose();throw;}
    }
    public void SignOut(bool disconnect=false) => Switch(CreateApi(Preferences.Server,null),!disconnect);
    public async Task ConnectAsync(string value,CancellationToken ct)
    {
        var previous=Api;
        var candidate=CreateApi(value,null);
        try
        {
            await candidate.CheckServerAsync(ct);
            ct.ThrowIfCancellationRequested();
            if(previous!=Api) return;
            if(Preferences.ServerEnabled && candidate.BaseUri==Api.BaseUri)Sync.Request(true);
            else Switch(candidate,true);
        }
        finally{if(candidate!=Api)candidate.Dispose();}
    }
    public void Dispose(){Sync.Dispose();Api.Dispose();}
}
