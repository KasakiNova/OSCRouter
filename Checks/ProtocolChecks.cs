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
        for (int i = 0; i < 1000; i++)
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
                     "Copies":[{{copy}},{{copy}}],"Trusted":{},"DarkMode":true,"Future":42}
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
                Assert.AreEqual(1, saved.Main.Extra!["More"].GetInt32());
            }
            File.WriteAllText(file, """{"SchemaVersion":999}""");
            Assert.Throws<NotSupportedException>(() => Settings.Load(file));
        }
        finally { directory.Delete(recursive: true); }
    }
}
