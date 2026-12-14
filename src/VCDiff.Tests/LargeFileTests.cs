using System;
using System.Collections.Generic;
using System.IO;
using VCDiff.Decoders;
using VCDiff.Encoders;
using VCDiff.Includes;
using VCDiff.Shared;
using Xunit;

namespace VCDiff.Tests
{
    public sealed class LargeFactAttribute : FactAttribute
    {
        public LargeFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("VCDIFF_LARGE_TESTS") != "1")
            {
                Skip = "Set VCDIFF_LARGE_TESTS=1 to run tests that need more than 10 GB of memory.";
            }
        }
    }

    internal sealed class SyntheticStream : Stream
    {
        private readonly long length;
        private long position;

        public SyntheticStream(long length)
        {
            this.length = length;
        }

        public static byte ByteAt(long position)
        {
            ulong z = (ulong)(position >> 3) + 0x9E3779B97F4A7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            z ^= z >> 31;
            return (byte)(z >> (int)((position & 7) * 8));
        }

        public static byte[] Slice(long start, int count)
        {
            var bytes = new byte[count];
            for (int i = 0; i < count; i++)
            {
                bytes[i] = ByteAt(start + i);
            }
            return bytes;
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;

        public override long Position
        {
            get => position;
            set => position = value;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int toRead = (int)Math.Max(0, Math.Min(count, length - position));
            for (int i = 0; i < toRead; i++)
            {
                buffer[offset + i] = ByteAt(position + i);
            }
            position += toRead;
            return toRead;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => position + offset,
                _ => length + offset
            };
            return position;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    public class LargeFileTests
    {
        private const byte CopySelfSizeInSizesSection = 19;
        private const byte VcdSource = 0x01;

        private static void WriteVarint(List<byte> output, long value)
        {
            var groups = new Stack<byte>();
            groups.Push((byte)(value & 0x7F));
            value >>= 7;
            while (value > 0)
            {
                groups.Push((byte)((value & 0x7F) | 0x80));
                value >>= 7;
            }
            output.AddRange(groups);
        }

        private static byte[] SingleCopyDelta(long segmentLength, long segmentPosition, long address, int size)
        {
            var body = new List<byte>();
            WriteVarint(body, size);
            body.Add(0x00);
            WriteVarint(body, 0);

            var instructions = new List<byte> { CopySelfSizeInSizesSection };
            WriteVarint(instructions, size);
            var addresses = new List<byte>();
            WriteVarint(addresses, address);

            WriteVarint(body, instructions.Count);
            WriteVarint(body, addresses.Count);
            body.AddRange(instructions);
            body.AddRange(addresses);

            var delta = new List<byte> { 0xD6, 0xC3, 0xC4, 0x00, 0x00, VcdSource };
            WriteVarint(delta, segmentLength);
            WriteVarint(delta, segmentPosition);
            WriteVarint(delta, body.Count);
            delta.AddRange(body);
            return delta.ToArray();
        }

        private static (VCDiffResult result, long written, byte[] output) Decode(Stream source, byte[] delta)
        {
            using var output = new MemoryStream();
            using var decoder = new VcDecoder(source, new MemoryStream(delta), output);
            var result = decoder.Decode(out long written);
            return (result, written, output.ToArray());
        }

        [Fact]
        public void DecodesCopyFromSourceSegmentBeyond4GB()
        {
            const long sourceLength = 5L * 1024 * 1024 * 1024;
            const long segmentPosition = 4L * 1024 * 1024 * 1024 + 12345;
            const int size = 100;

            var delta = SingleCopyDelta(size, segmentPosition, 0, size);
            var (result, written, output) = Decode(new SyntheticStream(sourceLength), delta);

            Assert.Equal(VCDiffResult.SUCCESS, result);
            Assert.Equal(size, written);
            Assert.Equal(SyntheticStream.Slice(segmentPosition, size), output);
        }

        [Fact]
        public void DecodesCopyAddressWhoseLow32BitsAreAllOnes()
        {
            const long sourceLength = 9L * 1024 * 1024 * 1024;
            const long address = 0x1_FFFF_FFFFL;
            const int size = 100;

            var delta = SingleCopyDelta(sourceLength, 0, address, size);
            var (result, written, output) = Decode(new SyntheticStream(sourceLength), delta);

            Assert.Equal(VCDiffResult.SUCCESS, result);
            Assert.Equal(size, written);
            Assert.Equal(SyntheticStream.Slice(address, size), output);
        }

        [Fact]
        public void CopyAddressBeyondSourceSegmentReportsError()
        {
            const long sourceLength = 9L * 1024 * 1024 * 1024;

            var delta = SingleCopyDelta(5L * 1024 * 1024 * 1024, 0, 0x1_FFFF_FFFFL, 100);
            var (result, written, _) = Decode(new SyntheticStream(sourceLength), delta);

            Assert.Equal(VCDiffResult.ERROR, result);
            Assert.Equal(0, written);
        }

        [Fact]
        public void OverflowingSourceSegmentVarintReportsError()
        {
            var delta = new List<byte> { 0xD6, 0xC3, 0xC4, 0x00, 0x00, VcdSource };
            for (int i = 0; i < 10; i++)
            {
                delta.Add(0xFF);
            }
            delta.Add(0x7F);

            var (result, written, _) = Decode(new SyntheticStream(1024), delta.ToArray());

            Assert.Equal(VCDiffResult.ERROR, result);
            Assert.Equal(0, written);
        }

        [LargeFact]
        public void EncodesAndDecodesCopiesFromBeyond2GB()
        {
            const long sourceLength = (1L << 31) + (64L << 20);
            const int pieceSize = 1 << 20;
            long[] pieceOffsets = { (1L << 31) + 1000, 100, (1L << 31) + (50L << 20) };

            using var target = new MemoryStream();
            var noise = new byte[4096];
            new Random(7).NextBytes(noise);
            foreach (var offset in pieceOffsets)
            {
                var piece = SyntheticStream.Slice(offset, pieceSize);
                target.Write(piece, 0, piece.Length);
                target.Write(noise, 0, noise.Length);
            }
            var expected = target.ToArray();

            using var delta = new MemoryStream();
            using (var encoder = new VcEncoder(new SyntheticStream(sourceLength), new MemoryStream(expected), delta, maxBufferSize: 4, blockSize: 32))
            {
                Assert.Equal(VCDiffResult.SUCCESS, encoder.Encode(checksumFormat: ChecksumFormat.Xdelta3));
            }

            Assert.True(delta.Length < 64 * 1024, $"Delta was {delta.Length} bytes; copies from beyond 2 GB were not found.");

            var (result, written, output) = Decode(new SyntheticStream(sourceLength), delta.ToArray());
            Assert.Equal(VCDiffResult.SUCCESS, result);
            Assert.Equal(expected.Length, written);
            Assert.Equal(expected, output);
        }
    }
}
