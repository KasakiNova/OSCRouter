using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OscRouter;
using static Checks;

[TestClass]
public sealed class UiChecks
{
    [TestMethod]
    public void SecondLaunchRestoresHiddenOwnerAndTrayExitReleasesPortDuringModal() => RunWindow("lifetime");

    [TestMethod]
    public void MonitorRecoversFromHideAndKeepsSelectionWhileTrustChanges() => RunWindow("monitor");

    [TestMethod]
    public void PartialStartupKeepsHealthyRouteAndRuleEditsPreserveOrder() => RunWindow("policy");

    [TestMethod]
    public void ShutdownReleasesPortsEvenWithoutTrayAndWithCloseToTray() => RunWindow("no-tray");

    [TestMethod]
    public void LockedPreferencesWithoutTrayStillAllowExitAndReleasePorts() => RunWindow("locked-no-tray");

    [TestMethod]
    public void FatalReleasesPortsWithBlockedDispatcherAndLogsAreBoundedAndRedacted() => RunWindow("fatal");

    [TestMethod]
    public void SecondProcessWakeQueuedBeforeExitCannotReopenClosedWindow() => RunWindow("late-wake");

    [TestMethod]
    public void PortSuggestionWrapsPastConfiguredListenersWithoutBindingThem()
    {
        Assert.AreEqual(9101, MainWindow.SuggestInputPort([new(65535), new(9100)]));
        Assert.AreEqual(9100, MainWindow.SuggestInputPort([new(65535)]));
    }

    [TestMethod]
    public void DistinctOutputsStillRespectGlobalTrustAndEvictionsKeepSelectionSafe() => RunWindow("paths");

    internal static void RunWindow(string mode)
    {
        var root = NewTestDirectory();
        try
        {
            using var output = Local();
            using var first = Local();
            using var second = Local();
            int a = Port(first), b = Port(second);
            var settings = new Settings([new(a), new(b)], Destination(output), [], new() { ["/" + Guid.NewGuid().ToString("N")] = a })
                { CloseToTray = true, DarkMode = mode == "theme" ? true : null };
            settings.Save(Path.Combine(root.FullName, "router.json"));
            first.Dispose();
            second.Dispose();
            RunUiChild("--ui-child", mode, root.FullName);
            CheckReleased(a);
            CheckReleased(b);
        }
        finally { root.Delete(true); }
    }

    static void CheckReleased(int port)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ExclusiveAddressUse = true };
        socket.Bind(new IPEndPoint(IPAddress.Loopback, port));
    }

    public static int RunChild(string[] args)
    {
        string root = args[2];
        string file = Path.Combine(root, "router.json");
        if (!File.Exists(file)) return 2;
        var settings = Settings.Load(file);
        using var main = args[1] == "policy" ? Local() : null;
        using var copy = args[1] == "policy" ? Local() : null;
        using var occupied = args[1] == "policy" ? Local() : null;
        if (occupied != null)
        {
            string path = settings.Trusted.Keys.Single();
            using var extra = System.Text.Json.JsonDocument.Parse("42");
            var rule = new Rule(0, Match.精确, path, Destination(copy!)) { Extra = new() { ["Future"] = extra.RootElement } };
            settings = settings with
            {
                Inputs = [.. settings.Inputs, new(Port(occupied))],
                Main = Destination(main!),
                Copies = [rule, rule with { Path = path + "/two" }]
            };
            settings.Save(file);
        }
        if (args[1] == "paths")
        {
            Checks.InitializeWpf();
            CheckPaths(settings, file);
            return 0;
        }
        var app = new App(root, Path.Combine(root, "local"));
        app.InitializeComponent();
        bool completed = false, released = false;
        app.Exit += (_, _) =>
        {
            occupied?.Dispose();
            if (args[1] != "secondary")
                foreach (var input in settings.Inputs) CheckReleased(input.Port);
            released = true;
        };
        app.Startup += (_, _) => app.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            try
            {
                var window = (MainWindow)app.MainWindow;
                Assert.AreNotEqual("secondary", args[1], "Duplicate process created a second window");
                void Exit() => window.Tray.Menu!.Items.OfType<MenuItem>().Last().RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                if (args[1] == "fatal")
                {
                    CheckFatal(app, window, settings, root);
                    completed = true;
                    Exit();
                    return;
                }
                if (args[1] == "late-wake")
                {
                    // Keep dispatching after Close so the real activation callback must run, not get discarded on shutdown.
                    app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                    window.Close();
                    Assert.IsFalse(window.IsVisible);
                    var posted = new TaskCompletionSource<DispatcherOperation>(TaskCreationOptions.RunContinuationsAsynchronously);
                    void OnPosted(object? sender, DispatcherHookEventArgs e)
                    {
                        if (Thread.CurrentThread.IsThreadPoolThread && e.Operation.Priority == DispatcherPriority.Normal)
                            posted.TrySetResult(e.Operation);
                    }
                    window.Dispatcher.Hooks.OperationPosted += OnPosted;
                    try
                    {
                        RunUiChild("--ui-child", "secondary", root);
                        Assert.IsTrue(posted.Task.Wait(TimeSpan.FromSeconds(3)), "No second-process activation queued");
                    }
                    finally { window.Dispatcher.Hooks.OperationPosted -= OnPosted; }
                    var activation = posted.Task.GetAwaiter().GetResult();
                    Assert.AreEqual(DispatcherOperationStatus.Pending, activation.Status);
                    Exit();
                    window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    Assert.AreEqual(DispatcherOperationStatus.Completed, activation.Status);
                    activation.Task.GetAwaiter().GetResult();
                    Assert.IsFalse(window.IsVisible || window.Tray.IsRegistered);
                    Assert.AreEqual(0, app.Windows.Count);
                    completed = true;
                    app.Shutdown();
                    return;
                }
                if (args[1] is "no-tray" or "locked-no-tray")
                {
                    window.Width = window.MinWidth;
                    window.Height = window.MinHeight;
                    window.Tray.Dispose();
                    Assert.IsFalse(window.Tray.IsRegistered);
                    window.Close();
                    Assert.IsTrue(window.IsVisible && window.ShowInTaskbar && window.WindowState == WindowState.Minimized);
                    window.RestoreWindow();
                    Assert.IsTrue(window.TrayNotice.IsVisible && window.CloseToTray.IsChecked == true);
                    if (args[1] == "locked-no-tray")
                    {
                        using var locked = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read);
                        window.CloseToTray.IsChecked = false;
                        window.CloseToTray.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                        window.UpdateLayout();
                        Assert.IsTrue(window.CloseToTray.IsChecked == true && Settings.Load(file).CloseToTray);
                        Assert.IsTrue(window.TrayMessage.IsVisible && window.TrayMessage.Text.Contains("保存失败"));
                        Assert.IsTrue(window.TrayMessage.ActualHeight >= window.TrayMessage.DesiredSize.Height);
                        Assert.IsTrue(window.TrayExitButton.IsVisible && window.TrayExitButton.IsEnabled);
                        window.TrayExitButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Assert.IsFalse(window.IsVisible);
                        completed = true;
                        return;
                    }
                    completed = true;
                    app.Shutdown(1);
                    return;
                }
                if (args[1] is "monitor" or "policy" or "theme")
                {
                    if (args[1] == "theme") Checks.CheckProductionTheme(window, settings.Inputs[0].Port);
                    else if (args[1] == "monitor") CheckMonitor(window, settings);
                    else CheckPolicy(window, settings, file, main!, copy!, occupied!);
                    completed = true;
                    Exit();
                    return;
                }
                Assert.AreEqual(ShutdownMode.OnMainWindowClose, app.ShutdownMode);
                foreach (var input in settings.Inputs)
                    Assert.ThrowsExactly<SocketException>(() => CheckReleased(input.Port));
                window.Close();
                Assert.IsFalse(window.IsVisible);
                RunUiChild("--ui-child", "secondary", root);
                Until(() => window.IsVisible && window.WindowState == WindowState.Normal, "Second launch did not restore the primary");
                window.Navigation.SelectedIndex = 1;
                window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
                {
                    completed = window.OwnedWindows.OfType<Window>().Single().IsVisible && window.Tray.IsRegistered;
                    Exit();
                }));
                window.NewRuleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.IsFalse(window.IsVisible);
                window.RestoreWindow();
                Assert.IsFalse(window.IsVisible, "A delayed activation reopened the closed owner");
                Assert.IsFalse(window.Tray.IsRegistered);
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); completed = false; app.Shutdown(2); }
        }));
        int result = app.Run();
        int expected = args[1] == "no-tray" ? 1 : 0;
        return result == expected && released && (completed || args[1] == "secondary") ? 0 : 1;
    }

    static void Until(Func<bool> ready, string reason)
    {
        long limit = Environment.TickCount64 + 2500;
        while (!ready() && Environment.TickCount64 < limit)
        {
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Thread.Sleep(5);
        }
        Assert.IsTrue(ready(), reason);
    }

    static void CheckFatal(App app, MainWindow window, Settings settings, string root)
    {
        string log = Path.Combine(root, "OscRouter.crash.log");
        const string secret = "private-exception-detail";
        File.WriteAllText(log, new string('x', 64 * 1024 - 1));
        Parallel.For(0, 32, _ =>
        {
            try { throw new InvalidOperationException(secret); }
            catch (InvalidOperationException error) { app.Log(error); }
        });
        Assert.IsTrue(new FileInfo(log).Length <= 64 * 1024);
        string trace = File.ReadAllText(log);
        Assert.IsFalse(trace.Contains(secret));
        Assert.IsTrue(trace.Contains(nameof(CheckFatal)));
        Assert.AreEqual(32, File.ReadLines(log).Count(line => line.Contains("System.InvalidOperationException 0x")));

        foreach (var input in settings.Inputs) Assert.ThrowsExactly<SocketException>(() => CheckReleased(input.Port));
        Assert.IsTrue(window.Tray.IsRegistered);
        // Do not pump the UI while the worker waits for tray cleanup to time out.
        using (window.Dispatcher.DisableProcessing())
        {
            var fatal = Task.Run(() => app.Fatal(app, new UnhandledExceptionEventArgs(new IOException(secret), true)));
            Assert.IsTrue(fatal.Wait(TimeSpan.FromSeconds(4)), "Fatal blocked waiting for the dispatcher");
        }
        Assert.IsTrue(window.Tray.IsRegistered, "The UI cleanup unexpectedly ran");
        foreach (var input in settings.Inputs) CheckReleased(input.Port);
        string after = File.ReadAllText(log);
        Assert.IsTrue(after.Contains("System.IO.IOException 0x") && after.Contains("System.TimeoutException 0x"));
        Assert.IsFalse(after.Contains(secret));
    }

    static void CheckPaths(Settings settings, string file)
    {
        using var main = Local();
        using var copy = Local();
        using var sender = Local();
        int a = settings.Inputs[0].Port, b = settings.Inputs[1].Port;
        using var ipv6 = Socket.OSSupportsIPv6 ? new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp)
            { ExclusiveAddressUse = true, DualMode = false } : null;
        ipv6?.Bind(new IPEndPoint(IPAddress.IPv6Loopback, a));
        const string shared = "/scope";
        using var router = new Router(settings with
        {
            Inputs = [new(a), new(b, false, false)], Main = Destination(main),
            Copies = [new(b, Match.精确, shared, Destination(copy))], Trusted = new(), CloseToTray = false
        });
        var window = new MainWindow(router, file);
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        window.Show();
        try
        {
            Until(() => router.Active == 2 && window.Paths.IsVisible, "Loopback listeners were not ready");
            var table = window.Paths;
            var packet = Packet(shared, 1);
            sender.SendTo(packet, new IPEndPoint(IPAddress.Loopback, a));
            Expect(main, packet);
            if (ipv6 != null)
            {
                Assert.AreEqual("仅 IPv4", ((MainWindow.PortItem)window.Inputs.Items[0]).Status);
                Assert.IsTrue(window.PortWarning.IsVisible && window.PortWarning.Text.Contains("重新监听"));
                ipv6.Dispose();
                window.RetryButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.IsFalse(window.PortWarning.IsVisible);
            }
            sender.SendTo(packet, new IPEndPoint(IPAddress.Loopback, b));
            Expect(copy, packet);
            Until(() => table.Items.Count == 1 && ((MainWindow.PathRow)table.Items[0]).State == "多来源·目标不同",
                "Disjoint targets should have a neutral status");
            table.SelectedIndex = 0;
            Assert.AreSame(window.FindResource("TextFillColorSecondaryBrush"), window.Notice.Foreground);
            Assert.IsTrue(window.TrustButton.IsEnabled && window.TrustButton.ToolTip.ToString()!.Contains("所有复制目标"));
            Assert.IsTrue(window.Notice.Text.Contains("其他入口"));
            window.UpdateLayout();
            Assert.IsTrue(window.Notice.IsVisible && window.Notice.ActualHeight >= window.Notice.DesiredSize.Height);
            Assert.IsTrue(window.Search.ActualWidth > 100 && window.ClearButton.IsVisible);
            window.TrustButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.AreEqual(a, Settings.Load(file).Trusted[shared]);
            sender.SendTo(packet, new IPEndPoint(IPAddress.Loopback, b));
            Until(() => router.Traffic.Read(b).Single().Count == 2, "Blocked source missing");
            Assert.IsFalse(copy.Poll(20000, SelectMode.SelectRead), "Trust must block even a non-overlapping copy target");

            byte[] args = [.. StringBytes(",i"), .. Number(7)];
            for (int i = 1; i < 4096; i++) router.Traffic.Record(a, 1, $"/row/{i}", args);
            window.RefreshMonitor();
            Assert.AreEqual(4096, table.Items.Count);
            table.SelectedIndex = 0;
            Assert.IsTrue(window.UndoButton.IsEnabled);
            router.Traffic.Record(a, 1, "/replacement", args);
            window.RefreshMonitor();
            window.UpdateLayout();
            Assert.IsNull(table.SelectedItem);
            Assert.IsFalse(window.TrustButton.IsEnabled || window.UndoButton.IsEnabled || window.CopyButton.IsEnabled);
            Assert.AreEqual("/replacement", ((TextBlock)table.Columns[0].GetCellContent(table.Items[0])).Text);
            Assert.AreEqual("7", ((TextBlock)table.Columns[1].GetCellContent(table.Items[0])).Text);
            Assert.AreEqual(a, router.Settings.Trusted[shared]);

            table.SelectedIndex = 2048;
            var selected = table.SelectedItem;
            table.ScrollIntoView(selected);
            Until(() => table.Columns[0].GetCellContent(selected) is TextBlock { IsVisible: true }, "Selection not scrolled into view");
            router.Traffic.Record(a, 1, "/another", args);
            window.RefreshMonitor();
            window.UpdateLayout();
            Assert.AreSame(selected, table.SelectedItem);
            Assert.IsTrue(table.Columns[0].GetCellContent(selected) is TextBlock { IsVisible: true, Text: "/row/2048" });

            window.Search.Text = "/row/2";
            Assert.AreSame(selected, table.SelectedItem);
            table.SelectedIndex = 0;
            Assert.AreEqual("/row/2", ((MainWindow.PathRow)table.SelectedItem).Path);
            router.Traffic.Record(a, 1, "/outside", args);
            window.RefreshMonitor();
            Assert.IsNull(table.SelectedItem);
            Assert.IsTrue(table.Items.Cast<MainWindow.PathRow>().All(row => row.Path.StartsWith("/row/2", StringComparison.Ordinal)));
            window.Search.Text = "replacement";
            Assert.AreEqual(1, table.Items.Count);
            router.Traffic.Record(a, 1, "/replacement/two", args);
            window.RefreshMonitor();
            Assert.AreEqual(2, table.Items.Count);
        }
        finally { window.Close(); }
    }

    static void CheckMonitor(MainWindow window, Settings settings)
    {
        using var a = Local();
        using var b = Local();
        var endpoint = new IPEndPoint(IPAddress.Loopback, settings.Inputs[1].Port);
        var packet = Packet(settings.Trusted.Keys.Single(), 42);
        window.Inputs.SelectedIndex = 1;
        window.Hide();
        a.SendTo(packet, endpoint);
        b.SendTo(packet, endpoint);
        a.SendTo(packet, endpoint);
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        window.Show();
        Until(() => window.Paths.Items.OfType<MainWindow.PathRow>().Any(r => r.Count == 3), "Missing hidden traffic");
        window.Paths.SelectedIndex = 0;
        var row = (MainWindow.PathRow)window.Paths.SelectedItem;
        Assert.IsTrue(row.State.Contains("已拦截"));
        Assert.AreNotSame(window.FindResource("SystemFillColorCautionBrush"), window.Notice.Foreground);
        window.UndoButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.AreSame(row, window.Paths.SelectedItem);
        Assert.IsTrue(row.State.Contains("拆分"));
        Assert.IsFalse(window.TrustButton.IsEnabled);
        window.ClearButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.AreEqual(0, window.Paths.Items.Count);
        Assert.IsFalse(window.CopyButton.IsEnabled);

        window.Inputs.SelectedIndex = 0;
        window.Navigation.SelectedIndex = 1;
        var other = (MainWindow.PortItem)window.Inputs.Items[1];
        Assert.AreNotEqual("冲突", other.Status);
        var background = Packet("/" + Guid.NewGuid().ToString("N"), 43);
        a.SendTo(background, endpoint);
        b.SendTo(background, endpoint);
        a.SendTo(background, endpoint);
        Until(() => other.Status == "冲突", "Background conflict not shown on the other port");
        Assert.AreNotEqual("冲突", ((MainWindow.PortItem)window.Inputs.Items[0]).Status);
        window.Navigation.SelectedIndex = 0;
        Assert.AreNotSame(window.FindResource("SystemFillColorCautionBrush"), window.Notice.Foreground);
    }

    static void CheckPolicy(MainWindow window, Settings settings, string file, Socket main, Socket copy, Socket occupied)
    {
        window.Height = window.MinHeight;
        window.Width = window.MinWidth;
        window.UpdateLayout();
        var first = (FrameworkElement)window.Inputs.ItemContainerGenerator.ContainerFromIndex(0);
        Assert.IsTrue(window.Inputs.ActualHeight >= 2 * first.ActualHeight, "Minimum height leaves no space for port selection");
        Assert.IsTrue(window.GpuRendering.IsVisible && window.ThemeButton.IsVisible);
        var prefill = window.Dispatcher.InvokeAsync(() =>
        {
            var dialog = window.OwnedWindows.OfType<Window>().Single();
            try
            {
                var form = ((StackPanel)dialog.Content).Children.OfType<StackPanel>().Single();
                string value = form.Children.OfType<TextBox>().Single().Text;
                Assert.IsTrue(int.TryParse(value, out int port) && port is >= 1 and <= 65535);
                Assert.IsFalse(settings.Inputs.Any(input => input.Port == port));
            }
            finally { dialog.Close(); }
        }, DispatcherPriority.ApplicationIdle);
        window.AddInputButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        prefill.Task.GetAwaiter().GetResult();
        var failed = (MainWindow.PortItem)window.Inputs.Items[2];
        Assert.IsFalse(string.IsNullOrEmpty(failed.Error));
        using var sender = Local();
        var endpoint = new IPEndPoint(IPAddress.Loopback, settings.Inputs[0].Port);
        string path = settings.Copies[0].Path;
        EndPoint Send(int id, bool forward)
        {
            byte[] packet = Packet(path, id);
            sender.SendTo(packet, endpoint);
            EndPoint source = new IPEndPoint(IPAddress.Loopback, 0);
            byte[] data = new byte[256];
            int length = copy.ReceiveFrom(data, ref source);
            Assert.IsTrue(packet.AsSpan().SequenceEqual(data.AsSpan(0, length)));
            if (forward) Expect(main, packet);
            else Assert.IsFalse(main.Poll(20000, SelectMode.SelectRead));
            return source;
        }
        var original = Send(1, true);
        window.ForwardMain.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        Assert.IsFalse(Settings.Load(file).Inputs[0].ForwardToMain);
        Assert.AreEqual(original, Send(2, false));
        window.ForwardMain.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        Assert.AreEqual(original, Send(3, true));
        occupied.Dispose();
        window.RetryButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.IsNull(((MainWindow.PortItem)window.Inputs.Items[2]).Error);
        Assert.ThrowsExactly<SocketException>(() => CheckReleased(failed.Port));
        Assert.AreEqual(original, Send(4, true));

        window.Navigation.SelectedIndex = 2;
        window.Trusts.SelectedIndex = 0;
        window.Navigation.SelectedIndex = 1;
        window.Rules.SelectedIndex = 0;
        window.GpuRendering.IsChecked = false;
        window.GpuRendering.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        Assert.AreEqual(0, window.Rules.SelectedIndex);
        Assert.AreEqual(0, window.Trusts.SelectedIndex);
        void EditSelected()
        {
            var dialog = window.OwnedWindows.OfType<Window>().Single();
            try
            {
                var form = ((StackPanel)dialog.Content).Children.OfType<StackPanel>().Single();
                var fields = form.Children.OfType<TextBox>().ToArray();
                var info = form.Children.OfType<TextBlock>().Single();
                string hint = info.Text;
                var save = form.Children.OfType<StackPanel>().Single().Children.OfType<Button>().Single(b => b.IsDefault);
                fields[0].Text = "invalid";
                save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.IsTrue(dialog.IsVisible && info.Text != hint);
                fields[0].Text = path + "/edited";
                save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            finally { if (dialog.IsVisible) dialog.Close(); }
        }
        void Edit(int index)
        {
            window.Rules.SelectedIndex = index;
            var edit = window.Dispatcher.InvokeAsync(EditSelected, DispatcherPriority.ApplicationIdle);
            window.EditButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            edit.Task.GetAwaiter().GetResult();
        }
        Edit(0);
        var rules = Settings.Load(file).Copies;
        Assert.AreEqual(path + "/edited", rules[0].Path);
        Assert.AreEqual(path + "/two", rules[1].Path);
        Edit(1);
        var kept = Settings.Load(file).Copies.Single();
        Assert.AreEqual(path + "/edited", kept.Path);
        Assert.AreEqual("42", kept.Extra!["Future"].ToString());
        Assert.AreEqual(0, window.Rules.SelectedIndex);
    }

    [TestMethod]
    public void ReadOnlyPortableMigratesOnceWithoutOverwritingEitherCopy()
    {
        var root = NewTestDirectory();
        string portable = Path.Combine(root.FullName, "router.json");
        string local = Path.Combine(root.FullName, "local");
        try
        {
            string expected = Path.Combine(local, "OscRouter", "router.json");
            Assert.AreEqual(expected, ConfigLocation.Resolve(root.FullName, local).FileName);
            File.WriteAllText(portable, "original");
            Assert.AreEqual(portable, ConfigLocation.Resolve(root.FullName, local).FileName);
            File.SetAttributes(portable, FileAttributes.ReadOnly);
            var location = ConfigLocation.Resolve(root.FullName, local);
            Assert.AreEqual(expected, location.FileName);
            location.Migrate();
            Assert.AreEqual("original", File.ReadAllText(expected));
            File.WriteAllText(expected, "updated");
            location.Migrate();
            Assert.AreEqual("updated", File.ReadAllText(expected));
            Assert.AreEqual("original", File.ReadAllText(portable));
        }
        finally
        {
            if (File.Exists(portable)) File.SetAttributes(portable, FileAttributes.Normal);
            root.Delete(true);
        }
    }

    [TestMethod]
    public void CorruptConfigRequiresConsentAndSuccessfulBackup()
    {
        var root = NewTestDirectory();
        var location = new ConfigLocation(Path.Combine(root.FullName, "router.json"));
        try
        {
            File.WriteAllText(location.FileName, """{"SchemaVersion":99}""");
            Assert.ThrowsExactly<NotSupportedException>(() => location.OpenRouter(_ => true));
            Assert.AreEqual("""{"SchemaVersion":99}""", File.ReadAllText(location.FileName));
            File.WriteAllText(location.FileName, "{bad");
            Assert.IsNull(location.OpenRouter(_ => false));
            Assert.AreEqual("{bad", File.ReadAllText(location.FileName));
            using (File.Open(location.FileName, FileMode.Open, FileAccess.Read, FileShare.Read))
                Assert.ThrowsExactly<IOException>(() => location.OpenRouter(_ => true));
            Assert.AreEqual("{bad", File.ReadAllText(location.FileName));
            using var recovered = location.OpenRouter(_ => true);
            Assert.IsNotNull(recovered);
            Assert.AreEqual("{bad", File.ReadAllText(root.GetFiles("router.json.corrupt.*").Single().FullName));
            using var reopened = location.OpenRouter(_ => false);
            Assert.IsNotNull(reopened);
        }
        finally { root.Delete(true); }
    }
}
