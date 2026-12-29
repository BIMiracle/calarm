using System.Security.Cryptography;
using System.Text;
using Calarm.Core;

namespace Calarm.Windows;

public sealed class Preferences
{
    // LocalState gives MSIX one stable location for diagnostics, tokens and
    // SQLite; the build toolchain and SSH tools remain outside the package.
    public static string Root {get;}=global::Windows.Storage.ApplicationData.Current.LocalFolder.Path;
    private readonly string file;
    private Dictionary<string,string> values=[];
    public Preferences()
    {
        Directory.CreateDirectory(Root);file=Path.Combine(Root,"preferences.json");
        try {if(File.Exists(file))values=Wire.Read<Dictionary<string,string>>(File.ReadAllText(file));}catch(Exception e)when(e is IOException or System.Text.Json.JsonException) { }
    }
    public string Get(string key,string fallback="")=>values.GetValueOrDefault(key,fallback);
    public void Set(string key,string value){values[key]=value;File.WriteAllText(file+".tmp",Wire.Json(values));File.Move(file+".tmp",file,true);}
    public string Device(string username)
    {
        var key="device:"+Wire.Hash(Server+"|"+username.Trim().ToLowerInvariant());var id=Get(key);
        if(!Guid.TryParse(id,out _)){id=Guid.NewGuid().ToString();Set(key,id);}return id;
    }
    public string Server => ServerSettings.Read(values).Address;
    public bool ServerEnabled => ServerSettings.Read(values).Enabled;
    public void SetServer(string url,bool enabled)
    {
        values["server"]=url;
        Set("serverEnabled",enabled?"true":"false");
    }
    public Session? LoadSession()
    {
        try {var file=Path.Combine(Root,"session.dpapi");return File.Exists(file)?Wire.Read<Session>(Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(file),Encoding.UTF8.GetBytes(Server),DataProtectionScope.CurrentUser))):null;}
        catch(Exception e)when(e is IOException or CryptographicException or System.Text.Json.JsonException){return null;}
    }
    public void SaveSession(Session? session)
    {
        var file=Path.Combine(Root,"session.dpapi");if(session is null){File.Delete(file);return;}
        var bytes=ProtectedData.Protect(Encoding.UTF8.GetBytes(Wire.Json(session)),Encoding.UTF8.GetBytes(Server),DataProtectionScope.CurrentUser);
        File.WriteAllBytes(file+".tmp",bytes);File.Move(file+".tmp",file,true);
    }
    public string BootstrapInvite()
    {
        try {var file=Path.Combine(Root,"bootstrap.invite");return File.Exists(file)?Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(file),null,DataProtectionScope.CurrentUser)):"";}
        catch(Exception e)when(e is IOException or CryptographicException){return "";}
    }
    public static void Log(Exception e)
    {
        try {Directory.CreateDirectory(Root);File.AppendAllText(Path.Combine(Root,"diagnostics.log"),$"{DateTimeOffset.Now:O} {e.GetType().Name}: {e.Message}\n{e.StackTrace}\n");}catch(IOException) { }
    }
}
