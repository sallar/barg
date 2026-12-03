using System.Buffers.Binary;
using System.IO.Compression;

namespace BargCore;

/// A minimal ZIP writer: what an EPUB container needs (stored or deflated entries, no extra fields).
/// System.IO.Compression's archive can't promise `mimetype` comes first, stored, with no extras.
sealed class ZipWriter
{
    readonly MemoryStream data = new();
    readonly MemoryStream centralDirectory = new();
    int count;

    public void Add(string name, byte[] contents, bool compress = true)
    {
        uint crc = Crc32.Update(Crc32.Start, contents) ^ Crc32.Start;
        var deflated = compress ? Deflate(contents) : null;
        var body = deflated ?? contents;
        ushort method = (ushort)(deflated is null ? 0 : 8);
        var nameBytes = System.Text.Encoding.UTF8.GetBytes(name);
        uint offset = (uint)data.Length;
        // 1980-01-01 00:00, as Python's ZipInfo defaults to.
        const ushort time = 0, date = (0 << 9) | (1 << 5) | 1;

        var local = new Writer(data);
        local.U32(0x0403_4B50); local.U16(20); local.U16(0x0800); local.U16(method);
        local.U16(time); local.U16(date); local.U32(crc);
        local.U32((uint)body.Length); local.U32((uint)contents.Length);
        local.U16((ushort)nameBytes.Length); local.U16(0);
        data.Write(nameBytes); data.Write(body);

        var central = new Writer(centralDirectory);
        central.U32(0x0201_4B50); central.U16(20); central.U16(20); central.U16(0x0800);
        central.U16(method); central.U16(time); central.U16(date); central.U32(crc);
        central.U32((uint)body.Length); central.U32((uint)contents.Length);
        central.U16((ushort)nameBytes.Length); central.U16(0); central.U16(0);
        central.U16(0); central.U16(0); central.U32(0); central.U32(offset);
        centralDirectory.Write(nameBytes);
        count++;
    }

    public byte[] Finished()
    {
        using var output = new MemoryStream();
        data.Position = 0; data.CopyTo(output);
        centralDirectory.Position = 0; centralDirectory.CopyTo(output);
        var end = new Writer(output);
        end.U32(0x0605_4B50); end.U16(0); end.U16(0);
        end.U16((ushort)count); end.U16((ushort)count);
        end.U32((uint)centralDirectory.Length); end.U32((uint)data.Length); end.U16(0);
        return output.ToArray();
    }

    /// Raw DEFLATE, or null if it doesn't shrink.
    static byte[]? Deflate(byte[] input)
    {
        if (input.Length == 0) return null;
        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true)) deflate.Write(input);
        return output.Length < input.Length ? output.ToArray() : null;
    }

    readonly struct Writer(Stream stream)
    {
        public void U16(ushort value) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, value); stream.Write(b); }
        public void U32(uint value) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, value); stream.Write(b); }
    }
}

/// CRC-32 (IEEE), for ZIP entries and PNG chunks. Start with `Start`, finish by XOR with `Start`.
static class Crc32
{
    public const uint Start = 0xFFFF_FFFF;

    static readonly uint[] Table = Enumerable.Range(0, 256).Select(n =>
    {
        uint c = (uint)n;
        for (int k = 0; k < 8; k++) c = (c & 1) == 1 ? 0xEDB8_8320 ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    public static uint Update(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var b in data) crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }
}
