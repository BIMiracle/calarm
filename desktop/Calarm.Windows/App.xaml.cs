using Calarm.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;

namespace Calarm.Windows;

public partial class App : Application
{
    private MainWindow? window;
    private AppInstance? instance;
    private DispatcherQueue? queue;
    public App(){InitializeComponent();UnhandledException+=(_,e)=>{Preferences.Log(e.Exception);};}
    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        queue=DispatcherQueue.GetForCurrentThread();
        try
        {
            AppNotificationManager.Default.NotificationInvoked+=Notification;
            AppNotificationManager.Default.Register();
            var activation=AppInstance.GetCurrent().GetActivatedEventArgs();
            var command=Environment.GetCommandLineArgs();
            if(command.Length>=3&&command[1]=="--notification-probe")
            {NotificationProbe.Run(command[2]);AppNotificationManager.Default.Unregister();Exit();return;}
            instance=AppInstance.FindOrRegisterForKey("Calarm.Main");
            if(!instance.IsCurrent){await instance.RedirectActivationToAsync(activation);AppNotificationManager.Default.Unregister();Exit();return;}
            instance.Activated+=(_,e)=>queue.TryEnqueue(()=>{if(e.Kind==ExtendedActivationKind.AppNotification&&e.Data is AppNotificationActivatedEventArgs notification)Notification(AppNotificationManager.Default,notification);else window?.Show();});
            window=new MainWindow();
            if(activation.Kind is not (ExtendedActivationKind.StartupTask or ExtendedActivationKind.AppNotification)
                && !command.Contains("--background"))window.Show();
            File.WriteAllText(Path.Combine(Preferences.Root,"launch-state.json"),Wire.Json(new{kind=activation.Kind.ToString(),visible=window.AppWindow.IsVisible,loaded=((FrameworkElement)window.Content).IsLoaded,width=((FrameworkElement)window.Content).ActualWidth,height=((FrameworkElement)window.Content).ActualHeight}));
        }
        catch(Exception e){Preferences.Log(e);throw;}
    }
    private void Notification(AppNotificationManager sender,AppNotificationActivatedEventArgs args)
    {
        var values=args.Argument.Split('&',StringSplitOptions.RemoveEmptyEntries).Select(x=>x.Split('=',2)).Where(x=>x.Length==2).ToDictionary(x=>x[0],x=>Uri.UnescapeDataString(x[1]));
        var minutes=args.UserInput.TryGetValue("snooze",out var m)&&long.TryParse(m,out var n)?n:10;
        queue?.TryEnqueue(()=>window?.HandleAlarm(values.GetValueOrDefault("delivery",""),values.GetValueOrDefault("action","view"),minutes));
    }
    public void Quit()
    {
        window?.Dispose();AppNotificationManager.Default.Unregister();instance?.UnregisterKey();Exit();
    }
}
