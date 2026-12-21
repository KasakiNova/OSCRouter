using System.Collections.Concurrent;
using System.Text;

namespace OscRouter;

readonly record struct Reading(string Path, Preview Preview, long Count, DateTime LastUtc, long LastTick,
    bool Shared, bool MultipleSenders, bool HadConflict)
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

    sealed class Entry(string path, List<Entry> peers)
    {
        public readonly string Path = path;
        public readonly List<Entry> Peers = peers;
        public long Count, Tick, MultipleUntil;
        public ulong Sender, Previous;
        public long PreviousTick;
        public DateTime LastUtc;
        public volatile bool HadConflict;
        public Preview Preview = new();

        public bool Shared(long now)
        {
            if (!HadConflict || now - Tick > Window) return false;
            lock (Peers)
                foreach (var peer in Peers)
                    if (peer != this && now - Volatile.Read(ref peer.Tick) <= Window) return true;
            return false;
        }

        public void Record(ulong sender, ReadOnlySpan<byte> arguments, long now, DateTime utc)
        {
            // The low 32 bits identify the IP. A single same-IP port change may just be a restart.
            if (Count != 0 && Sender != sender)
            {
                if (now - Tick <= Window && ((uint)Sender != (uint)sender ||
                    (Previous == sender && now - PreviousTick <= Window)))
                {
                    MultipleUntil = now + Window;
                    HadConflict = true;
                }
                Previous = Sender;
                PreviousTick = Tick;
            }
            Sender = sender;
            Count++;
            Volatile.Write(ref Tick, now);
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

    readonly ConcurrentDictionary<int, Port> ports = new();
    readonly Dictionary<string, List<Entry>> paths = new(StringComparer.Ordinal);
    public long NotDisplayed;

    // Only membership changes need the cross-port index, not repeated packets.
    Entry Add(string path)
    {
        lock (paths)
        {
            if (!paths.TryGetValue(path, out var peers)) paths[path] = peers = [];
            var row = new Entry(path, peers);
            lock (peers)
            {
                if (peers.Count != 0)
                {
                    row.HadConflict = true;
                    foreach (var peer in peers) peer.HadConflict = true;
                }
                peers.Add(row);
            }
            return row;
        }
    }

    void Unlink(Entry row)
    {
        lock (paths)
        lock (row.Peers)
        {
            row.Peers.Remove(row);
            if (row.Peers.Count == 0) paths.Remove(row.Path);
        }
    }

    public void Record(int port, ulong sender, string path, ReadOnlySpan<byte> arguments)
    {
        var state = ports.GetOrAdd(port, static _ => new());
        lock (state)
            if (!state.Removed) Record(state, sender, path, arguments, Environment.TickCount64, DateTime.UtcNow);
    }

    public void RecordBatch(int port, ulong sender, List<Message> messages, ReadOnlySpan<byte> packet)
    {
        var state = ports.GetOrAdd(port, static _ => new());
        lock (state)
        {
            if (state.Removed) return;
            long now = Environment.TickCount64;
            var utc = DateTime.UtcNow;
            foreach (var m in messages)
                Record(state, sender, m.Path, packet[m.Arguments..m.End], now, utc);
        }
    }

    void Record(Port state, ulong sender, string path, ReadOnlySpan<byte> arguments, long now, DateTime utc)
    {
        if (!state.Rows.TryGetValue(path, out var node))
        {
            if (path.Length > 2048 || state.Rows.Count >= 4096)
            {
                state.Omitted++;
                Interlocked.Increment(ref NotDisplayed);
                if (path.Length > 2048) return;
                var oldest = state.Recent.First!.Value;
                state.Recent.RemoveFirst();
                state.Rows.Remove(oldest.Path);
                Unlink(oldest);
            }
            state.Rows[path] = node = state.Recent.AddLast(Add(path));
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
        if (!ports.TryGetValue(port, out var state)) return [];
        lock (state)
        {
            long now = Environment.TickCount64;
            var result = new Reading[state.Rows.Count];
            int i = 0;
            foreach (var node in state.Rows.Values)
            {
                var row = node.Value;
                row.Preview.Published = true;
                result[i++] = new(row.Path, row.Preview, row.Count, row.LastUtc, row.Tick,
                    row.Shared(now), row.MultipleUntil > now, row.HadConflict);
            }
            return result;
        }
    }

    public bool HasConflict(int port, IReadOnlyDictionary<string, int> trusted)
    {
        if (!ports.TryGetValue(port, out var state)) return false;
        lock (state)
        {
            long now = Environment.TickCount64;
            foreach (var node in state.Rows.Values)
            {
                var row = node.Value;
                if (!row.HadConflict) continue;
                int owner = trusted.GetValueOrDefault(row.Path);
                if (owner != 0 && owner != port) continue;
                if (row.MultipleUntil > now || (owner == 0 && row.Shared(now))) return true;
            }
            return false;
        }
    }

    public void Remove(int port)
    {
        if (!ports.TryRemove(port, out var state)) return;
        lock (state)
        {
            state.Removed = true;
            foreach (var row in state.Recent) Unlink(row);
            Interlocked.Add(ref NotDisplayed, -state.Omitted);
        }
    }

    public void Clear()
    {
        foreach (var port in ports.Keys) Remove(port);
    }
}
