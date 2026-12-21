using System.Diagnostics;

namespace OscRouter;

// One writer per listener. A filtered copy has its own downstream and message identity.
sealed class Feedback
{
    public readonly record struct Content(int Paths, int Values);
    Content?[] fingerprints = [];

    // Ignore nesting and timetags, but preserve selected message order and type tags.
    // Cache each message once, even if several partial copies include the same large blob.
    public Content Identify(ReadOnlySpan<byte> packet, List<Message> messages, bool[] keep, bool first)
    {
        if (first)
        {
            if (fingerprints.Length < messages.Count) fingerprints = new Content?[messages.Count];
            else fingerprints.AsSpan(0, messages.Count).Clear();
        }
        var paths = new HashCode();
        var values = new HashCode();
        for (int i = 0; i < messages.Count; i++)
        {
            if (!keep[i]) continue;
            if (fingerprints[i] is not Content item)
            {
                var m = messages[i];
                var hash = new HashCode();
                hash.AddBytes(packet[m.Arguments..m.End]);
                item = new(m.Path.GetHashCode(), hash.ToHashCode());
                fingerprints[i] = item;
            }
            paths.Add(item.Paths);
            values.Add(item.Values);
        }
        return new(paths.ToHashCode(), values.ToHashCode());
    }

    readonly record struct Key(ulong Source, ulong Target, int Paths, int? Values = null)
    {
        // Rotating ports and changing values must not evict the chain they belong to.
        public int Bucket
        {
            get
            {
                int hash = HashCode.Combine(Source, Target, Paths, Values);
                if (Values.HasValue) return 128 + (hash & 124);
                if (Source == Target || Source == (uint)Source) return hash & 60;
                return 64 + (hash & 60);
            }
        }
    }
    struct Window
    {
        public Key Key;
        public long Start, Tick;
        public int Count;

        public readonly bool Active(Key key, long now) => Key == key && now - Tick < interval &&
            (key.Source != key.Target || now - Start < horizon);
    }

    // Four candidates instead of one overwrite slot, with no per-peer or per-rule allocation.
    readonly Window[] recent = new Window[256];
    static readonly long interval = Stopwatch.Frequency * 36 / 1000;
    static readonly long horizon = Stopwatch.Frequency * 160 / 1000;

    ref Window Find(Key key)
    {
        int first = key.Bucket;
        int oldest = first;
        for (int i = first; i < first + 4; i++)
        {
            if (recent[i].Key == key) return ref recent[i];
            if (recent[i].Count == 0 || recent[i].Tick < recent[oldest].Tick) oldest = i;
        }
        return ref recent[oldest];
    }

    int Count(Key key, long now)
    {
        ref var window = ref Find(key);
        return window.Active(key, now) ? window.Count : 0;
    }

    void Record(Key key, long now, bool chain = false)
    {
        ref var window = ref Find(key);
        if (!window.Active(key, now))
            window = new() { Key = key, Start = now, Tick = now };
        if (chain) window.Tick = now;
        window.Count++;
    }

    public bool Block(ulong source, ulong target, Content content, long now)
    {
        var path = new Key(source, target, content.Paths);
        // A sink repeatedly returning its own path can change payload on every hop.
        // Bound the observation time too: a continuous 144 Hz source is not a rapid return.
        if (source == target)
        {
            if (Count(path, now) < 26) return false;
            Find(path) = default;
            return true;
        }
        // Slower two-hop repeats look just like normal tracking. Allow bursts and independent
        // steady sources, but bound identical rapid repeats and a flood of fresh source ports.
        if (Count(path with { Values = content.Values }, now) >= 24) return true;
        return Count(path, now) == 0 && Count(path with { Source = (uint)source }, now) >= 24;
    }

    public void Sent(ulong source, ulong target, Content content, long now)
    {
        var path = new Key(source, target, content.Paths);
        if (source != target)
        {
            if (Count(path, now) == 0) Record(path with { Source = (uint)source }, now);
            Record(path with { Values = content.Values }, now);
        }
        Record(path, now, chain: true);
    }
}
