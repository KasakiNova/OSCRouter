using System.Collections.Concurrent;
using System.Text;

namespace OscRouter;

readonly record struct Reading(string Path, Preview Preview, long Count, DateTime LastUtc, long LastTick,
    bool Shared, bool MultipleSenders, bool HadConflict, bool MultipleInputs)
{
    public DateTime Last => LastUtc.ToLocalTime();
    public string Value => Preview.Value;
}

// Reuse the receive-side buffer until a snapshot shares it with the UI.
sealed class Preview
{
    byte[] data = [];
    int length;
    string? value;
    public bool Published;

    public void Set(ReadOnlySpan<byte> arguments)
    {
        length = arguments.Length;
        if (length > 4096) return;
        if (data.Length < length) data = new byte[length];
        arguments.CopyTo(data);
    }

    public string Value
    {
        get
        {
            if (value != null) return value;
            if (length > 4096) return value = $"参数 {length} B（省略预览）";
            var text = new StringBuilder();
            Osc.Arguments(data.AsSpan(0, length), text);
            return value = text.ToString();
        }
    }
}

sealed class Traffic
{
    const int Window = 10000;

    sealed class Entry(int port, string path, List<Entry> peers, long tick)
    {
        public readonly string Path = path;
        public readonly List<Entry> Peers = peers;
        public long Count, MultipleUntil;
        public long Tick = tick;
        ulong sender;
        (ulong Sender, long Tick)[]? previous;
        int next;
        bool main;
        HashSet<int>? copies;
        public DateTime LastUtc;
        public volatile bool HadConflict;
        public Preview Preview = new();

        // Only paths with peers need destination matching. Group indices belong to one route snapshot.
        public void SetOutputs(Routes? routes)
        {
            copies?.Clear();
            main = routes == null;
            if (routes == null) return;
            foreach (var input in routes.Settings.Inputs)
                if (input.Port == port) { main = input.ForwardToMain; break; }
            for (int i = 0; i < routes.Copies.Length; i++)
                foreach (var rule in routes.Copies[i].Rules)
                    if ((rule.Port == 0 || rule.Port == port) && rule.Matches(Path))
                    {
                        (copies ??= []).Add(i);
                        break;
                    }
        }

        bool CompetesWith(Entry peer)
        {
            if (main && peer.main) return true;
            if (copies != null && peer.copies != null)
                foreach (int copy in copies)
                    if (peer.copies.Contains(copy)) return true;
            return false;
        }

        public (bool Multiple, bool Shared) Activity(long now, bool remember = false)
        {
            if (now - Volatile.Read(ref Tick) > Window) return default;
            bool multiple = false, shared = false;
            lock (Peers)
                foreach (var peer in Peers)
                {
                    if (peer == this || now - Volatile.Read(ref peer.Tick) > Window) continue;
                    multiple = true;
                    if (!CompetesWith(peer)) continue;
                    shared = true;
                    if (!remember) break;
                    HadConflict = peer.HadConflict = true;
                }
            return (multiple, shared);
        }

        public void Record(ulong source, ReadOnlySpan<byte> arguments, long now, DateTime utc)
        {
            bool resumed = now - Tick > Window;
            // The low 32 bits identify the IP. Only returning same-IP endpoints imply alternation.
            if (Count != 0 && sender != source && !resumed)
            {
                previous ??= new (ulong, long)[4];
                bool repeated = false;
                foreach (var item in previous)
                    if (item.Sender == source && now - item.Tick <= Window) { repeated = true; break; }
                if ((uint)sender != (uint)source || repeated)
                {
                    MultipleUntil = now + Window;
                    HadConflict = true;
                }
                previous[next] = (sender, Tick);
                next = (next + 1) % previous.Length;
            }
            sender = source;
            Count++;
            Volatile.Write(ref Tick, now);
            if (resumed) Activity(now, remember: true);
            LastUtc = utc;
            if (Preview.Published) Preview = new();
            Preview.Set(arguments);
        }
    }

    sealed class Port
    {
        public readonly Dictionary<string, LinkedListNode<Entry>> Rows = new(StringComparer.Ordinal);
        public readonly LinkedList<Entry> Recent = new();
        public long Omitted;
        public bool Removed;
    }

    // A batch captures one generation, including its cross-port index and omission counter.
    sealed class Generation(Routes? routes)
    {
        public readonly ConcurrentDictionary<int, Port> Ports = new();
        public readonly Dictionary<string, List<Entry>> Paths = new(StringComparer.Ordinal);
        public Routes? Routes = routes;
        public long NotDisplayed;

        public Entry Add(int port, string path, long now)
        {
            lock (Paths)
            {
                if (!Paths.TryGetValue(path, out var peers)) Paths[path] = peers = [];
                var row = new Entry(port, path, peers, now);
                lock (peers)
                {
                    if (peers.Count == 1) peers[0].SetOutputs(Routes);
                    if (peers.Count != 0)
                    {
                        row.SetOutputs(Routes);
                        row.Activity(now, remember: true);
                    }
                    peers.Add(row);
                }
                return row;
            }
        }

        public void Unlink(Entry row)
        {
            lock (Paths)
            lock (row.Peers)
            {
                row.Peers.Remove(row);
                if (row.Peers.Count == 0) Paths.Remove(row.Path);
            }
        }
    }

    readonly object configuration = new();
    volatile Generation current = new(null);
    public ref long NotDisplayed => ref current.NotDisplayed;

    public void SetRoutes(Routes routes)
    {
        lock (configuration)
        lock (current.Paths)
        {
            var previous = current.Routes;
            current.Routes = routes;
            if (previous != null && previous.Copies == routes.Copies && previous.Settings.Inputs == routes.Settings.Inputs)
                return;
            long now = Environment.TickCount64;
            foreach (var peers in current.Paths.Values)
            {
                if (peers.Count < 2) continue;
                lock (peers)
                {
                    foreach (var row in peers) row.SetOutputs(routes);
                    foreach (var row in peers) row.Activity(now, remember: true);
                }
            }
        }
    }

    public void Record(int port, ulong sender, string path, ReadOnlySpan<byte> arguments)
    {
        var generation = current;
        var state = generation.Ports.GetOrAdd(port, static _ => new());
        lock (state)
            if (!state.Removed) Record(generation, port, state, sender, path, arguments, Environment.TickCount64, DateTime.UtcNow);
    }

    public void RecordBatch(int port, ulong sender, List<Message> messages, ReadOnlySpan<byte> packet)
    {
        var generation = current;
        var state = generation.Ports.GetOrAdd(port, static _ => new());
        lock (state)
        {
            if (state.Removed) return;
            long now = Environment.TickCount64;
            var utc = DateTime.UtcNow;
            foreach (var m in messages)
                Record(generation, port, state, sender, m.Path, packet[m.Arguments..m.End], now, utc);
        }
    }

    static void Record(Generation generation, int port, Port state, ulong sender, string path,
        ReadOnlySpan<byte> arguments, long now, DateTime utc)
    {
        if (!state.Rows.TryGetValue(path, out var node))
        {
            if (path.Length > 2048 || state.Rows.Count >= 4096)
            {
                state.Omitted++;
                Interlocked.Increment(ref generation.NotDisplayed);
                if (path.Length > 2048) return;
                var oldest = state.Recent.First!.Value;
                state.Recent.RemoveFirst();
                state.Rows.Remove(oldest.Path);
                generation.Unlink(oldest);
            }
            state.Rows[path] = node = state.Recent.AddLast(generation.Add(port, path, now));
        }
        else if (node != state.Recent.Last)
        {
            state.Recent.Remove(node);
            state.Recent.AddLast(node);
        }
        node.Value.Record(sender, arguments, now, utc);
    }

    public Reading[] Read(int port)
    {
        if (!current.Ports.TryGetValue(port, out var state)) return [];
        lock (state)
        {
            long now = Environment.TickCount64;
            var result = new Reading[state.Rows.Count];
            int i = 0;
            foreach (var node in state.Rows.Values)
            {
                var row = node.Value;
                row.Preview.Published = true;
                var activity = row.Activity(now);
                result[i++] = new(row.Path, row.Preview, row.Count, row.LastUtc, row.Tick,
                    activity.Shared, row.MultipleUntil > now, row.HadConflict, activity.Multiple);
            }
            return result;
        }
    }

    public bool HasConflict(int port, IReadOnlyDictionary<string, int> trusted)
    {
        if (!current.Ports.TryGetValue(port, out var state)) return false;
        lock (state)
        {
            long now = Environment.TickCount64;
            foreach (var node in state.Rows.Values)
            {
                var row = node.Value;
                if (!row.HadConflict) continue;
                int owner = trusted.GetValueOrDefault(row.Path);
                if (owner != 0 && owner != port) continue;
                if (row.MultipleUntil > now || (owner == 0 && row.Activity(now).Shared)) return true;
            }
            return false;
        }
    }

    public void Remove(int port)
    {
        var generation = current;
        if (!generation.Ports.TryGetValue(port, out var state)) return;
        lock (state)
        {
            if (state.Removed) return;
            state.Removed = true;
            foreach (var row in state.Recent) generation.Unlink(row);
            Interlocked.Add(ref generation.NotDisplayed, -state.Omitted);
            generation.Ports.TryRemove(port, out _);
        }
    }

    public void Clear()
    {
        lock (configuration) current = new(current.Routes);
    }
}
