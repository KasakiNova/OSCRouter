using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using Microsoft.Testing.Platform.Builder;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OscRouter;
using Wpf.Ui.Appearance;

[assembly: DoNotParallelize]

static partial class Checks
{
    const string Eye = "/avatar/parameters/EyeLeft";
    static void Check(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }

    internal static Socket Local()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
            { ReceiveTimeout = 1000, ReceiveBufferSize = 1024 * 1024, ExclusiveAddressUse = true };
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return socket;
    }
    internal static int Port(Socket socket) => ((IPEndPoint)socket.LocalEndPoint!).Port;
    internal static Target Destination(Socket socket) => new("127.0.0.1", Port(socket));
    internal static byte[] Number(int value)
    {
        byte[] bytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        return bytes;
    }
    internal static byte[] StringBytes(string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        Array.Resize(ref bytes, (bytes.Length + 4) & ~3);
        return bytes;
    }
    internal static byte[] Packet(string path, int value) => [.. StringBytes(path), .. StringBytes(",i"), .. Number(value)];
    internal static byte[] Bundle(int stamp, params byte[][] items) => [.. StringBytes("#bundle"), .. Number(0), .. Number(stamp),
        .. items.SelectMany(item => Number(item.Length).Concat(item))];
    internal static void Expect(Socket socket, byte[] expected)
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
    static RenderTargetBitmap RenderView(FrameworkElement view)
    {
        var bitmap = new RenderTargetBitmap((int)view.ActualWidth, (int)view.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(view);
        return bitmap;
    }

    static void Capture(Window window, string directory, string name)
    {
        window.UpdateLayout();
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(RenderView((FrameworkElement)window.Content)));
        using var file = File.Create(Path.Combine(directory, $"{name}.png"));
        png.Save(file);
    }
    static void WaitFor(Func<bool> ready, string reason)
    {
        var timer = Stopwatch.StartNew();
        while (!ready() && timer.ElapsedMilliseconds < 1500) { Pump(); Thread.Sleep(5); }
        Check(ready(), reason);
    }

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--ui-child") return UiChecks.RunChild(args);
        switch (args)
        {
            case ["--wpf-smoke"]: Smoke(picture: false); return 0;
            case ["--picture"]: Smoke(picture: true); return 0;
            case ["--bench"]: return BenchmarkLoopback(withWindow: true);
            case ["--bench-engine"]: return BenchmarkLoopback(withWindow: false);
            case ["--bench-ui"]: BenchmarkUi(); return 0;
            default: return RunTests(args).GetAwaiter().GetResult();
        }
    }

    static async Task<int> RunTests(string[] args)
    {
        var builder = await TestApplication.CreateBuilderAsync(args);
        builder.AddMSTest(() => [typeof(Checks).Assembly]);
        using var application = await builder.BuildAsync();
        return await application.RunAsync();
    }

    internal static DirectoryInfo NewTestDirectory()
    {
        var root = typeof(Checks).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == "ChecksWorkspace").Value!;
        return Directory.CreateDirectory(Path.Combine(root, $"checks-{Guid.NewGuid():N}"));
    }

    internal static void RunUiChild(params string[] args)
    {
        string outputDirectory = Path.GetDirectoryName(typeof(Checks).Assembly.Location)!;
        var start = new ProcessStartInfo(Path.Combine(outputDirectory, "Checks.exe"))
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start WPF checks");
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        bool timedOut = !process.WaitForExit(15000);
        if (timedOut && !process.HasExited) process.Kill(entireProcessTree: true);
        Check(Task.WhenAll(output, errors).Wait(TimeSpan.FromSeconds(2)), $"WPF child output did not close ({args[0]})");
        Check(!timedOut && process.ExitCode == 0, $"WPF child {args[0]} {(timedOut ? "timed out" : $"exited with code {process.ExitCode}")}" +
            $"\n{output.Result}\n{errors.Result}");
    }

    internal static void InitializeWpf()
    {
        _ = new Application
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown,
            Resources = new ResourceDictionary
            {
                MergedDictionaries =
                {
                    new Wpf.Ui.Markup.ThemesDictionary { Theme = ApplicationTheme.Dark },
                    new ResourceDictionary { Source = new Uri("/OscRouter;component/AppResources.xaml", UriKind.Relative) },
                },
            },
        };
    }

    static void CheckTheme(MainWindow window, bool dark)
    {
        Check(ApplicationThemeManager.GetAppTheme() == (dark ? ApplicationTheme.Dark : ApplicationTheme.Light), "Unexpected application theme");
        Check((((SolidColorBrush)window.Paths.Background).Color.R < 128) == dark, "Table did not change with theme");
        Check((((SolidColorBrush)window.Counters.Foreground).Color.R > 128) == dark, "Status bar contrast lost");
        Check(window.ThemeButton.ActualWidth >= 90, "Theme action clipped");
        Check(((SolidColorBrush)window.TargetAddress.Foreground).Color ==
            (dark ? ApplicationAccentColorManager.SecondaryAccent : ApplicationAccentColorManager.PrimaryAccent), "Wrong accent for current theme");
    }

    internal static void CheckProductionTheme(MainWindow window, int inputPort)
    {
        using var sender = Local();
        sender.SendTo(Packet("/theme/check", 42), new IPEndPoint(IPAddress.Loopback, inputPort));
        var grid = window.Paths;
        WaitFor(() => grid.Items.Count == 1, "Theme check needs a visible OSC row");
        void CheckRenderedTheme(bool dark)
        {
            CheckTheme(window, dark);
            grid.SelectedIndex = -1;
            grid.UpdateLayout();
            var row = (DataGridRow)grid.ItemContainerGenerator.ContainerFromIndex(0);
            int x = (int)(grid.Columns[0].ActualWidth * .75);
            int y = (int)row.TranslatePoint(new Point(0, row.ActualHeight / 2), grid).Y;
            byte[] pixel = new byte[4];
            byte RedAt(RenderTargetBitmap image, int sampleY)
            {
                image.CopyPixels(new Int32Rect(x, sampleY, 1, 1), pixel, 4, 0);
                return pixel[2];
            }
            var image = RenderView(grid);
            byte header = RedAt(image, 10);
            byte background = RedAt(image, y);
            Check((header < 128) == dark && (background < 128) == dark,
                $"Rendered header and row did not follow theme (dark={dark}, header={header}, row={background})");
            grid.SelectedIndex = 0;
            grid.UpdateLayout();
            byte selected = RedAt(RenderView(grid), y);
            Check((selected < 128) == dark && selected != background,
                $"Rendered row did not show selection (dark={dark}, unselected={background}, selected={selected})");
        }
        CheckRenderedTheme(dark: true);
        Click(window.ThemeButton);
        CheckRenderedTheme(dark: false);
        Click(window.ThemeButton);
        CheckRenderedTheme(dark: true);
    }

    static void Smoke(bool picture)
    {
        InitializeWpf();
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
        using var router = new Router(config);
        port1.Dispose();
        port2.Dispose();
        var workspace = NewTestDirectory();
        string directory = workspace.FullName;
        string file = Path.Combine(directory, "router.json");
        try
        {
            var window = new MainWindow(router, file);
            window.Show();
            Pump();
            Check(router.Active == 2, "Both listeners must start");
            const string personalize = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
            bool windowsDark = Microsoft.Win32.Registry.GetValue(personalize, "AppsUseLightTheme", 1) is 0;
            Check(window.FollowSystem.IsChecked == true, "Default mode must follow Windows");
            CheckTheme(window, windowsDark);
            File.WriteAllText(file, """{"Inputs":[{"Port":9100}],"Main":{"Host":"127.0.0.1","Port":9000},"Copies":[],"Trusted":{}}""", Encoding.UTF8);
            Check(Settings.Load(file).DarkMode == null, "Old settings should follow Windows");
            Check(!Settings.Load(file).CloseToTray && window.CloseToTray.IsChecked == false, "Close must exit by default");
            void CheckRendering(MainWindow current, bool enabled)
            {
                var mode = enabled ? RenderMode.Default : RenderMode.SoftwareOnly;
                Check(current.GpuRendering.IsChecked == enabled && Settings.Load(file).UseGpuRendering == enabled &&
                    RenderOptions.ProcessRenderMode == mode &&
                    PresentationSource.FromVisual(current)?.CompositionTarget is HwndTarget target && target.RenderMode == mode,
                    "Saved GPU preference, checkbox and live render target disagree");
            }
            CheckRendering(window, true);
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
            CheckTheme(window, windowsDark);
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
            var occupied = Port(sender);
            router.Apply(config with { Inputs = [.. config.Inputs, new(occupied)] }, saveTo: null);
            Check(router.Active == 2 && router.PortErrors.ContainsKey(occupied), "Occupied port was not isolated");
            router.Apply(config);
            var eye = Packet(Eye, 42);
            byte[] chat = [.. StringBytes("/chatbox/input"), .. StringBytes(",sTF"), .. StringBytes("测试")];
            var mixed = Bundle(1, chat, Bundle(2, eye, chat));
            sender.SendTo(mixed, a);
            Expect(main, mixed);
            Expect(mirror, Bundle(1, Bundle(2, eye)));
            Expect(other, Bundle(1, Bundle(2, eye)));
            sender2.SendTo(eye, a);
            Expect(main, eye); Expect(mirror, eye); Expect(other, eye);
            var grid = window.Paths;
            MainWindow.PathRow Row(int index) => (MainWindow.PathRow)grid.Items[index];
            WaitFor(() => grid.Items.Count == 2 && Row(1).Count == 2, "Missing monitor update after sender port rollover");
            Check(!Row(1).State.Contains("拆分"), "One sender port change must not be a conflict");
            grid.SelectedIndex = 1;
            sender.SendTo(eye, a);
            Expect(main, eye); Expect(mirror, eye); Expect(other, eye);
            WaitFor(() => Row(1).Count == 3 && Row(1).State.Contains("拆分"), "Alternating sender conflict missing");
            Check(!window.TrustButton.IsEnabled, "Trust must not be offered for a same-input-only conflict");
            Check(Row(0).Value == "测试 true false" && Row(1).Value == "42", "Monitor argument previews");
            sender2.SendTo(eye, b);
            Expect(main, eye); Expect(mirror, eye);
            Check(window.Activity.Text == "正在接收", "Live activity indicator missing");
            window.Inputs.SelectedIndex = 1;
            WaitFor(() => grid.Items.Count == 1 && Row(0).State == "多入口冲突", "Cross-port conflict missing");
            grid.SelectedIndex = 0;
            Check(window.TrustButton.IsEnabled, "Trust must be offered for a cross-input conflict");
            window.Inputs.SelectedIndex = 0;
            grid.SelectedIndex = 1;
            Pump();
            if (picture) Capture(window, directory, windowsDark ? "dark" : "light");
            Click(window.ThemeButton);
            CheckTheme(window, !windowsDark);
            Check(window.Notice.Foreground == window.FindResource("SystemFillColorCautionBrush"), "Conflict color did not change with theme");
            Check(window.FollowSystem.IsChecked == false && Settings.Load(file).DarkMode == !windowsDark, "Manual selection not saved");
            Check(grid.SelectedIndex == 1 && router.Active == 2, "Theme switch reset monitor");
            if (picture) Capture(window, directory, windowsDark ? "light" : "dark");
            Click(window.ThemeButton);
            CheckTheme(window, windowsDark);
            Click(window.ThemeButton);
            window.FollowSystem.IsChecked = true;
            window.FollowSystem.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            Pump();
            CheckTheme(window, windowsDark);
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
                if (picture) Capture(dialog, directory, "rule");
                var save = form.Children.OfType<StackPanel>().Single().Children.OfType<Button>().Single(b => b.IsDefault);
                save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }, DispatcherPriority.ApplicationIdle);
            Click(window.CopyButton);
            Check(router.Settings.Copies.SequenceEqual(config.Copies) && window.Rules.Items.Count == 3 && window.Rules.IsVisible, "Duplicate rule from UI");
            if (picture) Capture(window, directory, "rules");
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

            // Cached hits and misses must stay case-sensitive, even after saturation and a live rule change.
            var upper = Packet("/avatar/parameters/Eye左", 1);
            var lower = Packet("/avatar/parameters/eye左", 2);
            var longName = Packet(Eye + new string('x', 300), 3);
            var many = Enumerable.Range(0, 520).Select(i => Packet(Eye + i, i)).ToArray();
            var full = Bundle(3, [upper, lower, .. many, longName, lower, upper]);
            sender2.SendTo(full, b);
            Expect(main, full);
            Expect(mirror, Bundle(3, [upper, .. many, longName, upper]));
            router.Apply(config with { Copies = [new(0, Match.通配, "/avatar/*/eye*", copy)] });
            var changed = Bundle(4, upper, lower);
            sender2.SendTo(changed, b);
            Expect(main, changed);
            Expect(mirror, Bundle(4, lower));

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
            window.GpuRendering.IsChecked = false;
            window.GpuRendering.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            Pump();
            CheckRendering(window, false);
            CheckTaskbarMinimize();
            var menu = window.Tray.Menu!.Items.OfType<MenuItem>().ToArray();
            window.CloseToTray.IsChecked = true;
            window.CloseToTray.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            Check(Settings.Load(file).CloseToTray, "Close-to-tray selection not saved");
            CheckTaskbarMinimize();
            if (picture) Capture(window, directory, "close-to-tray");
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
            CheckRendering(reopened, false);
            reopened.GpuRendering.IsChecked = true;
            reopened.GpuRendering.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            Pump();
            CheckRendering(reopened, true);
            Check(reopened.CloseToTray.IsChecked == true && router.Active == 2, "GPU toggle disturbed tray or listeners");
            WaitFor(() => reopened.Activity.Text == "监听中", "Activity never expired after the last packet");
            var wake = Packet("/test/wake", 81);
            sender.SendTo(wake, a);
            Expect(main, wake);
            WaitFor(() => reopened.Activity.Text == "正在接收" && reopened.Paths.Items.OfType<MainWindow.PathRow>()
                .Any(r => r.Path == "/test/wake" && r.Value == "81"), "First packet after idle did not refresh the monitor");
            reopened.CloseToTray.IsChecked = false;
            reopened.CloseToTray.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            reopened.Close();
            Check(!reopened.IsVisible && !reopened.Tray.IsRegistered && !Settings.Load(file).CloseToTray, "Unchecked close must exit");
            Console.WriteLine("PASS: WPF monitor, search, rule editor, conflicts, trust/undo, minimize, close-to-tray, background forwarding, restore/exit, unchecked close, saved settings, scoped outputs, nested bundles, malformed packets, loop/port guards and live rebind");
        }
        finally
        {
            if (picture)
            {
                File.Delete(file);
                Console.WriteLine($"Pictures: {directory}");
            }
            else workspace.Delete(recursive: true);
        }
    }
}

[TestClass]
public sealed class WpfSmokeChecks
{
    [TestMethod]
    public void MonitorRulesPreferencesAndTray() => Checks.RunUiChild("--wpf-smoke");

    [TestMethod]
    public void ProductionWindowSwitchesThemeInBothDirections() => UiChecks.RunWindow("theme");
}
