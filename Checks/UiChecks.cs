using System.IO;
using System.Net;
using System.Net.Sockets;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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
        string mode = args[1];
        if (mode == "secondary") return RunWinUi(null, root);
        return RunWinUi(async app =>
        {
            if (mode == "paths") await CheckPaths(settings, file);
            else
            {
                await Until(() => app.MainWindow is { } owner && Visible(owner.Paths) &&
                    owner.Inputs.Items.Count == settings.Inputs.Length, "Startup did not load the configured inputs");
                var window = app.MainWindow!;
                var presenter = (OverlappedPresenter)window.AppWindow.Presenter;
                switch (mode)
                {
                    case "fatal":
                        CheckFatal(app, window, settings, root);
                        window.Tray.Exit();
                        break;
                    case "late-wake":
                        window.RequestClose();
                        await Until(() => !window.AppWindow.IsVisible, "Close did not hide the primary");
                        // Hold this dispatcher until the real second-instance wake has been posted.
                        RunUiChild("--ui-child", "secondary", root);
                        Assert.IsTrue(SpinWait.SpinUntil(() => app.RestorePending, 3000), "No second-process activation queued");
                        window.Tray.Exit();
                        Assert.IsTrue(window.IsClosed);
                        await Until(() => !app.RestorePending, "Queued activation did not drain");
                        break;
                    case "no-tray":
                    case "locked-no-tray":
                        window.ResizeToMinimum();
                        window.Tray.Dispose();
                        Assert.IsFalse(window.Tray.IsRegistered);
                        window.RequestClose();
                        await Until(() => window.AppWindow.IsVisible && window.AppWindow.IsShownInSwitchers &&
                            presenter.State == OverlappedPresenterState.Minimized, "No-tray fallback did not minimize");
                        window.RestoreWindow();
                        await Until(() => presenter.State == OverlappedPresenterState.Restored && Visible(window.TrayNotice),
                            "Tray notice missing after restore");
                        Assert.IsTrue(window.CloseToTray.IsChecked == true);
                        if (mode == "locked-no-tray")
                        {
                            using var locked = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read);
                            await Toggle(window.CloseToTray);
                            window.MainRoot.UpdateLayout();
                            Assert.IsTrue(window.CloseToTray.IsChecked == true && Settings.Load(file).CloseToTray);
                            Assert.IsTrue(Visible(window.TrayMessage) && window.TrayMessage.Text.Contains("保存失败"));
                            AssertFits(window.TrayMessage);
                            await Click(window.TrayExitButton);
                        }
                        else window.ExitApplication();
                        break;
                    case "theme":
                        await CheckProductionTheme(window, settings.Inputs[0].Port);
                        window.Tray.Exit();
                        break;
                    case "monitor":
                        await CheckMonitor(window, settings);
                        window.Tray.Exit();
                        break;
                    case "policy":
                        await CheckPolicy(window, settings, file, main!, copy!, occupied!);
                        window.Tray.Exit();
                        break;
                    case "lifetime":
                        foreach (var input in settings.Inputs)
                            Assert.ThrowsExactly<SocketException>(() => CheckReleased(input.Port));
                        window.RequestClose();
                        await Until(() => !window.AppWindow.IsVisible, "Close did not hide the primary");
                        RunUiChild("--ui-child", "secondary", root);
                        await Until(() => window.AppWindow.IsVisible && presenter.State == OverlappedPresenterState.Restored,
                            "Second launch did not restore the primary");
                        window.Navigation.SelectedIndex = 1;
                        await OpenDialog(window, window.NewRuleButton);
                        Assert.IsTrue(window.Tray.IsRegistered);
                        window.Tray.Exit();
                        await Until(() => window.IsClosed && window.ActiveDialog == null, "Tray exit did not close editor and owner");
                        window.RestoreWindow();
                        break;
                    default: throw new ArgumentException($"Unknown UI mode: {mode}");
                }
                await Until(() => window.IsClosed && !window.Tray.IsRegistered && app.MainWindow == null,
                    "Closed owner retained its tray or was reopened");
            }
            occupied?.Dispose();
            foreach (var input in settings.Inputs) CheckReleased(input.Port);
            return 0;
        }, mode == "paths" ? null : root);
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
        var fatal = Task.Run(() => app.Fatal(app, new System.UnhandledExceptionEventArgs(new IOException(secret), true)));
        Assert.IsTrue(SpinWait.SpinUntil(() => fatal.IsCompleted, 4000), "Fatal blocked waiting for the dispatcher");
        fatal.GetAwaiter().GetResult();
        Assert.IsTrue(window.Tray.IsRegistered, "The UI cleanup unexpectedly ran");
        foreach (var input in settings.Inputs) CheckReleased(input.Port);
        string after = File.ReadAllText(log);
        Assert.IsTrue(after.Contains("System.IO.IOException 0x") && after.Contains("System.TimeoutException 0x"));
        Assert.IsFalse(after.Contains(secret));
    }

    static void AssertFits(TextBlock text)
    {
        Assert.IsTrue(Visible(text) && !text.IsTextTrimmed && text.RenderSize.Height + text.Margin.Top + text.Margin.Bottom >= text.DesiredSize.Height,
            $"Clipped text: {text.Text}, desired={text.DesiredSize.Height}, rendered={text.RenderSize.Height}");
    }

    static async Task CheckPaths(Settings settings, string file)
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
        window.Activate();
        window.ResizeToMinimum();
        try
        {
            await Until(() => router.Active == 2 && Visible(window.Paths), "Loopback listeners were not ready");
            var table = window.Paths;
            var packet = Packet(shared, 1);
            sender.SendTo(packet, new IPEndPoint(IPAddress.Loopback, a));
            Expect(main, packet);
            if (ipv6 != null)
            {
                Assert.AreEqual("仅 IPv4", ((PortItem)window.Inputs.Items[0]).Status);
                Assert.IsTrue(Visible(window.PortWarning) && window.PortWarning.Text.Contains("重新监听"));
                ipv6.Dispose();
                await Click(window.RetryButton);
                Assert.IsFalse(Visible(window.PortWarning));
            }
            sender.SendTo(packet, new IPEndPoint(IPAddress.Loopback, b));
            Expect(copy, packet);
            await Until(() => table.Items.Count == 1 && ((PathRow)table.Items[0]).State == "多来源·目标不同",
                "Disjoint targets should have a neutral status");
            table.SelectedIndex = 0;
            Assert.AreSame(window.Muted, window.Notice.Foreground);
            Assert.IsTrue(window.TrustButton.IsEnabled && ToolTipService.GetToolTip(window.TrustButton).ToString()!.Contains("所有复制目标"));
            Assert.IsTrue(window.Notice.Text.Contains("其他入口"));
            window.MainRoot.UpdateLayout();
            AssertFits(window.Notice);
            Assert.IsTrue(window.Search.ActualWidth > 100 && Visible(window.ClearButton));
            await Click(window.TrustButton);
            Assert.AreEqual(a, Settings.Load(file).Trusted[shared]);
            sender.SendTo(packet, new IPEndPoint(IPAddress.Loopback, b));
            await Until(() => router.Traffic.Read(b).Single().Count == 2, "Blocked source missing");
            Assert.IsFalse(copy.Poll(20000, SelectMode.SelectRead), "Trust must block even a non-overlapping copy target");

            byte[] args = [.. StringBytes(",i"), .. Number(7)];
            for (int i = 1; i < 4096; i++) router.Traffic.Record(a, 1, $"/row/{i}", args);
            window.RefreshMonitor();
            Assert.AreEqual(4096, table.Items.Count);
            table.SelectedIndex = 0;
            Assert.IsTrue(window.UndoButton.IsEnabled);
            router.Traffic.Record(a, 1, "/replacement", args);
            window.RefreshMonitor();
            window.MainRoot.UpdateLayout();
            Assert.IsNull(table.SelectedItem);
            Assert.IsFalse(window.TrustButton.IsEnabled || window.UndoButton.IsEnabled || window.CopyButton.IsEnabled);
            await Until(() => RowVisible(table, 0), "Replacement row did not render");
            var replacement = Cells(table, 0);
            Assert.AreEqual("/replacement", replacement[0].Text);
            Assert.AreEqual("7", replacement[1].Text);
            Assert.AreEqual(a, router.Settings.Trusted[shared]);

            table.SelectedIndex = 2048;
            var selected = table.SelectedItem;
            table.ScrollIntoView(selected);
            await Until(() => RowVisible(table, 2048), "Selection not scrolled into view");
            router.Traffic.Record(a, 1, "/another", args);
            window.RefreshMonitor();
            window.MainRoot.UpdateLayout();
            Assert.AreSame(selected, table.SelectedItem);
            Assert.AreEqual("/row/2048", Cells(table, 2048)[0].Text);

            window.Search.Text = "/row/2";
            await Until(() => table.Items.Count < 4096, "Search did not filter paths");
            Assert.AreSame(selected, table.SelectedItem);
            table.SelectedIndex = 0;
            Assert.AreEqual("/row/2", ((PathRow)table.SelectedItem).Path);
            router.Traffic.Record(a, 1, "/outside", args);
            window.RefreshMonitor();
            Assert.IsNull(table.SelectedItem);
            Assert.IsTrue(table.Items.Cast<PathRow>().All(row => row.Path.StartsWith("/row/2", StringComparison.Ordinal)));
            window.Search.Text = "replacement";
            await Until(() => table.Items.Count == 1, "Replacement search did not return one path");
            router.Traffic.Record(a, 1, "/replacement/two", args);
            window.RefreshMonitor();
            Assert.AreEqual(2, table.Items.Count);
        }
        finally { window.ExitApplication(); }
    }

    static async Task CheckMonitor(MainWindow window, Settings settings)
    {
        using var a = Local();
        using var b = Local();
        var endpoint = new IPEndPoint(IPAddress.Loopback, settings.Inputs[1].Port);
        var packet = Packet(settings.Trusted.Keys.Single(), 42);
        window.Inputs.SelectedIndex = 1;
        window.AppWindow.Hide();
        a.SendTo(packet, endpoint);
        b.SendTo(packet, endpoint);
        a.SendTo(packet, endpoint);
        await Idle();
        window.RestoreWindow();
        await Until(() => window.Paths.Items.OfType<PathRow>().Any(r => r.Count == 3), "Missing hidden traffic");
        window.Paths.SelectedIndex = 0;
        var row = (PathRow)window.Paths.SelectedItem;
        Assert.IsTrue(row.State.Contains("已拦截"));
        Assert.AreNotSame(window.Warning, window.Notice.Foreground);
        await Click(window.UndoButton);
        Assert.AreSame(row, window.Paths.SelectedItem);
        Assert.IsTrue(row.State.Contains("拆分"));
        Assert.IsFalse(window.TrustButton.IsEnabled);
        await Click(window.ClearButton);
        Assert.AreEqual(0, window.Paths.Items.Count);
        Assert.IsFalse(window.CopyButton.IsEnabled);

        window.Inputs.SelectedIndex = 0;
        window.Navigation.SelectedIndex = 1;
        var other = (PortItem)window.Inputs.Items[1];
        Assert.AreNotEqual("冲突", other.Status);
        var background = Packet("/" + Guid.NewGuid().ToString("N"), 43);
        a.SendTo(background, endpoint);
        b.SendTo(background, endpoint);
        a.SendTo(background, endpoint);
        await Until(() => other.Status == "冲突", "Background conflict not shown on the other port");
        Assert.AreNotEqual("冲突", ((PortItem)window.Inputs.Items[0]).Status);
        window.Navigation.SelectedIndex = 0;
        Assert.AreNotSame(window.Warning, window.Notice.Foreground);
    }

    static async Task CheckPolicy(MainWindow window, Settings settings, string file, Socket main, Socket copy, Socket occupied)
    {
        window.ResizeToMinimum();
        await Idle();
        window.MainRoot.UpdateLayout();
        var first = (FrameworkElement)window.Inputs.ContainerFromIndex(0);
        Assert.IsTrue(window.Inputs.ActualHeight >= 2 * first.ActualHeight, "Minimum height leaves no space for port selection");
        Assert.IsTrue(Visible(window.CloseToTray) && Visible(window.ThemeButton));
        var add = await OpenDialog(window, window.AddInputButton);
        string value = ((StackPanel)add.Content).Children.OfType<TextBox>().Single().Text;
        Assert.IsTrue(int.TryParse(value, out int port) && port is >= 1 and <= 65535);
        Assert.IsFalse(settings.Inputs.Any(input => input.Port == port));
        await CloseDialog(window);
        var failed = (PortItem)window.Inputs.Items[2];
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
        await Toggle(window.ForwardMain);
        Assert.IsFalse(Settings.Load(file).Inputs[0].ForwardToMain);
        Assert.AreEqual(original, Send(2, false));
        await Toggle(window.ForwardMain);
        Assert.AreEqual(original, Send(3, true));
        occupied.Dispose();
        await Click(window.RetryButton);
        Assert.IsNull(((PortItem)window.Inputs.Items[2]).Error);
        Assert.ThrowsExactly<SocketException>(() => CheckReleased(failed.Port));
        Assert.AreEqual(original, Send(4, true));

        window.Navigation.SelectedIndex = 2;
        window.Trusts.SelectedIndex = 0;
        window.Navigation.SelectedIndex = 1;
        window.Rules.SelectedIndex = 0;
        await Click(window.ThemeButton);
        Assert.AreEqual(0, window.Rules.SelectedIndex);
        Assert.AreEqual(0, window.Trusts.SelectedIndex);
        async Task Edit(int index)
        {
            window.Rules.SelectedIndex = index;
            var dialog = await OpenDialog(window, window.EditButton);
            var form = (StackPanel)dialog.Content;
            var pattern = form.Children.OfType<TextBox>().First();
            var info = form.Children.OfType<TextBlock>().Single(block => block.Name == "Validation");
            string hint = info.Text;
            pattern.Text = "invalid";
            await DialogButton(dialog, dialog.PrimaryButtonText);
            await Until(() => info.Text != hint && Visible(info), "Invalid rule did not show inline validation");
            Assert.AreSame(dialog, window.ActiveDialog);
            pattern.Text = path + "/edited";
            await CloseDialog(window, save: true);
        }
        await Edit(0);
        var rules = Settings.Load(file).Copies;
        Assert.AreEqual(path + "/edited", rules[0].Path);
        Assert.AreEqual(path + "/two", rules[1].Path);
        await Edit(1);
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
    public async Task CorruptConfigRequiresConsentAndSuccessfulBackup()
    {
        var root = NewTestDirectory();
        var location = new ConfigLocation(Path.Combine(root.FullName, "router.json"));
        try
        {
            File.WriteAllText(location.FileName, """{"SchemaVersion":99}""");
            await Assert.ThrowsExactlyAsync<NotSupportedException>(() => location.OpenRouterAsync(_ => Task.FromResult(true)));
            Assert.AreEqual("""{"SchemaVersion":99}""", File.ReadAllText(location.FileName));
            File.WriteAllText(location.FileName, "{bad");
            Assert.IsNull(await location.OpenRouterAsync(_ => Task.FromResult(false)));
            Assert.AreEqual("{bad", File.ReadAllText(location.FileName));
            using (File.Open(location.FileName, FileMode.Open, FileAccess.Read, FileShare.Read))
                await Assert.ThrowsExactlyAsync<IOException>(() => location.OpenRouterAsync(_ => Task.FromResult(true)));
            Assert.AreEqual("{bad", File.ReadAllText(location.FileName));
            using var recovered = await location.OpenRouterAsync(_ => Task.FromResult(true));
            Assert.IsNotNull(recovered);
            Assert.AreEqual("{bad", File.ReadAllText(root.GetFiles("router.json.corrupt.*").Single().FullName));
            using var reopened = await location.OpenRouterAsync(_ => Task.FromResult(false));
            Assert.IsNotNull(reopened);
        }
        finally { root.Delete(true); }
    }
}
