using System.Collections.Specialized;
using Calarm.Windows;
using Xunit;

namespace Calarm.Core.Tests;

public sealed class NotificationFeedTests
{
    private static NotificationRow Row(int i) => new((uint)i, "应用 · 10:00", $"通知 {i}", "内容");

    [Fact]
    public void RepeatedPollingOfALongListDoesNotChangeAnyContainer()
    {
        var initial = Enumerable.Range(1, 1000).Select(Row).ToArray();
        var feed = new NotificationFeed(initial);
        var changes = 0;
        feed.CollectionChanged += (_, _) => changes++;
        for (var i = 0; i < 10; i++) feed.Apply(initial.Select(row => row with { }).ToArray());
        Assert.Equal(0, changes);
        Assert.Same(initial[824], feed[824]);
    }

    [Fact]
    public void ArrivalAndDismissalPreserveExistingItemsPastTheOldPageBoundary()
    {
        var initial = Enumerable.Range(1, 500).Select(Row).ToArray();
        var feed = new NotificationFeed(initial);
        var changes = new List<NotifyCollectionChangedAction>();
        feed.CollectionChanged += (_, e) => changes.Add(e.Action);
        feed.Apply([Row(800), .. initial.SkipLast(1).Select(row => row with { })]);
        Assert.Equal(new[] { NotifyCollectionChangedAction.Remove, NotifyCollectionChangedAction.Add }, changes);
        Assert.Same(initial[307], feed[308]);
        Assert.Equal(500, feed.Count);
    }

    [Fact]
    public void UpdatedAndReorderedRowsDoNotResetTheList()
    {
        var original = new[] { Row(5), Row(4), Row(3), Row(2) };
        var feed = new NotificationFeed(original);
        var changes = new List<NotifyCollectionChangedAction>();
        feed.CollectionChanged += (_, e) => changes.Add(e.Action);
        var edited = Row(3) with { Body = "" };
        feed.Apply([edited, Row(5), Row(4), Row(2)]);
        Assert.Equal(new[] { NotifyCollectionChangedAction.Move, NotifyCollectionChangedAction.Replace }, changes);
        Assert.False(feed[0].HasBody);
        Assert.Same(original[0], feed[1]);
        Assert.Same(original[3], feed[3]);
    }

    [Fact]
    public void ClearIsOneResetAndNewArrivalsCanBeDisplayed()
    {
        var feed = new NotificationFeed(Enumerable.Range(1, 150).Select(Row));
        var changes = new List<NotifyCollectionChangedAction>();
        feed.CollectionChanged += (_, e) => changes.Add(e.Action);
        feed.Apply([]);
        feed.Apply([]);
        Assert.Empty(feed);
        Assert.Equal(NotifyCollectionChangedAction.Reset, Assert.Single(changes));
        feed.Apply([Row(151)]);
        Assert.Equal(Row(151), Assert.Single(feed));
    }
}
