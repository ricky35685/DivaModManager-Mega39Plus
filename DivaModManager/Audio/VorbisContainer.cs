using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Threading;

namespace DivaModManager.Audio
{
    // Validate a single Ogg logical stream before giving it to NVorbis.
    // In particular, an interrupted download can still have a perfectly
    // readable identification page, but no comment/setup or final page.
    internal static class VorbisContainer
    {
        private static readonly uint[] CrcTable = BuildTable();

        internal static void Validate(Stream source, CancellationToken token)
        {
            const int header = 27;
            var buffer = ArrayPool<byte>.Shared.Rent(header + 255 + 255 * 255);
            try
            {
                uint serial = 0;
                uint page = 0;
                long packets = 0;
                long lastGranule = 0;
                var continuation = false;
                var last = false;
                while (source.Position < source.Length)
                {
                    token.ThrowIfCancellationRequested();
                    ReadExactly(source, buffer, 0, header);
                    var id = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(14));
                    var flags = buffer[5];
                    if (last || BinaryPrimitives.ReadUInt32LittleEndian(buffer) != 0x5367674f ||
                        buffer[4] != 0 || (flags & ~7) != 0 ||
                        ((flags & 2) != 0) != (page == 0) || ((flags & 1) != 0) != continuation ||
                        (page != 0 && serial != id) || BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(18)) != page)
                        throw new InvalidDataException("Ogg 页不连续或不是单路音频。");
                    serial = id;
                    page++;
                    var segments = buffer[26];
                    ReadExactly(source, buffer, header, segments);
                    var position = header + segments;
                    var length = position;
                    for (var n = header; n < position; n++)
                        length += buffer[n];
                    ReadExactly(source, buffer, position, length - position);
                    var expected = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(22));
                    buffer.AsSpan(22, 4).Clear();
                    if (Checksum(buffer.AsSpan(0, length)) != expected)
                        throw new InvalidDataException($"Ogg 第 {page} 页校验失败。请用同版本原文件核对这一音轨。");

                    for (int n = 0; n < segments; n++)
                    {
                        var size = buffer[header + n];
                        if (!continuation && packets < 3 &&
                            (size < 7 || buffer[position] != 1 + 2 * packets ||
                            !buffer.AsSpan(position + 1, 6).SequenceEqual(Signature)))
                            throw new InvalidDataException("缺少 Vorbis 音频头或编码不支持。");
                        continuation = size == 255;
                        if (!continuation)
                            packets++;
                        position += size;
                    }
                    last = (flags & 4) != 0;
                    var granule = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(6));
                    if (granule >= 0)
                    {
                        if (granule < lastGranule)
                            throw new InvalidDataException("Ogg 页时间不连续。");
                        lastGranule = granule;
                    }
                }
                if (!last || continuation || packets < 4)
                    throw new InvalidDataException("Ogg 音频缺少结尾或未下载完整。");
                source.Position = 0;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
        }

        private static readonly byte[] Signature = System.Text.Encoding.ASCII.GetBytes("vorbis");

        private static void ReadExactly(Stream stream, byte[] data, int offset, int length)
        {
            while (length > 0)
            {
                var n = stream.Read(data, offset, length);
                if (n <= 0)
                    throw new InvalidDataException("Ogg 文件被截断。");
                offset += n;
                length -= n;
            }
        }

        // RFC 3533 §6.1 uses the non-reflected Ogg page CRC with zero init.
        // Process eight bytes per iteration when checking an entire library.
        private static uint Checksum(ReadOnlySpan<byte> page)
        {
            uint crc = 0;
            var t = CrcTable;
            while (page.Length >= 8)
            {
                var a = crc ^ BinaryPrimitives.ReadUInt32BigEndian(page);
                crc = t[1792 + (a >> 24)] ^ t[1536 + (byte)(a >> 16)] ^
                      t[1280 + (byte)(a >> 8)] ^ t[1024 + (byte)a] ^
                      t[768 + page[4]] ^ t[512 + page[5]] ^ t[256 + page[6]] ^ t[page[7]];
                page = page[8..];
            }
            foreach (var value in page)
                crc = (crc << 8) ^ t[(crc >> 24) ^ value];
            return crc;
        }

        private static uint[] BuildTable()
        {
            var table = new uint[8 * 256];
            for (uint i = 0; i < 256; i++)
            {
                var value = i << 24;
                for (var bit = 0; bit < 8; bit++)
                    value = (value << 1) ^ ((value & 0x80000000) != 0 ? 0x04c11db7u : 0u);
                table[i] = value;
            }
            for (int i = 256; i < table.Length; i++)
            {
                var previous = table[i - 256];
                table[i] = (previous << 8) ^ table[previous >> 24];
            }
            return table;
        }
    }
}
