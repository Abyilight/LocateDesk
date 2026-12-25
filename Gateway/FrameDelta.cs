using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;

namespace LocateDesk;

// Per-viewer, ordered WebSocket transport only. Encode *after* dropping stale
// pictures: references are to the last transmitted JPEG, not the last ACK.
// This works in the compressed domain without decoding or recompressing text.
internal sealed class FrameDelta
{
    private const int Limit = 512 * 1024;
    private const int MinRun = 16;
    private readonly int[] _index = new int[1 << 14];
    private byte[]? _previous;
    private uint? _stamp;

    public void Reset()
    {
        _previous = null;
        _stamp = null;
    }

    public byte[] Encode(byte[] jpeg)
    {
        var source = _previous;
        var stamp = _stamp;
        _previous = jpeg.Length is >= 4096 and <= Limit ? jpeg : null;
        _stamp = null;
        if (_previous == null || source == null) return jpeg;

        // Never expand a small packet or pay for a patch saving under 12.5%.
        var budget = jpeg.Length * 7 / 8;
        var buffer = ArrayPool<byte>.Shared.Rent(budget);
        try
        {
            var patch = buffer.AsSpan(0, budget);
            int length = WriteRuns(source, jpeg, patch);
            if (length == 0) return jpeg;
            "LDD1"u8.CopyTo(patch);
            BinaryPrimitives.WriteUInt32LittleEndian(patch[4..], stamp ?? Stamp(source));
            BinaryPrimitives.WriteInt32LittleEndian(patch[8..], jpeg.Length);
            _stamp = Stamp(jpeg);
            BinaryPrimitives.WriteUInt32LittleEndian(patch[12..], _stamp.Value);
            return patch[..length].ToArray();
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    // A local edit can shift everything below it by a few Huffman bits.
    // Look for the bit pattern 100000 at any alignment in each four bytes,
    // then index the 32 bits starting there. Always verify the actual bytes:
    // a new Huffman table, JPEG stuffing or a collision just ends the run.
    private static int Anchor(ReadOnlySpan<byte> bytes, out int slot)
    {
        var word = BinaryPrimitives.ReadUInt64BigEndian(bytes);
        var following = word << 1 | word << 2;
        following |= following << 2 | word << 5;
        int bit = BitOperations.LeadingZeroCount(word & ~following);
        uint key = (uint)((word << bit) >> 32);
        slot = (int)(unchecked(key * 0x9e3779b9u) >> 18);
        return bit;
    }

    // Little-endian run header: positive = literal bytes, negative = copy
    // that many bytes from the following bit offset (MSB first) in source.
    private int WriteRuns(ReadOnlySpan<byte> source, ReadOnlySpan<byte> jpeg, Span<byte> patch)
    {
        Array.Clear(_index);
        for (int at = 0; at <= source.Length - 8; at += 4)
        {
            var bit = Anchor(source[at..], out int slot);
            if (bit < 32) _index[slot] = at * 8 + bit;
        }

        int written = 16, literal = 0;
        for (int at = 0; at <= jpeg.Length - 8; at += 4)
        {
            int bit = Anchor(jpeg[at..], out int slot);
            int offset = _index[slot] - bit;
            if (bit >= 32 || offset < 0) continue;
            int start = offset >> 3, shift = offset & 7;
            int count = 0, back = 0;
            if (shift == 0)
            {
                count = jpeg[at..].CommonPrefixLength(source[start..]);
                if (count < 4) continue;
                while (back < start && back < at - literal && jpeg[at - back - 1] == source[start - back - 1]) back++;
            }
            else
            {
                int max = Math.Min(jpeg.Length - at, source.Length - start - 1);
                while (count < max && jpeg[at + count] == Shift(source, start + count, shift)) count++;
                if (count < 4) continue;
                while (back < start && back < at - literal && jpeg[at - back - 1] == Shift(source, start - back - 1, shift)) back++;
            }
            if (count + back < MinRun) continue;
            if (!Literal(patch, ref written, jpeg[literal..(at - back)]) || written + 8 > patch.Length) return 0;
            BinaryPrimitives.WriteInt32LittleEndian(patch[written..], -(count + back));
            BinaryPrimitives.WriteInt32LittleEndian(patch[(written + 4)..], offset - back * 8);
            written += 8;
            literal = at + count;
            at = literal - 4;
        }
        return Literal(patch, ref written, jpeg[literal..]) ? written : 0;
    }

    private static byte Shift(ReadOnlySpan<byte> data, int pos, int shift) =>
        (byte)((data[pos] << shift) | (data[pos + 1] >> (8 - shift)));

    private static bool Literal(Span<byte> patch, ref int written, ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return true;
        if (written + 4 + data.Length > patch.Length) return false;
        BinaryPrimitives.WriteInt32LittleEndian(patch[written..], data.Length);
        data.CopyTo(patch[(written + 4)..]);
        written += 4 + data.Length;
        return true;
    }

    // Fast consistency check for the previous and reconstructed frames.
    private static uint Stamp(ReadOnlySpan<byte> bytes)
    {
        uint value = 2166136261u;
        foreach (byte b in bytes) value = unchecked((value ^ b) * 16777619u);
        return value;
    }
}
