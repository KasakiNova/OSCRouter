using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Net;
using System.Net.Sockets;
using System.Text;
using OscRouter;
using Wpf.Ui.Appearance;

static class Checks
{
    const string Eye = "/avatar/parameters/EyeLeft";
    static void Check(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }

    static Socket Local()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
            { ReceiveTimeout = 1000, ReceiveBufferSize = 1024 * 1024, ExclusiveAddressUse = true };
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return socket;
    }
    static int Port(Socket socket) => ((IPEndPoint)socket.LocalEndPoint!).Port;
    static Target Destination(Socket socket) => new("127.0.0.1", Port(socket));
    static byte[] Number(int value)
    {
        byte[] bytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        return bytes;
    }
    static byte[] StringBytes(string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        Array.Resize(ref bytes, (bytes.Length + 4) & ~3);
        return bytes;
    }
    static byte[] Packet(string path, int value) => [.. StringBytes(path), .. StringBytes(",i"), .. Number(value)];
    static byte[] Bundle(int stamp, params byte[][] items) => [.. StringBytes("#bundle"), .. Number(0), .. Number(stamp),
        .. items.SelectMany(item => Number(item.Length).Concat(item))];
    static void Expect(Socket socket, byte[] expected)
    {
        byte[] buffer = new byte[65536];
        int size = socket.Receive(buffer);
        Check(expected.AsSpan().SequenceEqual(buffer.AsSpan(0, size)), "Unexpected UDP payload or duplicate");
    }
    static void Pump() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
    static void Click(Button button)
    {
        Check(button.IsEnabled && button.IsVisible, $"Cannot click {button.Content}");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
    }
    static void Capture(Window window, string name)
    {
        window.UpdateLayout();
        var view = (FrameworkElement)window.Content;
        var bitmap = new RenderTargetBitmap((int)view.ActualWidth, (int)view.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(view);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create($"agent_tmp/{name}.png");
        png.Save(file);
    }
    static void WaitFor(Func<bool> ready, string reason)
    {
        var timer = Stopwatch.StartNew();
        while (!ready() && timer.ElapsedMilliseconds < 1500) { Pump(); Thread.Sleep(5); }
        Check(ready(), reason);
    }

    [STAThread]
    static void Main(string[] args)
    {
        var app = new App();
        app.InitializeComponent();
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        using var main = Local();
        using var mirror = Local();
        using var other = Local();
        using var sender = Local();
        using var sender2 = Local();
        using var port1 = Local();
        using var port2 = Local();
        var a = (IPEndPoint)port1.LocalEndPoint!;
        var b = (IPEndPoint)port2.LocalEndPoint!;
        var copy = Destination(mirror);
        var config = new Settings([new(a.Port), new(b.Port)], Destination(main),
            [new(0, Match.通配, "/avatar/*/Eye*", copy), new(a.Port, Match.精确, Eye, copy),
             new(a.Port, Match.前缀, "/avatar/parameters/Eye", Destination(other))], new());
        if (args.Contains("--bench")) config = config with { Copies = [config.Copies[0]] };
        using var router = new Router(config);
        port1.Dispose();
        port2.Dispose();
        Directory.CreateDirectory("agent_tmp");
        string file = Path.GetFullPath($"agent_tmp/check-{Guid.NewGuid()}.json");
        try
        {
            var window = new MainWindow(router, file);
            window.Show();
            Pump();
            Check(router.Active == 2, "Both listeners must start");
            if (args.Contains("--bench"))
            {
                Benchmark(main, mirror, sender, sender2, a, b);
                window.Close();
                return;
            }
            const string personalize = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
            bool windowsDark = Microsoft.Win32.Registry.GetValue(personalize, "AppsUseLightTheme", 1) is 0;
            void CheckTheme(bool dark)
            {
                Check(ApplicationThemeManager.GetAppTheme() == (dark ? ApplicationTheme.Dark : ApplicationTheme.Light), "Unexpected application theme");
                Check((((SolidColorBrush)window.Paths.Background).Color.R < 128) == dark, "Table did not change with theme");
                Check((((SolidColorBrush)window.Counters.Foreground).Color.R > 128) == dark, "Status bar contrast lost");
                Check(window.ThemeButton.ActualWidth >= 90, "Theme action clipped");
                Check(((SolidColorBrush)window.TargetAddress.Foreground).Color ==
                    (dark ? ApplicationAccentColorManager.SecondaryAccent : ApplicationAccentColorManager.PrimaryAccent), "Wrong accent for current theme");
            }
            Check(window.FollowSystem.IsChecked == true, "Default mode must follow Windows");
            CheckTheme(windowsDark);
            File.WriteAllText(file, """{"Inputs":[{"Port":9100}],"Main":{"Host":"127.0.0.1","Port":9000},"Copies":[],"Trusted":{}}""", Encoding.UTF8);
            Check(Settings.Load(file).DarkMode == null, "Old settings should follow Windows");
            Check(!Settings.Load(file).CloseToTray && window.CloseToTray.IsChecked == false, "Close must exit by default");
            File.Delete(file);
            var accentKey = SystemColors.AccentColorKey;
            var system = SystemColors.AccentColor;
            Check(ApplicationAccentColorManager.SystemAccent == system, "Startup accent differs from Windows");
            var alternate = system == Colors.Coral ? Colors.SteelBlue : Colors.Coral;
            window.Resources[accentKey] = alternate;
            Pump();
            Check(ApplicationAccentColorManager.SystemAccent == alternate, "Live accent change ignored");
            window.Resources.Remove(accentKey);
            Pump();
            Check(ApplicationAccentColorManager.SystemAccent == system &&
                ((SolidColorBrush)window.FindResource("SelectionTint")).Color == ((SolidColorBrush)window.TargetAddress.Foreground).Color,
                "Windows accent not restored across controls");
            CheckTheme(windowsDark);
            Check(Settings.Load(file).Main == new Target("127.0.0.1", 9000) && Settings.Load(file).Inputs.Single() == new Input(9100), "Default endpoints");
            var wildcard = config.Copies[0].Compile();
            Check(wildcard(Eye) && !wildcard("/avatar/a/b/Eye") && !wildcard("/avatar/x/eyeLeft") &&
                new Rule(0, Match.通配, "/avatar/**", copy).Compile()("/avatar/a/b/Eye"), "Glob depth or case");
            foreach (var bad in new[] { config with { Main = new("127.0.0.1", a.Port) },
                config with { Copies = [new(0, Match.精确, Eye, new("127.0.0.1", b.Port))] },
                config with { Inputs = [new(a.Port), new(a.Port)] } })
            {
                try { router.Apply(bad); throw new InvalidOperationException("Unsafe settings accepted"); }
                catch (ArgumentException) { }
            }
            try { router.Apply(config with { Inputs = [.. config.Inputs, new(Port(sender))] }); throw new InvalidOperationException("Occupied port accepted"); }
            catch (IOException) { }
            var eye = Packet(Eye, 42);
            byte[] chat = [.. StringBytes("/chatbox/input"), .. StringBytes(",sTF"), .. StringBytes("测试")];
            var mixed = Bundle(1, chat, Bundle(2, eye, chat));
            sender.SendTo(mixed, a);
            Expect(main, mixed);
            Expect(mirror, Bundle(1, Bundle(2, eye)));
            Expect(other, Bundle(1, Bundle(2, eye)));
            sender2.SendTo(eye, a);
            Expect(main, eye); Expect(mirror, eye); Expect(other, eye);
            sender2.SendTo(eye, b);
            Expect(main, eye); Expect(mirror, eye);
            var grid = window.Paths;
            MainWindow.PathRow Row(int index) => (MainWindow.PathRow)grid.Items[index];
            WaitFor(() => grid.Items.Count == 2 && Row(1).State.Contains("拆分"), "Same-port conflict missing");
            Check(Row(0).Value == "测试 true false" && Row(1).Value == "42" && Row(1).Count == 2, "Monitor values and counts");
            Check(window.Activity.Text == "正在接收", "Live activity indicator missing");
            window.Inputs.SelectedIndex = 1;
            WaitFor(() => grid.Items.Count == 1 && Row(0).State == "多入口冲突", "Cross-port conflict missing");
            window.Inputs.SelectedIndex = 0;
            grid.SelectedIndex = 1;
            Pump();
            if (args.Contains("--picture")) Capture(window, windowsDark ? "dark" : "light");
            Click(window.ThemeButton);
            CheckTheme(!windowsDark);
            Check(window.Notice.Foreground == window.FindResource("SystemFillColorCautionBrush"), "Conflict color did not change with theme");
            Check(window.FollowSystem.IsChecked == false && Settings.Load(file).DarkMode == !windowsDark, "Manual selection not saved");
            Check(grid.SelectedIndex == 1 && router.Active == 2, "Theme switch reset monitor");
            if (args.Contains("--picture")) Capture(window, windowsDark ? "light" : "dark");
            Click(window.ThemeButton);
            CheckTheme(windowsDark);
            Click(window.ThemeButton);
            window.FollowSystem.IsChecked = true;
            window.FollowSystem.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            Pump();
            CheckTheme(windowsDark);
            Check(Settings.Load(file).DarkMode == null, "Automatic selection not saved");
            window.Search.Text = "not-found";
            Check(grid.Items.Count == 0, "Nonmatching paths still visible");
            Check(!window.CopyButton.IsEnabled && !window.TrustButton.IsEnabled, "Hidden selection still actionable");
            window.Search.Text = "eyeleft";
            Check(grid.Items.Count == 1 && Row(0).Path == Eye, "Case-insensitive path filter");
            grid.SelectedIndex = 0;
            window.Dispatcher.InvokeAsync(() =>
            {
                var dialog = window.OwnedWindows.OfType<Window>().Single();
                var form = ((StackPanel)dialog.Content).Children.OfType<StackPanel>().Single();
                var fields = form.Children.OfType<ComboBox>().ToArray();
                var text = form.Children.OfType<TextBox>().ToArray();
                Check((Input?)fields[0].SelectedItem == config.Inputs[0] && (Match?)fields[1].SelectedItem == Match.精确 &&
                    text[0].Text == Eye, "Copy dialog selection");
                fields[0].SelectedIndex = 0;
                fields[1].SelectedItem = Match.通配;
                text[0].Text = "/avatar/*/Eye*";
                text[2].Text = copy.Port.ToString();
                if (args.Contains("--picture")) Capture(dialog, "rule");
                var save = form.Children.OfType<StackPanel>().Single().Children.OfType<Button>().Single(b => b.IsDefault);
                save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }, DispatcherPriority.ApplicationIdle);
            Click(window.CopyButton);
            Check(router.Settings.Copies.SequenceEqual(config.Copies) && window.Rules.Items.Count == 3 && window.Rules.IsVisible, "Duplicate rule from UI");
            if (args.Contains("--picture")) Capture(window, "rules");
            window.Navigation.SelectedIndex = 0;
            window.Search.Clear();
            grid.SelectedIndex = 1;
            Click(window.TrustButton);
            var saved = Settings.Load(file);
            Check(saved.Trusted[Eye] == a.Port && saved.Copies.SequenceEqual(config.Copies) && saved.Inputs.SequenceEqual(config.Inputs), "Persisted policy");
            sender2.SendTo(mixed, b);
            Expect(main, Bundle(1, chat, Bundle(2, chat)));
            WaitFor(() => router.Traffic.Read(b.Port).Any(r => r.Path == Eye && r.Count == 2), "Blocked message missing in monitor");
            Check(!mirror.Poll(20000, SelectMode.SelectRead) && !other.Poll(20000, SelectMode.SelectRead), "Blocked or duplicate copy leaked");
            sender.SendTo(eye, a);
            Expect(main, eye); Expect(mirror, eye); Expect(other, eye);
            window.Navigation.SelectedIndex = 2;
            Check(window.Trusts.Items.Count == 1, "Trusted list missing");
            window.Trusts.SelectedIndex = 0;
            Click(window.RevokeButton);
            window.Navigation.SelectedIndex = 0;
            Check(Settings.Load(file).Trusted.Count == 0, "Undo trust");
            sender2.SendTo(eye, b);
            Expect(main, eye); Expect(mirror, eye);
            var corrupt = Bundle(1, eye, chat);
            BinaryPrimitives.WriteInt32BigEndian(corrupt.AsSpan(20 + eye.Length), int.MaxValue);
            sender.SendTo(corrupt, a);
            sender.SendTo(eye[..^4], a);
            sender.SendTo(new byte[] { 1, 2, 3 }, a);
            sender.SendTo(chat, a);
            Expect(main, chat);
            Check(router.Invalid == 3 && !other.Poll(20000, SelectMode.SelectRead) && !mirror.Poll(20000, SelectMode.SelectRead), "Malformed packet or scoped rule leaked");
            router.Apply(config with { Inputs = [new(a.Port)] });
            Check(router.Active == 1 && router.Traffic.Read(b.Port).Length == 0, "Removed port still present");
            router.Apply(config);
            Check(window.Tray.IsRegistered, "Tray not registered");
            var titleBar = ((Grid)window.Content).Children.OfType<Wpf.Ui.Controls.TitleBar>().Single();
            void CheckTaskbarMinimize()
            {
                titleBar.TemplateButtonCommand.Execute(Wpf.Ui.Controls.TitleBarButtonType.Minimize);
                Pump();
                Check(window.WindowState == WindowState.Minimized && window.IsVisible && window.ShowInTaskbar,
                    "Minimize must keep the window on the taskbar");
                sender2.SendTo(eye, b);
                Expect(main, eye); Expect(mirror, eye);
                window.WindowState = WindowState.Normal;
                Pump();
                Check(window.IsVisible && window.WindowState == WindowState.Normal, "Taskbar restore failed");
            }
            CheckTaskbarMinimize();
            var menu = window.Tray.Menu!.Items.OfType<MenuItem>().ToArray();
            window.CloseToTray.IsChecked = true;
            window.CloseToTray.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            Check(Settings.Load(file).CloseToTray, "Close-to-tray selection not saved");
            CheckTaskbarMinimize();
            if (args.Contains("--picture")) Capture(window, "close-to-tray");
            titleBar.TemplateButtonCommand.Execute(Wpf.Ui.Controls.TitleBarButtonType.Close);
            WaitFor(() => !window.IsVisible && window.Tray.IsRegistered, "Checked close did not hide to tray");
            sender2.SendTo(eye, b);
            Expect(main, eye); Expect(mirror, eye);
            menu[0].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            WaitFor(() => window.IsVisible && window.WindowState == WindowState.Normal, "Restore after close failed");
            Check(router.Errors == 0, "Socket errors");
            window.Close();
            menu[1].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(!window.IsVisible && !window.Tray.IsRegistered, "Tray exit did not override close-to-tray");
            router.Apply(Settings.Load(file));
            var reopened = new MainWindow(router, file);
            reopened.Show();
            Pump();
            Check(reopened.CloseToTray.IsChecked == true && reopened.Tray.IsRegistered, "Saved close behavior lost on reopen");
            reopened.CloseToTray.IsChecked = false;
            reopened.CloseToTray.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            reopened.Close();
            Check(!reopened.IsVisible && !reopened.Tray.IsRegistered && !Settings.Load(file).CloseToTray, "Unchecked close must exit");
            Console.WriteLine("PASS: WPF monitor, search, rule editor, conflicts, trust/undo, minimize, close-to-tray, background forwarding, restore/exit, unchecked close, saved settings, scoped outputs, nested bundles, malformed packets, loop/port guards and live rebind");
        }
        finally { File.Delete(file); }
    }

    static void Benchmark(Socket main, Socket mirror, Socket first, Socket second, IPEndPoint a, IPEndPoint b)
    {
        const int total = 20000;
        var sent = new long[total];
        long[] Receive(Socket socket)
        {
            var times = new long[total];
            var data = new byte[128];
            for (int i = 0; i < total; i++)
            {
                int size;
                try { size = socket.Receive(data); }
                catch (SocketException e) when (e.SocketErrorCode == SocketError.TimedOut) { break; }
                long received = Stopwatch.GetTimestamp();
                int id = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(size - 4));
                Check(times[id] == 0, "Duplicate delivery");
                times[id] = received;
            }
            return times;
        }
        var primary = Task.Factory.StartNew(() => Receive(main), TaskCreationOptions.LongRunning);
        var copies = Task.Factory.StartNew(() => Receive(mirror), TaskCreationOptions.LongRunning);
        var send = Task.Factory.StartNew(() =>
        {
            var packet = Packet(Eye, 0);
            long step = Stopwatch.Frequency / 10000;
            long next = Stopwatch.GetTimestamp();
            for (int i = 0; i < total; i++)
            {
                BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(packet.Length - 4), i);
                while (Stopwatch.GetTimestamp() < next) Thread.SpinWait(8);
                sent[i] = Stopwatch.GetTimestamp();
                if (i % 2 == 0) first.SendTo(packet, a); else second.SendTo(packet, b);
                // Never catch up a long scheduling pause with a packet flood.
                next = Math.Max(next + step, sent[i] - 3 * step);
            }
        }, TaskCreationOptions.LongRunning);
        var timeout = Stopwatch.StartNew();
        while (!(send.IsCompleted && primary.IsCompleted && copies.IsCompleted))
        {
            Check(timeout.Elapsed.TotalSeconds < 6, "Benchmark deadline");
            Pump(); Thread.Sleep(1);
        }
        send.GetAwaiter().GetResult();
        double seconds = (sent[^1] - sent[0]) / (double)Stopwatch.Frequency;
        Console.WriteLine($"Loopback: {total} sent / {seconds:F4} s = {(total - 1) / seconds:F0} messages/s");
        bool Report(string label, long[] times)
        {
            var delays = times.Select((t, i) => (t - sent[i]) * 1000.0 / Stopwatch.Frequency).Where(t => t >= 0).Order().ToArray();
            Check(delays.Length != 0, "No packets received");
            double p99 = delays[(int)Math.Ceiling(delays.Length * .99) - 1];
            Console.WriteLine($"{label}: received={delays.Length} lost={total - delays.Length} P50={delays[delays.Length / 2]:F4} ms P99={p99:F4} ms");
            return delays.Length == total && p99 < 2;
        }
        Check(Report("main", primary.Result) & Report("copy", copies.Result), "Loss or P99 target missed");
    }
}
