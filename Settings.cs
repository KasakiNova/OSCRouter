using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OscRouter;

record Input(int Port, bool Lan = false)
{
    public override string ToString() => $"{Port}     {(Lan ? "局域网" : "仅本机")}";
}

record Target(string Host, int Port)
{
    public override string ToString() => $"{Host}:{Port}";

    public IPEndPoint Resolve(Input[] inputs)
    {
        if (Port is < 1 or > 65535 || !IPAddress.TryParse(Host, out var ip) ||
            ip.AddressFamily != AddressFamily.InterNetwork || ip.ToString() != Host ||
            ip.GetAddressBytes()[0] is 0 or >= 224)
            throw new ArgumentException($"目标 {this} 无效，请填写 IPv4 单播地址和 1–65535 的端口。");
        if (inputs.Any(i => i.Port == Port) && (IPAddress.IsLoopback(ip) ||
            NetworkInterface.GetAllNetworkInterfaces().Any(n =>
                n.GetIPProperties().UnicastAddresses.Any(a => a.Address.Equals(ip)))))
            throw new ArgumentException($"目标 {this} 指向本机监听端口，已阻止回环。");
        return new(ip, Port);
    }
}

enum Match { 精确, 前缀, 通配 }
record Rule(int InputPort, Match Mode, string Path, Target Output)
{
    public Func<string, bool> Compile()
    {
        if (string.IsNullOrEmpty(Path) || Path[0] != '/' || Path.Any(char.IsControl))
            throw new ArgumentException("OSC 路径须以 / 开头，不能包含控制字符。");
        if (Mode == Match.精确) return path => path == Path;
        if (Mode == Match.前缀) return path => path.StartsWith(Path, StringComparison.Ordinal);
        if (Mode != Match.通配) throw new ArgumentException("未知匹配方式。");
        var pattern = Regex.Escape(Path).Replace(@"\*\*", ".*").Replace(@"\*", "[^/]*");
        return new Regex(@"\A" + pattern + @"\z", RegexOptions.NonBacktracking).IsMatch;
    }
}

record Settings(Input[] Inputs, Target Main, Rule[] Copies, Dictionary<string, int> Trusted)
{
    // Missing or null uses the Windows app mode, including configurations from older versions.
    public bool? DarkMode { get; set; }
    public bool CloseToTray { get; set; }
    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true
    };

    public static Settings Load(string file)
    {
        if (!File.Exists(file)) return new([new(9100)], new("127.0.0.1", 9000), [], new());
        return JsonSerializer.Deserialize<Settings>(File.ReadAllText(file), Json)
            ?? throw new JsonException("配置为空。");
    }

    public void Save(string file)
    {
        var temp = file + "." + Guid.NewGuid() + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(this, Json));
            File.Move(temp, file, true);
        }
        finally { File.Delete(temp); }
    }
}

sealed class Routes
{
    public readonly Settings Settings;
    public readonly SocketAddress Main;
    public readonly (SocketAddress Address, (int Port, Func<string, bool> Matches)[] Rules)[] Copies;

    public Routes(Settings settings)
    {
        Settings = settings;
        var inputs = settings.Inputs;
        if (inputs.Any(i => i == null || i.Port is < 1 or > 65535) ||
            inputs.DistinctBy(i => i.Port).Count() != inputs.Length)
            throw new ArgumentException("监听端口须为 1–65535，且不能重复。");
        bool Missing(int port) => !inputs.Any(i => i.Port == port);
        if (settings.Trusted.Any(t => !t.Key.StartsWith('/') || Missing(t.Value)) ||
            settings.Copies.Any(r => r == null || (r.InputPort != 0 && Missing(r.InputPort))))
            throw new ArgumentException("规则或信任设置指向不存在的入口，或路径无效。");
        Main = settings.Main.Resolve(inputs).Serialize();
        Copies = settings.Copies.GroupBy(r => r.Output).Select(g =>
        {
            if (g.Key == settings.Main) throw new ArgumentException("VRChat 已收到主路消息，请选择不同的复制目标。");
            return (g.Key.Resolve(inputs).Serialize(), g.Select(r => (r.InputPort, r.Compile())).ToArray());
        }).ToArray();
    }
}
