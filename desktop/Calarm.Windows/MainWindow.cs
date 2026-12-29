using System.Runtime.InteropServices;
using Calarm.Core;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;

namespace Calarm.Windows;

public sealed class MainWindow : Window,IDisposable
{
    private readonly AppServices services=new();
    private readonly Grid root=new();
    private Grid calendarGrid=new(),calendarLayout=new();
    private readonly ContentControl page=new(){HorizontalContentAlignment=HorizontalAlignment.Stretch,VerticalContentAlignment=VerticalAlignment.Stretch};
    private readonly TextBlock syncText=new(),accountText=new();
    private StackPanel agenda=new(){Spacing=12},allRules=new(){Spacing=10};
    private ComboBox years=new(){MinWidth=120},months=new(){MinWidth=90};
    private readonly DispatcherTimer timer=new(){Interval=TimeSpan.FromSeconds(20)};
    private readonly TrayIcon tray;
    private TaskbarClock? clock;
    private ClockFlyout? flyout;
    private bool refreshOnReturn;
    private bool ClockEnabled => services.Preferences.Get("taskbarClock","true") == "true";
    private DateOnly selected=DateOnly.FromDateTime(DateTime.Today),month=DateOnly.FromDateTime(DateTime.Today);
    private string currentPage="calendar";
    private bool changing,dialogOpen,disposing,themeInitialized;
    private static bool dark;
    private readonly SolidColorBrush blue=new(ColorHelper.FromArgb(255,83,106,244)),red=new(ColorHelper.FromArgb(255,245,57,71));
    private readonly List<(Button Button,string Page)> navigation=[];
    private Border? agendaCard;
    public MainWindow()
    {
        Title="Calarm · 日历与提醒";SystemBackdrop=new MicaBackdrop();Content=root;
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory,"Assets","Calarm.ico"));
        root.Loaded+=(_,_)=>File.WriteAllText(Path.Combine(Preferences.Root,"window-state.json"),Wire.Json(new{loaded=root.IsLoaded,width=root.ActualWidth,height=root.ActualHeight,visible=AppWindow.IsVisible,theme=root.ActualTheme.ToString()}));
        root.Background=Brush("ApplicationPageBackgroundThemeBrush");root.RowDefinitions.Add(new(){Height=new GridLength(56)});root.RowDefinitions.Add(new(){Height=new GridLength(1,GridUnitType.Star)});
        root.ColumnDefinitions.Add(new(){Width=new GridLength(172)});root.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});
        var header=new Grid{Padding=new Thickness(22,8,22,8),ColumnSpacing=16};header.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});header.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        var brand=new StackPanel{Orientation=Orientation.Horizontal,Spacing=11,VerticalAlignment=VerticalAlignment.Center};
        brand.Children.Add(new Image{Source=new BitmapImage(new Uri("ms-appx:///Assets/Square44x44Logo.png")),Width=28,Height=28});brand.Children.Add(Text("Calarm",20,true));header.Children.Add(brand);
        var status=new StackPanel{Orientation=Orientation.Horizontal,Spacing=12,VerticalAlignment=VerticalAlignment.Center};syncText.FontSize=12;syncText.Opacity=.7;syncText.MaxWidth=420;syncText.TextTrimming=TextTrimming.CharacterEllipsis;
        status.Children.Add(syncText);status.Children.Add(Button("\uE72C","刷新日历和提醒",()=>{if(services.Preferences.ServerEnabled)services.Sync.Request(true);else{Refresh();Schedule();}}));status.Children.Add(Button("\uE713","设置",()=>Navigate("settings")));Grid.SetColumn(status,1);header.Children.Add(status);Grid.SetColumnSpan(header,2);root.Children.Add(header);
        var rail=new StackPanel{Padding=new Thickness(12,24,12,14),Spacing=8};
        foreach(var (name,glyph,id) in new[]{("日历","\uE787","calendar"),("全部提醒","\uE823","reminders"),("我的设备","\uE772","devices"),("漏过的提醒","\uE81C","missed"),("设置","\uE713","settings")})
        {
            var content=new StackPanel{Orientation=Orientation.Horizontal,Spacing=12};content.Children.Add(new FontIcon{Glyph=glyph,FontSize=18});content.Children.Add(Text(name,14));
            var button=new Button{Content=content,HorizontalAlignment=HorizontalAlignment.Stretch,Padding=new Thickness(14,12,14,12),BorderThickness=new Thickness(0),Background=new SolidColorBrush(Colors.Transparent)};
            AutomationProperties.SetName(button,name);button.Click+=(_,_)=>Navigate(id);navigation.Add((button,id));rail.Children.Add(button);
        }
        var account=new Button{Content=accountText,HorizontalAlignment=HorizontalAlignment.Stretch,Margin=new Thickness(0,30,0,0)};account.Click+=async(_,_)=>
        {
            if(!services.Preferences.ServerEnabled)await ServerDialog();
            else await LoginDialog();
        };rail.Children.Add(account);
        Grid.SetRow(rail,1);root.Children.Add(rail);Grid.SetRow(page,1);Grid.SetColumn(page,1);page.Margin=new Thickness(8,16,24,24);root.Children.Add(page);
        services.Changed+=()=>DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,()=>
        {
            if(disposing)return;
            if(services.Workspace.SignedIn && services.Api.Session is null)
            {
                services.SignOut();
                if(currentPage=="settings")BuildSettings();
            }
            Refresh();
            Schedule();
        });
        services.Start();
        Schedule();
        AppWindow.Closing+=(_,e)=>{if(!disposing){e.Cancel=true;AppWindow.Hide();}};
        var hwnd=WinRT.Interop.WindowNative.GetWindowHandle(this);tray=new(hwnd,Show,()=>((App)Application.Current).Quit());
        var scale=GetDpiForWindow(hwnd)/96d;var display=DisplayArea.GetFromWindowId(AppWindow.Id,DisplayAreaFallback.Primary).WorkArea;
        AppWindow.Resize(new SizeInt32(Math.Min(display.Width,(int)(1280*scale)),Math.Min(display.Height,(int)(880*scale))));
        ApplyTheme();Navigate("calendar");timer.Tick+=(_,_)=>
        {
            Schedule();
            if(AppWindow.IsVisible && flyout?.IsOpen != true && currentPage=="calendar" &&
                selected==DateOnly.FromDateTime(DateTime.Today)) RefreshAgenda();
        };
        timer.Start();
        ConfigureClock();
        _=EnableStartup();
    }
    private static Brush Brush(string key)
    {
        var rgb=key switch
        {
            "ApplicationPageBackgroundThemeBrush"=>dark?0x202127:0xF4F5FA,
            "CardBackgroundFillColorDefaultBrush"=>dark?0x2B2C34:0xFFFFFF,
            "CardStrokeColorDefaultBrush"=>dark?0x3D3E48:0xE1E4ED,
            "TextFillColorPrimaryBrush"=>dark?0xF6F6FA:0x252834,
            "TextFillColorSecondaryBrush"=>dark?0xB9BBC8:0x666C7C,
            "SubtleFillColorSecondaryBrush"=>dark?0x35394C:0xE7EBFC,
            "DividerStrokeColorDefaultBrush"=>dark?0x444653:0xE5E7F0,
            "LayerFillColorDefaultBrush"=>dark?0x343640:0xF5F7FC,
            _=>dark?0xF6F6FA:0x252834
        };
        return new SolidColorBrush(ColorHelper.FromArgb(255,(byte)(rgb>>16),(byte)(rgb>>8),(byte)rgb));
    }
    private static TextBlock Text(string value,double size=14,bool strong=false)=>new(){Text=value,FontSize=size,FontWeight=strong?FontWeights.SemiBold:FontWeights.Normal,TextWrapping=TextWrapping.Wrap};
    private static Button Action(string label,Action action,bool accent=false)
    {
        var b=new Button{Content=label};if(accent)b.Style=(Style)Application.Current.Resources["AccentButtonStyle"];b.Click+=(_,_)=>action();return b;
    }
    private static Button Button(string glyph,string tooltip,Action action)
    {
        var b=new Button{Content=new FontIcon{Glyph=glyph,FontSize=16},Padding=new Thickness(10),Background=new SolidColorBrush(Colors.Transparent),BorderThickness=new Thickness(0)};
        ToolTipService.SetToolTip(b,tooltip);AutomationProperties.SetName(b,tooltip);b.Click+=(_,_)=>action();return b;
    }
    private static Border Card(UIElement content)=>new(){Background=Brush("CardBackgroundFillColorDefaultBrush"),BorderBrush=Brush("CardStrokeColorDefaultBrush"),BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(16),Padding=new Thickness(20),Child=content};
    public void Show()
    {
        flyout?.Dismiss();
        AppWindow.Show();
        Activate();
        if (refreshOnReturn) Refresh();
    }
    private void ConfigureClock()
    {
        clock?.Dispose();
        clock = null;
        flyout?.Shutdown();
        flyout = null;
        if (ClockEnabled) clock = new TaskbarClock(DispatcherQueue, ToggleClock, () => flyout?.Dismiss());
    }

    private async void ToggleClock(ClockTarget target)
    {
        if (disposing || clock is null) return;
        try
        {
            flyout ??= new ClockFlyout(services, OpenDay, handle =>
            {
                if (clock is not null) clock.Popup = handle;
                if (handle == 0 && refreshOnReturn && AppWindow.IsVisible)
                    DispatcherQueue.TryEnqueue(() => { if (refreshOnReturn && !disposing) Refresh(); });
            });
            flyout.Toggle(target, root.RequestedTheme);
        }
        catch (Exception e)
        {
            Preferences.Log(e);
            flyout?.Dismiss();
            try { await global::Windows.System.Launcher.LaunchUriAsync(new Uri("ms-actioncenter:")); }
            catch (Exception error) { Preferences.Log(error); }
        }
    }

    private void OpenDay(DateOnly date, bool add)
    {
        Show();
        if (dialogOpen) return;
        selected = date;
        month = new DateOnly(date.Year, date.Month, 1);
        services.Sync.SelectMonth(month);
        Navigate("calendar");
        if (!add) return;
        if (root.IsLoaded) _ = EditReminder(null, date);
        else root.Loaded += WhenLoaded;
        void WhenLoaded(object sender, RoutedEventArgs args)
        {
            root.Loaded -= WhenLoaded;
            _ = EditReminder(null, date);
        }
    }
    private void Navigate(string id)
    {
        currentPage=id;foreach(var nav in navigation)nav.Button.Background=nav.Page==id?Brush("SubtleFillColorSecondaryBrush"):new SolidColorBrush(Colors.Transparent);
        if(id=="calendar")BuildCalendar();else if(id=="reminders")BuildReminders();else if(id=="devices")BuildDevices();else if(id=="settings")BuildSettings();else BuildMissed();
        Refresh();
    }
    private void BuildCalendar()
    {
        calendarLayout.SizeChanged-=CalendarSizeChanged;
        years.SelectionChanged-=YearChanged;months.SelectionChanged-=MonthChanged;
        calendarLayout=new();calendarGrid=new();agenda=new(){Spacing=12};years=new(){MinWidth=120};months=new(){MinWidth=90};
        var container=new Grid{RowSpacing=18};container.RowDefinitions.Add(new(){Height=GridLength.Auto});container.RowDefinitions.Add(new(){Height=new GridLength(1,GridUnitType.Star)});
        var title=new Grid{ColumnSpacing=16};title.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});title.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        var heading=new StackPanel{Spacing=4};heading.Children.Add(Text("日历",28,true));heading.Children.Add(new TextBlock{Text="把日子记清，把重要的事留在心上。",Opacity=.65});title.Children.Add(heading);
        var add=Action("＋ 新建提醒",()=>_ =EditReminder(null,selected),true);Grid.SetColumn(add,1);add.VerticalAlignment=VerticalAlignment.Center;title.Children.Add(add);container.Children.Add(title);
        calendarLayout.Children.Clear();calendarLayout.RowDefinitions.Clear();calendarLayout.ColumnDefinitions.Clear();calendarLayout.RowSpacing=16;calendarLayout.ColumnSpacing=18;
        calendarLayout.RowDefinitions.Add(new(){Height=new GridLength(1,GridUnitType.Star)});calendarLayout.RowDefinitions.Add(new(){Height=GridLength.Auto});calendarLayout.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});calendarLayout.ColumnDefinitions.Add(new(){Width=new GridLength(284)});
        var calendar=new Grid{RowSpacing=15};calendar.RowDefinitions.Add(new(){Height=GridLength.Auto});calendar.RowDefinitions.Add(new(){Height=GridLength.Auto});calendar.RowDefinitions.Add(new(){Height=new GridLength(1,GridUnitType.Star)});
        var toolbar=new Grid{ColumnSpacing=8};toolbar.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});toolbar.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        var selectors=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};years.Items.Clear();for(var y=1901;y<=2100;y++)years.Items.Add($"{y}年");months.Items.Clear();for(var m=1;m<=12;m++)months.Items.Add($"{m}月");
        changing=true;years.SelectedIndex=month.Year-1901;months.SelectedIndex=month.Month-1;changing=false;
        years.SelectionChanged-=YearChanged;years.SelectionChanged+=YearChanged;months.SelectionChanged-=MonthChanged;months.SelectionChanged+=MonthChanged;
        selectors.Children.Add(years);selectors.Children.Add(months);selectors.Children.Add(Button("\uE76B","上个月",()=>ChangeMonth(-1)));selectors.Children.Add(Button("\uE76C","下个月",()=>ChangeMonth(1)));toolbar.Children.Add(selectors);
        var today=Action("今天",()=>{selected=DateOnly.FromDateTime(DateTime.Today);SetMonth(selected);});Grid.SetColumn(today,1);toolbar.Children.Add(today);calendar.Children.Add(toolbar);
        var weekdays=new Grid();for(var i=0;i<7;i++){weekdays.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});var t=Text("一二三四五六日"[i].ToString());t.HorizontalAlignment=HorizontalAlignment.Center;t.Foreground=i>=5?red:Brush("TextFillColorSecondaryBrush");Grid.SetColumn(t,i);weekdays.Children.Add(t);}Grid.SetRow(weekdays,1);calendar.Children.Add(weekdays);
        calendarGrid.Children.Clear();calendarGrid.RowDefinitions.Clear();calendarGrid.ColumnDefinitions.Clear();calendarGrid.RowSpacing=6;calendarGrid.ColumnSpacing=4;for(var i=0;i<6;i++)calendarGrid.RowDefinitions.Add(new(){Height=new GridLength(1,GridUnitType.Star)});for(var i=0;i<7;i++)calendarGrid.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});
        Grid.SetRow(calendarGrid,2);calendar.Children.Add(calendarGrid);var calendarCard=Card(calendar);calendarCard.MinHeight=575;calendarLayout.Children.Add(calendarCard);
        agenda.Children.Clear();agendaCard=Card(new ScrollViewer{Content=agenda,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled});Grid.SetColumn(agendaCard,1);calendarLayout.Children.Add(agendaCard);
        calendarLayout.SizeChanged-=CalendarSizeChanged;calendarLayout.SizeChanged+=CalendarSizeChanged;Grid.SetRow(calendarLayout,1);container.Children.Add(calendarLayout);page.Content=new ScrollViewer{Content=container,HorizontalContentAlignment=HorizontalAlignment.Stretch,VerticalContentAlignment=VerticalAlignment.Stretch,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled};
    }
    private void CalendarSizeChanged(object sender,SizeChangedEventArgs e)
    {
        if(agendaCard is null)return;var narrow=e.NewSize.Width<880;
        calendarLayout.MinHeight=narrow?820:575;
        calendarLayout.ColumnDefinitions[1].Width=narrow?new GridLength(0):new GridLength(284);
        Grid.SetColumn(agendaCard,narrow?0:1);Grid.SetRow(agendaCard,narrow?1:0);
        agendaCard.MaxHeight=narrow?220:double.PositiveInfinity;
    }
    private void YearChanged(object sender,SelectionChangedEventArgs e){if(!changing&&years.SelectedIndex>=0)SetMonth(new(years.SelectedIndex+1901,month.Month,1));}
    private void MonthChanged(object sender,SelectionChangedEventArgs e){if(!changing&&months.SelectedIndex>=0)SetMonth(new(month.Year,months.SelectedIndex+1,1));}
    private void ChangeMonth(int amount){var next=month.AddMonths(amount);if(next.Year is>=1901 and<=2100)SetMonth(next);}
    private void SetMonth(DateOnly value){month=new(value.Year,value.Month,1);changing=true;years.SelectedIndex=month.Year-1901;months.SelectedIndex=month.Month-1;changing=false;services.Sync.SelectMonth(month);Refresh();}
    private void Refresh()
    {
        if(disposing)return;syncText.Text=services.Sync.Status;
        flyout?.Refresh();
        refreshOnReturn = !AppWindow.IsVisible || flyout?.IsOpen == true;
        if (refreshOnReturn) return;
        accountText.Text=services.Api.Session?.Username??(services.Preferences.ServerEnabled?"登录 / 邀请注册":"连接服务器");
        if(currentPage=="calendar"){DrawDays();RefreshAgenda();}
        else if(currentPage=="reminders")RefreshRules();else if(currentPage=="devices")BuildDevices();else if(currentPage=="missed")BuildMissed();
    }
    private void DrawDays()
    {
        calendarGrid.Children.Clear();var entries=services.Calendar.Month(month);
        for(var i=0;i<42;i++)
        {
            var day=entries[i].Day;var date=day.Date;var today=date==DateOnly.FromDateTime(DateTime.Today);var chosen=date==selected;var active=date.Month==month.Month;
            var color=today?blue:Recurrence.Weekday(date)>=6||day.DayKind=="holiday"?red:Brush("TextFillColorPrimaryBrush");
            var cell=new Grid{MinHeight=69,Padding=new Thickness(3,6,3,6)};
            var labels=new StackPanel{VerticalAlignment=VerticalAlignment.Center,HorizontalAlignment=HorizontalAlignment.Center,Spacing=1};
            var number=Text(date.Day.ToString(),28,true);number.HorizontalAlignment=HorizontalAlignment.Center;number.Foreground=color;labels.Children.Add(number);
            var label=Text(day.Label,12);label.MaxWidth=85;label.TextTrimming=TextTrimming.CharacterEllipsis;label.TextWrapping=TextWrapping.NoWrap;label.HorizontalAlignment=HorizontalAlignment.Center;label.Foreground=color;labels.Children.Add(label);
            if(entries[i].Reminders.Count>0)labels.Children.Add(new Border{Width=4,Height=4,CornerRadius=new CornerRadius(2),Background=entries[i].SpecialOccasion is not null?red:blue,HorizontalAlignment=HorizontalAlignment.Center,Margin=new Thickness(0,3,0,0)});
            cell.Children.Add(labels);
            if(day.DayKind is "holiday" or "workday"||today)
            {
                var badge=new Border{Background=today?blue:day.DayKind=="holiday"?red:new SolidColorBrush(ColorHelper.FromArgb(255,83,97,128)),CornerRadius=new CornerRadius(4),Padding=new Thickness(3,0,3,1),HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Top,Child=new TextBlock{Text=today?"今":day.DayKind=="holiday"?"休":"班",Foreground=new SolidColorBrush(Colors.White),FontSize=11}};cell.Children.Add(badge);
            }
            var button=new Button{Content=cell,Padding=new Thickness(0),HorizontalAlignment=HorizontalAlignment.Stretch,VerticalAlignment=VerticalAlignment.Stretch,HorizontalContentAlignment=HorizontalAlignment.Stretch,
                BorderThickness=new Thickness(chosen||today?2:0),BorderBrush=blue,CornerRadius=new CornerRadius(12),Background=day.DayKind=="holiday"?new SolidColorBrush(ColorHelper.FromArgb(root.ActualTheme==ElementTheme.Dark?(byte)28:(byte)10,245,57,71)):new SolidColorBrush(Colors.Transparent),Opacity=active?1:.3};
            AutomationProperties.SetName(button,$"{date:yyyy年M月d日} {day.Label} {(day.DayKind=="holiday"?"放假":day.DayKind=="workday"?"补班":"")}");
            ToolTipService.SetToolTip(button,$"{date:yyyy-MM-dd} {day.LunarLabel} {day.Festival} {day.SolarTerm}\n{day.HolidayName}{(day.DataKnown?"":" · 调休数据未知，暂按普通周末判断")}");
            button.Click+=(_,_)=>{selected=date;if(date.Month!=month.Month)SetMonth(date);else Refresh();};Grid.SetColumn(button,i%7);Grid.SetRow(button,i/7);calendarGrid.Children.Add(button);
        }
    }
    private void RefreshAgenda()
    {
        agenda.Children.Clear();var day=services.Calendar.Day(selected);agenda.Children.Add(Text($"{selected:M月d日}",23,true));agenda.Children.Add(new TextBlock{Text=$"星期{"一二三四五六日"[Recurrence.Weekday(selected)-1]} · 农历{day.LunarLabel} {day.Festival} {day.SolarTerm}",Opacity=.65,TextWrapping=TextWrapping.Wrap});
        var jump=new ComboBox{PlaceholderText="跳转假期",HorizontalAlignment=HorizontalAlignment.Stretch};var holidays=services.Store.Holidays().Where(y=>y.Year==month.Year).SelectMany(y=>y.Days).Where(d=>d.IsOffDay&&d.Date.Year==month.Year).GroupBy(d=>d.Name).Select(g=>g.OrderBy(d=>d.Date).First()).OrderBy(d=>d.Date).ToList();
        foreach(var holiday in holidays)jump.Items.Add($"{holiday.Name} · {holiday.Date:M/d}");jump.SelectionChanged+=(_,_)=>{if(jump.SelectedIndex>=0){selected=holidays[jump.SelectedIndex].Date;SetMonth(selected);}};agenda.Children.Add(jump);
        if(!day.DataKnown)agenda.Children.Add(new InfoBar{IsOpen=true,IsClosable=false,Severity=InfoBarSeverity.Informational,Message="调休数据未知，暂按普通周末判断",FontSize=12});
        else agenda.Children.Add(new TextBlock{Text=day.DayKind=="workday"?"调休补班日":day.DayKind=="holiday"?$"{day.HolidayName} · 休息日":day.IsRestDay?"周末休息日":"工作日",Foreground=day.DayKind=="holiday"?red:Brush("TextFillColorSecondaryBrush")});
        agenda.Children.Add(new Border{Height=1,Background=Brush("DividerStrokeColorDefaultBrush"),Margin=new Thickness(0,5,0,5)});
        var rules=services.Calendar.Reminders().Where(x=>Recurrence.Matches(x.Reminder,selected,day.IsRestDay)).OrderBy(x=>x.Reminder.Time).ToList();
        agenda.Children.Add(Text($"当天提醒 · {rules.Count}",14,true));
        if(rules.Count==0)agenda.Children.Add(new TextBlock{Text="这一天还没有提醒。\n留一点空白，也很好。",Opacity=.55,Margin=new Thickness(0,14,0,14),TextWrapping=TextWrapping.Wrap});
        foreach(var local in rules)agenda.Children.Add(ReminderCard(local,true));
        agenda.Children.Add(Action("＋ 添加这一天的提醒",()=>_=EditReminder(null,selected)));
        var source=new TextBlock{Text=services.Preferences.ServerEnabled?"农历 / 节气：百度优先，离线本地计算\n调休：多源校验与本机缓存":"农历和节气在本机计算。连接服务器后可获取放假和补班安排。",FontSize=11,Opacity=.5,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,22,0,0)};agenda.Children.Add(source);
    }
    private UIElement ReminderCard(LocalReminder local,bool occurrence)
    {
        var r=local.Reminder;var panel=new StackPanel{Spacing=6};var header=new Grid();header.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});header.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        var info=new StackPanel{Spacing=4};info.Children.Add(Text(r.Time,22,true));info.Children.Add(Text(occurrence?Recurrence.OccurrenceTitle(r,selected):r.Title,15,true));info.Children.Add(new TextBlock{Text=Recurrence.Summary(r),FontSize=12,Opacity=.65,TextWrapping=TextWrapping.Wrap});header.Children.Add(info);
        if(r.Frequency==Frequency.Once)info.Children.Add(Text(r.StartDate.ToString("yyyy-MM-dd"),12));
        var devices=local.LocalOnly?null:services.Store.Devices().ToDictionary(d=>d.Id,d=>d.Name);
        string DeviceName(string? id)=>id is null?"未选择":devices?.GetValueOrDefault(id,id)??"此电脑";
        var targetText=local.LocalOnly?"仅本机 · 此电脑响铃":r.Routing.Mode==RouteMode.Primary?$"主设备：{DeviceName(r.Routing.PrimaryDeviceId)} · 备用 {r.Routing.BackupDeviceIds.Count} 台 · {r.Routing.AckTimeoutSeconds} 秒":$"设备：{string.Join("、",r.Routing.DeviceIds.Select(DeviceName))}";
        if(!local.LocalOnly&&!r.Routing.Targets.Contains(services.DeviceId))targetText+=" · 此电脑不响铃";
        info.Children.Add(new TextBlock{Text=targetText,FontSize=11,Opacity=.6,TextWrapping=TextWrapping.Wrap});
        if(r.Timezone!=Recurrence.LocalIanaTimezone)info.Children.Add(new TextBlock{Text=r.Timezone,FontSize=11,Opacity=.6});
        var store=services.Workspace.ReminderStore(local.LocalOnly);
        var menu=new MenuFlyout();var edit=new MenuFlyoutItem{Text="编辑提醒"};edit.Click+=async(_,_)=>await EditReminder(local,selected);menu.Items.Add(edit);
        if(occurrence&&r.Frequency!=Frequency.Once){var single=new MenuFlyoutItem{Text="仅删除这一次"};single.Click+=(_,_)=>Delete(store,r,selected);menu.Items.Add(single);}
        var delete=new MenuFlyoutItem{Text=r.Frequency==Frequency.Once?"删除提醒":"删除整个重复提醒"};delete.Click+=async(_,_)=>await DeleteSeries(store,r);menu.Items.Add(delete);
        var more=new Button{Content=new FontIcon{Glyph="\uE712"},Flyout=menu,VerticalAlignment=VerticalAlignment.Top,Padding=new Thickness(8),Background=new SolidColorBrush(Colors.Transparent),BorderThickness=new Thickness(0)};AutomationProperties.SetName(more,"提醒操作："+r.Title);Grid.SetColumn(more,1);header.Children.Add(more);panel.Children.Add(header);
        if(local.Conflict is not null){panel.Children.Add(new InfoBar{Message="此提醒存在同步冲突",Severity=InfoBarSeverity.Warning,IsOpen=true,IsClosable=false});panel.Children.Add(Action("选择保留的内容",()=>_=ConflictDialog(local)));}
        else if(!local.LocalOnly && store.Setting("rejected:"+r.Id) is {} rejected)panel.Children.Add(new InfoBar{Message=rejected+"。编辑此提醒后可重新提交。",Severity=InfoBarSeverity.Error,IsOpen=true,IsClosable=false});
        else if(local.Pending)panel.Children.Add(new TextBlock{Text="待同步 · 当前修改仅在本机生效",FontSize=11,Foreground=blue,TextWrapping=TextWrapping.Wrap});
        return new Border{Child=panel,Padding=new Thickness(12),Background=Brush("LayerFillColorDefaultBrush"),CornerRadius=new CornerRadius(10)};
    }
    private void BuildReminders(){allRules=new(){Spacing=10};var panel=new StackPanel{Spacing=18};panel.Children.Add(Text("全部提醒",28,true));panel.Children.Add(Action("＋ 新建提醒",()=>_=EditReminder(null,selected),true));panel.Children.Add(allRules);page.Content=new ScrollViewer{Content=panel};RefreshRules();}
    private void RefreshRules(){allRules.Children.Clear();var rules=services.Calendar.Reminders().Where(x=>x.Reminder.DeletedAt is null||x.Conflict is not null).OrderBy(x=>x.Reminder.Time);foreach(var rule in rules)allRules.Children.Add(ReminderCard(rule,false));if(allRules.Children.Count==0)allRules.Children.Add(Text("还没有提醒。点击“新建提醒”添加第一条。"));}
    private void BuildDevices()
    {
        var panel=new StackPanel{Spacing=16};panel.Children.Add(Text("我的设备",28,true));
        if(!services.Workspace.SignedIn)
        {
            panel.Children.Add(Card(Text("此电脑 · 本机提醒\n无需账号即可使用。连接服务器并登录后，可添加跨设备提醒。")));
            panel.Children.Add(AccountCard());
            page.Content=new ScrollViewer{Content=panel};return;
        }
        panel.Children.Add(Text("提醒可以单独指定设备，也可以由主设备超时后转交给备用设备。"));
        foreach(var d in services.Store.Devices())
        {
            var row=new StackPanel{Spacing=8};row.Children.Add(Text(d.Name+(d.Id==services.DeviceId?" · 此电脑":""),18,true));row.Children.Add(new TextBlock{Text=d.RevokedAt is null?$"最后同步：{DateTimeOffset.FromUnixTimeSeconds(d.LastSeen).ToLocalTime():g}":"已撤销 · 再次登录可重新启用",Opacity=.65});
            if(d.RevokedAt is null){var rename=Action("重命名",()=>_=RenameDevice(d));row.Children.Add(rename);if(d.Id!=services.DeviceId)row.Children.Add(Action("撤销此设备",()=>_=RevokeDevice(d)));}
            panel.Children.Add(Card(row));
        }
        page.Content=new ScrollViewer{Content=panel};
    }
    private void BuildMissed()
    {
        var panel=new StackPanel{Spacing=14};panel.Children.Add(Text("漏过的提醒",28,true));panel.Children.Add(Text("超过送达窗口的提醒会留在这里，恢复后不会集中补响。"));
        foreach(var item in services.Workspace.AlarmStores.SelectMany(s=>s.NotificationLog()).Where(x=>x.State=="missed").OrderByDescending(x=>x.Delivery.DueAt))panel.Children.Add(Card(Text($"{item.Delivery.Title}\n{DateTimeOffset.FromUnixTimeSeconds(item.Delivery.DueAt).ToLocalTime():f}")));
        if(panel.Children.Count==2)panel.Children.Add(new TextBlock{Text="目前没有漏过的提醒",Opacity=.6,Margin=new Thickness(0,24,0,0)});page.Content=new ScrollViewer{Content=panel};
    }
    private Border AccountCard()
    {
        var account=new StackPanel{Spacing=12};
        account.Children.Add(Text("账号与同步",18,true));
        if(!services.Preferences.ServerEnabled)
        {
            account.Children.Add(Text("仅本机模式 · 日历和提醒可以离线使用。连接服务器可更新节假日，登录后可选择跨设备同步。"));
            account.Children.Add(Action("连接服务器",()=>_=ServerDialog(),true));
            return Card(account);
        }
        var signedIn=services.Api.Session is not null;
        account.Children.Add(Text(services.Api.Session is {} session?$"{session.Username} · 此电脑 {Environment.MachineName}":"已启用公开日历 · 提醒仅保存在此电脑"));
        account.Children.Add(Text(services.Preferences.Server,13));
        account.Children.Add(Text("本机提醒不会上传。退出账号后，本机提醒仍会响铃。",13));
        var row=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};
        row.Children.Add(Action(signedIn?"切换账号":"登录 / 邀请注册",()=>_=LoginDialog(),true));
        if(signedIn)row.Children.Add(Action("退出登录",()=>SignOut(false)));
        row.Children.Add(Action("更换服务器",()=>_=ServerDialog()));
        row.Children.Add(Action("仅在本机使用",()=>SignOut(true)));
        account.Children.Add(row);
        return Card(account);
    }
    private void SignOut(bool disconnect)
    {
        services.SignOut(disconnect);
        Navigate(currentPage);
    }
    private async Task ServerDialog()
    {
        if(dialogOpen)return;
        dialogOpen=true;
        using var cancel=new CancellationTokenSource();
        try
        {
            var address=new TextBox{Header="服务器地址",Text=services.Preferences.Server,MinWidth=350};
            var status=new InfoBar{IsClosable=false};
            var form=new StackPanel{Spacing=12};
            form.Children.Add(Text("使用自托管的 Calarm 服务。远程地址需要 HTTPS，本机可用回环地址。",13));
            form.Children.Add(address);
            form.Children.Add(Text("连接后会更新公开日历。登录账号才能同步提醒，本机提醒始终留在此电脑。",13));
            if(services.Workspace.SignedIn)
                form.Children.Add(Text("更换服务器将退出当前账号，暂停该账号的提醒。重新登录原服务器可继续使用。",13));
            form.Children.Add(status);
            var dialog=new ContentDialog{XamlRoot=root.XamlRoot,Title="连接服务器",Content=form,PrimaryButtonText="连接",CloseButtonText="取消",DefaultButton=ContentDialogButton.Primary,RequestedTheme=root.RequestedTheme};
            dialog.Closing+=(_,_)=>cancel.Cancel();
            dialog.PrimaryButtonClick+=async(_,e)=>
            {
                e.Cancel=true;dialog.IsPrimaryButtonEnabled=false;address.IsEnabled=false;
                status.Severity=InfoBarSeverity.Informational;status.Message="正在检查服务器…";status.IsOpen=true;
                try
                {
                    await services.ConnectAsync(address.Text,cancel.Token);
                    dialog.Hide();
                    Navigate(currentPage);
                }
                catch(OperationCanceledException)when(cancel.IsCancellationRequested){}
                catch(Exception ex)
                {
                    status.Severity=InfoBarSeverity.Error;
                    status.Message=ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException
                        ?"无法连接 Calarm，请检查网络和服务器地址。":ex.Message;
                    dialog.IsPrimaryButtonEnabled=true;address.IsEnabled=true;
                }
            };
            await dialog.ShowAsync();
        }
        finally{dialogOpen=false;}
    }
    private void BuildSettings()
    {
        var panel=new StackPanel{Spacing=18,MaxWidth=760,HorizontalAlignment=HorizontalAlignment.Left};panel.Children.Add(Text("设置",28,true));
        var taskbar = new StackPanel { Spacing = 10 };
        taskbar.Children.Add(Text("任务栏时钟", 18, true));
        var useClock = new ToggleSwitch { Header = "点击任务栏时间打开 Calarm 日历和通知", IsOn = ClockEnabled };
        useClock.Toggled += (_, _) =>
        {
            services.Preferences.Set("taskbarClock", useClock.IsOn ? "true" : "false");
            ConfigureClock();
        };
        taskbar.Children.Add(useClock);
        taskbar.Children.Add(Text("关闭此选项或退出后台即可恢复系统日历。按 Win + N 始终可以查看 Windows 通知中心。", 13));
        taskbar.Children.Add(Text("首次在弹窗中选择“允许读取通知”后，可在本机查看其他应用的通知。通知内容不会保存或同步。", 13));
        taskbar.Children.Add(Action("通知访问权限", () => _ = global::Windows.System.Launcher.LaunchUriAsync(new Uri("ms-settings:privacy-notifications"))));
        panel.Children.Add(Card(taskbar));
        var appearance=new StackPanel{Spacing=12};appearance.Children.Add(Text("外观",18,true));var theme=new ComboBox{Header="主题",HorizontalAlignment=HorizontalAlignment.Stretch};theme.Items.Add("跟随系统");theme.Items.Add("浅色");theme.Items.Add("深色");theme.SelectedIndex=int.TryParse(services.Preferences.Get("theme","0"),out var t)?t:0;theme.SelectionChanged+=(_,_)=>{services.Preferences.Set("theme",theme.SelectedIndex.ToString());ApplyTheme();};appearance.Children.Add(theme);panel.Children.Add(Card(appearance));
        panel.Children.Add(AccountCard());
        var alarm=new StackPanel{Spacing=12};alarm.Children.Add(Text("系统提醒",18,true));alarm.Children.Add(Text(services.Alarms.Status));alarm.Children.Add(Text("关闭窗口后继续在托盘维护提醒。已预排的通知由 Windows 负责送达；关机、睡眠和系统通知设置会影响响铃。默认不唤醒电脑。",13));alarm.Children.Add(Action("打开 Windows 时钟",()=>_=global::Windows.System.Launcher.LaunchUriAsync(new Uri("ms-clock:"))));alarm.Children.Add(Action("打开 Windows 通知设置",()=>_=global::Windows.System.Launcher.LaunchUriAsync(new Uri("ms-settings:notifications"))));
        var startup=new ToggleSwitch{Header="登录 Windows 后恢复提醒",IsOn=services.Preferences.Get("startup","true")=="true"};startup.Toggled+=async(_,_)=>{services.Preferences.Set("startup",startup.IsOn?"true":"false");await EnableStartup();};alarm.Children.Add(startup);panel.Children.Add(Card(alarm));
        var source=new StackPanel{Spacing=8};source.Children.Add(Text("节假日数据",18,true));
        source.Children.Add(Text(services.Preferences.ServerEnabled
            ?"服务器提供日历和调休数据。更新失败时保留最近的有效缓存，未知年份暂按普通周末判断。"
            :"农历、节气和节日在本机计算。仅本机模式按普通周末判断休息日，连接服务器可获取放假和补班安排。",13));
        foreach(var y in services.Store.Holidays().OrderByDescending(x=>x.Year).Take(4))source.Children.Add(new TextBlock{Text=$"{y.Year} · {DateTimeOffset.FromUnixTimeSeconds(y.UpdatedAt).ToLocalTime():g}\n{y.Source}\n版本 {y.Version[..Math.Min(12,y.Version.Length)]}",FontSize=11,Opacity=.65,TextWrapping=TextWrapping.Wrap});panel.Children.Add(Card(source));
        var version=global::Windows.ApplicationModel.Package.Current.Id.Version;
        panel.Children.Add(Text($"Calarm {version.Major}.{version.Minor}.{version.Build} · Windows 11 x64",12));page.Content=new ScrollViewer{Content=panel,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled};
    }
    private void ApplyTheme()
    {
        root.RequestedTheme=services.Preferences.Get("theme","0") switch{"1"=>ElementTheme.Light,"2"=>ElementTheme.Dark,_=>ElementTheme.Default};
        root.ActualThemeChanged-=ThemeChanged;root.ActualThemeChanged+=ThemeChanged;ThemeChanged(root,null!);
    }
    private void ThemeChanged(FrameworkElement sender,object args)
    {
        var next=root.ActualTheme==ElementTheme.Dark;
        if(themeInitialized&&next==dark)return;
        dark=next;themeInitialized=true;root.Background=Brush("ApplicationPageBackgroundThemeBrush");
        AppWindow.TitleBar.PreferredTheme=root.ActualTheme==ElementTheme.Dark?TitleBarTheme.Dark:TitleBarTheme.Light;
        if(page.Content is not null)DispatcherQueue.TryEnqueue(()=>Navigate(currentPage));
    }
    private async Task EnableStartup()
    {
        try {var task=await global::Windows.ApplicationModel.StartupTask.GetAsync("CalarmStartup");if(services.Preferences.Get("startup","true")=="true")await task.RequestEnableAsync();else task.Disable();}
        catch(Exception e){Preferences.Log(e);}
    }
    private void Schedule()
    {
        try {services.Alarms.Reconcile(services.Workspace,DateTimeOffset.UtcNow.ToUnixTimeSeconds());}
        catch(Exception e){Preferences.Log(e);syncText.Text="系统通知排程失败："+e.Message;}
    }
    public void HandleAlarm(string id,string action,long minutes)
    {
        if(action=="view"){Show();Navigate("reminders");return;}
        if(action is not("close" or "snooze") || services.Workspace.FindAlarm(id) is not {} alarm)return;
        alarm.Store.QueueAction(alarm.Delivery,services.DeviceId,action,Math.Clamp(minutes,1,1440));
        services.Alarms.Remove(alarm.Delivery);
        if(!alarm.Store.LocalOnly)services.Sync.Request();
        Schedule();Refresh();
    }
    private void Delete(LocalStore store,Reminder r,DateOnly? date)
    {
        if(!services.Workspace.AlarmStores.Contains(store))return;
        try{store.QueueDelete(r.Id,date);if(!store.LocalOnly)services.Sync.Request();Refresh();Schedule();}catch(Exception e){_=Message("无法删除",e.Message);}
    }
    private async Task DeleteSeries(LocalStore store,Reminder r){if(await Confirm("删除提醒",$"删除“{r.Title}”{(r.Frequency==Frequency.Once?"":"的全部重复提醒")}？") )Delete(store,r,null);}
    private async Task<bool> Confirm(string title,string text)
    {
        if(dialogOpen)return false;dialogOpen=true;try {var dialog=new ContentDialog{XamlRoot=root.XamlRoot,Title=title,Content=Text(text),PrimaryButtonText="删除",CloseButtonText="取消",DefaultButton=ContentDialogButton.Close,RequestedTheme=root.RequestedTheme};return await dialog.ShowAsync()==ContentDialogResult.Primary;}finally{dialogOpen=false;}
    }
    private async Task Message(string title,string message)
    {
        if(dialogOpen)return;dialogOpen=true;try{await new ContentDialog{XamlRoot=root.XamlRoot,Title=title,Content=Text(message),CloseButtonText="知道了",RequestedTheme=root.RequestedTheme}.ShowAsync();}finally{dialogOpen=false;}
    }
    private async Task LoginDialog()
    {
        if(dialogOpen)return;dialogOpen=true;
        try
        {
            var dialog=new ContentDialog{XamlRoot=root.XamlRoot,Title="连接你的日历",PrimaryButtonText="继续",CloseButtonText="取消",DefaultButton=ContentDialogButton.Primary,RequestedTheme=root.RequestedTheme};
            var form=new StackPanel{Spacing=12,MinWidth=350};var register=new ToggleSwitch{Header="使用邀请码注册新账号"};var username=new TextBox{Header="账号",Text=services.Api.Session?.Username??""};var password=new PasswordBox{Header="密码（至少 8 个字符）",PasswordRevealMode=PasswordRevealMode.Peek};var device=new TextBox{Header="此设备名称",Text=Environment.MachineName};var invite=new TextBox{Header="邀请码",Text=services.Preferences.BootstrapInvite(),Visibility=Visibility.Collapsed};register.Toggled+=(_,_)=>invite.Visibility=register.IsOn?Visibility.Visible:Visibility.Collapsed;
            var error=new InfoBar{Severity=InfoBarSeverity.Error,IsClosable=false};form.Children.Add(Text(services.Preferences.Server,12));form.Children.Add(Text("每个账号拥有独立的提醒与设备。登录不会上传本机提醒。密码只用于本次登录，令牌使用 Windows 账户保护后保存在本机。",12));foreach(var control in new UIElement[]{register,username,password,device,invite,error})form.Children.Add(control);dialog.Content=form;
            dialog.PrimaryButtonClick+=async(_,e)=>
            {
                e.Cancel=true;var defer=e.GetDeferral();dialog.IsPrimaryButtonEnabled=false;
                try{await services.AuthenticateAsync(username.Text,password.Password,device.Text,invite.Text,register.IsOn);password.Password="";File.Delete(Path.Combine(Preferences.Root,"bootstrap.invite"));dialog.Hide();Refresh();if(currentPage=="settings")BuildSettings();}
                catch(Exception ex){error.Message=ex is HttpRequestException?"无法连接服务器，请检查网络和服务器地址":ex.Message;error.IsOpen=true;}
                finally{dialog.IsPrimaryButtonEnabled=true;defer.Complete();}
            };
            await dialog.ShowAsync();password.Password="";
        }
        finally{dialogOpen=false;}
    }
    private async Task EditReminder(LocalReminder? existing,DateOnly date)
    {
        if(dialogOpen)return;dialogOpen=true;
        try
        {
            var workspace=services.Workspace;
            var devices=services.Store.Devices().Where(d=>d.RevokedAt is null).ToList();if(!devices.Any(d=>d.Id==services.DeviceId))devices.Add(new(services.DeviceId,Environment.MachineName,DateTimeOffset.UtcNow.ToUnixTimeSeconds(),null));
            var r=existing is null?new Reminder{StartDate=date,Routing=new(){DeviceIds=[services.DeviceId]}}:Wire.Copy(existing.Reminder);
            var form=new StackPanel{Spacing=13,MinWidth=420};var title=new TextBox{Header="提醒内容",Text=r.Title,MaxLength=120};var day=new CalendarDatePicker{Header="开始日期",Date=new DateTimeOffset(r.StartDate.ToDateTime(TimeOnly.MinValue)),MinDate=new DateTimeOffset(1901,1,1,0,0,0,TimeSpan.Zero),MaxDate=new DateTimeOffset(2100,12,31,0,0,0,TimeSpan.Zero)};var time=new TimePicker{Header="响铃时间",ClockIdentifier="24HourClock",Time=TimeOnly.Parse(r.Time).ToTimeSpan()};
            var row=new StackPanel{Orientation=Orientation.Horizontal,Spacing=16};row.Children.Add(day);row.Children.Add(time);
            var frequency=new ComboBox{Header="重复",ItemsSource=new[]{"不重复","每天","每周","每月","每年"},SelectedIndex=(int)r.Frequency,HorizontalAlignment=HorizontalAlignment.Stretch};
            var weekdays=new StackPanel{Orientation=Orientation.Horizontal,Spacing=7};var checks=new List<CheckBox>();for(var i=1;i<=7;i++){var c=new CheckBox{Content="一二三四五六日"[i-1].ToString(),IsChecked=r.Weekdays.Contains((uint)i),MinWidth=0};checks.Add(c);weekdays.Children.Add(c);}
            var monthly=new NumberBox{Header="每月几号（当月不存在该日期时跳过）",Minimum=1,Maximum=31,Value=r.MonthDay??(uint)r.StartDate.Day,SpinButtonPlacementMode=NumberBoxSpinButtonPlacementMode.Compact};
            var yearly=new TextBlock{FontSize=13,Foreground=Brush("TextFillColorSecondaryBrush"),TextWrapping=TextWrapping.Wrap};
            void FrequencyVisibility()
            {
                var repeat=(Frequency)frequency.SelectedIndex;
                weekdays.Visibility=repeat==Frequency.Weekly?Visibility.Visible:Visibility.Collapsed;
                monthly.Visibility=repeat==Frequency.Monthly?Visibility.Visible:Visibility.Collapsed;
                yearly.Visibility=repeat==Frequency.Yearly?Visibility.Visible:Visibility.Collapsed;
                if(repeat!=Frequency.Yearly)return;
                if(day.Date is not {} start){yearly.Text="请选择生日或纪念日的起始日期。";return;}
                var leap=start.Month==2 && start.Day==29;
                yearly.Text=leap?"每年 2 月 29 日提醒，非闰年跳过。":$"每年 {start:M月d日} 提醒。";
                if(title.Text.TrimEnd().EndsWith("纪念日",StringComparison.Ordinal))
                    yearly.Text+=$" 从 {start.Year} 年起计算周年数。";
            }
            frequency.SelectionChanged+=(_,_)=>FrequencyVisibility();
            day.DateChanged+=(_,_)=>FrequencyVisibility();
            title.TextChanged+=(_,_)=>FrequencyVisibility();
            FrequencyVisibility();
            var skip=new ComboBox{Header="日期过滤",ItemsSource=new[]{"不跳过","跳过休息日（含周末和放假）","跳过工作日（含补班）"},SelectedIndex=(int)r.SkipMode,HorizontalAlignment=HorizontalAlignment.Stretch};
            var hasEnd=new CheckBox{Content="设置结束日期",IsChecked=r.EndDate is not null};var end=new CalendarDatePicker{Date=r.EndDate is {} e?new DateTimeOffset(e.ToDateTime(TimeOnly.MinValue)):null,Visibility=r.EndDate is null?Visibility.Collapsed:Visibility.Visible};hasEnd.Checked+=(_,_)=>end.Visibility=Visibility.Visible;hasEnd.Unchecked+=(_,_)=>end.Visibility=Visibility.Collapsed;
            var zone=new TextBox{Header="时区（创建时使用本机时区）",Text=r.Timezone};
            var mode=new ComboBox{Header="提醒设备",ItemsSource=new[]{"指定设备，各自处理","主设备优先，超时转交"},SelectedIndex=(int)r.Routing.Mode,HorizontalAlignment=HorizontalAlignment.Stretch};
            var targets=new StackPanel{Spacing=6};var targetChecks=new List<CheckBox>();foreach(var device in devices){var c=new CheckBox{Content=device.Name+(device.Id==services.DeviceId?"（此电脑）":""),IsChecked=r.Routing.DeviceIds.Contains(device.Id),Tag=device.Id};targetChecks.Add(c);targets.Children.Add(c);}
            var primary=new ComboBox{Header="主设备",ItemsSource=devices.Select(d=>d.Name).ToList(),SelectedIndex=Math.Max(0,devices.FindIndex(d=>d.Id==r.Routing.PrimaryDeviceId)),HorizontalAlignment=HorizontalAlignment.Stretch};
            var backups=new StackPanel{Spacing=6};backups.Children.Add(Text("备用设备（可选多个）",12));var backupChecks=new List<CheckBox>();foreach(var device in devices){var c=new CheckBox{Content=device.Name,IsChecked=r.Routing.BackupDeviceIds.Contains(device.Id),Tag=device.Id};backupChecks.Add(c);backups.Children.Add(c);}
            var timeout=new NumberBox{Header="主设备响应时限（秒）",Minimum=10,Maximum=86400,Value=r.Routing.AckTimeoutSeconds,SpinButtonPlacementMode=NumberBoxSpinButtonPlacementMode.Compact};
            void ModeVisibility(){var isPrimary=mode.SelectedIndex==1;targets.Visibility=isPrimary?Visibility.Collapsed:Visibility.Visible;primary.Visibility=backups.Visibility=timeout.Visibility=isPrimary?Visibility.Visible:Visibility.Collapsed;}
            mode.SelectionChanged+=(_,_)=>ModeVisibility();ModeVisibility();var error=new InfoBar{Severity=InfoBarSeverity.Error,IsClosable=false};
            foreach(var control in new UIElement[]{title,row,frequency,weekdays,monthly,yearly,skip,hasEnd,end,zone})form.Children.Add(control);
            var localOnly=new CheckBox{Content="仅保存在这台电脑，不同步",IsChecked=existing?.LocalOnly??!workspace.SignedIn};
            var routing=new StackPanel{Spacing=12};
            foreach(var control in new UIElement[]{mode,targets,primary,backups,timeout,Text("转交从计划响铃时间起计时；点击“关闭”或“稍后提醒”才算响应。稍后提醒由操作设备继续负责。",12)})routing.Children.Add(control);
            if(workspace.SignedIn && existing is null)
            {
                localOnly.Checked+=(_,_)=>routing.Visibility=Visibility.Collapsed;
                localOnly.Unchecked+=(_,_)=>routing.Visibility=Visibility.Visible;
                form.Children.Add(localOnly);
            }
            if(localOnly.IsChecked==true)form.Children.Add(Text("提醒仅保存在这台电脑，由 Windows 在本机响铃。",13));
            else form.Children.Add(routing);
            form.Children.Add(error);
            var dialog=new ContentDialog{XamlRoot=root.XamlRoot,Title=existing is null?"新建提醒":"编辑提醒",PrimaryButtonText="保存提醒",CloseButtonText="取消",DefaultButton=ContentDialogButton.Primary,Content=new ScrollViewer{Content=form,MaxHeight=570,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled},RequestedTheme=root.RequestedTheme};
            dialog.PrimaryButtonClick+=(_,e)=>
            {
                try
                {
                    r.Title=title.Text;r.StartDate=DateOnly.FromDateTime((day.Date??throw new ArgumentException("请选择开始日期")).DateTime);r.Time=TimeOnly.FromTimeSpan(time.Time).ToString("HH:mm");r.Timezone=zone.Text.Trim();r.Frequency=(Frequency)frequency.SelectedIndex;
                    r.Weekdays=r.Frequency==Frequency.Weekly?checks.Select((c,i)=>(c,i)).Where(x=>x.c.IsChecked==true).Select(x=>(uint)x.i+1).ToList():[];
                    r.MonthDay=r.Frequency==Frequency.Monthly?(uint)(double.IsNaN(monthly.Value)?0:monthly.Value):null;r.EndDate=hasEnd.IsChecked==true?DateOnly.FromDateTime((end.Date??throw new ArgumentException("请选择结束日期")).DateTime):null;r.SkipMode=(SkipMode)skip.SelectedIndex;
                    r.Routing=new(){Mode=(RouteMode)mode.SelectedIndex,DeviceIds=mode.SelectedIndex==0?targetChecks.Where(c=>c.IsChecked==true).Select(c=>(string)c.Tag).ToList():[],PrimaryDeviceId=mode.SelectedIndex==1?devices[primary.SelectedIndex].Id:null,BackupDeviceIds=mode.SelectedIndex==1?backupChecks.Where(c=>c.IsChecked==true).Select(c=>(string)c.Tag).ToList():[],AckTimeoutSeconds=(long)(double.IsNaN(timeout.Value)?0:timeout.Value)};
                    if(workspace!=services.Workspace)throw new InvalidOperationException("当前账号已变化，请重新打开提醒。");
                    var store=workspace.ReminderStore(localOnly.IsChecked==true);
                    store.QueueSave(r);if(!store.LocalOnly)services.Sync.Request();Refresh();Schedule();
                }
                catch(Exception ex){e.Cancel=true;error.Message=ex.Message;error.IsOpen=true;}
            };
            await dialog.ShowAsync();
        }
        finally{dialogOpen=false;}
    }
    private async Task ConflictDialog(LocalReminder local)
    {
        if(dialogOpen||local.Conflict is null)return;dialogOpen=true;
        try{var r=local.Conflict;var devices=services.Store.Devices().ToDictionary(d=>d.Id,d=>d.Name);
            string Name(string? id)=>id is null?"未选择":devices.GetValueOrDefault(id,id);
            string Describe(Reminder value)=>$"{value.Title}{(value.DeletedAt is null?"":"（已删除）")}\n{value.StartDate:yyyy-MM-dd} {value.Time} · {value.Timezone}\n{Recurrence.Summary(value)} · 结束：{(value.EndDate is {} end?end.ToString("yyyy-MM-dd"):"不设限")}\n"+
                (value.Routing.Mode==RouteMode.Primary?$"主设备：{Name(value.Routing.PrimaryDeviceId)}\n备用：{string.Join("、",value.Routing.BackupDeviceIds.Select(Name))}\n响应时限：{value.Routing.AckTimeoutSeconds} 秒":$"指定设备：{string.Join("、",value.Routing.DeviceIds.Select(Name))}")+
                $"\n排除日期：{(value.ExcludedDates.Count==0?"无":string.Join("、",value.ExcludedDates.Select(d=>d.ToString("yyyy-MM-dd"))))}";
            var message=$"本机内容：\n{Describe(local.Reminder)}\n\n服务器版本 {r.Version}：\n{Describe(r)}\n\n选择本机编辑时，以服务器当前版本重新提交；服务器已删除而本机仍保留内容时，将另存为新提醒。";
            var result=await new ContentDialog{XamlRoot=root.XamlRoot,Title="处理同步冲突",Content=new ScrollViewer{Content=Text(message),MaxHeight=500},PrimaryButtonText="保留本机内容",SecondaryButtonText="使用服务器内容",CloseButtonText="稍后处理",RequestedTheme=root.RequestedTheme}.ShowAsync();
            if(result!=ContentDialogResult.None){services.Store.Resolve(local.Reminder.Id,result==ContentDialogResult.Primary);services.Sync.Request();Refresh();Schedule();}}
        finally{dialogOpen=false;}
    }
    private async Task RenameDevice(Device device)
    {
        if(dialogOpen)return;dialogOpen=true;try{var name=new TextBox{Text=device.Name,MaxLength=80};var dialog=new ContentDialog{XamlRoot=root.XamlRoot,Title="重命名设备",Content=name,PrimaryButtonText="保存",CloseButtonText="取消",RequestedTheme=root.RequestedTheme};if(await dialog.ShowAsync()==ContentDialogResult.Primary){await services.Api.SendAsync("PATCH","v1/devices/"+device.Id,Wire.Json(new{name=name.Text,revoked=false}),Guid.NewGuid().ToString());services.Sync.Request();}}
        catch(Exception e){Preferences.Log(e);syncText.Text=e.Message;}finally{dialogOpen=false;}
    }
    private async Task RevokeDevice(Device device)
    {
        if(!await Confirm("撤销设备",$"撤销“{device.Name}”后，它需要重新登录才能同步和接收新提醒。"))return;
        try{await services.Api.SendAsync("PATCH","v1/devices/"+device.Id,Wire.Json(new{revoked=true}),Guid.NewGuid().ToString());services.Sync.Request();}catch(Exception e){await Message("无法撤销",e.Message);}
    }
    public void Dispose(){disposing=true;timer.Stop();clock?.Dispose();flyout?.Shutdown();tray.Dispose();services.Dispose();}
    [DllImport("user32.dll")]private static extern uint GetDpiForWindow(nint hwnd);
}
