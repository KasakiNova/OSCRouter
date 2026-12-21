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
            settings = settings with
            {
                Inputs = [.. settings.Inputs, new(Port(occupied))],
                Main = Destination(main!),
                Copies = [new(0, Match.精确, path, Destination(copy!)), new(0, Match.精确, path + "/two", Destination(copy!))]
            };
            settings.Save(file);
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
                Assert.IsFalse(window.Tray.IsRegistered);
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); completed = false; app.Shutdown(2); }
        }));
        int result = app.Run();
        return result == 0 && released && (completed || args[1] == "secondary") ? 0 : 1;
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
        window.UpdateLayout();
        var first = (FrameworkElement)window.Inputs.ItemContainerGenerator.ContainerFromIndex(0);
        Assert.IsTrue(window.Inputs.ActualHeight >= 2 * first.ActualHeight, "Minimum height leaves no space for port selection");
        Assert.IsTrue(window.GpuRendering.IsVisible && window.ThemeButton.IsVisible);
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
        var edit = window.Dispatcher.InvokeAsync(() =>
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
        }, DispatcherPriority.ApplicationIdle);
        window.EditButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        edit.Task.GetAwaiter().GetResult();
        var rules = Settings.Load(file).Copies;
        Assert.AreEqual(path + "/edited", rules[0].Path);
        Assert.AreEqual(path + "/two", rules[1].Path);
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
