using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace OscRouter;

sealed class Router : IDisposable
{
    readonly Dictionary<int, Listener> listeners = [];
    readonly List<Listener> staged = [];
    readonly Dictionary<int, string> portErrors = [], portWarnings = [];
    volatile Routes routes;
    // Keep a single source port: alternating UDP flows into the same sink can queue on Windows.
    readonly Socket output;
    readonly int outputPort;
    int outputOwners = 1;
    bool editing, disposed;
    LocalNetwork? network;
    long networkTick;
    public Settings Settings => routes.Settings;
    public IReadOnlyDictionary<int, string> PortErrors => portErrors;
    public IReadOnlyDictionary<int, string> PortWarnings => portWarnings;
    public readonly Traffic Traffic = new();
    public long Received, Forwarded, Copied, Invalid, Errors, LoopDrops;
    public volatile string? LastError;
    public int Active { get { lock (listeners) return listeners.Count; } }
    public event Action? Updated;

    public Router(Settings settings)
    {
        NetworkChange.NetworkAddressChanged += AddressesChanged;
        try
        {
            routes = new(settings);
            Traffic.SetRoutes(routes);
            output = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            output.SendBufferSize = 1024 * 1024;
            output.ExclusiveAddressUse = true;
            output.Bind(new IPEndPoint(IPAddress.Any, 0));
            outputPort = ((IPEndPoint)output.LocalEndPoint!).Port;
            if (OperatingSystem.IsWindows())
            {
                // A closed destination must not reset the socket used by the other copies.
                const int SioUdpConnReset = unchecked((int)0x9800000C);
                try { output.IOControl(SioUdpConnReset, [0, 0, 0, 0], null); }
                catch (SocketException e) { Error(e); }
            }
            Interlocked.CompareExchange(ref network, routes.Network, null);
            Volatile.Write(ref networkTick, Environment.TickCount64);
        }
        catch
        {
            NetworkChange.NetworkAddressChanged -= AddressesChanged;
            output?.Dispose();
            throw;
        }
    }

    // Initial validation covers existing addresses. DHCP or VPN changes can introduce new self-routes.
    void AddressesChanged(object? sender, EventArgs args)
    {
        try
        {
            Volatile.Write(ref network, new LocalNetwork());
            Volatile.Write(ref networkTick, Environment.TickCount64);
        }
        catch (NetworkInformationException e)
        {
            Volatile.Write(ref network, null);
            Error(e);
        }
    }

    bool UnsafeAfterNetworkChange(SocketAddress address, Routes current)
    {
        var local = Volatile.Read(ref network);
        if (local == current.Network) return false;
        var bytes = address.Buffer.Span;
        uint ip = BinaryPrimitives.ReadUInt32BigEndian(bytes[4..]);
        if (local != null)
        {
            if (!local.IsUnicast(ip)) return true;
            if (!local.IsLocal(ip)) return false;
        }
        int port = BinaryPrimitives.ReadUInt16BigEndian(bytes[2..]);
        foreach (var input in current.Settings.Inputs)
            if (input.Lan && input.Port == port) return true;
        return false;
    }

    bool FromOwnOutput(ulong source) =>
        (ushort)(source >> 32) == outputPort &&
        (Volatile.Read(ref network) ?? routes.Network).IsLocal((uint)source);

    // Serialize edits, but never make fatal cleanup wait for network queries or disk I/O.
    void BeginEdit()
    {
        lock (listeners)
        {
            CheckOpen();
            if (editing) throw new InvalidOperationException("配置正在更新。");
            editing = true;
        }
    }

    void CheckOpen()
    {
        if (disposed) throw new ObjectDisposedException(nameof(Router));
    }

    void EndEdit()
    {
        lock (listeners) editing = false;
    }

    public void UpdatePreferences(bool? darkMode, bool closeToTray, bool useGpuRendering, string file)
    {
        BeginEdit();
        try
        {
            var next = routes.WithPreferences(darkMode, closeToTray, useGpuRendering);
            next.Settings.Save(file);
            lock (listeners)
            {
                CheckOpen();
                routes = next;
            }
        }
        finally { EndEdit(); }
    }

    public void Apply(Settings settings, string? saveTo = null)
    {
        BeginEdit();
        try { ApplyCore(settings, saveTo); }
        finally { EndEdit(); }
    }

    // Startup/retry isolates failed inputs. A saved edit stages additions before touching live ports.
    void ApplyCore(Settings settings, string? saveTo)
    {
        // Refresh on the next edit after a missed notification or a failed address query.
        var previousNetwork = Volatile.Read(ref network);
        bool expired = Environment.TickCount64 - Volatile.Read(ref networkTick) >= 60_000;
        var next = routes.Update(settings, expired ? null : previousNetwork);
        var replaced = new List<Input>();
        var failures = new Dictionary<int, string>();
        try
        {
            foreach (var input in settings.Inputs)
            lock (listeners)
            {
                CheckOpen();
                if (listeners.TryGetValue(input.Port, out var live))
                {
                    if (live.Input.Lan != input.Lan) replaced.Add(live.Input);
                    continue;
                }
                if (saveTo != null && portErrors.TryGetValue(input.Port, out var error) &&
                    Settings.Inputs.Any(i => i.Port == input.Port && i.Lan == input.Lan))
                {
                    failures[input.Port] = error;
                    continue;
                }
                try { staged.Add(new Listener(this, input)); }
                catch (IOException e) when (saveTo == null) { failures[input.Port] = e.Message; }
            }
            // Exclusive same-port binds must wait until the new file is flushed and ready to replace.
            void Rebind()
            {
                foreach (var old in replaced)
                {
                    Stop(old.Port);
                    lock (listeners)
                    {
                        CheckOpen();
                        staged.Add(new Listener(this, settings.Inputs.Single(i => i.Port == old.Port)));
                    }
                }
            }
            if (saveTo == null) Rebind();
            else settings.Save(saveTo, Rebind);
        }
        catch
        {
            lock (listeners)
            {
                CloseStaged();
                foreach (var old in replaced)
                {
                    if (disposed || listeners.ContainsKey(old.Port)) continue;
                    try { Start(new Listener(this, old)); }
                    catch (IOException e) { portErrors[old.Port] = e.Message; }
                }
            }
            throw;
        }
        foreach (var old in Settings.Inputs)
        {
            if (settings.Inputs.Any(i => i.Port == old.Port)) continue;
            Stop(old.Port);
            Traffic.Remove(old.Port);
        }
        if (next.Network != previousNetwork && Interlocked.CompareExchange(ref network, next.Network, previousNetwork) == previousNetwork)
            Volatile.Write(ref networkTick, Environment.TickCount64);
        lock (listeners)
        {
            CheckOpen();
            routes = next;
        }
        // Re-evaluating monitor paths may invoke many matchers. Keep shutdown independent.
        Traffic.SetRoutes(next);
        lock (listeners)
        {
            CheckOpen();
            portErrors.Clear();
            foreach (var failure in failures) portErrors.Add(failure.Key, failure.Value);
            if (saveTo == null)
                foreach (var live in listeners.Values)
                    if (portWarnings.ContainsKey(live.Input.Port)) live.RetryIPv6();
            foreach (var listener in staged) Start(listener);
            staged.Clear();
        }
    }

    void Start(Listener listener)
    {
        listeners.Add(listener.Input.Port, listener);
        listener.Start();
    }

    void Stop(int port)
    {
        Listener? listener;
        lock (listeners)
        {
            CheckOpen();
            if (!listeners.Remove(port, out listener)) return;
            listener.Close();
            portWarnings.Remove(port);
        }
        listener.Join(Environment.TickCount64 + 1000);
    }

    void CloseStaged()
    {
        foreach (var listener in staged) listener.Close();
        staged.Clear();
    }

    public void Dispose()
    {
        Listener[] closing;
        lock (listeners)
        {
            if (disposed) return;
            disposed = true;
            CloseStaged();
            closing = [.. listeners.Values];
            listeners.Clear();
            foreach (var listener in closing) listener.Close();
        }
        NetworkChange.NetworkAddressChanged -= AddressesChanged;
        ReleaseOutput();
        long deadline = Environment.TickCount64 + 1000;
        foreach (var listener in closing) listener.Join(deadline);
    }

    // A timed-out listener must finish its last send before the shared socket is closed.
    void ReleaseOutput()
    {
        if (Interlocked.Decrement(ref outputOwners) == 0) output.Dispose();
    }

    void Error(Exception e)
    {
        LastError = e is SocketException socket ? socket.SocketErrorCode.ToString() : e.GetType().Name;
        Interlocked.Increment(ref Errors);
    }

    void Notify()
    {
        foreach (var update in Delegate.EnumerateInvocationList(Updated))
        {
            try { update(); }
            catch (Exception e) { Error(e); }
        }
    }

    internal struct ReceiveBackoff
    {
        int delay;
        public int Next() => delay = delay == 0 ? 10 : Math.Min(250, delay * 2);
        public void Reset() => delay = 0;
    }

    sealed class Listener
    {
        readonly Socket socket;
        Listener? ipv6;
        Task? receiver;
        readonly Router router;
        public readonly Input Input;
        readonly Osc osc = new();
        readonly List<Message> messages = [];
        readonly Feedback feedback = new();
        bool[] allowed = [], selected = [];
        byte[] filtered = [];
        volatile bool stopped;

        public Listener(Router router, Input input, bool v6 = false)
        {
            this.router = router;
            Input = input;
            var ip = v6 ? IPAddress.IPv6Loopback : input.Lan ? IPAddress.Any : IPAddress.Loopback;
            try
            {
                socket = new Socket(ip.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
                socket.ExclusiveAddressUse = true;
                socket.ReceiveBufferSize = 1024 * 1024;
                socket.Bind(new IPEndPoint(ip, input.Port));
            }
            catch (SocketException e)
            {
                socket?.Dispose();
                if (v6) throw;
                throw new IOException($"无法监听 {input.Port}：{e.Message}", e);
            }
        }

        public void RetryIPv6()
        {
            router.portWarnings.Remove(Input.Port);
            try { ipv6 = new Listener(router, Input, true); }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.AddressFamilyNotSupported
                or SocketError.AddressNotAvailable or SocketError.ProtocolNotSupported) { return; }
            catch (SocketException e)
            {
                router.portWarnings[Input.Port] = $"无法监听 [::1]:{Input.Port}：{e.Message}";
                return;
            }
            ipv6.Start();
        }

        public void Start()
        {
            Interlocked.Increment(ref router.outputOwners);
            receiver = Task.Run(async () =>
            {
                try { await Run().ConfigureAwait(false); }
                finally { router.ReleaseOutput(); }
            });
            if (socket.AddressFamily == AddressFamily.InterNetwork && Socket.OSSupportsIPv6) RetryIPv6();
        }

        public void Close()
        {
            stopped = true;
            socket.Dispose();
            ipv6?.Close();
        }

        public void Join(long deadline)
        {
            try
            {
                if (receiver != null && !receiver.Wait((int)Math.Max(0, deadline - Environment.TickCount64)))
                    router.Error(new TimeoutException());
            }
            catch (AggregateException e) { router.Error(e.GetBaseException()); }
            ipv6?.Join(deadline);
        }

        async Task Run()
        {
            var buffer = new byte[65536];
            var sender = new SocketAddress(socket.AddressFamily);
            var backoff = new ReceiveBackoff();
            while (!stopped)
            {
                try
                {
                    int size = await socket.ReceiveFromAsync(buffer, SocketFlags.None, sender).ConfigureAwait(false);
                    if (stopped) return;
                    backoff.Reset();
                    Interlocked.Increment(ref router.Received);
                    // IPv6 accepts only ::1, so a zero IP distinguishes it from every IPv4 sender.
                    ulong source = BinaryPrimitives.ReadUInt64BigEndian(sender.Buffer.Span);
                    if (router.FromOwnOutput(source)) Interlocked.Increment(ref router.LoopDrops);
                    else Route(buffer.AsSpan(0, size), source);
                }
                catch (Exception e)
                {
                    if (stopped) return;
                    router.Error(e);
                    await Task.Delay(backoff.Next()).ConfigureAwait(false);
                }
                router.Notify();
            }
        }

        void Route(ReadOnlySpan<byte> packet, ulong sender)
        {
            messages.Clear();
            if (!osc.Parse(packet, messages)) { Interlocked.Increment(ref router.Invalid); return; }
            if (messages.Count == 0) return;
            var delivery = new Delivery(sender, Stopwatch.GetTimestamp());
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
            if (count > 0)
            {
                foreach (var input in routes.Settings.Inputs)
                    if (input.Port == Input.Port && input.ForwardToMain)
                    {
                        Send(packet, routes.Main, allowed, count, routes, ref router.Forwarded, ref delivery);
                        break;
                    }
            }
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
                if (hits > 0) Send(packet, copy.Address, selected, hits, routes, ref router.Copied, ref delivery);
            }
            if (delivery.Dropped) Interlocked.Increment(ref router.LoopDrops);
            if (!stopped) router.Traffic.RecordBatch(Input.Port, sender, messages, packet);
        }

        struct Delivery(ulong sender, long now)
        {
            public readonly ulong Sender = sender;
            public readonly long Now = now;
            public Feedback.Content? Full;
            public bool Identified, Dropped;
        }

        void Send(ReadOnlySpan<byte> packet, SocketAddress address, bool[] keep, int count, Routes routes,
            ref long sent, ref Delivery delivery)
        {
            if (stopped) return;
            if (router.UnsafeAfterNetworkChange(address, routes))
            {
                delivery.Dropped = true;
                return;
            }
            ulong target = BinaryPrimitives.ReadUInt64BigEndian(address.Buffer.Span);
            if (delivery.Full is not Feedback.Content content || count != messages.Count)
            {
                content = feedback.Identify(packet, messages, keep, !delivery.Identified);
                delivery.Identified = true;
                if (count == messages.Count) delivery.Full = content;
            }
            if (feedback.Block(delivery.Sender, target, content, delivery.Now))
            {
                delivery.Dropped = true;
                return;
            }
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
                feedback.Sent(delivery.Sender, target, content, delivery.Now);
                Interlocked.Increment(ref sent);
            }
            catch (SocketException e) { router.Error(e); }
        }
    }
}
