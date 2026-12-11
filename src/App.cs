using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;

internal sealed class Reading
{
    internal readonly string Id, Name, Transport, Kind, Status;
    internal readonly int? Percent;
    internal readonly DateTime Time = DateTime.Now;
    internal bool Valid { get { return Percent.HasValue || Status != "电量不可用"; } }
    internal string Value { get { return Percent.HasValue ? Percent.Value + "%" : Status; } }
    internal Reading(string id, string name, string transport, string kind, int? percent, string status)
    { Id = id; Name = name; Transport = transport; Kind = kind; Percent = percent; Status = status; }
    internal bool Low(int limit) { return Percent.HasValue ? Percent.Value <= limit : Status == "低" || Status == "极低"; }
}

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--diagnose")
        {
            var devices = Receiver.Scan().Concat(Bluetooth()).ToArray();
            File.WriteAllLines(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "diagnostics.txt"),
                devices.Select(d => d.Name + " | " + d.Transport + " | " + d.Value), Encoding.UTF8);
            return;
        }
        bool first;
        using (var activate = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\PeripheralBattery.Show"))
        using (var mutex = new Mutex(true, @"Local\PeripheralBattery", out first))
        {
            bool silent = args.Contains("--background");
            if (!first)
            {
                if (!silent) activate.Set();
                return;
            }
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            using (var tray = new BatteryTray())
            {
                var registration = ThreadPool.RegisterWaitForSingleObject(activate,
                    delegate { app.Dispatcher.BeginInvoke(new Action(tray.Show)); }, null, Timeout.Infinite, false);
                try
                {
                    if (!silent) app.Dispatcher.BeginInvoke(new Action(tray.Show));
                    app.Run();
                }
                finally { registration.Unregister(null); }
            }
        }
    }

    internal static List<Reading> Bluetooth()
    {
        var readings = new List<Reading>();
        try
        {
            string script;
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Bluetooth.ps1"))
            using (var reader = new StreamReader(stream)) script = reader.ReadToEnd();
            string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                "-NoLogo -NoProfile -NonInteractive -EncodedCommand " + encoded)
            { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            using (var process = Process.Start(start))
            {
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(20000)) { process.Kill(); return readings; }
                if (!Task.WaitAll(new Task[] { stdout, stderr }, 2000)) return readings;
                foreach (string line in stdout.Result.Split('\n'))
                {
                    string[] parts = line.Trim().Split('|');
                    if (parts.Length != 3) continue;
                    string name = Encoding.UTF8.GetString(Convert.FromBase64String(parts[1]));
                    int percent;
                    readings.Add(new Reading("ble:" + parts[0], name, "蓝牙", "设备",
                        int.TryParse(parts[2], out percent) && percent >= 0 && percent <= 100 ? (int?)percent : null, "电量不可用"));
                }
            }
        }
        catch (System.ComponentModel.Win32Exception) { }
        catch (IOException) { }
        catch (FormatException) { }
        return readings;
    }
}

internal sealed class BatteryTray : IDisposable
{
    private static readonly int[] RefreshIntervals = { 1, 2, 5, 10, 15, 30, 60 };
    private const string Preferences = @"Software\PeripheralBattery";
    private const string Startup = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private readonly Forms.NotifyIcon tray;
    private Icon batteryIcon;
    private readonly DispatcherTimer timer;
    private readonly Window panel;
    private readonly Dictionary<string, Reading> history = new Dictionary<string, Reading>();
    private readonly HashSet<string> notified = new HashSet<string>();
    private List<Reading> devices = new List<Reading>();
    private bool refreshing, settings, alerts, autostart, failed;
    private int threshold;
    private int refreshMinutes;
    private DateTime? updated;
    private Brush surface, card, ink, muted, border, accent, warning;
    private Forms.Screen screen;

    internal BatteryTray()
    {
        using (var key = Registry.CurrentUser.OpenSubKey(Preferences))
        {
            alerts = key == null || Convert.ToInt32(key.GetValue("Alerts", 1)) != 0;
            threshold = key == null ? 20 : Math.Max(5, Math.Min(50, Convert.ToInt32(key.GetValue("Threshold", 20))));
            int savedInterval;
            refreshMinutes = key != null && int.TryParse(Convert.ToString(key.GetValue("RefreshMinutes")), out savedInterval)
                && RefreshIntervals.Contains(savedInterval) ? savedInterval : 5;
        }
        using (var key = Registry.CurrentUser.OpenSubKey(Startup))
            autostart = key != null && key.GetValue("PeripheralBattery") != null;

        panel = new Window
        {
            Title = "设备电量", Width = 344, SizeToContent = SizeToContent.Height, MaxHeight = 520,
            WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = System.Windows.Media.Brushes.Transparent,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, Topmost = true
        };
        panel.Deactivated += delegate { panel.Hide(); };
        panel.PreviewKeyDown += delegate(object sender, System.Windows.Input.KeyEventArgs e) { if (e.Key == Key.Escape) panel.Hide(); };
        panel.SizeChanged += delegate { if (panel.IsVisible) Position(); };

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("查看电量", null, delegate { Show(); });
        menu.Items.Add("立即刷新", null, async delegate { await Refresh(); });
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("退出", null, delegate { Application.Current.Shutdown(); });

        tray = new Forms.NotifyIcon { Text = "设备电量", ContextMenuStrip = menu, Visible = true };
        UpdateTrayIcon();
        tray.MouseClick += delegate(object sender, Forms.MouseEventArgs e)
        {
            if (e.Button != Forms.MouseButtons.Left) return;
            if (panel.IsVisible) panel.Hide(); else Show();
        };
        timer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(refreshMinutes) };
        timer.Tick += async delegate { await Refresh(); };
        timer.Start();
        panel.Dispatcher.BeginInvoke(new Action(async delegate { await Refresh(); }));
    }

    internal void Show()
    {
        screen = Forms.Screen.PrimaryScreen;
        settings = false;
        Render();
        panel.Show();
        Position();
        panel.Activate();
    }

    private void Position()
    {
        if (screen == null) return;
        var area = screen.WorkingArea;
        var transform = PresentationSource.FromVisual(panel);
        if (transform == null) return;
        var hwnd = new WindowInteropHelper(panel).Handle;
        PlaceWindow(hwnd, area, panel.ActualWidth, panel.ActualHeight, transform.CompositionTarget.TransformToDevice);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    private static void PlaceWindow(IntPtr handle, Rectangle area, double width, double height, Matrix scale)
    {
        SetWindowPos(handle, IntPtr.Zero, area.Right - (int)Math.Ceiling(width * scale.M11) - 10,
            area.Bottom - (int)Math.Ceiling(height * scale.M22) - 10, 0, 0, 0x15);
    }

    private async Task Refresh()
    {
        if (refreshing) return;
        refreshing = true;
        failed = false;
        if (panel.IsVisible && !settings) Render();
        try
        {
            var usb = Task.Run(() => Receiver.Scan().ToList());
            var ble = Task.Run(() => Program.Bluetooth());
            await Task.WhenAll(usb, ble);
            devices = usb.Result.Concat(ble.Result).OrderBy(item => item.Kind == "鼠标" ? 0 : item.Kind == "键盘" ? 1 : 2).ToList();
            foreach (var device in devices.Where(item => item.Valid))
            {
                history[device.Id] = device;
                if (!device.Low(threshold)) notified.Remove(device.Id);
                else if (alerts && notified.Add(device.Id))
                    tray.ShowBalloonTip(5000, "外设电量低", device.Name + " · " + device.Value, Forms.ToolTipIcon.Warning);
            }
            updated = DateTime.Now;
            UpdateTrayIcon();
        }
        catch (Exception) { failed = true; }
        finally
        {
            refreshing = false;
            if (panel.IsVisible && !settings) Render();
        }
    }

    private void UpdateTrayIcon()
    {
        var lowest = devices.Where(device => device.Percent.HasValue)
            .OrderBy(device => device.Percent.Value).FirstOrDefault();
        bool low = devices.Any(device => device.Valid && device.Low(threshold));
        Icon next = DrawBattery(lowest == null ? null : lowest.Percent, low);
        tray.Icon = next;
        if (batteryIcon != null) batteryIcon.Dispose();
        batteryIcon = next;
        string tooltip = lowest != null ? "设备电量 · 最低 " + lowest.Value + " · " + lowest.Name
            : low ? "设备电量 · 有设备电量低" : "设备电量 · 暂无百分比";
        tray.Text = tooltip.Length <= 63 ? tooltip : tooltip.Substring(0, 63);
    }

    private static Icon DrawBattery(int? percent, bool low)
    {
        using (var bitmap = new Bitmap(32, 32))
        using (var graphics = Graphics.FromImage(bitmap))
        using (var outline = new System.Drawing.Pen(System.Drawing.Color.FromArgb(38, 53, 58), 2))
        using (var shell = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(239, 247, 245)))
        using (var fill = new System.Drawing.SolidBrush(low
            ? System.Drawing.Color.FromArgb(202, 104, 12) : System.Drawing.Color.FromArgb(0, 136, 113)))
        {
            graphics.FillRectangle(shell, 2, 7, 25, 18);
            graphics.FillRectangle(shell, 27, 12, 4, 8);
            graphics.DrawRectangle(outline, 2, 7, 25, 18);
            graphics.DrawLine(outline, 30, 12, 30, 20);
            if (percent.HasValue && percent.Value > 0)
                graphics.FillRectangle(fill, 5, 10, Math.Max(1, (int)Math.Round(20 * percent.Value / 100.0)), 12);
            else if (!percent.HasValue)
                graphics.DrawLine(outline, 11, 16, 18, 16);

            IntPtr handle = bitmap.GetHicon();
            try { using (Icon temporary = Icon.FromHandle(handle)) return (Icon)temporary.Clone(); }
            finally { DestroyIcon(handle); }
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);

    private static Brush Paint(string hex)
    { return new SolidColorBrush((Color)System.Windows.Media.ColorConverter.ConvertFromString(hex)); }

    private void Theme()
    {
        bool dark = Convert.ToInt32(Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) ?? 1) == 0;
        surface = Paint(dark ? "#171E23" : "#F6F9F8");
        card = Paint(dark ? "#212A30" : "#FFFFFF");
        ink = Paint(dark ? "#EFF5F4" : "#192827");
        muted = Paint(dark ? "#ABBDBD" : "#506864");
        border = Paint(dark ? "#354348" : "#D8E5E1");
        accent = Paint(dark ? "#75D3BF" : "#007D6E");
        warning = Paint(dark ? "#FFC47D" : "#975000");
    }

    private static TextBlock Text(string value, double size, Brush color, bool bold = false)
    {
        return new TextBlock { Text = value, FontSize = size, Foreground = color,
            VerticalAlignment = VerticalAlignment.Center, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, TextTrimming = TextTrimming.CharacterEllipsis };
    }

    private Button ActionButton(string label, RoutedEventHandler click)
    {
        var button = new Button { Content = label, Foreground = ink, Background = card, BorderBrush = border,
            Padding = new Thickness(9, 4, 9, 4), Cursor = Cursors.Hand };
        button.Click += click;
        return button;
    }

    private static DockPanel Row(UIElement left, UIElement right)
    {
        var row = new DockPanel();
        DockPanel.SetDock(right, Dock.Right);
        row.Children.Add(right);
        row.Children.Add(left);
        return row;
    }

    private void Render()
    {
        Theme();
        var container = new DockPanel();
        var heading = Row(Text(settings ? "设置" : "设备电量", 23, ink, true),
            settings ? ActionButton("返回", delegate { settings = false; Render(); }) :
            ActionButton(refreshing ? "读取中…" : "刷新", async delegate { await Refresh(); }));
        heading.Margin = new Thickness(0, 0, 0, 16);
        DockPanel.SetDock(heading, Dock.Top);
        container.Children.Add(heading);

        var rows = new StackPanel();
        if (settings) BuildSettings(rows);
        else
        {
            var footer = Row(Text(refreshing ? "正在读取设备…" : failed ? "刷新失败，请重试" :
                updated.HasValue ? "上次刷新 " + updated.Value.ToString("HH:mm") : "等待首次刷新", 12, muted),
                ActionButton("设置", delegate { settings = true; Render(); }));
            footer.Margin = new Thickness(0, 10, 0, 0);
            DockPanel.SetDock(footer, Dock.Bottom);
            container.Children.Add(footer);

            var live = new HashSet<string>(devices.Select(device => device.Id));
            foreach (var device in devices) rows.Children.Add(Card(device, false));
            foreach (var device in history.Values.Where(item => !live.Contains(item.Id))) rows.Children.Add(Card(device, true));
            if (rows.Children.Count == 0)
                rows.Children.Add(new TextBlock { Text = refreshing ? "正在查找无线设备…" : "当前未识别到支持的无线设备。", Foreground = muted,
                    TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) });
        }
        container.Children.Add(new ScrollViewer { Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        panel.Content = new Border { Child = container, Background = surface, BorderBrush = border, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(18), Padding = new Thickness(16), Margin = new Thickness(8),
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 13, ShadowDepth = 1, Opacity = 0.25 } };
    }

    private Border Card(Reading device, bool missing)
    {
        Reading last;
        history.TryGetValue(device.Id, out last);
        bool current = !missing && device.Valid;
        string value = current ? device.Value : last == null ? "电量不可用" : "上次 " + last.Value;
        Brush tone = current ? (device.Low(threshold) ? warning : accent) : muted;
        var body = new StackPanel();
        var title = Text(device.Name, 14, ink, true);
        title.ToolTip = device.Name;
        var content = new DockPanel();
        content.Children.Add(new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(device.Kind == "鼠标"
                ? "M7,2 C3,2 2,5 2,8 L2,12 C2,15 4,17 7,17 C10,17 12,15 12,12 L12,8 C12,5 11,2 7,2 M7,3 L7,8"
                : "M2,4 L16,4 L16,14 L2,14 Z M4,7 L6,7 M8,7 L10,7 M12,7 L14,7 M4,10 L6,10 M8,10 L14,10"),
            Stroke = muted, StrokeThickness = 1.25, Width = 16, Height = 17, Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0)
        });
        content.Children.Add(title);
        body.Children.Add(Row(content, Text(value, current ? 20 : 12, tone, true)));
        string detail = device.Transport + (device.Kind == "设备" ? "" : "  ·  " + device.Kind);
        if (current && device.Low(threshold)) detail += "  ·  电量低";
        if (!current && last != null) detail += "  ·  " + last.Time.ToString("MM-dd HH:mm");
        if (missing) detail += "  ·  暂未响应";
        body.Children.Add(Text(detail, 12, muted));
        if (current && device.Percent.HasValue)
            body.Children.Add(new ProgressBar { Value = device.Percent.Value, Maximum = 100, Height = 4,
                Margin = new Thickness(0, 9, 0, 0), Foreground = tone, Background = border, BorderThickness = new Thickness(0) });
        return new Border { Child = body, Padding = new Thickness(12), Margin = new Thickness(0, 0, 0, 7),
            Background = card, BorderBrush = border, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12) };
    }

    private void BuildSettings(StackPanel rows)
    {
        AddToggle(rows, "低电量提醒", alerts, value => { alerts = value; Save(); });
        var selector = new ComboBox { MinWidth = 60 };
        selector.ItemsSource = Enumerable.Range(5, 46).ToArray();
        selector.SelectedItem = threshold; AutomationProperties.SetName(selector, "低电量提醒阈值");
        selector.SelectionChanged += delegate { if (selector.SelectedItem is int) { threshold = (int)selector.SelectedItem; Save(); UpdateTrayIcon(); } };
        var limit = Row(Text("提醒阈值 (%)", 14, ink), selector);
        limit.Margin = new Thickness(0, 8, 0, 14);
        rows.Children.Add(limit);
        var interval = new ComboBox { ItemsSource = RefreshIntervals, SelectedItem = refreshMinutes, MinWidth = 60 };
        AutomationProperties.SetName(interval, "自动刷新间隔（分钟）");
        interval.SelectionChanged += delegate
        {
            if (!(interval.SelectedItem is int)) return;
            refreshMinutes = (int)interval.SelectedItem;
            timer.Stop();
            timer.Interval = TimeSpan.FromMinutes(refreshMinutes);
            timer.Start();
            Save();
        };
        var refresh = Row(Text("自动刷新间隔（分钟）", 14, ink), interval);
        refresh.Margin = new Thickness(0, 0, 0, 14);
        rows.Children.Add(refresh);
        AddToggle(rows, "开机启动", autostart, value =>
        {
            using (var key = Registry.CurrentUser.CreateSubKey(Startup))
            {
                if (value) key.SetValue("PeripheralBattery", "\"" + Assembly.GetExecutingAssembly().Location + "\" --background");
                else key.DeleteValue("PeripheralBattery", false);
            }
            autostart = value;
        });
    }

    private void AddToggle(StackPanel rows, string label, bool current, Action<bool> change)
    {
        var check = new CheckBox { Content = label, Foreground = ink, IsChecked = current, Margin = new Thickness(0, 5, 0, 5) };
        check.Checked += delegate { change(true); };
        check.Unchecked += delegate { change(false); };
        rows.Children.Add(check);
    }

    private void Save()
    {
        using (var key = Registry.CurrentUser.CreateSubKey(Preferences))
        {
            key.SetValue("Alerts", alerts ? 1 : 0);
            key.SetValue("Threshold", threshold);
            key.SetValue("RefreshMinutes", refreshMinutes);
        }
    }

    public void Dispose()
    {
        timer.Stop();
        tray.Visible = false;
        tray.ContextMenuStrip.Dispose();
        tray.Dispose();
        if (batteryIcon != null) batteryIcon.Dispose();
    }
}
