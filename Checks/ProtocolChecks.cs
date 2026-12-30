using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OscRouter;
using static Checks;

[TestClass]
public sealed class ProtocolChecks
{
    static Settings Config() => new([new(9100)], new("127.0.0.1", 9000), [], new());

    [TestMethod]
    public void InvalidBundleRollsBackEveryElement()
    {
        var osc = new Osc();
        var seed = new Message("/prior", 4, 8);
        List<Message> messages = [seed];
        var many = Enumerable.Range(0, 520).Select(i => Packet($"/p/{i}", i));
        Assert.IsFalse(osc.Parse(Bundle(1, [.. many, [1, 2, 3, 4]]), messages));
        Assert.AreEqual(seed, messages.Single());
        var hot = Packet("/hot", 3);
        Assert.IsTrue(osc.Parse(hot, messages));
        Assert.IsTrue(osc.Parse(hot, messages));
        Assert.AreSame(messages[1].Path, messages[2].Path);
    }

    [TestMethod]
    public void OverflowEvictsOneCommittedPathWithoutChangingMessages()
    {
        var osc = new Osc();
        var packets = Enumerable.Range(0, Osc.CachedPaths + 1).Select(i => Packet($"/p/{i}", i)).ToArray();
        var full = Bundle(1, packets[..^1]);
        List<Message> initial = [], current = [];
        Assert.IsTrue(osc.Parse(full, initial));
        Assert.IsFalse(osc.Parse(Bundle(1, packets[^1], [1, 2, 3, 4]), current));
        Assert.IsTrue(osc.Parse(full, current));
        for (int i = 0; i < initial.Count; i++) Assert.AreSame(initial[i].Path, current[i].Path);

        Assert.IsTrue(osc.Parse(packets[^1], []));
        current.Clear();
        Assert.IsTrue(osc.Parse(full, current));
        CollectionAssert.AreEqual(initial, current);
        Assert.AreEqual(1, initial.Where((m, i) => !ReferenceEquals(m.Path, current[i].Path)).Count());
        for (int pass = 0; pass < 2; pass++)
        for (int i = 0; i < packets.Length; i++)
        {
            current.Clear();
            Assert.IsTrue(osc.Parse(packets[i], current));
            int end = packets[i].Length;
            Assert.AreEqual(new Message($"/p/{i}", end - 8, end), current.Single());
        }
    }

    [TestMethod]
    public void ConcretePathsHaveOnePolicyAcrossMessagesRulesAndTrust()
    {
        var osc = new Osc();
        var config = Config();
        foreach (var c in "\u0001\u007f\u0080\u0085\u009f #*,?[]{}")
        {
            string path = "/eye" + c;
            Assert.IsFalse(osc.Parse(Packet(path, 1), []));
            Assert.Throws<ArgumentException>(() => new Rule(0, Match.精确, path, config.Main).Compile());
            Assert.Throws<ArgumentException>(() => new Routes(config with { Trusted = new() { [path] = 9100 } }));
        }
        var matches = new Rule(0, Match.通配, "/a/*", config.Main).Compile();
        for (int i = 0; i < 600; i++) Assert.IsTrue(matches($"/a/{i}"));
        Assert.IsTrue(matches("/a/左"));
        Assert.IsFalse(matches("/a/b/左"));
    }

    [TestMethod]
    public void ValidTagsDepthAndEmptyBranches()
    {
        var osc = new Osc();
        List<Message> messages = [];
        Assert.IsFalse(osc.Parse([], messages));
        Assert.IsTrue(osc.Parse(Bundle(1), messages));
        Assert.IsEmpty(messages);
        byte[] mixed = [.. StringBytes("/参数"), .. StringBytes(",ifcmrdhtTFIN[sSb]"), .. new byte[44],
            .. StringBytes("val"), .. StringBytes("sym"), .. Number(1), 42, 0, 0, 0];
        var nested = mixed;
        for (int depth = 1; depth <= 33; depth++)
        {
            nested = Bundle(depth, nested);
            if (depth >= 31) Assert.AreEqual(depth <= 32, osc.Parse(nested, []));
        }
        var packet = Bundle(1, Bundle(2), Bundle(3, mixed), Packet("/skip", 1));
        var output = new byte[packet.Length];
        int index = 0;
        int length = Osc.Filter(packet, output, [true, false], ref index);
        CollectionAssert.AreEqual(Bundle(1, Bundle(3, mixed)), output[..length]);
    }

    [TestMethod]
    public void InvalidArgumentsAndMutatedPacketsNeverLeakPartialMessages()
    {
        var osc = new Osc();
        foreach (string tag in new[] { ",s", ",S" })
            Assert.IsFalse(osc.Parse([.. StringBytes("/x"), .. StringBytes(tag), 255, 254, 0, 0], []));
        Assert.IsFalse(Osc.Arguments([.. StringBytes(",b"), .. Number(1), 42], new()));
        foreach (int length in new[] { -1, 5, int.MaxValue })
            Assert.IsFalse(Osc.Arguments([.. StringBytes(",b"), .. Number(length), .. Number(0)], null));
        var random = new Random(1701);
        var seed = Bundle(1, Packet("/a", 1), Bundle(2, Packet("/b", 2)));
        List<Message> messages = [];
        for (int i = 0; i < 10_000; i++)
        {
            var packet = seed.ToArray();
            if (i % 2 == 0) random.NextBytes(packet);
            else packet[random.Next(packet.Length)] ^= (byte)random.Next(1, 256);
            messages.Clear();
            if (!osc.Parse(packet, messages)) Assert.IsEmpty(messages);
            else foreach (var m in messages) Assert.IsTrue(Osc.Arguments(packet[m.Arguments..m.End], new()));
        }
    }

    [TestMethod]
    public void BlobPaddingMustBeZeroAndRollbackNestedBundles()
    {
        static byte[] Blob(byte[] payload, int padding) =>
            [.. StringBytes(",b"), .. Number(payload.Length), .. payload, .. new byte[padding]];

        Assert.IsTrue(Osc.Arguments(Blob(new byte[] { 0x10, 0xA1, 0x00, 0xFF }, 0), null));
        Assert.IsTrue(Osc.Arguments(Blob(new byte[] { 0x10 }, 3), null));
        Assert.IsTrue(Osc.Arguments(Blob(new byte[] { 0x10, 0xA1 }, 2), null));
        Assert.IsTrue(Osc.Arguments(Blob(new byte[] { 0x10, 0xA1, 0x00 }, 1), null));

        Assert.IsFalse(Osc.Arguments([.. StringBytes(",b"), .. Number(1), 0xAA, 0xBB, 0x00, 0x00], null));
        Assert.IsFalse(Osc.Arguments([.. StringBytes(",b"), .. Number(4)], null));

        byte[] invalidBlob = [.. StringBytes("/x"), .. StringBytes(",b"), .. Number(1), 0xAA, 0xBB, 0x00, 0x00];
        var packet = Bundle(1, Packet("/a", 1), Bundle(2, Packet("/b", 2), invalidBlob));
        List<Message> messages = [];

        Assert.IsFalse(new Osc().Parse(packet, messages));
        Assert.AreEqual(0, messages.Count);
    }

    [TestMethod]
    public void PreviewOnlyTruncatesAtScalarBoundariesAndUsesInvariantNumbers()
    {
        static string Preview(string value)
        {
            var text = new StringBuilder();
            Assert.IsTrue(Osc.Arguments([.. StringBytes(",s"), .. StringBytes(value)], text));
            return text.ToString();
        }
        const string pair = "\U0001F600";
        string exact = new string('中', 254) + pair;
        Assert.AreEqual(exact, Preview(exact));
        Assert.AreEqual(exact + "…", Preview(exact + "x"));
        var pairs = string.Concat(Enumerable.Repeat(pair, 128));
        Assert.AreEqual(pairs + "…", Preview(pairs + pairs));
        Assert.AreEqual(new string('x', 255) + "…", Preview(new string('x', 255) + pair));
        Assert.AreEqual("a b c d", Preview("a\nb\rc\td"));
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("fr-FR");
            var text = new StringBuilder();
            Assert.IsTrue(Osc.Arguments([.. StringBytes(",f"), .. Number(0x3fc00000)], text));
            Assert.AreEqual("1.5", text.ToString());
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [TestMethod]
    public void EquivalentDestinationsAndDirectedBroadcasts()
    {
        var config = Config();
        var first = new Rule(0, Match.精确, "/a", new("127.0.0.2", 9000));
        Assert.Throws<ArgumentException>(() => new Routes(config with { Copies = [first] }));
        var routes = new Routes(config with { Copies = [first with { Output = new("localhost", 9200) },
            first with { Path = "/b", Output = new("127.0.0.2", 9200) }] });
        Assert.HasCount(2, routes.Copies.Single().Rules);
        Assert.AreEqual(IPAddress.Loopback, new Target("localhost", 9000).Resolve([]).Address);
        Assert.Throws<ArgumentException>(() => new Target("127.255.255.255", 9000).Resolve([]));
        Assert.AreEqual("127.0.0.255", new Target("127.0.0.255", 9000).Resolve([]).Address.ToString());

        var local = NetworkInterface.GetAllNetworkInterfaces().SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork &&
                !IPAddress.IsLoopback(a.Address) && a.PrefixLength is > 0 and < 31);
        if (local != null)
        {
            var bytes = local.Address.GetAddressBytes().Zip(local.IPv4Mask.GetAddressBytes(), (ip, mask) => (byte)(ip | ~mask));
            var broadcast = new IPAddress(bytes.ToArray());
            Assert.Throws<ArgumentException>(() => new Target(broadcast.ToString(), 9000).Resolve([]));
        }
    }

    [TestMethod]
    public void LocalCopyAddressesKeepTheirScopedRulesInEitherOrder()
    {
        var network = new LocalNetwork([(IPAddress.Parse("192.0.2.1"), 24), (IPAddress.Parse("192.0.2.2"), 24)]);
        Rule[] rules = [new(9100, Match.精确, "/a", new("localhost", 9200)),
            new(9101, Match.精确, "/b", new("192.0.2.1", 9200)), new(9100, Match.精确, "/c", new("192.0.2.2", 9200))];
        var config = Config() with { Inputs = [new(9100), new(9101)] };
        foreach (var order in new[] { rules, Enumerable.Reverse(rules).ToArray() })
        {
            var routes = new Routes(config with { Copies = order }, network);
            Assert.HasCount(3, routes.Copies);
            foreach (var rule in rules)
            {
                var destination = routes.Copies.Single(c => c.Rules.Any(r => r.Port == rule.InputPort && r.Matches(rule.Path)));
                Assert.AreEqual(rule.Output.Resolve(config.Inputs, network).Serialize(), destination.Address);
            }
        }
        foreach (int port in new[] { 9000, 9100 })
            Assert.Throws<ArgumentException>(() => new Routes(config with
                { Copies = [rules[1] with { Output = new("192.0.2.1", port) }] }, network));
    }

    [TestMethod]
    public void OnlySubnetBoundariesAreReserved()
    {
        var network = new LocalNetwork([(IPAddress.Parse("192.0.2.1"), 25), (IPAddress.Parse("192.0.2.129"), 25),
            (IPAddress.Parse("10.1.2.1"), 16), (IPAddress.Parse("198.51.100.0"), 31), (IPAddress.Parse("203.0.113.0"), 32)]);
        foreach (string ip in new[] { "127.0.0.0", "192.0.2.0", "192.0.2.127", "192.0.2.128", "192.0.2.255",
            "10.1.0.0", "10.1.255.255" })
            Assert.Throws<ArgumentException>(() => new Target(ip, 9000).Resolve([], network));
        foreach (string ip in new[] { "10.1.2.0", "10.1.2.255", "198.51.100.0", "198.51.100.1", "203.0.113.0" })
            Assert.AreEqual(ip, new Target(ip, 9000).Resolve([], network).Address.ToString());
    }

    [TestMethod]
    public void ExplicitLocalUnicastWinsOverAnOverlappingSubnetBoundary()
    {
        var network = new LocalNetwork([(IPAddress.Parse("10.1.2.0"), 32), (IPAddress.Parse("10.1.2.1"), 24),
            (IPAddress.Parse("10.1.3.1"), 24), (IPAddress.Parse("10.1.3.255"), 31),
            (IPAddress.Parse("127.0.0.0"), 32), (IPAddress.Parse("127.255.255.255"), 32)]);
        foreach (var host in new[] { "10.1.2.0", "10.1.3.255" })
        {
            var target = new Target(host, 9100);
            Assert.AreEqual(host, target.Resolve([], network).Address.ToString());
            Assert.Throws<ArgumentException>(() => target.Resolve([new(9100)], network));
        }
        foreach (var host in new[] { "10.1.2.255", "10.1.3.0", "127.0.0.0", "127.255.255.255" })
            Assert.Throws<ArgumentException>(() => new Target(host, 9100).Resolve([], network));
    }

    [TestMethod]
    public void TrustAndRetryReuseCompiledRoutesButStillValidateChanges()
    {
        var network = new LocalNetwork([]);
        var rule = new Rule(9100, Match.通配, "/a/*", new("192.0.2.7", 9200));
        var config = Config() with { Copies = [rule] };
        var routes = new Routes(config, network);
        var trusted = config with { Trusted = new() { ["/a/x"] = 9100 } };
        var updated = routes.Update(trusted, network);
        Assert.AreSame(trusted, updated.Settings);
        Assert.IsEmpty(routes.Settings.Trusted);
        Assert.AreSame(routes.Main, updated.Main);
        Assert.AreSame(routes.Copies, updated.Copies);
        Assert.AreSame(updated.Copies, updated.Update(trusted, network).Copies);
        Assert.Throws<ArgumentException>(() => updated.Update(trusted with { Trusted = new() { ["bad"] = 9100 } }, network));
        Assert.Throws<ArgumentException>(() => updated.Update(trusted with { Trusted = new() { ["/a/x"] = 9101 } }, network));

        Assert.Throws<ArgumentException>(() => updated.Update(trusted with { Inputs = [new(9101)] }, network));
        Assert.Throws<ArgumentException>(() => updated.Update(trusted with { Main = rule.Output }, network));
        var changed = updated.Update(trusted with { Copies = [rule with { Path = "/b/*" }] }, network);
        var matches = changed.Copies.Single().Rules.Single().Matches;
        Assert.IsTrue(matches("/b/x"));
        Assert.IsFalse(matches("/a/x"));
        var newNetwork = new LocalNetwork([(IPAddress.Parse("192.0.2.6"), 30)]);
        Assert.Throws<ArgumentException>(() => updated.Update(trusted, newNetwork));
        var defaults = Config();
        Assert.AreNotSame(network, new Routes(defaults, network).Update(defaults, null).Network);
    }

    [TestMethod]
    public void OnlyWriteProtectionAllowsPortableIoFallback()
    {
        Assert.IsTrue(ConfigLocation.IsWriteProtected(new IOException("write protected", unchecked((int)0x80070013))));
        foreach (uint code in new[] { 0x8007001Eu, 0x80070070u, 0x80070020u, 0x80130013u })
            Assert.IsFalse(ConfigLocation.IsWriteProtected(new IOException("other error", unchecked((int)code))));
    }

    [TestMethod]
    public void AbortedReplacementPreservesOriginalAndRemovesStagedFile()
    {
        var directory = NewTestDirectory();
        string file = Path.Combine(directory.FullName, "config.json");
        try
        {
            Config().Save(file);
            var original = File.ReadAllBytes(file);
            var next = Config() with { CloseToTray = true };
            var failure = new IOException("Rebind failed");
            var error = Assert.ThrowsExactly<IOException>(() => next.Save(file, () => throw failure));
            Assert.AreSame(failure, error);
            CollectionAssert.AreEqual(original, File.ReadAllBytes(file));
            Assert.HasCount(1, directory.GetFiles());
        }
        finally { directory.Delete(recursive: true); }
    }

    [TestMethod]
    public void InvalidConfigCannotBecomeLiveRoutes()
    {
        const string json = """{"Inputs":[{"Port":9100}],"Main":{"Host":"127.0.0.1","Port":9000},"Copies":[],"Trusted":{}}""";
        const string badMode = """[{"InputPort":0,"Mode":3,"Path":"/a","Output":{"Host":"127.0.0.1","Port":9200}}]""";
        var directory = NewTestDirectory();
        string file = Path.Combine(directory.FullName, "invalid.json");
        try
        {
            foreach (var value in new[] { json[..^1], json.Replace("\"Copies\":[]", "\"Copies\":null") })
            {
                File.WriteAllText(file, value);
                Assert.Throws<JsonException>(() => Settings.Load(file));
            }
            foreach (var value in new[] { json.Replace("[]", "[null]"), json.Replace("[]", badMode),
                json.Replace("9100", "9100},{\"Port\":9100"), json.Replace("9100", "65536"),
                json.Replace("{}", """{"/a\u0001b":9100}""") })
            {
                File.WriteAllText(file, value);
                Assert.Throws<ArgumentException>(() => new Routes(Settings.Load(file)));
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [TestMethod]
    public void RulesCompareExtensionValuesAndPreserveDistinctMetadata()
    {
        const string rule = """
            {"InputPort":0,"Mode":0,"Path":"/a","Meta":{"a":1,"b":[true,null]},
             "Output":{"Host":"127.0.0.1","Port":9200,"More":{"name":"x","v":2}}}
            """;
        var equivalent = rule.Replace("\"a\":1,\"b\":[true,null]", "\"b\":[true,null],\"a\":1.0")
            .Replace("\"name\":\"x\",\"v\":2", "\"v\":2,\"name\":\"x\"");
        var differentRule = rule.Replace("true", "false");
        var differentOutput = rule.Replace("\"x\"", "\"y\"");
        var directory = NewTestDirectory();
        string file = Path.Combine(directory.FullName, "config.json");
        try
        {
            File.WriteAllText(file, $$"""
                {"Inputs":[{"Port":9100}],"Main":{"Host":"127.0.0.1","Port":9000},"Trusted":{},
                 "Copies":[{{rule}},{{equivalent}},{{differentRule}},{{differentOutput}}]}
                """);
            var loaded = Settings.Load(file);
            Assert.HasCount(3, loaded.Copies);
            loaded.Save(file);
            var saved = Settings.Load(file).Copies;
            Assert.HasCount(3, saved);
            Assert.IsTrue(Settings.SameRule(loaded.Copies[0], saved[0]));
            Assert.IsTrue(saved[0].Extra!["Meta"].GetProperty("b")[0].GetBoolean());
            Assert.IsFalse(saved[1].Extra!["Meta"].GetProperty("b")[0].GetBoolean());
            Assert.AreEqual("y", saved[2].Output.Extra!["More"].GetProperty("name").GetString());
        }
        finally { directory.Delete(true); }
    }

    [TestMethod]
    public async Task MalformedVersionsRequireConsentButFutureIntegersCannotBeReset()
    {
        var directory = NewTestDirectory();
        var location = new ConfigLocation(Path.Combine(directory.FullName, "router.json"));
        try
        {
            foreach (var version in new[] { "\"abc\"", "null", "true", "1.5" })
            {
                var json = $$"""{"SchemaVersion":{{version}}}""";
                File.WriteAllText(location.FileName, json);
                Assert.Throws<JsonException>(() => Settings.Load(location.FileName));
                Assert.IsNull(await location.OpenRouterAsync(_ => Task.FromResult(false)));
                Assert.AreEqual(json, File.ReadAllText(location.FileName));
            }
            const string future = """{"SchemaVersion":123456789012345678901234567890}""";
            File.WriteAllText(location.FileName, future);
            await Assert.ThrowsExactlyAsync<NotSupportedException>(() => location.OpenRouterAsync(_ => Task.FromResult(true)));
            Assert.AreEqual(future, File.ReadAllText(location.FileName));
        }
        finally { directory.Delete(true); }
    }

    [TestMethod]
    public void LegacyConfigMigratesWithoutLosingPreferencesOrUnknownFields()
    {
        const string rule = """{"InputPort":0,"Mode":0,"Path":"/a","Output":{"Host":"127.0.0.1","Port":9200}}""";
        var directory = NewTestDirectory();
        string file = Path.Combine(directory.FullName, "config.json");
        try
        {
            Assert.AreEqual(new Input(9100), Settings.Load(file).Inputs.Single());
            foreach (var (number, mode) in new[] { (0, Match.精确), (1, Match.前缀), (2, Match.通配) })
            {
                var copy = rule.Replace("\"Mode\":0", $"\"Mode\":{number}");
                File.WriteAllText(file, $$"""
                    {"Inputs":[{"Port":9001,"Lan":true},{"Port":9100}],"Main":{"Host":"127.0.0.1","Port":9000,"More":1},
                     "Copies":[{{copy}},{{copy}}],"Trusted":{},"DarkMode":true,"UseGpuRendering":false,"Future":42}
                    """);
                var config = Settings.Load(file);
                Assert.AreEqual(mode, config.Copies.Single().Mode);
                Assert.IsFalse(config.Inputs[0].ForwardToMain);
                Assert.IsTrue(config.Inputs[0].Lan && config.Inputs[1].ForwardToMain);
                (config with { Inputs = [config.Inputs[0] with { ForwardToMain = true }] }).Save(file);
                using var document = JsonDocument.Parse(File.ReadAllText(file));
                Assert.AreEqual(1, document.RootElement.GetProperty("SchemaVersion").GetInt32());
                Assert.AreEqual(JsonValueKind.String, document.RootElement.GetProperty("Copies")[0].GetProperty("Mode").ValueKind);
                var saved = Settings.Load(file);
                Assert.IsTrue(saved.Inputs.Single().ForwardToMain && saved.DarkMode == true);
                Assert.AreEqual(mode, saved.Copies.Single().Mode);
                Assert.AreEqual(42, saved.Extra!["Future"].GetInt32());
                Assert.IsFalse(saved.Extra["UseGpuRendering"].GetBoolean());
                Assert.AreEqual(1, saved.Main.Extra!["More"].GetInt32());
            }
            File.WriteAllText(file, """{"SchemaVersion":999}""");
            Assert.Throws<NotSupportedException>(() => Settings.Load(file));
        }
        finally { directory.Delete(recursive: true); }
    }
}
