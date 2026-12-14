using System.Buffers.Binary;
using System.Text;

namespace AirPro.Core.Protocol;

/// <summary>
/// Exact Apple Binary Property List (bplist00) serializer and deserializer.
/// Uses explicit object-graph child index mapping so nested dictionaries with shared
/// strings/numbers never suffer reference aliasing.
/// </summary>
public static class BinaryPlist
{
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("bplist00");
    private const int MaxObjects = 65536;
    private const int MaxDepth = 32;
    private const int MaxByteAllocation = 8 * 1024 * 1024;

    public static bool IsBinaryPlist(ReadOnlySpan<byte> data) =>
        data.Length >= 40 && data[..8].SequenceEqual(Magic);

    public static object? Parse(ReadOnlySpan<byte> data)
    {
        if (!IsBinaryPlist(data))
            throw new FormatException("Not a valid bplist00 payload.");

        var trailer = data[^32..];
        int offsetIntSize = trailer[6];
        int objectRefSize = trailer[7];
        long numObjects = BinaryPrimitives.ReadInt64BigEndian(trailer.Slice(8, 8));
        long topObject = BinaryPrimitives.ReadInt64BigEndian(trailer.Slice(16, 8));
        long offsetTableOffset = BinaryPrimitives.ReadInt64BigEndian(trailer.Slice(24, 8));

        if (offsetIntSize < 1 || offsetIntSize > 8)
            throw new FormatException($"Invalid bplist offsetIntSize: {offsetIntSize}");
        if (objectRefSize < 1 || objectRefSize > 8)
            throw new FormatException($"Invalid bplist objectRefSize: {objectRefSize}");
        if (numObjects < 1 || numObjects > MaxObjects)
            throw new FormatException($"Invalid bplist numObjects: {numObjects}");
        if (topObject < 0 || topObject >= numObjects)
            throw new FormatException($"Invalid bplist topObject: {topObject}");

        long offsetTableEnd = data.Length - 32L;
        if (offsetTableOffset < 8 || offsetTableOffset > offsetTableEnd)
            throw new FormatException($"Invalid bplist offsetTableOffset: {offsetTableOffset}");
        if (numObjects * offsetIntSize > offsetTableEnd - offsetTableOffset)
            throw new FormatException("bplist offset table exceeds payload bounds.");

        var offsets = new long[numObjects];
        for (long i = 0; i < numObjects; i++)
        {
            int pos = (int)(offsetTableOffset + i * offsetIntSize);
            long objOffset = ReadBigEndianInt(data.Slice(pos, offsetIntSize));
            if (objOffset < 8 || objOffset >= offsetTableOffset)
                throw new FormatException($"Invalid bplist object offset: {objOffset}");
            offsets[i] = objOffset;
        }

        return ReadObject(data, offsets, (int)topObject, objectRefSize, 0);
    }

    private static object? ReadObject(ReadOnlySpan<byte> data, long[] offsets, int index, int refSize, int depth)
    {
        if (depth > MaxDepth)
            throw new FormatException("Binary plist nesting depth exceeded.");
        if ((uint)index >= (uint)offsets.Length)
            throw new FormatException("Invalid bplist object reference.");

        int offset = (int)offsets[index];
        if ((uint)offset >= (uint)data.Length)
            throw new FormatException("Binary plist object offset out of bounds.");

        byte marker = data[offset];
        int type = (marker & 0xF0) >> 4;
        int info = marker & 0x0F;

        switch (type)
        {
            case 0x0:
                return info switch
                {
                    0x0 => null,
                    0x8 => false,
                    0x9 => true,
                    _ => null
                };
            case 0x1:
            {
                if (info > 4)
                    throw new FormatException($"Unsupported bplist integer size exponent: {info}");
                int byteCount = 1 << info;
                if (offset + 1 + byteCount > data.Length)
                    throw new FormatException("Binary plist integer out of bounds.");
                return ReadSignedOrUnsignedInt(data.Slice(offset + 1, byteCount));
            }
            case 0x2:
            {
                if (info > 3)
                    throw new FormatException($"Unsupported bplist real size exponent: {info}");
                int byteCount = 1 << info;
                if (offset + 1 + byteCount > data.Length)
                    throw new FormatException("Binary plist real out of bounds.");
                if (byteCount == 4)
                    return (double)BinaryPrimitives.ReadSingleBigEndian(data.Slice(offset + 1, 4));
                if (byteCount == 8)
                    return BinaryPrimitives.ReadDoubleBigEndian(data.Slice(offset + 1, 8));
                throw new NotSupportedException($"Unsupported real size {byteCount}");
            }
            case 0x3:
                if (offset + 9 > data.Length)
                    throw new FormatException("Binary plist date out of bounds.");
                return BinaryPrimitives.ReadDoubleBigEndian(data.Slice(offset + 1, 8));
            case 0x4:
            {
                (int count, int headerLen) = ReadLength(data, offset, info);
                if (count < 0 || count > MaxByteAllocation || offset + headerLen + count > data.Length)
                    throw new FormatException("Binary plist data out of bounds.");
                return data.Slice(offset + headerLen, count).ToArray();
            }
            case 0x5:
            {
                (int count, int headerLen) = ReadLength(data, offset, info);
                if (count < 0 || count > MaxByteAllocation || offset + headerLen + count > data.Length)
                    throw new FormatException("Binary plist ASCII string out of bounds.");
                return Encoding.ASCII.GetString(data.Slice(offset + headerLen, count));
            }
            case 0x6:
            {
                (int count, int headerLen) = ReadLength(data, offset, info);
                if (count < 0 || count > MaxByteAllocation / 2 || (long)offset + headerLen + (long)count * 2 > data.Length)
                    throw new FormatException("Binary plist UTF-16 string out of bounds.");
                return Encoding.BigEndianUnicode.GetString(data.Slice(offset + headerLen, count * 2));
            }
            case 0x8:
            {
                int byteCount = info + 1;
                if (offset + 1 + byteCount > data.Length)
                    throw new FormatException("Binary plist UID out of bounds.");
                return ReadBigEndianInt(data.Slice(offset + 1, byteCount));
            }
            case 0xA:
            {
                (int count, int headerLen) = ReadLength(data, offset, info);
                if (count < 0 || count > MaxObjects || (long)offset + headerLen + (long)count * refSize > data.Length)
                    throw new FormatException("Binary plist array out of bounds.");
                var list = new List<object?>(count);
                int pos = offset + headerLen;
                for (int i = 0; i < count; i++)
                {
                    int objRef = (int)ReadBigEndianInt(data.Slice(pos + i * refSize, refSize));
                    list.Add(ReadObject(data, offsets, objRef, refSize, depth + 1));
                }
                return list;
            }
            case 0xD:
            {
                (int count, int headerLen) = ReadLength(data, offset, info);
                if (count < 0 || count > MaxObjects || (long)offset + headerLen + (long)count * 2 * refSize > data.Length)
                    throw new FormatException("Binary plist dictionary out of bounds.");
                var dict = new Dictionary<string, object?>(count, StringComparer.Ordinal);
                int keysStart = offset + headerLen;
                int valsStart = keysStart + count * refSize;
                for (int i = 0; i < count; i++)
                {
                    int keyRef = (int)ReadBigEndianInt(data.Slice(keysStart + i * refSize, refSize));
                    int valRef = (int)ReadBigEndianInt(data.Slice(valsStart + i * refSize, refSize));
                    string key = ReadObject(data, offsets, keyRef, refSize, depth + 1)?.ToString() ?? "";
                    dict[key] = ReadObject(data, offsets, valRef, refSize, depth + 1);
                }
                return dict;
            }
            default:
                throw new NotSupportedException($"Unsupported bplist marker 0x{marker:X2}");
        }
    }

    private static (int Count, int HeaderLen) ReadLength(ReadOnlySpan<byte> data, int offset, int info)
    {
        if (info != 0x0F)
            return (info, 1);

        if (offset + 2 > data.Length)
            throw new FormatException("Binary plist extended length out of bounds.");

        byte intMarker = data[offset + 1];
        if ((intMarker & 0xF0) != 0x10)
            throw new FormatException($"Invalid bplist extended length marker: 0x{intMarker:X2}");

        int sizeExp = intMarker & 0x0F;
        if (sizeExp > 3)
            throw new FormatException($"Unsupported bplist length integer size exponent: {sizeExp}");

        int byteCount = 1 << sizeExp;
        if (offset + 2 + byteCount > data.Length)
            throw new FormatException("Binary plist extended length bytes out of bounds.");

        long count = ReadBigEndianInt(data.Slice(offset + 2, byteCount));
        if (count < 0 || count > MaxByteAllocation)
            throw new FormatException($"Binary plist length out of range: {count}");

        return ((int)count, 2 + byteCount);
    }

    private static long ReadBigEndianInt(ReadOnlySpan<byte> bytes)
    {
        long result = 0;
        foreach (byte b in bytes)
            result = (result << 8) | b;
        return result;
    }

    private static long ReadSignedOrUnsignedInt(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 8)
            return BinaryPrimitives.ReadInt64BigEndian(bytes);
        if (bytes.Length == 16)
            return BinaryPrimitives.ReadInt64BigEndian(bytes.Slice(8, 8));
        return ReadBigEndianInt(bytes);
    }

    private sealed class PlistNode
    {
        public object Value { get; init; } = "";
        public int[]? ChildRefs { get; set; }
    }

    public static byte[] Serialize(object root)
    {
        var nodes = new List<PlistNode>();
        CollectNode(root, nodes);

        int objectRefSize = nodes.Count < 256 ? 1 : nodes.Count < 65536 ? 2 : 4;
        using var ms = new MemoryStream(1024);
        ms.Write(Magic);

        var offsets = new long[nodes.Count];
        for (int i = 0; i < nodes.Count; i++)
        {
            offsets[i] = ms.Position;
            WriteNode(ms, nodes[i], objectRefSize);
        }

        long offsetTableOffset = ms.Position;
        int offsetIntSize = offsetTableOffset < 256 ? 1 : offsetTableOffset < 65536 ? 2 : 4;
        for (int i = 0; i < offsets.Length; i++)
            WriteBigEndianInt(ms, offsets[i], offsetIntSize);

        Span<byte> trailer = stackalloc byte[32];
        trailer.Clear();
        trailer[6] = (byte)offsetIntSize;
        trailer[7] = (byte)objectRefSize;
        BinaryPrimitives.WriteInt64BigEndian(trailer.Slice(8, 8), nodes.Count);
        BinaryPrimitives.WriteInt64BigEndian(trailer.Slice(16, 8), 0);
        BinaryPrimitives.WriteInt64BigEndian(trailer.Slice(24, 8), offsetTableOffset);
        ms.Write(trailer);

        return ms.ToArray();
    }

    private static int CollectNode(object obj, List<PlistNode> nodes)
    {
        int myIdx = nodes.Count;
        var node = new PlistNode { Value = obj };
        nodes.Add(node);

        if (obj is IDictionary<string, object?> dict)
        {
            int count = dict.Count;
            var refs = new int[count * 2];
            int k = 0;
            foreach (var kvp in dict)
                refs[k++] = CollectNode(kvp.Key, nodes);
            foreach (var kvp in dict)
                refs[k++] = CollectNode(kvp.Value ?? "", nodes);
            node.ChildRefs = refs;
        }
        else if (obj is IList<object?> list)
        {
            var refs = new int[list.Count];
            for (int i = 0; i < list.Count; i++)
                refs[i] = CollectNode(list[i] ?? "", nodes);
            node.ChildRefs = refs;
        }

        return myIdx;
    }

    private static void WriteNode(MemoryStream ms, PlistNode node, int refSize)
    {
        switch (node.Value)
        {
            case bool b:
                ms.WriteByte(b ? (byte)0x09 : (byte)0x08);
                break;
            case int i:
                WritePlistInt(ms, i);
                break;
            case uint u:
                WritePlistInt(ms, u);
                break;
            case long l:
                WritePlistInt(ms, l);
                break;
            case ulong ul:
                WritePlistUInt64(ms, ul);
                break;
            case double d:
            {
                ms.WriteByte(0x23);
                Span<byte> buf = stackalloc byte[8];
                BinaryPrimitives.WriteDoubleBigEndian(buf, d);
                ms.Write(buf);
                break;
            }
            case float f:
            {
                ms.WriteByte(0x22);
                Span<byte> buf = stackalloc byte[4];
                BinaryPrimitives.WriteSingleBigEndian(buf, f);
                ms.Write(buf);
                break;
            }
            case byte[] bytes:
                WriteMarkerAndLength(ms, 0x40, bytes.Length);
                ms.Write(bytes);
                break;
            case string s:
            {
                bool isAscii = true;
                foreach (char c in s)
                {
                    if (c > 0x7F) { isAscii = false; break; }
                }
                if (isAscii)
                {
                    byte[] ascii = Encoding.ASCII.GetBytes(s);
                    WriteMarkerAndLength(ms, 0x50, ascii.Length);
                    ms.Write(ascii);
                }
                else
                {
                    byte[] utf16 = Encoding.BigEndianUnicode.GetBytes(s);
                    WriteMarkerAndLength(ms, 0x60, s.Length);
                    ms.Write(utf16);
                }
                break;
            }
            case IList<object?> list:
            {
                WriteMarkerAndLength(ms, 0xA0, list.Count);
                foreach (int r in node.ChildRefs!)
                    WriteBigEndianInt(ms, r, refSize);
                break;
            }
            case IDictionary<string, object?> dict:
            {
                WriteMarkerAndLength(ms, 0xD0, dict.Count);
                foreach (int r in node.ChildRefs!)
                    WriteBigEndianInt(ms, r, refSize);
                break;
            }
            default:
                throw new NotSupportedException($"Unsupported plist value type: {node.Value.GetType()}");
        }
    }

    private static void WriteMarkerAndLength(MemoryStream ms, byte typeHighNibble, int length)
    {
        if (length < 15)
        {
            ms.WriteByte((byte)(typeHighNibble | length));
        }
        else
        {
            ms.WriteByte((byte)(typeHighNibble | 0x0F));
            WritePlistInt(ms, length);
        }
    }

    private static void WritePlistInt(MemoryStream ms, long value)
    {
        if (value >= 0 && value <= 0xFF)
        {
            ms.WriteByte(0x10);
            ms.WriteByte((byte)value);
        }
        else if (value >= 0 && value <= 0xFFFF)
        {
            ms.WriteByte(0x11);
            Span<byte> b = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(b, (ushort)value);
            ms.Write(b);
        }
        else if (value >= 0 && value <= 0xFFFFFFFFL)
        {
            ms.WriteByte(0x12);
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(b, (uint)value);
            ms.Write(b);
        }
        else
        {
            ms.WriteByte(0x13);
            Span<byte> b = stackalloc byte[8];
            BinaryPrimitives.WriteInt64BigEndian(b, value);
            ms.Write(b);
        }
    }

    private static void WritePlistUInt64(MemoryStream ms, ulong value)
    {
        if (value <= long.MaxValue)
        {
            WritePlistInt(ms, (long)value);
            return;
        }
        ms.WriteByte(0x14);
        Span<byte> b = stackalloc byte[16];
        b.Clear();
        BinaryPrimitives.WriteUInt64BigEndian(b.Slice(8, 8), value);
        ms.Write(b);
    }

    private static void WriteBigEndianInt(MemoryStream ms, long value, int byteSize)
    {
        for (int i = byteSize - 1; i >= 0; i--)
            ms.WriteByte((byte)((value >> (i * 8)) & 0xFF));
    }

    public static string? GetString(Dictionary<string, object?> dict, string key) =>
        dict.TryGetValue(key, out var v) ? v?.ToString() : null;

    public static long? GetInt64(Dictionary<string, object?> dict, string key) =>
        dict.TryGetValue(key, out var v) && v != null ? Convert.ToInt64(v) : null;

    public static byte[]? GetBytes(Dictionary<string, object?> dict, string key) =>
        dict.TryGetValue(key, out var v) ? v as byte[] : null;
}
