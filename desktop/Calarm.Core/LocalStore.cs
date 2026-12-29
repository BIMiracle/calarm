using Microsoft.Data.Sqlite;

namespace Calarm.Core;

public sealed class LocalStore
{
    private readonly object gate = new();
    private readonly string connectionString;
    public string? LocalDeviceId { get; }
    public bool LocalOnly => LocalDeviceId is not null;
    public LocalStore(string path, bool localOnly = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        connectionString = new SqliteConnectionStringBuilder { DataSource = path, DefaultTimeout = 5 }.ToString();
        using var c = Open();
        Exec(c, null, """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=FULL;
            CREATE TABLE IF NOT EXISTS settings(key TEXT PRIMARY KEY,value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS reminders(id TEXT PRIMARY KEY,payload TEXT NOT NULL,server_payload TEXT,dirty INTEGER NOT NULL DEFAULT 0,conflict TEXT);
            CREATE TABLE IF NOT EXISTS outbox(sequence INTEGER PRIMARY KEY AUTOINCREMENT,id TEXT NOT NULL UNIQUE,entity_id TEXT NOT NULL,method TEXT NOT NULL,path TEXT NOT NULL,payload TEXT NOT NULL,base_version INTEGER NOT NULL,kind TEXT NOT NULL,status TEXT NOT NULL DEFAULT 'pending',attempted INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS devices(id TEXT PRIMARY KEY,payload TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS calendar(date TEXT PRIMARY KEY,payload TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS holidays(year INTEGER PRIMARY KEY,payload TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS deliveries(id TEXT PRIMARY KEY,payload TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS local_deliveries(id TEXT PRIMARY KEY,action_id TEXT NOT NULL,payload TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS notifications(id TEXT PRIMARY KEY,payload TEXT NOT NULL,state TEXT NOT NULL,due_at INTEGER NOT NULL,expires_at INTEGER NOT NULL);
            PRAGMA user_version=1;
            """);
        if (localOnly)
        {
            // This identity belongs to this database, independent of any account or URL.
            Exec(c, null, "INSERT OR IGNORE INTO settings(key,value) VALUES('localDeviceId',$0)", Guid.NewGuid().ToString());
        }
        LocalDeviceId = Scalar(c, null, "SELECT value FROM settings WHERE key='localDeviceId'");
    }
    private SqliteConnection Open() { var c = new SqliteConnection(connectionString); c.Open(); return c; }
    private static SqliteCommand Cmd(SqliteConnection c, SqliteTransaction? tx, string sql, params object?[] args)
    {
        var cmd = c.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = sql;
        for (var i = 0; i < args.Length; i++) cmd.Parameters.AddWithValue("$" + i, args[i] ?? DBNull.Value);
        return cmd;
    }
    private static void Exec(SqliteConnection c, SqliteTransaction? tx, string sql, params object?[] args) { using var q = Cmd(c, tx, sql, args); q.ExecuteNonQuery(); }
    private static string? Scalar(SqliteConnection c, SqliteTransaction? tx, string sql, params object?[] args) { using var q = Cmd(c, tx, sql, args); return q.ExecuteScalar() as string; }
    private static List<T> Rows<T>(SqliteConnection c, SqliteTransaction? tx, string sql, Func<SqliteDataReader,T> read, params object?[] args)
    {
        using var q = Cmd(c, tx, sql, args); using var rows = q.ExecuteReader(); var result = new List<T>();
        while (rows.Read()) result.Add(read(rows)); return result;
    }
    private LocalReminder ReadRow(SqliteDataReader r) => new(Wire.Read<Reminder>(r.GetString(0)),
        r.GetInt64(1)!=0, r.IsDBNull(2)?null:Wire.Read<Reminder>(r.GetString(2)), LocalOnly);
    private LocalReminder? ReadLocal(SqliteConnection c, SqliteTransaction? tx, string id) => Rows(c, tx,
        "SELECT payload,dirty,conflict FROM reminders WHERE id=$0", ReadRow,id).FirstOrDefault();
    public List<LocalReminder> Reminders() { lock(gate) { using var c=Open(); return Rows(c,null,"SELECT payload,dirty,conflict FROM reminders ORDER BY id",ReadRow); } }
    public LocalReminder? GetReminder(string id) { lock(gate) {using var c=Open();return ReadLocal(c,null,id);} }
    public List<Device> Devices() {lock(gate) {using var c=Open();return Rows(c,null,"SELECT payload FROM devices ORDER BY id",r=>Wire.Read<Device>(r.GetString(0)));} }
    public string? Setting(string key) {lock(gate) {using var c=Open();return Scalar(c,null,"SELECT value FROM settings WHERE key=$0",key);} }
    public void SetSetting(string key,string value) {lock(gate) {using var c=Open();Exec(c,null,"INSERT INTO settings(key,value) VALUES($0,$1) ON CONFLICT(key) DO UPDATE SET value=excluded.value",key,value);} }
    public long Cursor => long.TryParse(Setting("cursor"),out var n)?n:0;
    public int PendingCount { get {lock(gate) {using var c=Open();using var q=Cmd(c,null,"SELECT COUNT(*) FROM outbox");return Convert.ToInt32(q.ExecuteScalar());}} }
    private static void Enqueue(SqliteConnection c,SqliteTransaction tx,string entity,string method,string path,string payload,long version,string kind,string? id=null)
    {
        Exec(c,tx,"INSERT INTO outbox(id,entity_id,method,path,payload,base_version,kind) VALUES($0,$1,$2,$3,$4,$5,$6)",id??Guid.NewGuid().ToString(),entity,method,path,payload,version,kind);
    }
    private static long? RebaseRejected(SqliteConnection c,SqliteTransaction tx,string id)
    {
        if(Scalar(c,tx,"SELECT value FROM settings WHERE key=$0","rejected:"+id) is null)return null;
        var baseline=Scalar(c,tx,"SELECT server_payload FROM reminders WHERE id=$0",id);
        Exec(c,tx,"DELETE FROM outbox WHERE entity_id=$0 AND kind='reminder'",id);
        Exec(c,tx,"DELETE FROM settings WHERE key=$0","rejected:"+id);
        return baseline is null?0:Wire.Read<Reminder>(baseline).Version;
    }
    public void Reject(OutboxItem item,string message)
    {
        lock(gate){using var c=Open();using var tx=c.BeginTransaction();Exec(c,tx,"UPDATE outbox SET status='rejected' WHERE entity_id=$0 AND kind='reminder'",item.EntityId);Exec(c,tx,"INSERT INTO settings(key,value) VALUES($0,$1) ON CONFLICT(key) DO UPDATE SET value=excluded.value","rejected:"+item.EntityId,message);tx.Commit();}
    }
    public void QueueSave(Reminder value)
    {
        var r=Wire.Copy(value);
        if(LocalDeviceId is {} device)r.Routing=new(){ DeviceIds=[device] };
        Recurrence.Validate(r);r.Title=r.Title.Trim();
        lock(gate)
        {
            using var c=Open();using var tx=c.BeginTransaction();var old=ReadLocal(c,tx,r.Id);
            if(old?.Conflict!=null) throw new InvalidOperationException("请先处理此提醒的同步冲突");
            if(old?.Reminder.DeletedAt!=null || (old!=null && old.Reminder.Version!=r.Version)) throw new InvalidOperationException("此提醒已更改，请重新打开编辑");
            if(LocalOnly)
            {
                if(old is null && r.Version!=0)throw new InvalidOperationException("此提醒已删除");
                r.Version++;
                Exec(c,tx,"INSERT INTO reminders(id,payload) VALUES($0,$1) ON CONFLICT(id) DO UPDATE SET payload=excluded.payload",r.Id,Wire.Json(r));
                tx.Commit();return;
            }
            var version=RebaseRejected(c,tx,r.Id)??old?.Reminder.Version??0;r.Version=version;
            var payload=Wire.Json(r);Enqueue(c,tx,r.Id,version==0?"POST":"PUT",version==0?"v1/reminders":"v1/reminders/"+r.Id,payload,version,"reminder");
            r.Version=version+1;
            Exec(c,tx,"INSERT INTO reminders(id,payload,dirty) VALUES($0,$1,1) ON CONFLICT(id) DO UPDATE SET payload=excluded.payload,dirty=1",r.Id,Wire.Json(r));tx.Commit();
        }
    }
    public void QueueDelete(string id,DateOnly? date=null)
    {
        lock(gate)
        {
            using var c=Open();using var tx=c.BeginTransaction();var old=ReadLocal(c,tx,id)??throw new InvalidOperationException("提醒不存在");
            if(old.Conflict!=null) throw new InvalidOperationException("请先处理同步冲突");
            if(old.Reminder.DeletedAt!=null) return;
            if(LocalOnly)
            {
                var local=old.Reminder;
                if(date is {} excluded)
                {
                    if(!local.ExcludedDates.Contains(excluded))local.ExcludedDates.Add(excluded);
                    local.Version++;
                    Exec(c,tx,"UPDATE reminders SET payload=$0 WHERE id=$1",Wire.Json(local),id);
                }
                else Exec(c,tx,"DELETE FROM reminders WHERE id=$0",id);
                Exec(c,tx,"DELETE FROM local_deliveries WHERE json_extract(payload,'$.reminderId')=$0 AND ($1 IS NULL OR json_extract(payload,'$.occurrenceId')=$1)",
                    id,date is {} day ? Recurrence.OccurrenceId(local,day) : null);
                tx.Commit();return;
            }
            var r=Wire.Copy(old.Reminder);var version=RebaseRejected(c,tx,id)??r.Version;r.Version=version;
            if(date==null)
            {
                var server=Scalar(c,tx,"SELECT server_payload FROM reminders WHERE id=$0",id);
                using var q=Cmd(c,tx,"SELECT COUNT(*) FROM outbox WHERE entity_id=$0 AND attempted=1",id);
                if(server==null && Convert.ToInt64(q.ExecuteScalar())==0)
                {Exec(c,tx,"DELETE FROM outbox WHERE entity_id=$0",id);Exec(c,tx,"DELETE FROM reminders WHERE id=$0",id);tx.Commit();return;}
                r.DeletedAt=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            }
            else if(!r.ExcludedDates.Contains(date.Value)) r.ExcludedDates.Add(date.Value);
            r.Version++;
            var endpoint="v1/reminders/"+id+(date is {} d?$"/occurrences/{d:yyyy-MM-dd}":"");
            if(version==0&&date is not null){var body=Wire.Copy(r);body.Version=0;Enqueue(c,tx,id,"POST","v1/reminders",Wire.Json(body),0,"reminder");}
            else Enqueue(c,tx,id,"DELETE",endpoint,"null",version,"reminder");
            Exec(c,tx,"UPDATE reminders SET payload=$0,dirty=1 WHERE id=$1",Wire.Json(r),id);tx.Commit();
        }
    }
    public List<OutboxItem> Outbox()
    {
        lock(gate) {using var c=Open();return Rows(c,null,"SELECT sequence,id,entity_id,method,path,payload,base_version,kind,attempted FROM outbox WHERE status='pending' ORDER BY sequence",r=>new OutboxItem(r.GetInt64(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetString(4),r.GetString(5),r.GetInt64(6),r.GetString(7),r.GetInt64(8)!=0));}
    }
    public bool Attempt(OutboxItem item) {lock(gate) {using var c=Open();using var q=Cmd(c,null,"UPDATE outbox SET attempted=1 WHERE id=$0 AND status='pending'",item.Id);return q.ExecuteNonQuery()==1;} }
    public void Complete(OutboxItem item,string result)
    {
        lock(gate)
        {
            using var c=Open();using var tx=c.BeginTransaction();Exec(c,tx,"DELETE FROM outbox WHERE id=$0",item.Id);
            if(item.Kind=="reminder")
            {
                Exec(c,tx,"DELETE FROM settings WHERE key=$0","rejected:"+item.EntityId);
                var r=Wire.Read<Reminder>(result);
                using var q=Cmd(c,tx,"SELECT COUNT(*) FROM outbox WHERE entity_id=$0 AND kind='reminder'",item.EntityId);var remaining=Convert.ToInt64(q.ExecuteScalar());
                if(remaining==0) Exec(c,tx,"UPDATE reminders SET payload=$0,server_payload=$0,dirty=0,conflict=NULL WHERE id=$1",Wire.Json(r),r.Id);
                else Exec(c,tx,"UPDATE reminders SET server_payload=$0 WHERE id=$1",Wire.Json(r),r.Id);
            }
            else if(item.Kind=="action") Exec(c,tx,"DELETE FROM local_deliveries WHERE action_id=$0",item.Id);
            tx.Commit();
        }
    }
    public void Conflict(OutboxItem item,Reminder remote)
    {
        lock(gate) {using var c=Open();using var tx=c.BeginTransaction();Exec(c,tx,"UPDATE reminders SET conflict=$0 WHERE id=$1",Wire.Json(remote),item.EntityId);Exec(c,tx,"UPDATE outbox SET status='conflict' WHERE entity_id=$0",item.EntityId);tx.Commit();}
    }
    public void Resolve(string id,bool keepLocal)
    {
        Reminder? replacement=null;
        lock(gate)
        {
            using var c=Open();using var tx=c.BeginTransaction();var local=ReadLocal(c,tx,id)??throw new InvalidOperationException("记录不存在");var remote=local.Conflict??throw new InvalidOperationException("没有待处理的冲突");
            Exec(c,tx,"DELETE FROM outbox WHERE entity_id=$0",id);
            Exec(c,tx,"DELETE FROM settings WHERE key=$0","rejected:"+id);
            Exec(c,tx,"UPDATE reminders SET payload=$0,server_payload=$0,dirty=0,conflict=NULL WHERE id=$1",Wire.Json(remote),id);
            if(keepLocal)
            {
                replacement=Wire.Copy(local.Reminder);replacement.Version=remote.Version;
                if(remote.DeletedAt!=null && replacement.DeletedAt!=null) replacement=null;
                else if(remote.DeletedAt!=null) {replacement.Id=Guid.NewGuid().ToString();replacement.Version=0;replacement.DeletedAt=null;replacement.Title+="（本机副本）";}
                else if(replacement.DeletedAt!=null)
                {
                    var expected=remote.Version;replacement.Version=expected+1;
                    Enqueue(c,tx,id,"DELETE","v1/reminders/"+id,"null",expected,"reminder");Exec(c,tx,"UPDATE reminders SET payload=$0,dirty=1 WHERE id=$1",Wire.Json(replacement),id);replacement=null;
                }
            }
            tx.Commit();
        }
        if(replacement!=null) QueueSave(replacement);
    }
    public void ApplySync(SyncResponse response)
    {
        if(LocalOnly)throw new InvalidOperationException("本机提醒不接受服务器同步");
        lock(gate)
        {
            using var c=Open();using var tx=c.BeginTransaction();
            foreach(var change in response.Changes.Where(x=>x.EntityType=="reminder"))
            {
                var remote=Wire.Read<Reminder>(change.Payload.GetRawText());var local=ReadLocal(c,tx,remote.Id);var baseline=Scalar(c,tx,"SELECT server_payload FROM reminders WHERE id=$0",remote.Id);
                var known=baseline==null?0:Wire.Read<Reminder>(baseline).Version;if(remote.Version<=known) continue;
                if(local?.Pending==true)
                {Exec(c,tx,"UPDATE reminders SET conflict=$0 WHERE id=$1",Wire.Json(remote),remote.Id);Exec(c,tx,"UPDATE outbox SET status='conflict' WHERE entity_id=$0",remote.Id);}
                else Exec(c,tx,"INSERT INTO reminders(id,payload,server_payload) VALUES($0,$1,$1) ON CONFLICT(id) DO UPDATE SET payload=excluded.payload,server_payload=excluded.server_payload,dirty=0,conflict=NULL",remote.Id,Wire.Json(remote));
            }
            Exec(c,tx,"DELETE FROM devices");foreach(var d in response.Devices) Exec(c,tx,"INSERT INTO devices(id,payload) VALUES($0,$1)",d.Id,Wire.Json(d));
            Exec(c,tx,"DELETE FROM deliveries");foreach(var d in response.Deliveries) Exec(c,tx,"INSERT INTO deliveries(id,payload) VALUES($0,$1)",d.Id,Wire.Json(d));
            Exec(c,tx,"INSERT INTO settings(key,value) VALUES('cursor',$0) ON CONFLICT(key) DO UPDATE SET value=excluded.value",response.Cursor.ToString());
            Exec(c,tx,"INSERT INTO settings(key,value) VALUES('lastSync',$0) ON CONFLICT(key) DO UPDATE SET value=excluded.value",response.ServerTime.ToString());tx.Commit();
        }
    }
    public void SaveCalendar(IEnumerable<CalendarDay> days)
    {lock(gate) {using var c=Open();using var tx=c.BeginTransaction();foreach(var d in days) Exec(c,tx,"INSERT INTO calendar(date,payload) VALUES($0,$1) ON CONFLICT(date) DO UPDATE SET payload=excluded.payload",d.Date.ToString("yyyy-MM-dd"),Wire.Json(d));tx.Commit();}}
    public CalendarDay? CachedDay(DateOnly date) {lock(gate) {using var c=Open();var json=Scalar(c,null,"SELECT payload FROM calendar WHERE date=$0",date.ToString("yyyy-MM-dd"));return json==null?null:Wire.Read<CalendarDay>(json);} }
    internal Dictionary<DateOnly, CalendarDay> CachedDays(DateOnly first, DateOnly last)
    {
        lock (gate)
        {
            using var c = Open();
            return Rows(c, null, "SELECT payload FROM calendar WHERE date BETWEEN $0 AND $1",
                r => Wire.Read<CalendarDay>(r.GetString(0)), first.ToString("yyyy-MM-dd"), last.ToString("yyyy-MM-dd"))
                .ToDictionary(day => day.Date);
        }
    }
    public void SaveHolidays(HolidayYear year) {if(!year.Known)return;lock(gate) {using var c=Open();Exec(c,null,"INSERT INTO holidays(year,payload) VALUES($0,$1) ON CONFLICT(year) DO UPDATE SET payload=excluded.payload",year.Year,Wire.Json(year));} }
    public List<HolidayYear> Holidays() {lock(gate) {using var c=Open();return Rows(c,null,"SELECT payload FROM holidays",r=>Wire.Read<HolidayYear>(r.GetString(0)));} }
    public List<Delivery> ServerDeliveries() {lock(gate) {using var c=Open();return Rows(c,null,"SELECT payload FROM deliveries UNION ALL SELECT payload FROM local_deliveries",r=>Wire.Read<Delivery>(r.GetString(0))).DistinctBy(d=>d.Id).ToList();} }
    public void QueueAction(Delivery d,string device,string kind,long minutes=10)
    {
        lock(gate)
        {
            using var c=Open();using var tx=c.BeginTransaction();if(Scalar(c,tx,"SELECT state FROM notifications WHERE id=$0",d.Id)=="handled")return;
            var at=DateTimeOffset.UtcNow.ToUnixTimeSeconds();var action=new AlarmAction(Guid.NewGuid().ToString(),d.Id,kind,kind=="snooze"?minutes:null,at);
            if(LocalDeviceId is {} localDevice)
            {
                if(ReadLocal(c,tx,d.ReminderId) is null)return;
                device=localDevice;
                Exec(c,tx,"DELETE FROM local_deliveries WHERE id=$0 OR json_extract(payload,'$.expiresAt')<=$1",d.Id,at);
            }
            else Enqueue(c,tx,d.OccurrenceId,"POST",$"v1/occurrences/{d.OccurrenceId}/actions",Wire.Json(action),0,"action",action.Id);
            Exec(c,tx,"INSERT INTO notifications(id,payload,state,due_at,expires_at) VALUES($0,$1,'handled',$2,$3) ON CONFLICT(id) DO UPDATE SET state='handled'",d.Id,Wire.Json(d),d.DueAt,d.ExpiresAt);
            if(kind=="snooze")
            {
                var seq=d.Sequence+1;var due=at+minutes*60;var next=d with {Id=Delivery.MakeId(d.OccurrenceId,device,seq),DueAt=due,ExpiresAt=due+300,Sequence=seq,Kind="snooze"};
                Exec(c,tx,"INSERT INTO local_deliveries(id,action_id,payload) VALUES($0,$1,$2) ON CONFLICT(id) DO UPDATE SET action_id=excluded.action_id,payload=excluded.payload",next.Id,action.Id,Wire.Json(next));
            }
            tx.Commit();
        }
    }
    public NotificationRecord? Notification(string id) {lock(gate) {using var c=Open();return Rows(c,null,"SELECT payload,state FROM notifications WHERE id=$0",r=>new NotificationRecord(Wire.Read<Delivery>(r.GetString(0)),r.GetString(1)),id).FirstOrDefault();} }
    public List<NotificationRecord> NotificationLog() {lock(gate) {using var c=Open();return Rows(c,null,"SELECT payload,state FROM notifications ORDER BY due_at DESC LIMIT 1000",r=>new NotificationRecord(Wire.Read<Delivery>(r.GetString(0)),r.GetString(1)));} }
    public void MarkNotification(Delivery d,string state) {lock(gate) {using var c=Open();Exec(c,null,"INSERT INTO notifications(id,payload,state,due_at,expires_at) VALUES($0,$1,$2,$3,$4) ON CONFLICT(id) DO UPDATE SET payload=excluded.payload,state=excluded.state,due_at=excluded.due_at,expires_at=excluded.expires_at",d.Id,Wire.Json(d),state,d.DueAt,d.ExpiresAt);} }
}
