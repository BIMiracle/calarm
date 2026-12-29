using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;
using Launcher = Windows.System.Launcher;

namespace Calarm.Windows;

// Never pass notifications to the account store, sync engine or diagnostics.
public sealed partial class ClockNotifications : UserControl
{
    private readonly DispatcherTimer timer = new();
    private NotificationFeed? feed;
    private UserNotificationListener? subscribed;
    private ScrollViewer? scroller;
    private Action? action;
    private int generation;
    private long lastScroll = -1000;
    private bool visible, reading, pending, changing;
    public bool Asking { get; private set; }
    public bool Scrolling => visible && Environment.TickCount64 - lastScroll < 220;
    // Retain only the height between openings, never the notification contents.
    internal int? PreferredHeight { get; private set; }
    internal event Action? PreferredHeightChanged;

    private void PreferHeight(int? height)
    {
        if (PreferredHeight == height) return;
        PreferredHeight = height;
        PreferredHeightChanged?.Invoke();
    }

    public ClockNotifications()
    {
        InitializeComponent();
        Notices.ItemContainerTransitions = new TransitionCollection();
        timer.Tick += (_, _) => RequestRefresh();
    }

    private void OnListLoaded(object sender, RoutedEventArgs e)
    {
        if (scroller is not null) return;
        scroller = FindScrollViewer(Notices);
        if (scroller is not null) scroller.ViewChanged += (_, _) => lastScroll = Environment.TickCount64;
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        if (root is ScrollViewer scroll) return scroll;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindScrollViewer(VisualTreeHelper.GetChild(root, i)) is { } child) return child;
        return null;
    }

    public void Show()
    {
        visible = true;
        lastScroll = -1000;
        scroller?.ChangeView(null, 0, null, true);
        RequestRefresh();
    }

    public void Hide()
    {
        visible = false;
        generation++;
        pending = false;
        StopListening();
        Reset();
        Placeholder.Visibility = Visibility.Collapsed;
    }

    private void Reset()
    {
        Notices.ItemsSource = null;
        feed = null;
        action = null;
        Heading.Text = "通知";
        ClearAll.IsEnabled = false;
    }

    private void Listen(UserNotificationListener listener)
    {
        if (timer.IsEnabled) return;
        // Packaged Windows builds can deliver change events. Some desktop versions
        // reject the subscription, so keep polling only while this pane is open.
        try
        {
            listener.NotificationChanged += OnNotificationChanged;
            subscribed = listener;
        }
        catch (Exception) { subscribed = null; }
        timer.Interval = TimeSpan.FromSeconds(subscribed is null ? 4 : 20);
        timer.Start();
    }

    private void StopListening()
    {
        timer.Stop();
        if (subscribed is null) return;
        try { subscribed.NotificationChanged -= OnNotificationChanged; } catch (Exception) { }
        subscribed = null;
    }

    private void OnNotificationChanged(UserNotificationListener sender, UserNotificationChangedEventArgs args) =>
        DispatcherQueue.TryEnqueue(RequestRefresh);

    private void RequestRefresh()
    {
        if (!visible) return;
        if (reading || changing) { pending = true; return; }
        _ = RefreshAsync();
    }

    private async Task RefreshAsync(bool request = false)
    {
        if (!visible || reading || changing) return;
        reading = true;
        pending = false;
        var started = generation;
        try
        {
            var listener = UserNotificationListener.Current;
            Asking = request;
            var status = request ? await listener.RequestAccessAsync() : listener.GetAccessStatus();
            Asking = false;
            if (!visible || started != generation) return;
            if (status != UserNotificationListenerAccessStatus.Allowed)
            {
                if (status == UserNotificationListenerAccessStatus.Denied)
                    Message("Windows 已关闭通知访问权限。", "通知权限设置", () => _ = LaunchAsync("ms-settings:privacy-notifications"));
                else
                    Message("允许后可在此查看其他应用的通知，内容仅在本机显示。", "允许读取通知", () => _ = RefreshAsync(true));
                return;
            }

            Listen(listener);
            // All WinRT enumeration, app-name lookup and text extraction stay off the UI thread.
            var snapshot = await Task.Run(async () =>
            {
                var items = await listener.GetNotificationsAsync(NotificationKinds.Toast);
                return items.OrderByDescending(n => n.CreationTime).ThenByDescending(n => n.Id)
                    .Select(Read).ToArray();
            });
            while (visible && started == generation && Scrolling) await Task.Delay(120);
            if (!visible || started != generation) return;
            if (feed is null)
            {
                feed = new NotificationFeed(snapshot);
                Notices.ItemsSource = feed;
            }
            else feed.Apply(snapshot);
            UpdateHeader();
        }
        catch (Exception)
        {
            if (visible && started == generation)
                Message("暂时无法读取通知，可按 Win + N 查看。", "重试", () => _ = RefreshAsync(true));
        }
        finally
        {
            Asking = reading = false;
            if (pending && visible && !changing) RequestRefresh();
        }
    }

    private void UpdateHeader()
    {
        var count = feed?.Count ?? 0;
        Heading.Text = count == 0 ? "通知" : $"通知 · {count}";
        ClearAll.IsEnabled = !changing && count > 0;
        Status.Text = "暂无新通知";
        Placeholder.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ActionButton.Visibility = Visibility.Collapsed;
        action = null;
        PreferHeight(ClockGeometry.NoticeHeight(count, count == 1 && feed![0].HasBody));
    }

    private static NotificationRow Read(UserNotification item)
    {
        var time = item.CreationTime.LocalDateTime;
        var clock = time.ToString(time.Date == DateTime.Today ? "HH:mm" : "M/d HH:mm");
        var name = "Windows";
        try
        {
            name = item.AppInfo.DisplayInfo.DisplayName;
            var visual = item.Notification.Visual;
            var binding = visual.GetBinding(KnownNotificationBindings.ToastGeneric) ?? visual.Bindings.FirstOrDefault();
            var lines = binding?.GetTextElements().Select(t => t.Text.Trim()).Where(s => s.Length > 0).ToArray() ?? [];
            return new(item.Id, $"{name}  ·  {clock}", lines.FirstOrDefault() ?? "新通知", string.Join("  ", lines.Skip(1)));
        }
        catch (Exception)
        {
            return new(item.Id, $"{name}  ·  {clock}", "在通知中心查看", "");
        }
    }

    private void OnRemove(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: NotificationRow row }) _ = RemoveAsync(row);
    }

    private void OnClearAll(object sender, RoutedEventArgs args) => _ = RemoveAsync(null);

    private async Task RemoveAsync(NotificationRow? row)
    {
        if (!visible || changing || feed is not { Count: > 0 } list) return;
        var started = ++generation; // discard any read that started before the click
        changing = true;
        ClearAll.IsEnabled = false;
        var failed = false;
        try
        {
            await Task.Run(() =>
            {
                var listener = UserNotificationListener.Current;
                if (listener.GetAccessStatus() != UserNotificationListenerAccessStatus.Allowed)
                    throw new UnauthorizedAccessException();
                if (row is null) listener.ClearNotifications();
                else listener.RemoveNotification(row.Id);
            });
            if (!visible || started != generation) return;
            if (row is null) list.Clear();
            else list.Remove(row);
            UpdateHeader();
        }
        catch (Exception)
        {
            if (visible && started == generation)
            {
                failed = true;
                Message("未能移除通知，请在 Windows 通知中心查看。", "刷新列表", RequestRefresh);
            }
        }
        finally
        {
            changing = false;
            if (visible && !failed) RequestRefresh();
        }
    }

    private void OnOpenCenter(object sender, RoutedEventArgs args) => _ = LaunchAsync("ms-actioncenter:");
    private void OnAction(object sender, RoutedEventArgs args) => action?.Invoke();

    private async Task LaunchAsync(string uri)
    {
        try { if (await Launcher.LaunchUriAsync(new Uri(uri))) return; }
        catch (Exception) { }
        if (visible) Message("请按 Win + N 查看通知，或在 Windows 设置中检查通知权限。", "返回", RequestRefresh);
    }

    private void Message(string text, string caption, Action callback)
    {
        StopListening();
        Reset();
        Status.Text = text;
        ActionButton.Content = caption;
        action = callback;
        ActionButton.Visibility = Placeholder.Visibility = Visibility.Visible;
        PreferHeight(146);
    }
}
