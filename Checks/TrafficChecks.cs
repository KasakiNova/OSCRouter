using System.Net.Sockets;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OscRouter;
using static Checks;

[TestClass]
public sealed class TrafficChecks
{
    [TestMethod]
    public void LiveRoutesDistinguishConcurrentInputsFromSharedDestinations()
    {
        const string path = "/avatar/x";
        var traffic = new Traffic();
        var mirror = new Target("127.0.0.1", 3);
        var settings = new Settings([new(1), new(2, false, false)], new("127.0.0.1", 4),
            [new(2, Match.通配, "/avatar/*", mirror), new(1, Match.精确, "/other", mirror)], new());
        var trusted = new Dictionary<string, int> { [path] = 1 };
        void CheckRoutes(Settings current, bool shared, bool history)
        {
            traffic.SetRoutes(new(current));
            for (int port = 1; port <= 2; port++)
            {
                var row = traffic.Read(port).Single();
                Assert.IsTrue(row.MultipleInputs);
                Assert.AreEqual(shared, row.Shared);
                Assert.AreEqual(history, row.HadConflict);
                Assert.AreEqual(shared, traffic.HasConflict(port, settings.Trusted));
                Assert.IsFalse(traffic.HasConflict(port, trusted));
            }
        }
        traffic.SetRoutes(new(settings));
        traffic.Record(1, 1, path, []);
        traffic.Record(2, 1, path, []);
        CheckRoutes(settings, false, false);
        CheckRoutes(settings with { Copies = [.. settings.Copies, new(1, Match.前缀, "/avatar/", mirror)] }, true, true);
        CheckRoutes(settings, false, true);
        CheckRoutes(settings with { Inputs = [new(1), new(2)] }, true, true);
        CheckRoutes(settings with { Copies = [new(0, Match.通配, "/avatar/*", mirror)] }, true, true);
        traffic.Remove(2);
        Assert.IsFalse(traffic.Read(1).Single().MultipleInputs);
    }

    [TestMethod]
    public void TrustAndRetryReuseMatchesButForwardingEditsRefreshLiveRows()
    {
        const string path = "/a";
        var traffic = new Traffic();
        var settings = new Settings([new(1), new(2, false, false)], new("127.0.0.1", 3),
            [new(0, Match.通配, "/*", new("127.0.0.1", 4))], new());
        var routes = new Routes(settings);
        int calls = 0;
        var match = routes.Copies[0].Rules[0].Matches;
        routes.Copies[0].Rules[0] = (0, value => { calls++; return match(value); });
        traffic.SetRoutes(routes);
        traffic.Record(1, 1, path, []);
        traffic.Record(2, 1, path, []);
        Assert.IsTrue(traffic.HasConflict(2, settings.Trusted));
        int initial = calls;
        Assert.IsTrue(initial > 0);

        var trusted = settings with { Trusted = new() { [path] = 1 } };
        routes = routes.Update(trusted, routes.Network);
        traffic.SetRoutes(routes);
        Assert.IsFalse(traffic.HasConflict(1, routes.Settings.Trusted));
        Assert.IsFalse(traffic.HasConflict(2, routes.Settings.Trusted));
        traffic.SetRoutes(routes.Update(trusted, routes.Network));
        Assert.IsTrue(traffic.Read(2).Single().Shared);
        Assert.AreEqual(initial, calls);

        var separate = settings with { Copies = [] };
        routes = routes.Update(separate, routes.Network);
        traffic.SetRoutes(routes);
        Assert.IsFalse(traffic.HasConflict(2, separate.Trusted));
        var both = separate with { Inputs = [new(1), new(2)] };
        traffic.SetRoutes(routes.Update(both, routes.Network));
        Assert.IsTrue(traffic.HasConflict(2, both.Trusted));
    }

    [TestMethod]
    public void SameIpNeedsARepeatEvenWithThreeToFiveRotatingPorts()
    {
        var traffic = new Traffic();
        for (int sources = 3; sources <= 5; sources++)
        {
            for (ulong i = 1; i <= (ulong)sources; i++) traffic.Record(sources, i << 32 | 1, "/a", []);
            Assert.IsFalse(traffic.Read(sources).Single().MultipleSenders);
            traffic.Record(sources, 1UL << 32 | 1, "/a", []);
            Assert.IsTrue(traffic.Read(sources).Single().MultipleSenders);
        }
        for (ulong i = 1; i <= 32; i++) traffic.Record(6, i << 32 | 1, "/restart", []);
        Assert.IsFalse(traffic.Read(6).Single().HadConflict);
    }

    [TestMethod]
    public async Task ClearIsolatesAnInFlightBatchIncludingOmissionsAndConflictHistory()
    {
        var traffic = new Traffic();
        var routes = new Routes(new([new(1), new(2, false, false)], new("127.0.0.1", 3),
            [new(0, Match.精确, "/a", new("127.0.0.1", 4))], new()));
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var match = routes.Copies[0].Rules[0].Matches;
        routes.Copies[0].Rules[0] = (0, path =>
        {
            entered.Set();
            Assert.IsTrue(resume.Wait(3000));
            return match(path);
        });
        traffic.SetRoutes(routes);
        string omitted = "/" + new string('x', 2048);
        traffic.Record(1, 1, omitted, []);
        traffic.Record(1, 1, "/a", []);
        var batch = Task.Run(() => traffic.RecordBatch(2, 1,
            [new("/a", 0, 0), new(omitted, 0, 0), new("/late", 0, 0)], []));
        try
        {
            Assert.IsTrue(entered.Wait(2000));
            traffic.Clear();
            Assert.AreEqual(0L, traffic.NotDisplayed);
            traffic.Record(1, 1, "/late", []);
            traffic.Record(1, 1, omitted, []);
        }
        finally
        {
            resume.Set();
            await batch.WaitAsync(TimeSpan.FromSeconds(3));
        }
        Assert.AreEqual(1L, traffic.NotDisplayed);
        Assert.AreEqual(0, traffic.Read(2).Length);
        Assert.IsFalse(traffic.Read(1).Single().HadConflict);
        traffic.Remove(1);
        Assert.AreEqual(0L, traffic.NotDisplayed);
    }

    [TestMethod]
    public void GlobalTrustFiltersOnlyTheBlockedPathAcrossSeparateOutputs()
    {
        using var main = Local();
        using var mirror = Local();
        using var sender = Local();
        using var first = Local();
        using var second = Local();
        var a = first.LocalEndPoint!;
        var b = second.LocalEndPoint!;
        int owner = Port(first), other = Port(second);
        var settings = new Settings([new(owner), new(other, false, false)], Destination(main),
            [new(other, Match.通配, "/avatar/*", Destination(mirror))], new());
        using var router = new Router(settings);
        first.Dispose();
        second.Dispose();
        router.Apply(settings);
        const string path = "/avatar/x";
        var one = Bundle(1, Packet(path, 1), Packet("/avatar/y", 2));
        var two = Bundle(2, Packet(path, 3), Packet("/avatar/y", 4));
        sender.SendTo(one, a);
        Expect(main, one);
        sender.SendTo(two, b);
        Expect(mirror, two);
        Assert.IsTrue(SpinWait.SpinUntil(() => router.Traffic.Read(owner).Any(r => r.Path == path && r.MultipleInputs), 1000));
        Assert.IsFalse(router.Traffic.HasConflict(other, settings.Trusted));
        Assert.IsFalse(router.Traffic.Read(owner).Any(r => r.HadConflict));
        router.Apply(settings with { Trusted = new() { [path] = owner } });
        sender.SendTo(two, b);
        Expect(mirror, Bundle(2, Packet("/avatar/y", 4)));
        sender.SendTo(one, a);
        Expect(main, one);
        Assert.IsFalse(main.Poll(20000, SelectMode.SelectRead));
        Assert.IsFalse(mirror.Poll(20000, SelectMode.SelectRead));
    }
}
