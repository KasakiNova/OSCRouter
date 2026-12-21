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
