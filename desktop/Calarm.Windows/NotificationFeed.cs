using System.Collections.ObjectModel;

namespace Calarm.Windows;

public sealed record NotificationRow(uint Id, string Source, string Title, string Body)
{
    public bool HasBody => Body.Length != 0;
}

// Keep the same objects and containers for rows that did not change. A new item
// at the top must not cause a reset, even when the user is far down the list.
internal sealed class NotificationFeed(IEnumerable<NotificationRow> initial)
    : ObservableCollection<NotificationRow>(initial)
{
    public void Apply(IReadOnlyList<NotificationRow> snapshot)
    {
        if (this.SequenceEqual(snapshot)) return;
        if (snapshot.Count == 0) { Clear(); return; }
        var incoming = snapshot.Select(row => row.Id).ToHashSet();
        for (var i = Count - 1; i >= 0; i--)
            if (!incoming.Contains(this[i].Id)) RemoveAt(i);

        var remaining = this.ToDictionary(row => row.Id);
        for (var i = 0; i < snapshot.Count; i++)
        {
            var row = snapshot[i];
            if (!remaining.TryGetValue(row.Id, out var old)) Insert(i, row);
            else
            {
                if (this[i].Id != row.Id) Move(IndexOf(old), i);
                if (old != row) this[i] = row;
            }
        }
    }
}
