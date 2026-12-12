using System.Buffers.Binary;
using System.IO;
using OpusSharp.Core;
using Xunit;

namespace Pim.Client.App.Tests;

internal static class OpusRecordingProbe
{
    internal sealed record Decoded(short[] Samples, int PreSkip, long Granule, int Pages, int Serial);

    internal static Decoded Decode(byte[] bytes)
    {
        using var packet = new MemoryStream();
        using var decoder = new OpusDecoder(16_000, 1);
        var pcm = new List<short>();
        var frame = new short[1_920];
        var cursor = 0;
        var sequence = 0;
        var serial = 0;
        var packets = 0;
        var preSkip = 0;
        long granule = 0;
        while (cursor < bytes.Length)
        {
            var page = bytes.AsSpan(cursor);
            Assert.True(page.Length >= 27 && page[..4].SequenceEqual("OggS"u8));
            Assert.Equal(0, page[4]);
            var flags = page[5];
            Assert.Equal(sequence == 0, (flags & 2) != 0);
            Assert.Equal(packet.Length != 0, (flags & 1) != 0);
            var pageSerial = BinaryPrimitives.ReadInt32LittleEndian(page[14..]);
            if (sequence == 0) serial = pageSerial;
            Assert.Equal(serial, pageSerial);
            Assert.Equal(sequence++, BinaryPrimitives.ReadInt32LittleEndian(page[18..]));
            var lacing = page.Slice(27, page[26]).ToArray();
            var header = 27 + lacing.Length;
            var length = header + lacing.Sum(value => (int)value);
            page = page[..length];
            uint crc = 0;
            for (var index = 0; index < page.Length; index++)
            {
                crc ^= (uint)(index is >= 22 and < 26 ? 0 : page[index]) << 24;
                for (var bit = 0; bit < 8; bit++)
                {
                    crc = (crc << 1) ^ ((crc & 0x80000000) == 0 ? 0u : 0x04c11db7u);
                }
            }
            Assert.Equal(BinaryPrimitives.ReadUInt32LittleEndian(page[22..]), crc);
            granule = BinaryPrimitives.ReadInt64LittleEndian(page[6..]);
            var payload = header;
            foreach (var size in lacing)
            {
                packet.Write(page.Slice(payload, size));
                payload += size;
                if (size == 255) continue;
                var data = packet.ToArray();
                packet.SetLength(0);
                switch (packets++)
                {
                    case 0:
                        Assert.True(data.AsSpan(0, 8).SequenceEqual("OpusHead"u8));
                        Assert.Equal(1, data[9]);
                        Assert.Equal(16_000, BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(12)));
                        preSkip = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(10));
                        break;
                    case 1:
                        Assert.True(data.AsSpan(0, 8).SequenceEqual("OpusTags"u8));
                        break;
                    default:
                        var samples = decoder.Decode(data, data.Length, frame, frame.Length, false);
                        Assert.InRange(samples, 1, frame.Length);
                        pcm.AddRange(frame.AsSpan(0, samples).ToArray());
                        break;
                }
            }
            cursor += length;
            Assert.Equal(cursor == bytes.Length, (flags & 4) != 0);
        }
        Assert.Equal(0L, packet.Length);
        Assert.True(granule > preSkip && granule <= pcm.Count * 3L);
        Assert.Equal(0L, (granule - preSkip) % 3);
        return new(pcm.Skip(preSkip / 3).Take(checked((int)((granule - preSkip) / 3))).ToArray(),
            preSkip, granule, sequence, serial);
    }
}
