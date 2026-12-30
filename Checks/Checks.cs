using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Testing.Platform.Builder;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OscRouter;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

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

    internal static int RunWinUi(Func<App, Task<int>>? run, string? root = null)
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        App? app = null;
        int result = 1;
        Application.Start(_ =>
        {
            var queue = DispatcherQueue.GetForCurrentThread();
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(queue));
            app = root == null ? new App(manual: true) : new App(root, Path.Combine(root, "local"));
            if (run == null) return; // A secondary instance must exit on its own without opening a window.
            queue.TryEnqueue(DispatcherQueuePriority.Low, async () =>
            {
                try
                {
                    // Keep the dispatcher alive across the last-window close and any pending activation.
                    var anchor = new Window();
                    result = await run(app);
                    anchor.Close();
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine(error);
                    result = 1;
                    app.Exit();
                }
            });
        });
        if (app == null || app.ExitCode != 0 || app.MainWindow != null) return 1;
        return run == null ? 0 : result;
    }

    [DllImport("user32.dll")]
    static extern nint SendMessageW(nint window, uint message, nint wParam, nint lParam);

    internal static void RequestClose(this MainWindow window) =>
        SendMessageW(WinRT.Interop.WindowNative.GetWindowHandle(window), 0x10, 0, 0);

    internal static void ResizeToMinimum(this MainWindow window)
    {
        var presenter = (OverlappedPresenter)window.AppWindow.Presenter;
        window.AppWindow.Resize(new Windows.Graphics.SizeInt32(presenter.PreferredMinimumWidth!.Value, presenter.PreferredMinimumHeight!.Value));
    }

    internal static Task Idle()
    {
        var idle = new TaskCompletionSource();
        Check(DispatcherQueue.GetForCurrentThread().TryEnqueue(DispatcherQueuePriority.Low, idle.SetResult), "Dispatcher stopped");
        return idle.Task;
    }

    internal static async Task Until(Func<bool> ready, string reason)
    {
        long limit = Environment.TickCount64 + 3000;
        while (!ready())
        {
            Check(Environment.TickCount64 < limit, reason);
            await Task.Delay(10);
        }
    }

    internal static bool Visible(FrameworkElement element)
    {
        if (!element.IsLoaded || element.ActualWidth <= 0 || element.ActualHeight <= 0) return false;
        for (DependencyObject? node = element; node != null; node = VisualTreeHelper.GetParent(node))
            if (node is UIElement { Visibility: Visibility.Collapsed }) return false;
        return true;
    }

    internal static Task Click(Button button)
    {
        button.UpdateLayout();
        Check(button.IsEnabled && Visible(button), $"Cannot click {button.Content}");
        new ButtonAutomationPeer(button).Invoke();
        return Idle();
    }

    internal static Task Toggle(CheckBox box)
    {
        Check(box.IsEnabled && Visible(box), $"Cannot toggle {box.Content}");
        new CheckBoxAutomationPeer(box).Toggle();
        return Idle();
    }

    static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var item in Descendants<T>(child)) yield return item;
        }
    }

    internal static bool RowVisible(ListView table, int index)
    {
        if (table.ContainerFromIndex(index) is not FrameworkElement row || !Visible(row)) return false;
        double top = row.TransformToVisual(table).TransformPoint(default).Y;
        return top < table.ActualHeight && top + row.ActualHeight > 0;
    }

    internal static TextBlock[] Cells(ListView table, int index)
    {
        Check(RowVisible(table, index), $"Path row {index} is not visible");
        return Descendants<TextBlock>(table.ContainerFromIndex(index)).Where(Visible).ToArray();
    }

    internal static async Task<ContentDialog> OpenDialog(MainWindow window, Button button)
    {
        await Click(button);
        await Until(() => window.ActiveDialog is { } dialog && Visible(dialog) &&
            Descendants<Button>(dialog).Any(b => Equals(b.Content, dialog.CloseButtonText) && Visible(b)),
            $"No dialog opened for {button.Content}");
        return window.ActiveDialog!;
    }

    internal static Task DialogButton(ContentDialog dialog, string text) =>
        Click(Descendants<Button>(dialog).Single(b => Equals(b.Content, text) && Visible(b)));

    internal static async Task CloseDialog(MainWindow window, bool save = false)
    {
        var dialog = window.ActiveDialog!;
        await DialogButton(dialog, save ? dialog.PrimaryButtonText : dialog.CloseButtonText);
        await Until(() => window.ActiveDialog == null, $"Dialog did not close: {dialog.Title}");
    }

    static async Task<RenderTargetBitmap> RenderView(FrameworkElement view)
    {
        view.UpdateLayout();
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(view);
        Check(bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0, $"Empty capture: {view.Name}");
        return bitmap;
    }

    static async Task Capture(FrameworkElement view, string directory, string name)
    {
        // Let the native entrance transition finish before capturing the live visual tree.
        await Task.Delay(350);
        var image = await RenderView(view);
        using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(await image.GetPixelsAsync(), BitmapPixelFormat.Bgra8,
            image.PixelWidth, image.PixelHeight, BitmapAlphaMode.Premultiplied);
        var folder = await StorageFolder.GetFolderFromPathAsync(directory);
        var file = await folder.CreateFileAsync($"{name}.png");
        using var stream = await file.OpenAsync(FileAccessMode.ReadWrite);
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetSoftwareBitmap(bitmap);
        await encoder.FlushAsync();
    }

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--ui-child") return UiChecks.RunChild(args);
        switch (args)
        {
            case ["--winui-smoke"]: return RunWinUi(_ => Smoke(picture: false));
            case ["--picture"]: return RunWinUi(_ => Smoke(picture: true));
            case ["--bench"]: return RunWinUi(_ => BenchmarkLoopback(withWindow: true));
            case ["--bench-engine"]: return BenchmarkLoopback(withWindow: false).GetAwaiter().GetResult();
            case ["--bench-ui"]: return RunWinUi(_ => BenchmarkUi());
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
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start WinUI checks");
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        bool timedOut = !process.WaitForExit(15000);
        if (timedOut && !process.HasExited) process.Kill(entireProcessTree: true);
        Check(Task.WhenAll(output, errors).Wait(TimeSpan.FromSeconds(2)), $"WinUI child output did not close ({args[0]})");
        Check(!timedOut && process.ExitCode == 0, $"WinUI child {args[0]} {(timedOut ? "timed out" : $"exited with code {process.ExitCode}")}" +
            $"\n{output.Result}\n{errors.Result}");
    }

    static void CheckTheme(MainWindow window, bool dark)
    {
        Check(window.MainRoot.ActualTheme == (dark ? ElementTheme.Dark : ElementTheme.Light), "Unexpected window theme");
        Check((((SolidColorBrush)window.PathsSurface.Background).Color.R < 128) == dark, "Table did not change with theme");
        Check((((SolidColorBrush)window.Counters.Foreground).Color.R > 128) == dark, "Status bar contrast lost");
        Check(window.ThemeButton.ActualWidth >= 90, "Theme action clipped");
        Check(((SolidColorBrush)window.TargetAddress.Foreground).Color == ((SolidColorBrush)window.Accent).Color,
            "Wrong accent for current theme");
    }

    internal static async Task CheckProductionTheme(MainWindow window, int inputPort)
    {
        using var sender = Local();
        sender.SendTo(Packet("/theme/check", 42), new IPEndPoint(IPAddress.Loopback, inputPort));
        var grid = window.Paths;
        var surface = window.PathsSurface;
        await Until(() => grid.Items.Count == 1 && RowVisible(grid, 0), "Theme check needs a visible OSC row");
        async Task CheckRenderedTheme(bool dark)
        {
            CheckTheme(window, dark);
            grid.SelectedIndex = -1;
            grid.UpdateLayout();
            // Sample the row's top padding, not the glyphs in its text block.
            var row = (FrameworkElement)grid.ContainerFromIndex(0);
            var sample = row.TransformToVisual(surface).TransformPoint(new(row.ActualWidth / 4, row.ActualHeight / 5));
            async Task<(int header, int row)> Sample()
            {
                await Task.Delay(250);
                var image = await RenderView(surface);
                using var reader = DataReader.FromBuffer(await image.GetPixelsAsync());
                byte[] pixels = new byte[reader.UnconsumedBufferLength];
                reader.ReadBytes(pixels);
                int x = (int)(sample.X * image.PixelWidth / surface.ActualWidth);
                int Pixel(double y) => BitConverter.ToInt32(pixels,
                    4 * ((int)(y * image.PixelHeight / surface.ActualHeight) * image.PixelWidth + x));
                return (Pixel(10), Pixel(sample.Y));
            }
            bool Matches(int bgra) => (((bgra >> 16) & 255) < 128) == dark;
            var (header, background) = await Sample();
            Check(Matches(header) && Matches(background),
                $"Rendered header and row did not follow theme (dark={dark}, header={header:X}, row={background:X})");
            grid.SelectedIndex = 0;
            var (_, selected) = await Sample();
            Check(Matches(selected) && selected != background,
                $"Rendered row did not show selection (dark={dark}, unselected={background:X}, selected={selected:X})");
        }
        await CheckRenderedTheme(dark: true);
        await Click(window.ThemeButton);
        await CheckRenderedTheme(dark: false);
        await Click(window.ThemeButton);
        await CheckRenderedTheme(dark: true);
    }

    static async Task<int> Smoke(bool picture)
    {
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
            window.Activate();
            await Until(() => Visible(window.Paths) && window.Inputs.Items.Count == 2, "Monitor did not load");
            Check(router.Active == 2, "Both listeners must start");
            const string personalize = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
            bool windowsDark = Microsoft.Win32.Registry.GetValue(personalize, "AppsUseLightTheme", 1) is 0;
            Check(window.FollowSystem.IsChecked == true, "Default mode must follow Windows");
            CheckTheme(window, windowsDark);
            File.WriteAllText(file, """{"Inputs":[{"Port":9100}],"Main":{"Host":"127.0.0.1","Port":9000},"Copies":[],"Trusted":{}}""", Encoding.UTF8);
            Check(Settings.Load(file).DarkMode == null, "Old settings should follow Windows");
            Check(!Settings.Load(file).CloseToTray && window.CloseToTray.IsChecked == false, "Close must exit by default");
            File.Delete(file);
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
            PathRow Row(int index) => (PathRow)grid.Items[index];
            await Until(() => grid.Items.Count == 2 && Row(1).Count == 2, "Missing monitor update after sender port rollover");
            Check(!Row(1).State.Contains("拆分"), "One sender port change must not be a conflict");
            grid.SelectedIndex = 1;
            sender.SendTo(eye, a);
            Expect(main, eye); Expect(mirror, eye); Expect(other, eye);
            await Until(() => Row(1).Count == 3 && Row(1).State.Contains("拆分"), "Alternating sender conflict missing");
            Check(!window.TrustButton.IsEnabled, "Trust must not be offered for a same-input-only conflict");
            Check(Row(0).Value == "测试 true false" && Row(1).Value == "42", "Monitor argument previews");
            sender2.SendTo(eye, b);
            Expect(main, eye); Expect(mirror, eye);
            Check(window.Activity.Text == "正在接收", "Live activity indicator missing");
            window.Inputs.SelectedIndex = 1;
            await Until(() => grid.Items.Count == 1 && Row(0).State == "多入口冲突", "Cross-port conflict missing");
            grid.SelectedIndex = 0;
            Check(window.TrustButton.IsEnabled, "Trust must be offered for a cross-input conflict");
            window.Inputs.SelectedIndex = 0;
            grid.SelectedIndex = 1;
            await Idle();
            if (picture) await Capture(window.MainRoot, directory, windowsDark ? "dark" : "light");
            await Click(window.ThemeButton);
            CheckTheme(window, !windowsDark);
            Check(window.Notice.Foreground == window.Warning, "Conflict color did not change with theme");
            Check(window.FollowSystem.IsChecked == false && Settings.Load(file).DarkMode == !windowsDark, "Manual selection not saved");
            Check(grid.SelectedIndex == 1 && router.Active == 2, "Theme switch reset monitor");
            if (picture) await Capture(window.MainRoot, directory, windowsDark ? "light" : "dark");
            await Click(window.ThemeButton);
            CheckTheme(window, windowsDark);
            await Click(window.ThemeButton);
            await Toggle(window.FollowSystem);
            CheckTheme(window, windowsDark);
            Check(Settings.Load(file).DarkMode == null, "Automatic selection not saved");

            var before = File.ReadAllBytes(file);
            var about = await OpenDialog(window, window.AboutButton);
            if (picture) await Capture(about, directory, "about");
            var aboutText = (RichTextBlock)about.Content;
            aboutText.SelectAll();
            Check(aboutText.SelectedText.Contains("OSC 路由器") &&
                aboutText.SelectedText.Contains("作者：KasakiNova") &&
                aboutText.SelectedText.Contains("https://github.com/KasakiNova/OSCRouter") &&
                aboutText.SelectedText.Contains("Apache-2.0"), "Cannot select the complete About text");
            await CloseDialog(window);
            var scope = await OpenDialog(window, window.ScopeButton);
            Check(scope.PrimaryButtonText.Length != 0 && scope.CloseButtonText == "取消" &&
                scope.DefaultButton == ContentDialogButton.Close && ((TextBlock)scope.Content).Text.Contains(a.Port.ToString()),
                "Opening a listener must identify the port and default to cancellation");
            if (picture) await Capture(scope, directory, "scope");
            await CloseDialog(window);
            Check(before.SequenceEqual(File.ReadAllBytes(file)) && router.Settings.Inputs.SequenceEqual(config.Inputs),
                "Dismissing About or cancelling network exposure changed settings");

            window.Search.Text = "not-found";
            await Until(() => grid.Items.Count == 0, "Nonmatching paths still visible");
            Check(!window.CopyButton.IsEnabled && !window.TrustButton.IsEnabled, "Hidden selection still actionable");
            window.Search.Text = "eyeleft";
            await Until(() => grid.Items.Count == 1 && Row(0).Path == Eye, "Case-insensitive path filter");
            grid.SelectedIndex = 0;
            var dialog = await OpenDialog(window, window.CopyButton);
            var form = (StackPanel)dialog.Content;
            var fields = form.Children.OfType<ComboBox>().ToArray();
            var text = form.Children.OfType<TextBox>().ToArray();
            Check(fields[0].SelectedIndex == 1 && fields[1].SelectedIndex == (int)Match.精确 &&
                text[0].Text == Eye, "Copy dialog selection");
            fields[0].SelectedIndex = 0;
            fields[1].SelectedIndex = (int)Match.通配;
            text[0].Text = "/avatar/*/Eye*";
            text[2].Text = copy.Port.ToString();
            if (picture) await Capture(dialog, directory, "rule");
            await CloseDialog(window, save: true);
            await Until(() => Visible(window.Rules), "Saving a copy did not navigate to the rules");
            Check(router.Settings.Copies.SequenceEqual(config.Copies) && window.Rules.Items.Count == 3, "Duplicate rule from UI");
            if (picture) await Capture(window.MainRoot, directory, "rules");
            window.Navigation.SelectedIndex = 0;
            window.Search.Text = "";
            await Until(() => grid.Items.Count == 2, "Clearing search did not restore paths");
            grid.SelectedIndex = 1;
            await Click(window.TrustButton);
            var saved = Settings.Load(file);
            Check(saved.Trusted[Eye] == a.Port && saved.Copies.SequenceEqual(config.Copies) && saved.Inputs.SequenceEqual(config.Inputs), "Persisted policy");
            sender2.SendTo(mixed, b);
            Expect(main, Bundle(1, chat, Bundle(2, chat)));
            await Until(() => router.Traffic.Read(b.Port).Any(r => r.Path == Eye && r.Count == 2), "Blocked message missing in monitor");
            Check(!mirror.Poll(20000, SelectMode.SelectRead) && !other.Poll(20000, SelectMode.SelectRead), "Blocked or duplicate copy leaked");
            sender.SendTo(eye, a);
            Expect(main, eye); Expect(mirror, eye); Expect(other, eye);
            window.Navigation.SelectedIndex = 2;
            Check(window.Trusts.Items.Count == 1, "Trusted list missing");
            window.Trusts.SelectedIndex = 0;
            await Click(window.RevokeButton);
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
            var presenter = (OverlappedPresenter)window.AppWindow.Presenter;
            async Task CheckTaskbarMinimize()
            {
                presenter.Minimize();
                await Until(() => presenter.State == OverlappedPresenterState.Minimized && window.AppWindow.IsVisible &&
                    window.AppWindow.IsShownInSwitchers, "Minimize must keep the window on the taskbar");
                sender2.SendTo(eye, b);
                Expect(main, eye); Expect(mirror, eye);
                presenter.Restore();
                await Until(() => window.AppWindow.IsVisible && presenter.State == OverlappedPresenterState.Restored, "Taskbar restore failed");
            }
            await CheckTaskbarMinimize();
            await Toggle(window.CloseToTray);
            Check(Settings.Load(file).CloseToTray, "Close-to-tray selection not saved");
            await CheckTaskbarMinimize();
            if (picture) await Capture(window.MainRoot, directory, "close-to-tray");
            window.RequestClose();
            await Until(() => !window.AppWindow.IsVisible && window.Tray.IsRegistered, "Checked close did not hide to tray");
            sender2.SendTo(eye, b);
            Expect(main, eye); Expect(mirror, eye);
            window.Tray.Open();
            await Until(() => window.AppWindow.IsVisible && presenter.State == OverlappedPresenterState.Restored, "Restore after close failed");
            Check(router.Errors == 0, "Socket errors");
            window.RequestClose();
            await Until(() => !window.AppWindow.IsVisible, "Second close did not hide to tray");
            window.Tray.Exit();
            await Until(() => window.IsClosed && !window.Tray.IsRegistered, "Tray exit did not override close-to-tray");
            router.Apply(Settings.Load(file));
            var reopened = new MainWindow(router, file);
            reopened.Activate();
            await Until(() => Visible(reopened.Paths) && reopened.Inputs.Items.Count == 2, "Monitor did not reopen");
            Check(reopened.CloseToTray.IsChecked == true && reopened.Tray.IsRegistered, "Saved close behavior lost on reopen");
            CheckTheme(reopened, windowsDark);
            Check(router.Active == 2, "Reopened listeners are not active");
            await Until(() => reopened.Activity.Text == "监听中", "Activity never expired after the last packet");
            var wake = Packet("/test/wake", 81);
            sender.SendTo(wake, a);
            Expect(main, wake);
            await Until(() => reopened.Activity.Text == "正在接收" && reopened.Paths.Items.OfType<PathRow>()
                .Any(r => r.Path == "/test/wake" && r.Value == "81"), "First packet after idle did not refresh the monitor");
            await Toggle(reopened.CloseToTray);
            reopened.RequestClose();
            await Until(() => reopened.IsClosed && !reopened.Tray.IsRegistered, "Unchecked close must exit");
            Check(!Settings.Load(file).CloseToTray, "Unchecked close was not saved");
            Console.WriteLine("PASS: WinUI monitor, search, rule editor, About, scope cancellation, conflicts, trust/undo, minimize, close-to-tray, background forwarding, restore/exit, unchecked close, saved settings, scoped outputs, nested bundles, malformed packets, loop/port guards and live rebind");
            return 0;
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
public sealed class WinUiSmokeChecks
{
    [TestMethod]
    public void MonitorRulesPreferencesAndTray() => Checks.RunUiChild("--winui-smoke");

    [TestMethod]
    public void ProductionWindowSwitchesThemeInBothDirections() => UiChecks.RunWindow("theme");
}
