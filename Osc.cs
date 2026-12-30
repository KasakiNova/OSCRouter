using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Unicode;

namespace OscRouter;

readonly record struct Message(string Path, int Arguments, int End);

sealed class Osc
{
    internal const int CachedPaths = 512;
    internal const int MaxCachedLength = 256;

    // Keep repeated names per input without interning unbounded LAN data.
    readonly HashSet<string> paths = new(StringComparer.Ordinal);
    string[]? slots;

    public static bool ValidPath(string path, bool wildcard = false)
    {
        if (string.IsNullOrEmpty(path) || path[0] != '/') return false;
        foreach (char c in path)
            if (char.IsControl(c) || c is ' ' or '#' or ',' or '?' or '[' or ']' or '{' or '}' ||
                (c == '*' && !wildcard)) return false;
        return true;
    }

    string DecodePath(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > MaxCachedLength * 3) return Encoding.UTF8.GetString(bytes);
        Span<char> chars = stackalloc char[bytes.Length];
        var name = chars[..Encoding.UTF8.GetChars(bytes, chars)];
        return paths.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(name, out var path) ? path : new string(name);
    }

    static int StringSize(ReadOnlySpan<byte> bytes, out int end)
    {
        end = bytes.IndexOf((byte)0);
        int size = (end + 4) & ~3;
        return end < 0 || size > bytes.Length || bytes[end..size].ContainsAnyExcept((byte)0) ? 0 : size;
    }

    // Parse the complete datagram before exposing any part to the monitor or outputs.
    public bool Parse(ReadOnlySpan<byte> packet, List<Message> messages)
    {
        int start = messages.Count;
        if (!ParseElement(packet, messages, 0, 0))
        {
            messages.RemoveRange(start, messages.Count - start);
            return false;
        }
        for (int i = start; i < messages.Count; i++)
        {
            var path = messages[i].Path;
            if (path.Length > MaxCachedLength) continue;
            if (paths.Count == CachedPaths)
            {
                if (paths.Contains(path)) continue;
                // FIFO misses on every packet in a repeating cycle just over capacity.
                slots ??= paths.ToArray();
                ref var slot = ref slots[(uint)path.GetHashCode() % CachedPaths];
                paths.Remove(slot);
                slot = path;
            }
            paths.Add(path);
        }
        return true;
    }

    bool ParseElement(ReadOnlySpan<byte> packet, List<Message> messages, int offset, int depth)
    {
        if (packet.Length < 4 || packet.Length % 4 != 0 || depth > 32) return false;
        if (packet[0] == '/')
        {
            int size = StringSize(packet, out int end);
            if (size == 0 || !Arguments(packet[size..], null)) return false;
            var name = packet[..end];
            if (!Utf8.IsValid(name)) return false;
            var path = DecodePath(name);
            if (!ValidPath(path)) return false;
            messages.Add(new(path, offset + size, offset + packet.Length));
            return true;
        }
        if (packet.Length < 16 || !packet.StartsWith("#bundle\0"u8)) return false;
        int pos = 16;
        while (pos < packet.Length)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(packet[pos..]);
            pos += 4;
            if (length <= 0 || length > packet.Length - pos ||
                !ParseElement(packet.Slice(pos, length), messages, offset + pos, depth + 1)) return false;
            pos += length;
        }
        return true;
    }

    const int PreviewLength = 256;

    static void AppendString(StringBuilder text, ReadOnlySpan<byte> bytes)
    {
        // Decode one extra scalar so an exact fit and a split surrogate pair differ.
        Span<char> chars = stackalloc char[PreviewLength + 2];
        Utf8.ToUtf16(bytes, chars, out _, out int written);
        foreach (char c in chars[..written])
            text.Append(char.IsControl(c) ? ' ' : c);
    }

    // Only the monitor formats values. Routing keeps the original type tags and bytes.
    public static bool Arguments(ReadOnlySpan<byte> data, StringBuilder? text)
    {
        if (data.IsEmpty) return true;
        if (data.Length % 4 != 0) return false;
        int size = StringSize(data, out int end);
        if (size == 0 || data[0] != ',') return false;
        var tags = data[1..end];
        data = data[size..];
        int arrays = 0;
        foreach (char tag in tags)
        {
            size = tag switch
            {
                'i' or 'f' or 'c' or 'm' or 'r' => 4,
                'd' or 'h' or 't' => 8,
                'T' or 'F' or 'I' or 'N' or '[' or ']' => 0,
                's' or 'S' => StringSize(data, out end),
                'b' when data.Length >= 4 => 4,
                _ => -1
            };
            if (size < 0 || size > data.Length || (tag is 's' or 'S' && size == 0)) return false;
            if (tag == '[') arrays++;
            if (tag == ']' && --arrays < 0) return false;
            if (tag == 'b')
            {
                int bytes = BinaryPrimitives.ReadInt32BigEndian(data);
                if (bytes < 0 || bytes > data.Length - 4) return false;
                int padded = (bytes + 3) & ~3;
                if (padded > data.Length - 4 ||
                    data.Slice(4 + bytes, padded - bytes).ContainsAnyExcept((byte)0)) return false;
                size += padded;
            }
            if (tag is 's' or 'S' && !Utf8.IsValid(data[..end])) return false;
            if (text != null && text.Length <= PreviewLength)
            {
                if (text.Length > 0) text.Append(' ');
                if (tag is 's' or 'S') AppendString(text, data[..end]);
                else text.Append(tag switch
                {
                    'i' => BinaryPrimitives.ReadInt32BigEndian(data).ToString(CultureInfo.InvariantCulture),
                    'f' => BinaryPrimitives.ReadSingleBigEndian(data).ToString("G7", CultureInfo.InvariantCulture),
                    'h' => BinaryPrimitives.ReadInt64BigEndian(data).ToString(CultureInfo.InvariantCulture),
                    'd' => BinaryPrimitives.ReadDoubleBigEndian(data).ToString("G12", CultureInfo.InvariantCulture),
                    't' => BinaryPrimitives.ReadUInt64BigEndian(data).ToString(CultureInfo.InvariantCulture),
                    'b' => $"Blob ({BinaryPrimitives.ReadInt32BigEndian(data)} B)",
                    'T' => "true", 'F' => "false", 'N' => "null", 'I' => "∞",
                    '[' or ']' => tag.ToString(), _ => Convert.ToHexString(data[..size])
                });
            }
            data = data[size..];
        }
        if (text is { Length: > PreviewLength })
        {
            text.Length = char.IsHighSurrogate(text[PreviewLength - 1]) ? PreviewLength - 1 : PreviewLength;
            text.Append('…');
        }
        return data.IsEmpty && arrays == 0;
    }

    // Rebuild only partially selected bundles, retaining timetags, nesting and wire order.
    public static int Filter(ReadOnlySpan<byte> packet, Span<byte> dest, ReadOnlySpan<bool> keep, ref int index)
    {
        if (packet[0] == '/')
        {
            if (!keep[index++]) return 0;
            packet.CopyTo(dest);
            return packet.Length;
        }
        packet[..16].CopyTo(dest);
        int written = 16;
        for (int pos = 16; pos < packet.Length;)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(packet[pos..]);
            pos += 4;
            int retained = Filter(packet.Slice(pos, length), dest[(written + 4)..], keep, ref index);
            if (retained > 0)
            {
                BinaryPrimitives.WriteInt32BigEndian(dest[written..], retained);
                written += 4 + retained;
            }
            pos += length;
        }
        return written == 16 ? 0 : written;
    }
}
