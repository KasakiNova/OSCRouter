using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace OscRouter;

sealed class Router : IDisposable
{
    readonly Dictionary<int, Listener> listeners = [];
    readonly Socket output = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    volatile Routes routes;
    public Settings Settings => routes.Settings;
    public readonly Traffic Traffic = new();
    public long Received, Forwarded, Copied, Invalid, Errors;
    public volatile string? LastError;
    public int Active => listeners.Count;

    public Router(Settings settings)
    {
        routes = new(settings);
        output.Bind(new IPEndPoint(IPAddress.Any, 0));
    }

    // Reuse unchanged listeners so a rule edit never interrupts reception.
    public void Apply(Settings settings, string? saveTo = null)
    {
        var next = new Routes(settings);
        var removed = listeners.Values.Where(l => !settings.Inputs.Contains(l.Input)).ToArray();
        foreach (var l in removed) Stop(l);
        var added = new List<Listener>();
        try
        {
            foreach (var input in settings.Inputs)
                if (!listeners.ContainsKey(input.Port)) added.Add(new Listener(this, input));
            if (saveTo != null) settings.Save(saveTo);
        }
        catch
        {
            foreach (var l in added) l.Dispose();
            foreach (var l in removed) Start(new Listener(this, l.Input));
            throw;
        }
        routes = next;
        foreach (var l in removed)
            if (!settings.Inputs.Any(i => i.Port == l.Input.Port)) Traffic.Remove(l.Input.Port);
        foreach (var l in added) Start(l);
    }

    void Start(Listener listener)
    {
        listeners.Add(listener.Input.Port, listener);
        listener.Start();
    }

    void Stop(Listener listener)
    {
        listeners.Remove(listener.Input.Port);
        listener.Dispose();
    }

    public void Dispose()
    {
        foreach (var listener in listeners.Values) listener.Dispose();
        listeners.Clear();
        output.Dispose();
    }

    void Error(SocketException e)
    {
        Interlocked.Increment(ref Errors);
        LastError = e.SocketErrorCode.ToString();
    }

    sealed class Listener : IDisposable
    {
        readonly Socket socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        Task? receiver;
        readonly Router router;
        public readonly Input Input;
        readonly List<Message> messages = [];
        bool[] allowed = [], selected = [];
        byte[] filtered = [];
        volatile bool stopped;

        public Listener(Router router, Input input)
        {
            this.router = router;
            Input = input;
            try
            {
                socket.ExclusiveAddressUse = true;
                socket.ReceiveBufferSize = 1024 * 1024;
                socket.Bind(new IPEndPoint(input.Lan ? IPAddress.Any : IPAddress.Loopback, input.Port));
            }
            catch (SocketException e)
            {
                socket.Dispose();
                throw new IOException($"无法监听 {input.Port}：{e.Message}", e);
            }
        }

        public void Start() => receiver = Task.Run(Run);
        public void Dispose()
        {
            stopped = true;
            socket.Dispose();
            receiver?.GetAwaiter().GetResult();
        }

        async Task Run()
        {
            var buffer = new byte[65536];
            var sender = new SocketAddress(AddressFamily.InterNetwork);
            while (!stopped)
            {
                try
                {
                    int size = await socket.ReceiveFromAsync(buffer, SocketFlags.None, sender).ConfigureAwait(false);
                    Interlocked.Increment(ref router.Received);
                    Route(buffer.AsSpan(0, size), BinaryPrimitives.ReadUInt64BigEndian(sender.Buffer.Span));
                }
                catch (ObjectDisposedException) when (stopped) { return; }
                catch (SocketException e)
                {
                    if (stopped) return;
                    router.Error(e);
                    await Task.Delay(10).ConfigureAwait(false);
                }
            }
        }

        void Route(ReadOnlySpan<byte> packet, ulong sender)
        {
            messages.Clear();
            if (!Osc.Parse(packet, messages)) { Interlocked.Increment(ref router.Invalid); return; }
            var routes = router.routes;
            if (allowed.Length < messages.Count)
            {
                allowed = new bool[messages.Count];
                selected = new bool[messages.Count];
            }
            int count = 0;
            for (int i = 0; i < messages.Count; i++)
            {
                var m = messages[i];
                allowed[i] = !routes.Settings.Trusted.TryGetValue(m.Path, out int port) || port == Input.Port;
                if (allowed[i]) count++;
            }
            if (count > 0 || messages.Count == 0)
                Send(packet, routes.Main, allowed, count, ref router.Forwarded);
            foreach (var copy in routes.Copies)
            {
                int hits = 0;
                for (int i = 0; i < messages.Count; i++)
                {
                    selected[i] = false;
                    if (!allowed[i]) continue;
                    foreach (var rule in copy.Rules)
                    {
                        if ((rule.Port == 0 || rule.Port == Input.Port) && rule.Matches(messages[i].Path))
                        {
                            selected[i] = true;
                            hits++;
                            break;
                        }
                    }
                }
                if (hits > 0) Send(packet, copy.Address, selected, hits, ref router.Copied);
            }
            foreach (var m in messages)
                router.Traffic.Record(Input.Port, sender, m.Path, packet[m.Arguments..m.End]);
        }

        void Send(ReadOnlySpan<byte> packet, SocketAddress address, bool[] keep, int count, ref long sent)
        {
            if (count != messages.Count)
            {
                if (filtered.Length < packet.Length) filtered = new byte[packet.Length];
                int index = 0;
                int size = Osc.Filter(packet, filtered, keep, ref index);
                packet = filtered.AsSpan(0, size);
            }
            try
            {
                router.output.SendTo(packet, SocketFlags.None, address);
                Interlocked.Increment(ref sent);
            }
            catch (SocketException e) { router.Error(e); }
        }
    }
}
