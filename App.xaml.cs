using System.Threading;
using System.Windows;
using Forms = System.Windows.Forms;

namespace BluetoothBattery;

public partial class App : System.Windows.Application
{
    private Forms.NotifyIcon? tray;
    private readonly Dictionary<TrayBatteryState, System.Drawing.Icon> icons = new();
    private BluetoothUpdates? updates;
    private readonly Queue<BatteryNotice> notices = new();
    private NotificationWindow? notification;
    private TrayBatteryState trayState;
    private bool exiting;
    private Forms.ContextMenuStrip? menu;
    private MainWindow? panel;
    private Mutex? instance;
    private EventWaitHandle? openSignal;
    private RegisteredWaitHandle? openWait;
    private bool ownsInstance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        string sessionKey = $"Local\\BluetoothBattery.{Environment.UserName}";
        openSignal = new EventWaitHandle(false, EventResetMode.AutoReset, sessionKey + ".Open");
        instance = new Mutex(true, sessionKey, out ownsInstance);
        if (!ownsInstance)
        {
            openSignal.Set();
            Shutdown();
            return;
        }

        updates = new BluetoothUpdates(Dispatcher);
        panel = new MainWindow(updates);
        MainWindow = panel;
        updates.SnapshotChanged += OnSnapshot;
        updates.ReadFailed += panel.ShowReadError;
        foreach (var state in Enum.GetValues<TrayBatteryState>())
        {
            string filename = state == TrayBatteryState.Normal ? "BluetoothBattery.ico" : $"Tray{state}.ico";
            using var stream = GetResourceStream(new Uri(filename, UriKind.Relative)).Stream;
            icons.Add(state, new System.Drawing.Icon(stream));
        }
        menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open Bluetooth Battery", null, (_, _) => OpenAtTray());
        menu.Items.Add("Exit Bluetooth Battery", null, (_, _) => Quit());
        tray = new Forms.NotifyIcon
        {
            Text = "Bluetooth Battery",
            Icon = icons[TrayBatteryState.Normal],
            ContextMenuStrip = menu,
            Visible = true
        };
        tray.MouseClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left)
                OpenAtTray();
        };

        openWait = ThreadPool.RegisterWaitForSingleObject(openSignal,
            (_, _) => Dispatcher.BeginInvoke(() => panel?.Open(Forms.Screen.PrimaryScreen!)), null, -1, false);
        panel.Open(Forms.Screen.PrimaryScreen!);
        updates.Start();
    }

    private void OpenAtTray() => panel?.Open(Forms.Screen.FromPoint(Forms.Cursor.Position));

    private void OnSnapshot(BatterySnapshot snapshot, IReadOnlyList<BatteryNotice> batteryNotices)
    {
        if (exiting)
            return;

        panel?.ShowSnapshot(snapshot);
        var updatedState = BatteryMonitor.GetTrayState(snapshot.Connected);
        if (tray is not null && updatedState != trayState)
        {
            trayState = updatedState;
            tray.Icon = icons[trayState];
            tray.Text = trayState switch
            {
                TrayBatteryState.Low => "Bluetooth Battery · Low battery",
                TrayBatteryState.Charging => "Bluetooth Battery · Charging",
                TrayBatteryState.Full => "Bluetooth Battery · Fully charged",
                _ => "Bluetooth Battery"
            };
        }

        foreach (var notice in batteryNotices)
            notices.Enqueue(notice);
        ShowNextNotification();
    }

    private void ShowNextNotification()
    {
        if (exiting || notification is not null || panel is null || !notices.TryDequeue(out var notice))
            return;

        notification = new NotificationWindow(notice, panel);
        notification.Closed += (_, _) =>
        {
            notification = null;
            Dispatcher.BeginInvoke(ShowNextNotification);
        };
        notification.Show();
    }

    private void Quit()
    {
        exiting = true;
        Shutdown();
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        exiting = !e.Cancel;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        updates?.Dispose();
        openWait?.Unregister(null);
        tray?.Dispose();
        menu?.Dispose();
        foreach (var icon in icons.Values)
            icon.Dispose();
        openSignal?.Dispose();
        if (ownsInstance)
            instance?.ReleaseMutex();
        instance?.Dispose();
        base.OnExit(e);
    }
}


