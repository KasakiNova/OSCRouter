using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OscRouter;
using static Checks;

[TestClass]
public sealed class EngineChecks
{
    [TestMethod]
    public void ThrowingObserverDoesNotStopReceptionOrLeakEitherPort()
    {
        using var main = Local();
        using var sender = Local();
        using var first = Local();
        using var second = Local();
        var a = first.LocalEndPoint!;
        var b = second.LocalEndPoint!;
        var config = new Settings([new(Port(first)), new(Port(second))], Destination(main), [], new());
        first.Dispose();
        second.Dispose();
        using (var router = new Router(config))
        {
            int notified = 0;
            router.Updated += () => throw new InvalidOperationException();
            router.Updated += () => Interlocked.Increment(ref notified);
            router.Apply(config);
            for (int i = 0; i < 2; i++)
            {
                var packet = Packet("/a", i);
                sender.SendTo(packet, a);
                Expect(main, packet);
            }
            Assert.IsTrue(SpinWait.SpinUntil(() => Volatile.Read(ref notified) == 2, 1000));
            Assert.AreEqual(2L, router.Errors);
        }
        using var freeA = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        using var freeB = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        freeA.Bind(a);
        freeB.Bind(b);
    }

    [TestMethod]
    public void BusyPortDoesNotBlockStartupOrEditsAndOnlyRetriesOnRequest()
    {
        using var main = Local();
        using var sender = Local();
        using var first = Local();
        using var busy = Local();
        var a = first.LocalEndPoint!;
        int b = Port(busy);
        var config = new Settings([new(Port(first)), new(b)], Destination(main), [], new());
        using var router = new Router(config);
        first.Dispose();
        router.Apply(config);
        Assert.AreEqual(1, router.Active);
        Assert.IsTrue(router.PortErrors.ContainsKey(b));
        var directory = NewTestDirectory();
        string file = Path.Combine(directory.FullName, "router.json");
        try
        {
            var next = config with { Trusted = new() { ["/a"] = config.Inputs[0].Port } };
            router.Apply(next, file);
            Assert.AreEqual(config.Inputs[0].Port, Settings.Load(file).Trusted["/a"]);
            busy.Dispose();
            router.Apply(config, file);
            Assert.AreEqual(1, router.Active);
            router.Apply(config);
            Assert.AreEqual(2, router.Active);
            Assert.AreEqual(0, router.PortErrors.Count);
            var removed = config with { Inputs = [new(b)] };
            Assert.ThrowsExactly<DirectoryNotFoundException>(() => router.Apply(removed, Path.Combine(file + ".missing", "test.json")));
            Assert.AreEqual(2, router.Active);
            Assert.AreEqual(config, router.Settings);
            var packet = Packet("/a", 1);
            sender.SendTo(packet, a);
            Expect(main, packet);
        }
        finally { directory.Delete(recursive: true); }
    }

    [TestMethod]
    public void LockedFileRollsBackSamePortRebindAndReleasesStagedInput()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Requires Windows file sharing semantics.");
        using var main = Local();
        using var sender = Local();
        using var first = Local();
        using var extra = Local();
        var a = first.LocalEndPoint!;
        var b = extra.LocalEndPoint!;
        var config = new Settings([new(Port(first))], Destination(main), [], new());
        var next = config with { Inputs = [new(Port(first), Lan: true), new(Port(extra))] };
        using var router = new Router(config);
        first.Dispose();
        var directory = NewTestDirectory();
        string file = Path.Combine(directory.FullName, "router.json");
        try
        {
            router.Apply(config, file);
            var original = File.ReadAllBytes(file);
            SocketAddress Forward(int value)
            {
                var packet = Packet("/rollback", value);
                sender.SendTo(packet, a);
                var source = new SocketAddress(AddressFamily.InterNetwork);
                var received = new byte[packet.Length];
                Assert.AreEqual(packet.Length, main.ReceiveFrom(received, SocketFlags.None, source));
                CollectionAssert.AreEqual(packet, received);
                return source;
            }
            var before = Forward(1);
            extra.Dispose();
            // The temp file can be written and the wildcard socket staged, but not committed.
            using (var locked = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try
                {
                    router.Apply(next, file);
                    throw new InvalidOperationException("Replacement succeeded despite the file lock.");
                }
                catch (UnauthorizedAccessException e) { Assert.AreEqual(unchecked((int)0x80070005), e.HResult); }
                catch (IOException e) { Assert.AreEqual(unchecked((int)0x80070020), e.HResult); }
            }
            Assert.AreSame(config, router.Settings);
            Assert.AreEqual(1, router.Active);
            Assert.AreEqual(0, router.PortErrors.Count);
            Assert.AreEqual(before, Forward(2));
            CollectionAssert.AreEqual(original, File.ReadAllBytes(file));
            CollectionAssert.AreEquivalent(new[] { file }, Directory.GetFiles(directory.FullName));
            using var released = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            released.Bind(b);
        }
        finally { directory.Delete(recursive: true); }
    }

    [TestMethod]
    public void SlowAndThreeWayConflictsAreSymmetricAndRespectTrust()
    {
        var traffic = new Traffic();
        traffic.Record(1, 1, "/slow", []);
        traffic.Record(1, 1, "/three", []);
        traffic.Record(2, 1, "/three", []);
        Thread.Sleep(3150);
        traffic.Record(2, 1, "/slow", []);
        traffic.Record(3, 1, "/three", []);
        traffic.Record(2, 1, "/three", []);
        var trusted = new Dictionary<string, int> { ["/slow"] = 1, ["/three"] = 2 };
        for (int port = 1; port <= 3; port++)
        {
            Assert.IsTrue(traffic.HasConflict(port, new Dictionary<string, int>()));
            Assert.IsTrue(traffic.Read(port).All(r => r.Shared && r.HadConflict));
            Assert.IsFalse(traffic.HasConflict(port, trusted));
        }
        traffic.Remove(2);
        var slow = traffic.Read(1).Single(r => r.Path == "/slow");
        Assert.IsFalse(slow.Shared);
        Assert.IsTrue(slow.HadConflict);
    }

    [TestMethod]
    public void MonitorEvictsColdPathsAndResetsCounters()
    {
        var traffic = new Traffic();
        for (int i = 0; i < 4096; i++) traffic.Record(1, 1, "/" + i, []);
        traffic.Record(1, 1, "/0", []);
        traffic.Record(1, 1, "/new", []);
        traffic.Record(2, 1, "/new", []);
        var rows = traffic.Read(1);
        Assert.AreEqual(4096, rows.Length);
        Assert.AreEqual(2L, rows.Single(r => r.Path == "/0").Count);
        Assert.IsFalse(rows.Any(r => r.Path == "/1"));
        Assert.IsTrue(rows.Single(r => r.Path == "/new").Shared);
        Assert.IsTrue(traffic.Read(2).Single().Shared);
        traffic.Record(1, 1, "/" + new string('x', 2048), []);
        Assert.IsTrue(traffic.NotDisplayed > 0);
        traffic.Remove(1);
        Assert.AreEqual(0L, traffic.NotDisplayed);
        traffic.Clear();
        Assert.AreEqual(0, traffic.Read(2).Length);
    }

    [TestMethod]
    public void DistinctAddressesConflictAndPreviewSnapshotsKeepTheirOwnValue()
    {
        var traffic = new Traffic();
        traffic.Record(1, 0x7f000001, "/a", [.. StringBytes(",i"), .. Number(7)]);
        var first = traffic.Read(1).Single();
        traffic.Record(1, 0x7f000002, "/a", [.. StringBytes(",i"), .. Number(8)]);
        var second = traffic.Read(1).Single();
        Assert.AreEqual("7", first.Value);
        Assert.AreEqual("8", second.Value);
        Assert.IsTrue(second.MultipleSenders);
        Assert.IsTrue(traffic.HasConflict(1, new Dictionary<string, int> { ["/a"] = 1 }));
    }

    [TestMethod]
    public void PortChangeAloneIsNotASenderConflictButAlternationIs()
    {
        using var main = Local();
        using var first = Local();
        using var second = Local();
        using var input = Local();
        int port = Port(input);
        var address = input.LocalEndPoint!;
        var config = new Settings([new(port)], Destination(main), [], new());
        using var router = new Router(config);
        input.Dispose();
        router.Apply(config);
        var packet = Packet("/a", 1);
        Reading Send(Socket sender, int count)
        {
            sender.SendTo(packet, address);
            Expect(main, packet);
            Assert.IsTrue(SpinWait.SpinUntil(() => router.Traffic.Read(port).SingleOrDefault().Count == count, 1000));
            return router.Traffic.Read(port).Single();
        }
        Send(first, 1);
        Assert.IsFalse(Send(second, 2).MultipleSenders);
        Assert.IsTrue(Send(first, 3).MultipleSenders);
        Assert.IsFalse(router.Traffic.HasConflict(port, new Dictionary<string, int> { ["/a"] = port + 1 }));
    }

    [TestMethod]
    public void CopyOnlyAndEmptyBundlesDoNotReachMain()
    {
        using var main = Local();
        using var copy = Local();
        using var sender = Local();
        using var input = Local();
        var address = input.LocalEndPoint!;
        int port = Port(input);
        var config = new Settings([new(port)], Destination(main), [new(0, Match.精确, "/a", Destination(copy))], new());
        using var router = new Router(config);
        input.Dispose();
        router.Apply(config);
        var mixed = Bundle(2, Bundle(1), Packet("/a", 7));
        sender.SendTo(Bundle(1), address);
        sender.SendTo(mixed, address);
        Expect(main, mixed);
        Expect(copy, mixed);
        router.Apply(config with { Inputs = [new(port) { ForwardToMain = false }] });
        sender.SendTo(mixed, address);
        Expect(copy, mixed);
        Assert.IsFalse(main.Poll(20000, SelectMode.SelectRead));
        Assert.AreEqual(1L, router.Forwarded);
    }

    [TestMethod]
    public void BusyIPv6OnlyWarnsAndRetriesWithoutReplacingIPv4()
    {
        if (!Socket.OSSupportsIPv6) Assert.Inconclusive("IPv6 unavailable");
        using var main = Local();
        using var input = Local();
        using var sender = Local();
        using var busy = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
        busy.ExclusiveAddressUse = true;
        int port = Port(input);
        var v4 = input.LocalEndPoint!;
        var v6 = new IPEndPoint(IPAddress.IPv6Loopback, port);
        busy.Bind(v6);
        var config = new Settings([new(port)], Destination(main), [], new());
        using var router = new Router(config);
        input.Dispose();
        router.Apply(config);
        Assert.AreEqual(1, router.Active);
        Assert.AreEqual(0, router.PortErrors.Count);
        Assert.IsTrue(router.PortWarnings.ContainsKey(port));
        var packet = Packet("/v4", 1);
        sender.SendTo(packet, v4);
        Expect(main, packet);
        busy.Dispose();
        var directory = NewTestDirectory();
        try
        {
            router.Apply(config, Path.Combine(directory.FullName, "router.json"));
            Assert.IsTrue(router.PortWarnings.ContainsKey(port));
            router.Apply(config);
            Assert.AreEqual(0, router.PortWarnings.Count);
            using var sender6 = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
            sender6.Bind(new IPEndPoint(IPAddress.IPv6Loopback, 0));
            var next = Packet("/v6", 2);
            sender6.SendTo(next, v6);
            Expect(main, next);
            sender.SendTo(packet, v4);
            Expect(main, packet);
        }
        finally { directory.Delete(recursive: true); }
    }

    [TestMethod]
    public void PreferenceChangesPublishOnlyAfterSaveAndSurviveRetry()
    {
        using var main = Local();
        using var busy = Local();
        using var copy = Local();
        var config = new Settings([new(Port(busy))], Destination(main), [new(0, Match.通配, "/a/*", Destination(copy))], new());
        using var router = new Router(config);
        router.Apply(config);
        busy.Dispose();
        var directory = NewTestDirectory();
        string file = Path.Combine(directory.FullName, "router.json");
        try
        {
            router.UpdatePreferences(true, true, false, file);
            var saved = router.Settings;
            Assert.AreEqual(config with { DarkMode = true, CloseToTray = true, UseGpuRendering = false }, saved);
            Assert.AreEqual(true, Settings.Load(file).DarkMode);
            Assert.AreEqual(0, router.Active);
            Assert.ThrowsExactly<DirectoryNotFoundException>(() =>
                router.UpdatePreferences(null, false, true, Path.Combine(file + ".missing", "router.json")));
            Assert.AreSame(saved, router.Settings);
            router.Apply(router.Settings);
            Assert.AreEqual(1, router.Active);
            Assert.AreEqual(saved, router.Settings);
        }
        finally { directory.Delete(recursive: true); }
    }

    [TestMethod]
    public void ConcurrentShutdownCannotReviveAnInput()
    {
        using var main = Local();
        using var input = Local();
        using var sender = Local();
        using var next = Local();
        var a = input.LocalEndPoint!;
        var b = next.LocalEndPoint!;
        var config = new Settings([new(Port(input))], Destination(main), [], new());
        var replacement = config with { Inputs = [new(Port(next))] };
        using var gate = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        using var router = new Router(config);
        input.Dispose();
        router.Apply(config);
        router.Updated += () => { entered.Set(); gate.Wait(3000); };
        var packet = Packet("/stop", 7);
        sender.SendTo(packet, a);
        Expect(main, packet);
        Assert.IsTrue(entered.Wait(1000));
        next.Dispose();
        var edit = Task.Run(() =>
        {
            try { router.Apply(replacement); }
            catch (ObjectDisposedException) { }
        });
        try
        {
            // The replacement is staged while the old listener finishes the callback.
            Assert.IsTrue(SpinWait.SpinUntil(() => router.Active == 0, 1000));
            router.Dispose();
            using var free = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            free.Bind(b);
        }
        finally { gate.Set(); }
        Assert.IsTrue(edit.Wait(3000));
        Assert.AreEqual(0, router.Active);
        Assert.ThrowsExactly<ObjectDisposedException>(() => router.Apply(config));
        using var original = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        original.Bind(a);
    }

    [TestMethod]
    public void IPv6LoopbackReachesIPv4Destination()
    {
        if (!Socket.OSSupportsIPv6) Assert.Inconclusive("IPv6 unavailable");
        using var main = Local();
        using var input = Local();
        using var sender = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
        sender.Bind(new IPEndPoint(IPAddress.IPv6Loopback, 0));
        int port = Port(input);
        var config = new Settings([new(port)], Destination(main), [], new());
        using var router = new Router(config);
        input.Dispose();
        router.Apply(config);
        var packet = Packet("/a", 1);
        sender.SendTo(packet, new IPEndPoint(IPAddress.IPv6Loopback, port));
        Expect(main, packet);
    }

    [TestMethod]
    public void DownstreamSourceIsStableAcrossInputsAndRuleEdits()
    {
        using var main = Local();
        using var copy = Local();
        using var sender = Local();
        using var first = Local();
        using var second = Local();
        var a = first.LocalEndPoint!;
        var b = second.LocalEndPoint!;
        var config = new Settings([new(Port(first)), new(Port(second))], Destination(main), [], new());
        using var router = new Router(config);
        first.Dispose();
        second.Dispose();
        router.Apply(config);

        SocketAddress Forward(EndPoint input, byte[] packet)
        {
            sender.SendTo(packet, input);
            var source = new SocketAddress(AddressFamily.InterNetwork);
            var buffer = new byte[packet.Length];
            Assert.AreEqual(packet.Length, main.ReceiveFrom(buffer, SocketFlags.None, source));
            CollectionAssert.AreEqual(packet, buffer);
            return source;
        }

        var endpoint = Forward(a, Packet("/a", 1));
        Assert.AreEqual(endpoint, Forward(b, Packet("/a", 2)));
        router.Apply(config with { Copies = [new(0, Match.精确, "/a", Destination(copy))] });
        var next = Packet("/a", 3);
        Assert.AreEqual(endpoint, Forward(a, next));
        Expect(copy, next);
        Assert.AreEqual(endpoint, Forward(b, next));
        Expect(copy, next);
    }

    [TestMethod]
    public void IndependentSendersCanRepeatValuesAndClosedMainDoesNotStopCopies()
    {
        using var main = Local();
        using var copy = Local();
        using var first = Local();
        using var second = Local();
        using var input = Local();
        var address = input.LocalEndPoint!;
        var config = new Settings([new(Port(input))], Destination(main), [new(0, Match.精确, "/a", Destination(copy))], new());
        using var router = new Router(config);
        input.Dispose();
        router.Apply(config);
        main.Dispose();
        var packet = Packet("/a", 1);
        for (int i = 0; i < 24; i++)
        {
            (i % 2 == 0 ? first : second).SendTo(packet, address);
            Expect(copy, packet);
            long start = Stopwatch.GetTimestamp();
            while (Stopwatch.GetTimestamp() - start < Stopwatch.Frequency / 3000) Thread.SpinWait(10);
        }
        Assert.AreEqual(0L, router.LoopDrops);
        Assert.AreEqual(24L, router.Received);
    }

    [TestMethod]
    public void ReceiveFailuresBackOffUntilTheNextSuccessfulRead()
    {
        var backoff = new Router.ReceiveBackoff();
        Assert.AreEqual(10, backoff.Next());
        Assert.AreEqual(20, backoff.Next());
        for (int i = 0; i < 32; i++) backoff.Next();
        Assert.AreEqual(250, backoff.Next());
        backoff.Reset();
        Assert.AreEqual(10, backoff.Next());
    }

    [TestMethod]
    public void FeedbackAllowsSteadySourcesBurstsAndDistinctTracking()
    {
        var feedback = new Feedback();
        var content = new Feedback.Content(7, 19);
        const ulong first = 0x10007f000001, second = 0x20007f000001, sink = 0x30007f000001;
        void Forward(ulong source, Feedback.Content value, long now)
        {
            Assert.IsFalse(feedback.Block(source, sink, value, now));
            feedback.Sent(source, sink, value, now);
        }
        for (int i = 0; i < 60; i++)
        {
            long now = Stopwatch.Frequency + i * Stopwatch.Frequency / 300;
            Forward(first, content, now);
        }
        for (int i = 0; i < 100; i++)
        {
            long now = 2 * Stopwatch.Frequency + i * Stopwatch.Frequency / 500;
            Forward(first, content, now);
            Forward(second, content, now);
        }
        for (int i = 0; i < 20; i++) Forward(first, content, 3 * Stopwatch.Frequency);
        for (int i = 0; i < 500; i++)
            Forward(first, content with { Values = i }, 4 * Stopwatch.Frequency + i * Stopwatch.Frequency / 10000);
    }

    [TestMethod]
    public void DirectSinkTrackingDoesNotAccumulateIntoAnEcho()
    {
        const ulong sink = 0x20007f000001;
        foreach (int rate in new[] { 60, 90, 120, 144 })
        {
            var feedback = new Feedback();
            for (int i = 0; i < 180; i++)
            {
                var content = new Feedback.Content(1, i);
                long now = Stopwatch.Frequency + i * Stopwatch.Frequency / rate;
                Assert.IsFalse(feedback.Block(sink, sink, content, now), $"{rate} Hz, sample {i}");
                feedback.Sent(sink, sink, content, now);
            }
        }
    }

    [TestMethod]
    public void DirectSinkQuietGapBreaksRapidChangingReturns()
    {
        const ulong sink = 0x20007f000001;
        var feedback = new Feedback();
        long now = Stopwatch.Frequency;
        for (int i = 0; i < 26; i++)
        {
            var content = new Feedback.Content(1, i);
            Assert.IsFalse(feedback.Block(sink, sink, content, now));
            feedback.Sent(sink, sink, content, now);
            now += Stopwatch.Frequency / 1000;
        }
        // Quiet enough to break the chain, but still inside the observation horizon.
        now += Stopwatch.Frequency / 20;
        Assert.IsFalse(feedback.Block(sink, sink, new(1, 26), now));
        feedback.Sent(sink, sink, new(1, 26), now);
        Assert.IsFalse(feedback.Block(sink, sink, new(1, 27), now + Stopwatch.Frequency / 200));
    }

    [TestMethod]
    public void FeedbackBoundsChangingValuesAndPortsButNotUnsentPackets()
    {
        var feedback = new Feedback();
        const ulong sink = 0x20007f000001;
        int returning = 0, rotating = 0;
        for (int i = 0; i < 40; i++)
        {
            var content = new Feedback.Content(1, i);
            long now = Stopwatch.Frequency + i * Stopwatch.Frequency / 200;
            if (!feedback.Block(sink, sink, content, now))
            {
                feedback.Sent(sink, sink, content, now);
                returning++;
            }
            ulong port = sink + ((ulong)(i + 1) << 32);
            long rapid = Stopwatch.Frequency + i * Stopwatch.Frequency / 4000;
            Assert.IsFalse(feedback.Block(port, sink + 1, content, rapid));
            if (!feedback.Block(port, sink, content, rapid))
            {
                feedback.Sent(port, sink, content, rapid);
                rotating++;
            }
        }
        Assert.IsTrue(returning < 40);
        Assert.IsTrue(rotating < 40);
        Assert.IsFalse(feedback.Block(sink, sink, new(1, 0), 2 * Stopwatch.Frequency));
    }

    [TestMethod]
    public void InterleavedTwoHopReturnsSurviveOldHashCollisionsAndRestamping()
    {
        const ulong bridge = 0x10007f000001, sink = 0x20007f000001;
        var buckets = new Dictionary<int, byte[]>();
        byte[]? first = null, second = null;
        for (int i = 0; i <= 128; i++)
        {
            var packet = Packet("/echo/" + i, 7);
            var hash = new HashCode();
            hash.Add(bridge);
            hash.AddBytes(packet);
            int bucket = hash.ToHashCode() & 127;
            if (buckets.TryGetValue(bucket, out first)) { second = packet; break; }
            buckets[bucket] = packet;
        }
        var feedback = new Feedback();
        var osc = new Osc();
        var messages = new List<Message>();
        int[] drops = [0, 0];
        for (int i = 0; i < 80; i++)
        {
            var packet = i % 2 == 0 ? first! : second!;
            if (i >= 40) packet = Bundle(i, packet);
            messages.Clear();
            Assert.IsTrue(osc.Parse(packet, messages));
            var content = feedback.Identify(packet, messages, [true], first: true);
            long now = Stopwatch.Frequency + i * Stopwatch.Frequency / 4000;
            if (feedback.Block(bridge, sink, content, now)) drops[i % 2]++;
            else feedback.Sent(bridge, sink, content, now);
        }
        Assert.IsTrue(drops[0] > 0 && drops[1] > 0);
    }

    [TestMethod]
    public void FilteredCopyCanBreakAChangingEchoWithoutDroppingMain()
    {
        using var main = Local();
        using var bridge = Local();
        using var input = Local();
        var address = input.LocalEndPoint!;
        var config = new Settings([new(Port(input))], Destination(main),
            [new(0, Match.精确, "/echo", Destination(bridge))], new());
        using var router = new Router(config);
        input.Dispose();
        router.Apply(config);
        bridge.SendTimeout = 1000;
        var clock = Stopwatch.StartNew();
        for (int i = 0; i < 36 && clock.ElapsedMilliseconds < 1500; i++)
        {
            var echo = Packet("/echo", i);
            var mixed = Bundle(i, Packet("/other/" + i, i), echo);
            bridge.SendTo(mixed, address);
            Expect(main, mixed);
            if (!bridge.Poll(100000, SelectMode.SelectRead)) break;
            Expect(bridge, Bundle(i, echo));
            long start = Stopwatch.GetTimestamp();
            while (Stopwatch.GetTimestamp() - start < Stopwatch.Frequency / 200) Thread.SpinWait(10);
        }
        Assert.AreEqual(1L, router.LoopDrops);
        Assert.AreEqual(router.Received, router.Forwarded);
        Assert.AreEqual(router.Forwarded - 1, router.Copied);
    }

    [TestMethod]
    public void GatedEchoStopsAndRecoversWithoutDroppingDistinctValues()
    {
        using var bridge = Local();
        using var input = Local();
        var address = input.LocalEndPoint!;
        var config = new Settings([new(Port(input))], Destination(bridge), [], new());
        using var router = new Router(config);
        input.Dispose();
        router.Apply(config);
        var packet = Packet("/echo", 0);
        var clock = Stopwatch.StartNew();
        // Only this test can return a datagram. At most 29 sends and 29 receives.
        for (int i = 0; i < 29 && clock.ElapsedMilliseconds < 500; i++)
        {
            var restamped = Bundle(i, packet);
            bridge.SendTo(restamped, address);
            if (!bridge.Poll(100000, SelectMode.SelectRead)) break;
            Expect(bridge, restamped);
            long start = Stopwatch.GetTimestamp();
            while (Stopwatch.GetTimestamp() - start < Stopwatch.Frequency / 3000) Thread.SpinWait(10);
        }
        Assert.IsTrue(router.LoopDrops > 0);
        for (int i = 1; i <= 24; i++)
        {
            var next = Packet("/echo", i);
            bridge.SendTo(next, address);
            Expect(bridge, next);
            Thread.Sleep(1);
        }
        var recovered = Bundle(30, packet);
        bridge.SendTo(recovered, address);
        Expect(bridge, recovered);
    }
}
