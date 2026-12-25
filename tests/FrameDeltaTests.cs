using System.Buffers.Binary;
using LocateDesk;

internal static class FrameDeltaTests
{
    public static void Run()
    {
        // Opaque, incompressible payload with JPEG markers. Shifting a large
        // range simulates changed Huffman code lengths below an edited cell.
        var random = new Random(377);
        byte[] Sample(int length)
        {
            var data = new byte[length];
            random.NextBytes(data);
            data[0] = data[^2] = 255;
            data[1] = 216;
            data[^1] = 217;
            return data;
        }
        var delta = new FrameDelta();
        var previous = Sample(40000);
        if (delta.Encode(previous) != previous) throw new Exception("Initial image must be a key frame");
        for (int shift = 0; shift < 8; shift++)
        {
            var current = Sample(previous.Length + 21);
            for (int i = 48; i < previous.Length - 48; i++)
                current[i + 21] = (byte)(previous[i] << shift | previous[i + 1] >> (8 - shift));
            var patch = delta.Encode(current);
            if (patch.Length > current.Length / 8 || !patch.AsSpan().StartsWith("LDD1"u8) ||
                !Decode(previous, patch).AsSpan().SequenceEqual(current))
                throw new Exception("Display delta was not compact and lossless at bit shift " + shift);
            previous = current;
        }
        delta.Reset();
        if (delta.Encode(previous) != previous) throw new Exception("Reused a stale display reference");
        var noise = Sample(50000);
        if (delta.Encode(noise) != noise) throw new Exception("Expanded an unrelated frame");
        foreach (int size in new[] { 1000, 4095, 524289 })
        {
            var data = Sample(size);
            if (delta.Encode(data) != data || delta.Encode(data) != data) throw new Exception("Exceeded delta size bounds");
        }
        Console.WriteLine("PASS: lossless bit-aligned display patches, key frames, reset and bounded fallback.");
    }

    // Deliberately simple, independent decoder (one bit at a time).
    private static byte[] Decode(byte[] previous, byte[] packet)
    {
        int Read(int pos) => BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(pos));
        byte[] result = new byte[Read(8)];
        int dest = 0, pos = 16;
        while (pos < packet.Length)
        {
            int run = Read(pos);
            pos += 4;
            if (run > 0)
            {
                Array.Copy(packet, pos, result, dest, run);
                dest += run;
                pos += run;
                continue;
            }
            int from = Read(pos);
            pos += 4;
            for (int i = 0; i < -run * 8; i++, from++)
                result[dest + i / 8] |= (byte)(((previous[from / 8] >> (7 - from % 8)) & 1) << (7 - i % 8));
            dest -= run;
        }
        if (dest != result.Length) throw new Exception("Display patch did not finish on a frame boundary");
        return result;
    }
}
