using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Calarm.Core;

public sealed class ApiException(int status,string message,JsonElement? details=null) : Exception(message)
{
    public int Status {get;}=status;
    public JsonElement? Details {get;}=details;
}

public sealed class ApiClient : IDisposable
{
    private readonly HttpClient http;
    private readonly SemaphoreSlim refreshGate=new(1,1);
    private readonly Action<Session?> saveSession;
    public Session? Session {get;private set;}
    public Uri BaseUri {get;}
    public event Action? SessionRevoked;
    public static Uri ServerAddress(string value)
    {
        if(!Uri.TryCreate(value.Trim(),UriKind.Absolute,out var uri) ||
            (uri.Scheme!="https" && !(uri.Scheme=="http" && uri.IsLoopback)) ||
            uri.UserInfo.Length!=0 || uri.Query.Length!=0 || uri.Fragment.Length!=0)
            throw new ArgumentException("请填写 HTTPS 地址或本机 HTTP 回环地址，不含账号、参数和片段。");
        return new Uri(uri.AbsoluteUri.TrimEnd('/')+"/");
    }
    public ApiClient(Uri baseUri,Session? session,Action<Session?> save,HttpMessageHandler? handler=null)
    {
        BaseUri=ServerAddress(baseUri.AbsoluteUri);Session=session;saveSession=save;
        http=handler is null?new HttpClient():new HttpClient(handler);
        http.BaseAddress=BaseUri;http.Timeout=TimeSpan.FromSeconds(30);http.DefaultRequestHeaders.UserAgent.ParseAdd("Calarm/1.0");
    }
    public async Task<Session> AuthenticateAsync(Credentials credentials,bool register,CancellationToken ct=default)
    {
        var text=await SendCoreAsync("POST",register?"v1/auth/register":"v1/auth/login",Wire.Json(credentials),null,null,ct,false);
        var session=Wire.Read<Session>(text);Session=session;saveSession(session);return session;
    }
    private async Task RefreshAsync(CancellationToken ct)
    {
        await refreshGate.WaitAsync(ct);
        try
        {
            var current=Session??throw new ApiException(401,"请登录账号");
            if(current.ExpiresAt>DateTimeOffset.UtcNow.ToUnixTimeSeconds()+60)return;
            try
            {
                var text=await SendCoreAsync("POST","v1/auth/refresh",Wire.Json(new{refreshToken=current.RefreshToken}),null,null,ct,false);
                var next=Wire.Read<Session>(text);Session=next;saveSession(next);
            }
            catch(ApiException e) when(e.Status==401) {Session=null;saveSession(null);SessionRevoked?.Invoke();throw;}
        }
        finally {refreshGate.Release();}
    }
    public async Task<T> GetAsync<T>(string path,CancellationToken ct=default)=>Wire.Read<T>(await SendAsync("GET",path,null,null,null,ct));
    public async Task<T> GetPublicAsync<T>(string path,CancellationToken ct=default)
        =>Wire.Read<T>(await SendCoreAsync("GET",path,null,null,null,ct,false));
    public async Task CheckServerAsync(CancellationToken ct=default)
    {
        var result=await GetPublicAsync<JsonElement>("health",ct);
        if(result.ValueKind!=JsonValueKind.Object || !result.TryGetProperty("status",out var status) ||
            status.ValueKind!=JsonValueKind.String || status.GetString()!="ok" ||
            !result.TryGetProperty("serverTime",out _))
            throw new InvalidOperationException("此地址没有返回 Calarm 服务状态，请检查 API 路径。");
    }
    public Task<string> SendAsync(string method,string path,string? payload=null,string? key=null,long? version=null,CancellationToken ct=default)
        =>SendCoreAsync(method,path,payload,key,version,ct,true);
    private async Task<string> SendCoreAsync(string method,string path,string? payload,string? key,long? version,CancellationToken ct,bool authenticated)
    {
        if(authenticated) await RefreshAsync(ct);
        for(var attempt=0;;attempt++)
        {
            using var request=new HttpRequestMessage(new HttpMethod(method),path);
            if(authenticated) request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",Session?.AccessToken??throw new ApiException(401,"请重新登录"));
            if(payload is not null && payload!="null")request.Content=new StringContent(payload,Encoding.UTF8,"application/json");
            if(key is not null)request.Headers.Add("Idempotency-Key",key);
            if(version>0)request.Headers.TryAddWithoutValidation("If-Match",version.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
            using var response=await http.SendAsync(request,ct);var text=await response.Content.ReadAsStringAsync(ct);
            if(response.StatusCode==HttpStatusCode.Unauthorized&&authenticated&&attempt==0&&Session is {} session)
            {
                Session=session with{ExpiresAt=0};await RefreshAsync(ct);continue;
            }
            if(!response.IsSuccessStatusCode)throw Error(response.StatusCode,text);
            return text;
        }
    }
    private static ApiException Error(HttpStatusCode code,string text)
    {
        try {using var json=JsonDocument.Parse(text);var root=json.RootElement;
            return new ApiException((int)code,root.TryGetProperty("message",out var m)?m.GetString()??"请求失败":"请求失败",
                root.TryGetProperty("details",out var d)?d.Clone():null);}
        catch(JsonException) {return new ApiException((int)code,$"服务器返回 {(int)code}，请稍后重试");}
    }
    public async Task ListenAsync(Action<string> received,CancellationToken ct)
    {
        await RefreshAsync(ct);
        using var request=new HttpRequestMessage(HttpMethod.Get,"v1/events");request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",Session!.AccessToken);
        using var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct);
        if(!response.IsSuccessStatusCode)throw Error(response.StatusCode,await response.Content.ReadAsStringAsync(ct));
        using var reader=new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        while(await reader.ReadLineAsync(ct) is {} line)
            if(line.StartsWith("event:",StringComparison.Ordinal))received(line[6..].Trim());
    }
    public void Dispose(){http.Dispose();refreshGate.Dispose();}
}
