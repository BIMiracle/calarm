namespace Calarm.Core;

// A server session adds another set of reminders. It never owns the local database.
public sealed class ReminderWorkspace
{
    public LocalStore Local { get; }
    public LocalStore Current { get; }
    public CalendarCache Calendar { get; }
    public string DeviceId { get; }
    public bool SignedIn { get; }
    public IEnumerable<LocalStore> AlarmStores => SignedIn ? [Local, Current] : [Local];

    public ReminderWorkspace(string root, LocalStore local, string? server, Session? session)
    {
        if (local.LocalDeviceId is not {} localId) throw new ArgumentException("需要本机提醒数据库");
        Local = local;
        if (server is null)
        {
            Current = local;
        }
        else if (session is null)
        {
            // Public calendar data is scoped to the chosen provider, outside all user accounts.
            Current = new(Path.Combine(root, "public", Wire.Hash(server), "cache.sqlite3"));
        }
        else
        {
            var key = Wire.Hash(server + "|" + session.Username.Trim().ToLowerInvariant());
            Current = new(Path.Combine(root, "accounts", key, "cache.sqlite3"));
            SignedIn = true;
        }
        DeviceId = SignedIn ? session!.DeviceId : localId;
        Calendar = new(Current, Local);
    }

    public LocalStore ReminderStore(bool localOnly) =>
        localOnly || !SignedIn ? Local : Current;

    public IReadOnlyList<(LocalStore Store, Delivery Delivery)> Plan(long now) =>
        AlarmStores.SelectMany(store => new AlarmPlanner(store, Calendar, store.LocalDeviceId ?? DeviceId)
            .Desired(now).Select(d => (Store: store, Delivery: d)))
            .OrderBy(item => item.Delivery.DueAt).Take(512).ToList();

    public (LocalStore Store, Delivery Delivery)? FindAlarm(string id)
    {
        foreach (var store in AlarmStores)
        {
            var delivery = store.Notification(id)?.Delivery ?? store.ServerDeliveries().FirstOrDefault(d => d.Id == id);
            if (delivery is not null) return (store, delivery);
        }
        return null;
    }
}
