using System.IO;
using System.Media;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;
using Wpf = System.Windows;

namespace BluetoothBattery;

internal sealed class NotificationWindow : Window
{
    private readonly DispatcherTimer timer;
    private readonly MainWindow panel;
    private readonly Stream soundStream;
    private readonly SoundPlayer sound;

    public NotificationWindow(BatteryNotice notice, MainWindow panel)
    {
        this.panel = panel;
        Title = notice.Title;
        Width = 336;
        SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        Topmost = true;
        UseLayoutRounding = true;
        FontFamily = new Wpf.Media.FontFamily("Segoe UI Variable, Segoe UI");

        bool dark = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "SystemUsesLightTheme", 1) is 0;
        bool contrast = SystemParameters.HighContrast;
        var (glyph, light, night, lightTint, nightTint) = notice.Kind switch
        {
            BatteryNoticeKind.Low => ("\uE7BA", "#A42132", "#FF9DA5", "#FBE7EA", "#532930"),
            BatteryNoticeKind.Charging => ("\uE945", "#126743", "#8DE8AE", "#E0F4E9", "#204B37"),
            BatteryNoticeKind.Full => ("\uE73E", "#126743", "#8DE8AE", "#E0F4E9", "#204B37"),
            BatteryNoticeKind.Unplugged => ("\uE945", "#515966", "#C0C3CD", "#ECEDF2", "#3B3D46"),
            BatteryNoticeKind.Connected => ("\uE702", "#005FB8", "#80C5FF", "#E6F0FC", "#233F58"),
            _ => ("\uE711", "#515966", "#C0C3CD", "#ECEDF2", "#3B3D46")
        };

        Background = Brush("#F8F9FC", "#202126", Wpf.SystemColors.WindowBrush);
        var accent = Brush(light, night, Wpf.SystemColors.WindowTextBrush);
        var card = new Border
        {
            Background = Background,
            BorderBrush = Brush("#D8DCE5", "#42444D", Wpf.SystemColors.WindowTextBrush),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8)
        };
        var grid = new Grid { Margin = new Thickness(12, 12, 14, 12) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var badge = new Border
        {
            CornerRadius = new CornerRadius(9),
            Width = 37,
            Height = 37,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
            Background = Brush(lightTint, nightTint, Wpf.SystemColors.WindowBrush),
            Child = new TextBlock
            {
                Text = glyph, FontSize = 17, FontFamily = new Wpf.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                Foreground = accent, HorizontalAlignment = Wpf.HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        grid.Children.Add(badge);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock
        {
            Text = notice.Title, FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = accent
        });
        text.Children.Add(new TextBlock
        {
            Text = notice.Message, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0),
            Foreground = Brush("#515966", "#C0C3CD", Wpf.SystemColors.WindowTextBrush)
        });
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        var dismiss = new Wpf.Controls.Button
        {
            Width = 28, Height = 28, Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Top, Focusable = false,
            ToolTip = "Dismiss notification",
            Template = DismissTemplate(Brush("#E4E8F0", "#3B3D46", Wpf.SystemColors.ControlBrush)),
            Content = new TextBlock
            {
                Text = "\uE711", FontSize = 12,
                FontFamily = new Wpf.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                Foreground = Brush("#515966", "#C0C3CD", Wpf.SystemColors.WindowTextBrush)
            }
        };
        AutomationProperties.SetName(dismiss, "Dismiss notification");
        dismiss.Click += (_, _) => Close();
        Grid.SetColumn(dismiss, 2);
        grid.Children.Add(dismiss);
        card.Child = grid;
        Content = card;

        soundStream = Wpf.Application.GetResourceStream(new Uri($"Notice{notice.Kind}.wav", UriKind.Relative)).Stream;
        sound = new SoundPlayer(soundStream);
        timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        timer.Tick += (_, _) => Close();
        Closed += (_, _) =>
        {
            timer.Stop();
            sound.Dispose();
            soundStream.Dispose();
        };

        SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            int rounded = 2;
            DwmSetWindowAttribute(handle, 33, ref rounded, sizeof(int));
            HwndSource.FromHwnd(handle)?.AddHook(KeepCurrentFocus);
        };
        Loaded += (_, _) =>
        {
            Place();
            timer.Start();
            try { sound.Play(); }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException) { }
        };
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(Place, DispatcherPriority.Loaded);
        SizeChanged += (_, _) => Place();

        Wpf.Media.Brush Brush(string day, string evening, Wpf.Media.Brush highContrast) =>
            contrast ? highContrast : (Wpf.Media.Brush)new BrushConverter().ConvertFromString(dark ? evening : day)!;
    }

    private static ControlTemplate DismissTemplate(Wpf.Media.Brush hover)
    {
        var surface = new FrameworkElementFactory(typeof(Border), "Surface");
        surface.SetValue(Border.BackgroundProperty, Wpf.Media.Brushes.Transparent);
        surface.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));

        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(HorizontalAlignmentProperty, Wpf.HorizontalAlignment.Center);
        content.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        surface.AppendChild(content);

        var template = new ControlTemplate(typeof(Wpf.Controls.Button)) { VisualTree = surface };
        var hoverTrigger = new Trigger { Property = IsMouseOverProperty, Value = true };
        hoverTrigger.Setters.Add(new Setter(Border.BackgroundProperty, hover, "Surface"));
        template.Triggers.Add(hoverTrigger);
        var pressed = new Trigger { Property = Wpf.Controls.Button.IsPressedProperty, Value = true };
        pressed.Setters.Add(new Setter(OpacityProperty, 0.65, "Surface"));
        template.Triggers.Add(pressed);
        return template;
    }

    private static IntPtr KeepCurrentFocus(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WmMouseActivate = 0x0021;
        const int DoNotActivate = 3;
        if (message != WmMouseActivate)
            return IntPtr.Zero;

        // Leave focus in the current app while forwarding the click to the dismiss button.
        handled = true;
        return new IntPtr(DoNotActivate);
    }

    private void Place()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero || !GetWindowRect(handle, out var rect))
            return;

        var screen = Forms.Screen.PrimaryScreen!;
        Drawing.Rectangle area = screen.WorkingArea;
        int margin = (int)Math.Round(16 * VisualTreeHelper.GetDpi(this).DpiScaleY);
        int height = rect.Bottom - rect.Top;
        int top = area.Bottom - height - margin;
        if (panel.IsVisible)
        {
            var panelHandle = new WindowInteropHelper(panel).Handle;
            if (Forms.Screen.FromHandle(panelHandle).DeviceName == screen.DeviceName &&
                GetWindowRect(panelHandle, out var panelRect) && panelRect.Top - height - margin >= area.Top)
                top = Math.Min(top, panelRect.Top - height - margin);
        }

        SetWindowPos(handle, IntPtr.Zero, area.Right - (rect.Right - rect.Left) - margin,
            top, 0, 0, 0x0015);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out Rect rect);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}


