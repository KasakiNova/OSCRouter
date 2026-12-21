using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace OscRouter;

record Input(int Port, bool Lan = false, bool ForwardToMain = true)
{
    // A legacy 9001 listener must not feed VRChat's output back into its input.
    [JsonConstructor]
    public Input(int Port) : this(Port, false) { }
    public Input(int Port, bool Lan) : this(Port, Lan, Port != 9001) { }

    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
    public override string ToString() => $"{Port}     {(Lan ? "局域网" : "仅本机")}";
}

sealed class LocalNetwork
{
    readonly HashSet<uint> local = [];
    readonly HashSet<uint> reserved = [];

    public LocalNetwork() : this(Addresses()) { }

    static IEnumerable<(IPAddress, int)> Addresses()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        foreach (var item in nic.GetIPProperties().UnicastAddresses)
            if (item.Address.AddressFamily == AddressFamily.InterNetwork)
                yield return (item.Address, item.PrefixLength);
    }

    internal LocalNetwork(IEnumerable<(IPAddress Address, int PrefixLength)> addresses)
    {
        foreach (var (ip, prefix) in addresses)
        {
            uint address = BinaryPrimitives.ReadUInt32BigEndian(ip.GetAddressBytes());
            local.Add(address);
            if (prefix is <= 0 or >= 31) continue;
            uint hosts = uint.MaxValue >> prefix;
            reserved.Add(address & ~hosts);
            reserved.Add(address | hosts);
        }
    }

    // Same big-endian numbering as the IPv4 field in SocketAddress.
    public bool IsLocal(uint ip) => ip >> 24 == 127 || local.Contains(ip);
    public bool IsUnicast(uint ip) => (ip >> 24) is > 0 and < 224 && ip is not (0x7f000000 or 0x7fffffff) &&
        (!reserved.Contains(ip) || local.Contains(ip));
    public bool IsLocal(IPAddress ip) => IsLocal(BinaryPrimitives.ReadUInt32BigEndian(ip.GetAddressBytes()));
    public bool IsUnicast(IPAddress ip) => IsUnicast(BinaryPrimitives.ReadUInt32BigEndian(ip.GetAddressBytes()));
}

record Target(string Host, int Port)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
    public override string ToString() => $"{Host}:{Port}";

    public IPEndPoint Resolve(Input[] inputs, LocalNetwork? network = null)
    {
        network ??= new();
        var host = string.Equals(Host, "localhost", StringComparison.OrdinalIgnoreCase) ? "127.0.0.1" : Host;
        if (Port is < 1 or > 65535 || !IPAddress.TryParse(host, out var ip) ||
            ip.AddressFamily != AddressFamily.InterNetwork || ip.ToString() != host || !network.IsUnicast(ip))
            throw new ArgumentException($"目标 {this} 无效，请填写 IPv4 单播地址或 localhost 和 1–65535 的端口。");
        if (inputs.Any(i => i.Port == Port) && network.IsLocal(ip))
            throw new ArgumentException($"目标 {this} 指向本机监听端口，已阻止回环。");
        return new(ip, Port);
    }
}

[JsonConverter(typeof(JsonStringEnumConverter<Match>))]
enum Match
{
    [JsonStringEnumMemberName("Exact")] 精确 = 0,
    [JsonStringEnumMemberName("Prefix")] 前缀 = 1,
    [JsonStringEnumMemberName("Wildcard")] 通配 = 2
}
record Rule(int InputPort, Match Mode, string Path, Target Output)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }

    public Func<string, bool> Compile()
    {
        if (!Osc.ValidPath(Path, Mode == Match.通配))
            throw new ArgumentException("OSC 路径须以 / 开头，不能含控制字符、空格或模式保留字符；仅通配规则允许 *。");
        if (Mode == Match.精确) return path => path == Path;
        if (Mode == Match.前缀) return path => path.StartsWith(Path, StringComparison.Ordinal);
        if (Mode != Match.通配) throw new ArgumentException("未知匹配方式。");
        var pattern = Regex.Escape(Path).Replace(@"\*\*", ".*").Replace(@"\*", "[^/]*");
        var regex = new Regex(@"\A" + pattern + @"\z", RegexOptions.NonBacktracking);
        // Initialize the matcher during configuration, not on the first packet.
        _ = regex.IsMatch(Path);
        // One replaceable positive match per slot. A collision costs only another regex check.
        var matches = new string?[Osc.CachedPaths];
        return path =>
        {
            if (path.Length > Osc.MaxCachedLength) return regex.IsMatch(path);
            ref var slot = ref matches[(uint)path.GetHashCode() % Osc.CachedPaths];
            if (Volatile.Read(ref slot) == path) return true;
            if (!regex.IsMatch(path)) return false;
            Volatile.Write(ref slot, path);
            return true;
        };
    }
}

record Settings(Input[] Inputs, Target Main, Rule[] Copies, Dictionary<string, int> Trusted)
{
    // Missing or null uses the Windows app mode, including configurations from older versions.
    public bool? DarkMode { get; init; }
    public bool CloseToTray { get; init; }
    public bool UseGpuRendering { get; init; } = true;
    const int CurrentVersion = 1;
    public int SchemaVersion => CurrentVersion;
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false
    };

    static bool SameExtra(Dictionary<string, JsonElement>? a, Dictionary<string, JsonElement>? b)
    {
        if (a == b) return true;
        if ((a?.Count ?? 0) != (b?.Count ?? 0)) return false;
        if (a == null) return true;
        foreach (var (key, value) in a)
            if (!b!.TryGetValue(key, out var other) || !JsonElement.DeepEquals(value, other)) return false;
        return true;
    }

    public static bool SameRule(Rule? a, Rule? b) => ReferenceEquals(a, b) ||
        (a != null && b != null && a.InputPort == b.InputPort && a.Mode == b.Mode && a.Path == b.Path &&
         a.Output.Host == b.Output.Host && a.Output.Port == b.Output.Port &&
         SameExtra(a.Extra, b.Extra) && SameExtra(a.Output.Extra, b.Output.Extra));

    static readonly EqualityComparer<Rule> RuleComparer = EqualityComparer<Rule>.Create(SameRule,
        r => HashCode.Combine(r.InputPort, r.Mode, r.Path, r.Output.Host, r.Output.Port));

    public static Rule[] DeduplicateRules(Rule[] rules) =>
        rules.Length < 2 ? rules : rules.Distinct(RuleComparer).ToArray();

    public static Settings Load(string file)
    {
        string json;
        try { json = File.ReadAllText(file); }
        catch (FileNotFoundException) { return new([new(9100)], new("127.0.0.1", 9000), [], new()); }

        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new JsonException("配置必须是 JSON 对象。");
        if (root.TryGetProperty(nameof(SchemaVersion), out var version))
        {
            if (version.ValueKind != JsonValueKind.Number)
                throw new JsonException("配置版本必须是整数。");
            bool fits = version.TryGetInt32(out var number);
            if (!fits && version.GetRawText().AsSpan().IndexOfAny('.', 'e', 'E') >= 0)
                throw new JsonException("配置版本必须是整数。");
            if (!fits || number != CurrentVersion)
                throw new NotSupportedException("不支持此配置版本，请使用对应版本的 OSC 路由器。");
        }

        var settings = root.Deserialize<Settings>(Json) ?? throw new JsonException("配置为空。");
        var copies = DeduplicateRules(settings.Copies);
        return copies == settings.Copies ? settings : settings with { Copies = copies };
    }

    public void Save(string file, Action? beforeReplace = null)
    {
        var temp = file + "." + Guid.NewGuid() + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, this, Json);
                stream.Flush(flushToDisk: true);
            }
            beforeReplace?.Invoke();
            File.Move(temp, file, true);
        }
        catch
        {
            try { File.Delete(temp); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }
}

sealed record Routes
{
    public readonly LocalNetwork Network;
    public Settings Settings { get; private init; }
    public readonly SocketAddress Main;
    public readonly (SocketAddress Address, (int Port, Func<string, bool> Matches)[] Rules)[] Copies;

    public Routes WithPreferences(bool? darkMode, bool closeToTray, bool useGpuRendering) => this with
    {
        Settings = Settings with { DarkMode = darkMode, CloseToTray = closeToTray, UseGpuRendering = useGpuRendering }
    };

    public Routes Update(Settings settings, LocalNetwork? network)
    {
        // Published settings collections are replaced, never edited in place.
        if (network != Network || settings.Inputs != Settings.Inputs || settings.Copies != Settings.Copies ||
            settings.Main != Settings.Main)
            return new Routes(settings, network);
        if (settings.Trusted != Settings.Trusted) ValidateTrust(settings);
        return ReferenceEquals(settings, Settings) ? this : this with { Settings = settings };
    }

    static void ValidateTrust(Settings settings)
    {
        foreach (var (path, port) in settings.Trusted)
        {
            bool found = false;
            foreach (var input in settings.Inputs)
                if (input.Port == port) { found = true; break; }
            if (!found || !Osc.ValidPath(path))
                throw new ArgumentException("信任设置指向不存在的入口，或路径无效。");
        }
    }

    public Routes(Settings settings, LocalNetwork? network = null)
    {
        Settings = settings;
        var inputs = settings.Inputs;
        if (inputs.Any(i => i == null || i.Port is < 1 or > 65535) ||
            inputs.DistinctBy(i => i.Port).Count() != inputs.Length)
            throw new ArgumentException("监听端口须为 1–65535，且不能重复。");
        ValidateTrust(settings);
        if (settings.Copies.Any(r => r == null || (r.InputPort != 0 && !inputs.Any(i => i.Port == r.InputPort))))
            throw new ArgumentException("规则指向不存在的入口。");
        Network = network ?? new LocalNetwork();
        var main = settings.Main.Resolve(inputs, Network);
        Main = main.Serialize();
        // Only loopback aliases share a delivery address; the main-output guard covers all local addresses.
        Copies = settings.Copies.Select(r => (Rule: r, Endpoint: r.Output.Resolve(inputs, Network)))
            .GroupBy(item => (IPAddress.IsLoopback(item.Endpoint.Address) ? IPAddress.Loopback : item.Endpoint.Address, item.Endpoint.Port))
            .Select(g =>
            {
                var ep = g.First().Endpoint;
                if (ep.Port == main.Port && (ep.Address.Equals(main.Address) || Network.IsLocal(ep.Address) && Network.IsLocal(main.Address)))
                    throw new ArgumentException("VRChat 已收到主路消息，请选择不同的复制目标。");
                return (ep.Serialize(), g.Select(item => (item.Rule.InputPort, item.Rule.Compile())).ToArray());
            }).ToArray();
    }
}
