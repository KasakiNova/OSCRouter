using System.Text;

namespace OscRouter;

readonly record struct Reading(string Path, string Value, long Count, DateTime Last, bool Shared, bool MultipleSenders);

sealed class Traffic
{
    sealed class Entry(string path)
    {
        public readonly string Path = path;
        public long Count, Tick, SharedUntil, MultipleUntil;
        public ulong Sender;
        public DateTime Last;
        public byte[] Data = [];
        public int Length;
        public string? Value;

        public Reading Read(long now)
        {
            lock (this)
            {
                if (Value == null)
                {
                    var text = new StringBuilder();
                    Osc.Arguments(Data.AsSpan(0, Length), text);
                    Value = text.Length >= 256 ? text.ToString(0, 256) + "…" : text.ToString();
                }
                return new(Path, Value, Count, Last, SharedUntil > now, MultipleUntil > now);
            }
        }
    }

    readonly Dictionary<int, Dictionary<string, Entry>> ports = [];
    readonly Dictionary<string, Entry> latest = new(StringComparer.Ordinal);
    readonly Lock gate = new();
    public long NotDisplayed;

    public void Record(int port, ulong sender, string path, ReadOnlySpan<byte> arguments)
    {
        lock (gate)
        {
            if (!ports.TryGetValue(port, out var rows)) ports[port] = rows = new(StringComparer.Ordinal);
            if (!rows.TryGetValue(path, out var row))
            {
                // A stream of unique LAN paths must not consume unbounded memory.
                if (rows.Count >= 4096 || path.Length > 2048) { NotDisplayed++; return; }
                rows[path] = row = new(path);
            }
            long now = Environment.TickCount64;
            if (latest.TryGetValue(path, out var prior) && prior != row && now - prior.Tick <= 3000)
            {
                lock (prior) prior.SharedUntil = now + 3000;
                lock (row) row.SharedUntil = now + 3000;
            }
            latest[path] = row;
            lock (row)
            {
                if (row.Count != 0 && row.Sender != sender && now - row.Tick <= 3000)
                    row.MultipleUntil = now + 3000;
                row.Sender = sender;
                row.Count++;
                row.Tick = now;
                row.Last = DateTime.Now;
                row.Value = null;
                if (arguments.Length > 4096)
                {
                    row.Value = $"参数 {arguments.Length} B（省略预览）";
                    return;
                }
                if (row.Data.Length < arguments.Length) row.Data = new byte[arguments.Length];
                arguments.CopyTo(row.Data);
                row.Length = arguments.Length;
            }
        }
    }

    public Reading[] Read(int port)
    {
        Entry[] entries;
        lock (gate) entries = ports.TryGetValue(port, out var rows) ? [.. rows.Values] : [];
        long now = Environment.TickCount64;
        return Array.ConvertAll(entries, e => e.Read(now));
    }

    public void Remove(int port)
    {
        lock (gate)
        {
            if (!ports.Remove(port, out var rows)) return;
            foreach (var row in rows.Values)
                if (latest.GetValueOrDefault(row.Path) == row) latest.Remove(row.Path);
        }
    }
}
