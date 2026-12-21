using System.Buffers.Binary;
using System.Text;

namespace OscRouter;

readonly record struct Message(string Path, int Arguments, int End);

static class Osc
{
    static int StringSize(ReadOnlySpan<byte> bytes)
    {
        int end = bytes.IndexOf((byte)0);
        int size = (end + 4) & ~3;
        return end < 0 || size > bytes.Length || bytes[end..size].ContainsAnyExcept((byte)0) ? 0 : size;
    }

    // Parse the complete datagram before exposing any part to the monitor or outputs.
    public static bool Parse(ReadOnlySpan<byte> packet, List<Message> messages, int offset = 0, int depth = 0)
    {
        if (packet.Length < 4 || packet.Length % 4 != 0 || depth > 32) return false;
        if (packet[0] == '/')
        {
            int size = StringSize(packet);
            if (size == 0 || !Arguments(packet[size..], null)) return false;
            var name = packet[..packet.IndexOf((byte)0)];
            if (!System.Text.Unicode.Utf8.IsValid(name) || name.ContainsAnyInRange((byte)0, (byte)31)) return false;
            messages.Add(new(Encoding.UTF8.GetString(name), offset + size, offset + packet.Length));
            return true;
        }
        if (packet.Length < 16 || !packet.StartsWith("#bundle\0"u8)) return false;
        int pos = 16;
        while (pos < packet.Length)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(packet[pos..]);
            pos += 4;
            if (length <= 0 || length > packet.Length - pos ||
                !Parse(packet.Slice(pos, length), messages, offset + pos, depth + 1)) return false;
            pos += length;
        }
        return true;
    }

    // Only the monitor formats values. Routing keeps the original type tags and bytes.
    public static bool Arguments(ReadOnlySpan<byte> data, StringBuilder? text)
    {
        if (data.IsEmpty) return true;
        int size = StringSize(data);
        if (size == 0 || data[0] != ',') return false;
        var tags = data[1..data.IndexOf((byte)0)];
        data = data[size..];
        int arrays = 0;
        foreach (char tag in tags)
        {
            size = tag switch
            {
                'i' or 'f' or 'c' or 'm' or 'r' => 4,
                'd' or 'h' or 't' => 8,
                'T' or 'F' or 'I' or 'N' or '[' or ']' => 0,
                's' or 'S' => StringSize(data),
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
                size += (bytes + 3) & ~3;
            }
            if (text != null && text.Length < 256)
            {
                if (text.Length > 0) text.Append(' ');
                text.Append(tag switch
                {
                    'i' => BinaryPrimitives.ReadInt32BigEndian(data).ToString(),
                    'f' => BinaryPrimitives.ReadSingleBigEndian(data).ToString("G7"),
                    'h' => BinaryPrimitives.ReadInt64BigEndian(data).ToString(),
                    'd' => BinaryPrimitives.ReadDoubleBigEndian(data).ToString("G12"),
                    't' => BinaryPrimitives.ReadUInt64BigEndian(data).ToString(),
                    's' or 'S' => Encoding.UTF8.GetString(data[..Math.Min(256, data.IndexOf((byte)0))]),
                    'b' => $"Blob ({BinaryPrimitives.ReadInt32BigEndian(data)} B)",
                    'T' => "true", 'F' => "false", 'N' => "null", 'I' => "∞",
                    '[' or ']' => tag.ToString(), _ => Convert.ToHexString(data[..size])
                });
            }
            data = data[size..];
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
