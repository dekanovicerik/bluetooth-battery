using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using SystemColors = System.Windows.SystemColors;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;
using Color = System.Windows.Media.Color;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace BluetoothBattery;

public partial class MainWindow : Window
{
    private const int BottomInset = 28;
    private readonly BluetoothUpdates updates;
    private bool placementPending;
    private Forms.Screen? screen;
    private IReadOnlyList<DeviceBattery>? lastReading;
    private IReadOnlyList<PairedDevice>? lastOffline;
    private PairedDevice? connecting;
    private string? disconnectingId;
    internal MainWindow(BluetoothUpdates updates)
    {
        this.updates = updates;
        InitializeComponent();
        Deactivated += (_, _) => Dismiss();
        SizeChanged += (_, _) => SchedulePlacement();
        DpiChanged += (_, _) => SchedulePlacement();
        SystemEvents.UserPreferenceChanged += OnPreferenceChanged;
        Closed += (_, _) =>
        {
            SystemEvents.UserPreferenceChanged -= OnPreferenceChanged;
        };
    }

    public void Open(Forms.Screen target)
    {
        if (IsVisible)
        {
            Activate();
            return;
        }

        screen = target;
        ApplyTheme();
        Subtitle.Text = "Checking connected devices…";
        Rows.Children.Clear();
        lastReading = null;
        lastOffline = null;
        OtherDevices.IsExpanded = false;
        PairedRows.Children.Clear();
        ConnectionFeedback.Visibility = Visibility.Collapsed;
        DisconnectFeedback.Visibility = Visibility.Collapsed;

        var handle = new WindowInteropHelper(this).EnsureHandle();
        int rounded = 2;
        DwmSetWindowAttribute(handle, 33, ref rounded, sizeof(int));
        Place();
        Show();
        Place();
        SchedulePlacement();
        Activate();
        if (updates.Current is { } snapshot)
            ShowSnapshot(snapshot);
    }

    private void Dismiss()
    {
        if (!IsVisible)
            return;

        Hide();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Dismiss();
            e.Handled = true;
        }

        base.OnPreviewKeyDown(e);
    }

    private void SchedulePlacement()
    {
        if (placementPending)
            return;

        placementPending = true;
        // SizeToContent can update the native window after WPF raises SizeChanged.
        Dispatcher.BeginInvoke(() =>
        {
            placementPending = false;
            if (IsVisible)
                Place();
        }, DispatcherPriority.Loaded);
    }

    private void Place()
    {
        if (screen is null)
            return;

        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero || !GetWindowRect(handle, out var rect))
            return;

        var work = screen.WorkingArea;
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleY;
        DeviceScroll.MaxHeight = Math.Clamp(work.Height / scale - 150 - BottomInset, 0, 392);
        int margin = (int)Math.Round(12 * scale);
        int left = Math.Max(work.Left + margin, work.Right - (rect.Right - rect.Left) - margin);
        int bottomMargin = (int)Math.Round(BottomInset * scale);
        int top = Math.Max(work.Top + margin, work.Bottom - (rect.Bottom - rect.Top) - bottomMargin);
        SetWindowPos(handle, IntPtr.Zero, left, top, 0, 0, 0x0015);
    }

    private async void RefreshClicked(object sender, RoutedEventArgs e)
    {
        RefreshButton.IsEnabled = false;
        try { await updates.RefreshAsync(readSubscriptions: true); }
        finally { RefreshButton.IsEnabled = true; }
    }

    internal void ShowSnapshot(BatterySnapshot snapshot)
    {
        if (!IsVisible)
            return;

        var readings = snapshot.Connected;
        Subtitle.Text = readings.Count switch
        {
            0 => "No connected Bluetooth devices",
            1 => "1 connected device",
            _ => $"{readings.Count} connected devices"
        };
        if (lastReading is null || !lastReading.SequenceEqual(readings))
        {
            ShowReadings(readings);
            lastReading = readings;
        }

        if (lastOffline is null || !lastOffline.SequenceEqual(snapshot.Offline))
        {
            lastOffline = snapshot.Offline;
            ShowPairedDevices();
        }
    }

    internal void ShowReadError()
    {
        if (!IsVisible)
            return;

        Subtitle.Text = lastReading is { Count: > 0 } ? "Showing last readings" : "Couldn’t check Bluetooth";
        if (lastReading is not { Count: > 0 })
            ShowMessage("Select Refresh to try again.");
    }

    private void ShowReadings(IReadOnlyList<DeviceBattery> readings)
    {
        Rows.Children.Clear();
        if (readings.Count == 0)
        {
            ShowMessage("Connect a paired device below or open Bluetooth settings.");
            return;
        }

        foreach (var device in readings)
        {
            var content = new Grid();
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(42) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var symbol = new Border
            {
                Width = 32, Height = 32, CornerRadius = new CornerRadius(8),
                VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
                Child = CreateGlyph(device.Kind switch
                {
                    DeviceKind.Audio or DeviceKind.Headphones => "\uE7F6",
                    DeviceKind.Mouse => "\uE962",
                    DeviceKind.Keyboard => "\uE765",
                    DeviceKind.Controller => "\uE7FC",
                    DeviceKind.Phone => "\uE8EA",
                    _ => "\uE702"
                }, 15, "AccentBrush")
            };
            symbol.SetResourceReference(Border.BackgroundProperty, "TintBrush");
            content.Children.Add(symbol);

            var identity = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
            identity.Children.Add(new TextBlock
            {
                Text = device.Name, FontSize = 14, FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = device.Name
            });
            var detail = new TextBlock
            {
                Text = disconnectingId == device.Id ? "Disconnecting…" :
                    device.EstimatedFull ? "Charged (estimated)" : device.IsFullOnPower ? "Fully charged" : device.IsCharging ? "Charging" :
                    device.Percent is null ? "Battery unavailable" : "Battery level",
                FontSize = 12, Margin = new Thickness(0, 2, 0, 0)
            };
            detail.SetResourceReference(TextBlock.ForegroundProperty, device.IsCharging || device.IsFullOnPower ? "ChargeBrush" : "SecondaryBrush");
            identity.Children.Add(detail);
            Grid.SetColumn(identity, 1);
            content.Children.Add(identity);

            var battery = new StackPanel { VerticalAlignment = VerticalAlignment.Center, MinWidth = 56 };
            var readout = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
            if (device.IsCharging)
            {
                var bolt = CreateGlyph(device.IsFullOnPower ? "\uE73E" : "\uE945", 12, "ChargeBrush");
                bolt.Margin = new Thickness(0, 0, 5, 0);
                if (device.IsCharging && SystemParameters.ClientAreaAnimation &&
                    (int?)Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced",
                        "TaskbarAnimations", 1) != 0)
                {
                    bolt.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, 0.45, TimeSpan.FromSeconds(0.9))
                    {
                        AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever
                    });
                }
                readout.Children.Add(bolt);
            }

            var percentage = new TextBlock
            {
                Text = device.Percent is int value ? $"{value}%" : "—",
                FontWeight = FontWeights.SemiBold, FontSize = 16
            };
            readout.Children.Add(percentage);
            battery.Children.Add(readout);

            if (device.Percent is int percent)
            {
                var fill = new Border
                {
                    Width = 56 * percent / 100.0,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
                    CornerRadius = new CornerRadius(2)
                };
                fill.SetResourceReference(Border.BackgroundProperty,
                    device.IsCharging || device.IsFullOnPower ? "ChargeBrush" :
                    percent <= BatteryMonitor.LowThreshold ? "LowBrush" : "AccentBrush");

                var track = new Border
                {
                    Height = 4, Width = 56, Margin = new Thickness(0, 5, 0, 0), CornerRadius = new CornerRadius(2),
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Right, Child = fill
                };
                track.SetResourceReference(Border.BackgroundProperty, "TrackBrush");
                battery.Children.Add(track);
            }

            Grid.SetColumn(battery, 2);
            content.Children.Add(battery);
            bool supportsDisconnect = device.AudioContainerId.HasValue;
            var action = new System.Windows.Controls.Button
            {
                Content = supportsDisconnect ? CreateDisconnectedGlyph() : CreateGlyph("\uE713", 14, "SecondaryBrush"),
                ToolTip = supportsDisconnect ? "Disconnect" : "Bluetooth settings",
                Style = (Style)FindResource("ControlButton"),
                Width = 32, Height = 33, Padding = new Thickness(0),
                Margin = new Thickness(7, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                IsEnabled = disconnectingId is null && connecting is null
            };
            System.Windows.Automation.AutomationProperties.SetName(action,
                supportsDisconnect ? $"Disconnect {device.Name}" : $"Manage {device.Name} in Bluetooth settings");
            action.Click += async (_, _) => await DisconnectAsync(device);
            Grid.SetColumn(action, 3);
            content.Children.Add(action);
            Rows.Children.Add(Card(content));
        }
    }

    private void ShowPairedDevices()
    {
        PairedRows.Children.Clear();
        if (lastOffline is null || lastOffline.Count == 0)
        {
            var empty = new TextBlock { Text = "No other paired devices", FontSize = 12, Margin = new Thickness(9, 3, 0, 7) };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryBrush");
            PairedRows.Children.Add(empty);
            return;
        }

        foreach (var device in lastOffline)
        {
            var isConnecting = connecting?.Id == device.Id;
            var content = new Grid();
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(29) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var icon = CreateDisconnectedGlyph();
            icon.ToolTip = "Disconnected";
            content.Children.Add(icon);

            var identity = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
            identity.Children.Add(new TextBlock
            {
                Text = device.Name, FontSize = 13, FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = device.Name
            });
            var detail = new TextBlock { Text = isConnecting ? "Connecting…" : "Disconnected", FontSize = 11 };
            detail.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryBrush");
            identity.Children.Add(detail);
            Grid.SetColumn(identity, 1);
            content.Children.Add(identity);

            var label = device.CanConnect ? "Connect" : "Settings";
            var button = new System.Windows.Controls.Button
            {
                Content = label, Style = (Style)FindResource("ControlButton"), VerticalAlignment = VerticalAlignment.Center,
                IsEnabled = connecting is null && disconnectingId is null, FontSize = 12,
                ToolTip = device.CanConnect ? $"Connect {device.Name}" : "Connect in Bluetooth settings"
            };
            System.Windows.Automation.AutomationProperties.SetName(button, $"Connect {device.Name}" +
                (device.CanConnect ? "" : " in Bluetooth settings"));
            button.Click += async (_, _) => await ConnectAsync(device);
            Grid.SetColumn(button, 2);
            content.Children.Add(button);

            var card = Card(content);
            card.MinHeight = 46;
            card.Padding = new Thickness(8, 4, 5, 4);
            PairedRows.Children.Add(card);
        }
    }

    private async Task DisconnectAsync(DeviceBattery device)
    {
        if (disconnectingId is not null || connecting is not null)
            return;

        if (!device.AudioContainerId.HasValue)
        {
            OpenBluetoothSettings();
            return;
        }

        disconnectingId = device.Id;
        DisconnectFeedback.Visibility = Visibility.Collapsed;
        ShowReadings(lastReading ?? []);
        ShowPairedDevices();
        bool disconnected = false;
        try
        {
            disconnected = await updates.ChangeConnectionAsync(token => BluetoothReader.DisconnectAsync(device, token), device.Id);
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or OperationCanceledException)
        {
        }
        finally
        {
            disconnectingId = null;
        }

        if (IsVisible && !disconnected)
        {
            DisconnectFeedback.Text = $"Couldn’t disconnect {device.Name}. Try Bluetooth settings.";
            DisconnectFeedback.Visibility = Visibility.Visible;
        }

        if (IsVisible)
        {
            ShowReadings(lastReading ?? []);
            ShowPairedDevices();
        }

        await updates.RefreshAsync(poll: false);
    }

    private async Task ConnectAsync(PairedDevice device)
    {
        if (connecting is not null || disconnectingId is not null)
            return;

        if (!device.CanConnect)
        {
            OpenBluetoothSettings();
            return;
        }

        connecting = device;
        ConnectionFeedback.Visibility = Visibility.Collapsed;
        DisconnectFeedback.Visibility = Visibility.Collapsed;
        ShowPairedDevices();
        bool connected = false;
        try
        {
            connected = await updates.ChangeConnectionAsync(token => BluetoothReader.ConnectAsync(device, token));
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or OperationCanceledException)
        {
        }
        finally
        {
            connecting = null;
            if (IsVisible)
                ShowPairedDevices();
        }

        if (IsVisible && !connected)
        {
            ConnectionFeedback.Text = $"Couldn’t connect to {device.Name}. Check that it’s on and nearby, or use Bluetooth settings.";
            ConnectionFeedback.Visibility = Visibility.Visible;
        }

        if (IsVisible)
            await updates.RefreshAsync(poll: false);
    }

    private Border Card(UIElement content)
    {
        var card = new Border
        {
            Child = content, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1),
            Padding = new Thickness(11, 10, 11, 10), Margin = new Thickness(0, 0, 0, 5), MinHeight = 59
        };
        card.SetResourceReference(Border.BackgroundProperty, "CardBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "StrokeBrush");
        return card;
    }

    private void ShowMessage(string message)
    {
        Rows.Children.Clear();
        var text = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        text.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryBrush");
        Rows.Children.Add(Card(text));
    }

    private static Grid CreateDisconnectedGlyph()
    {
        var statusGlyph = CreateGlyph("\uE702", 14, "SecondaryBrush");
        statusGlyph.Opacity = 0.65;
        var icon = new Grid { Width = 24, Height = 25, HorizontalAlignment = System.Windows.HorizontalAlignment.Left };
        icon.Children.Add(statusGlyph);
        var marker = new Border
        {
            Width = 11, Height = 11, CornerRadius = new CornerRadius(5.5),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
            Child = CreateGlyph("\uE711", 6, "SecondaryBrush")
        };
        marker.SetResourceReference(Border.BackgroundProperty, "CardBrush");
        icon.Children.Add(marker);
        return icon;
    }

    private static TextBlock CreateGlyph(string glyph, double size, string brush)
    {
        var icon = new TextBlock
        {
            Text = glyph, FontFamily = new System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = size, HorizontalAlignment = System.Windows.HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        icon.SetResourceReference(TextBlock.ForegroundProperty, brush);

        return icon;
    }

    private void OnPreferenceChanged(object sender, UserPreferenceChangedEventArgs e) =>
        Dispatcher.BeginInvoke(ApplyTheme);

    private void ApplyTheme()
    {
        bool dark = (int?)Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "SystemUsesLightTheme", 1) == 0;
        bool contrast = SystemParameters.HighContrast;
        SetBrush("PanelBrush", "#F8F9FC", "#202126", SystemColors.WindowColor);
        SetBrush("CardBrush", "#FFFFFF", "#2B2C32", SystemColors.WindowColor);
        SetBrush("FooterBrush", "#EFF1F6", "#25262C", SystemColors.WindowColor);
        SetBrush("TextBrush", "#17191D", "#F7F7FA", SystemColors.WindowTextColor);
        SetBrush("SecondaryBrush", "#515966", "#C0C3CD", SystemColors.WindowTextColor);
        SetBrush("StrokeBrush", "#E0E2E9", "#3B3D46", SystemColors.WindowTextColor);
        SetBrush("HoverBrush", "#E4E8F0", "#3D404A", SystemColors.ControlColor);
        SetBrush("TintBrush", "#E5F0FE", "#253D55", SystemColors.WindowColor);
        SetBrush("TrackBrush", "#E1E5EC", "#464B57", SystemColors.ControlColor);
        SetBrush("AccentBrush", "#005FB8", "#72BCFF", SystemColors.WindowTextColor);
        SetBrush("ChargeBrush", "#0E7247", "#70E3A7", SystemColors.WindowTextColor);
        SetBrush("LowBrush", "#AE4221", "#FFA383", SystemColors.WindowTextColor);

        var handle = new WindowInteropHelper(this).Handle;
        if (handle != IntPtr.Zero)
        {
            int darkWindow = dark && !contrast ? 1 : 0;
            DwmSetWindowAttribute(handle, 20, ref darkWindow, sizeof(int));
        }

        void SetBrush(string name, string light, string night, Color highContrast)
        {
            var brush = new SolidColorBrush(contrast ? highContrast :
                (Color)System.Windows.Media.ColorConverter.ConvertFromString(dark ? night : light));
            brush.Freeze();
            Resources[name] = brush;
        }
    }

    private void SettingsClicked(object sender, RoutedEventArgs e) => OpenBluetoothSettings();

    private void OpenBluetoothSettings()
    {
        Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true })?.Dispose();
        Dismiss();
    }

    private void DismissClicked(object sender, RoutedEventArgs e) => Dismiss();

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out Rect rect);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}













