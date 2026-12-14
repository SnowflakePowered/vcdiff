// SPDX-License-Identifier: Apache-2.0
// Adapted from DeltaSharp. Copyright (c) 2024 Israel Lot.
using System;
using System.Runtime.CompilerServices;
using VCDiff.Shared;
#if NET8_0_OR_GREATER
using System.Numerics;
using System.Runtime.Intrinsics;
#endif

namespace VCDiff.Encoders
{
    internal interface IWordBlock
    {
        int Size { get; }
        unsafe ulong Seed(byte* block);
    }

    internal readonly struct WordBlock8 : IWordBlock, IEquatable<WordBlock8>
    {
        public int Size => 8;

        public bool Equals(WordBlock8 other) => true;

        public override bool Equals(object? obj) => obj is WordBlock8;

        public override int GetHashCode() => 8;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public unsafe ulong Seed(byte* block) => Unsafe.ReadUnaligned<ulong>(block);
    }

    internal readonly struct WordBlock16 : IWordBlock, IEquatable<WordBlock16>
    {
        public int Size => 16;

        public bool Equals(WordBlock16 other) => true;

        public override bool Equals(object? obj) => obj is WordBlock16;

        public override int GetHashCode() => 16;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public unsafe ulong Seed(byte* block) => Fold(Unsafe.ReadUnaligned<ulong>(block), block + 8);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static unsafe ulong Fold(ulong seed, byte* nextWord)
            => unchecked(seed * 0x9E3779B97F4A7C15UL + Unsafe.ReadUnaligned<ulong>(nextWord));
    }

    internal readonly struct WordBlock32 : IWordBlock, IEquatable<WordBlock32>
    {
        public int Size => 32;

        public bool Equals(WordBlock32 other) => true;

        public override bool Equals(object? obj) => obj is WordBlock32;

        public override int GetHashCode() => 32;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public unsafe ulong Seed(byte* block)
        {
            ulong seed = default(WordBlock16).Seed(block);
            seed = WordBlock16.Fold(seed, block + 16);
            return WordBlock16.Fold(seed, block + 24);
        }
    }

    internal interface IWordHashMatcher : IDisposable
    {
        unsafe void FindBestMatch(long candidateStart, long targetStart, long targetEnd, byte* target, ref BlockHash.Match match);
    }

    internal static class WordHashMatcher
    {
        public static int CandidateLimit(int blockSize) => blockSize >= 32 ? 32 : 32 * (32 / blockSize);

        public static bool Supports(int blockSize) => blockSize == 8 || blockSize == 16 || blockSize == 32;

        public static IWordHashMatcher Create(ByteBuffer source, int blockSize)
            => blockSize switch
            {
                8 => new WordHashMatcher<WordBlock8>(source),
                16 => new WordHashMatcher<WordBlock16>(source),
                32 => new WordHashMatcher<WordBlock32>(source),
                _ => throw new ArgumentOutOfRangeException(nameof(blockSize))
            };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe long MatchForward(byte* x, byte* y, long length)
        {
            long i = 0;
#if NET8_0_OR_GREATER
            if (Vector128.IsHardwareAccelerated)
            {
                for (; i + 16 <= length; i += 16)
                {
                    uint mask = Vector128.Equals(Vector128.Load(x + i), Vector128.Load(y + i)).ExtractMostSignificantBits();
                    if (mask != 0xFFFF)
                    {
                        return i + BitOperations.TrailingZeroCount(~mask);
                    }
                }
            }
#endif
            for (; i + 8 <= length; i += 8)
            {
                if (Unsafe.ReadUnaligned<ulong>(x + i) != Unsafe.ReadUnaligned<ulong>(y + i))
                {
                    break;
                }
            }
            while (i < length && x[i] == y[i])
            {
                i++;
            }
            return i;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe long MatchBackward(byte* xEnd, byte* yEnd, long length)
        {
            long i = 0;
#if NET8_0_OR_GREATER
            if (Vector128.IsHardwareAccelerated)
            {
                for (; i + 16 <= length; i += 16)
                {
                    uint mask = Vector128.Equals(Vector128.Load(xEnd - i - 16), Vector128.Load(yEnd - i - 16)).ExtractMostSignificantBits();
                    if (mask != 0xFFFF)
                    {
                        return i + BitOperations.LeadingZeroCount(~mask << 16);
                    }
                }
            }
#endif
            for (; i + 8 <= length; i += 8)
            {
                if (Unsafe.ReadUnaligned<ulong>(xEnd - i - 8) != Unsafe.ReadUnaligned<ulong>(yEnd - i - 8))
                {
                    break;
                }
            }
            while (i < length && xEnd[-1 - i] == yEnd[-1 - i])
            {
                i++;
            }
            return i;
        }
    }

    internal sealed unsafe class WordHashMatcher<TBlock> : IWordHashMatcher
        where TBlock : struct, IWordBlock
    {
        private readonly byte* source;
        private readonly long sourceLength;
        private readonly ulong bucketMask;
        private readonly uint* heads;
        private readonly uint* links;
        private readonly NativeAllocation<uint> index;
        private bool disposed;

        public WordHashMatcher(ByteBuffer dictionary)
        {
            int blockSize = default(TBlock).Size;
            source = dictionary.DangerousGetBytePointer();
            sourceLength = dictionary.Length;
            long blocks = sourceLength / blockSize;
            if (blocks >= uint.MaxValue)
            {
                throw new ArgumentOutOfRangeException(nameof(dictionary), "The source has too many blocks for the block size.");
            }

            long buckets = 256;
            while (buckets < blocks * 2)
            {
                buckets <<= 1;
            }
            bucketMask = (ulong)(buckets - 1);

            index = new NativeAllocation<uint>(buckets + blocks);
            heads = index.Pointer;
            links = index.Pointer + buckets;
            for (long cleared = 0; cleared < buckets; cleared += int.MaxValue / sizeof(uint))
            {
                long count = Math.Min(buckets - cleared, int.MaxValue / sizeof(uint));
                new Span<uint>(heads + cleared, (int)count).Clear();
            }

            for (long block = blocks - 1; block >= 0; block--)
            {
                ulong bucket = Bucket(source + block * blockSize);
                links[block] = heads[bucket];
                heads[bucket] = (uint)(block + 1);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ulong Bucket(byte* block)
        {
            unchecked
            {
                ulong hash = default(TBlock).Seed(block);
                hash ^= hash >> 30;
                hash *= 0xBF58476D1CE4E5B9UL;
                hash ^= hash >> 27;
                hash *= 0x94D049BB133111EBUL;
                hash ^= hash >> 31;
                return hash & bucketMask;
            }
        }

        public void FindBestMatch(long candidateStart, long targetStart, long targetEnd, byte* target, ref BlockHash.Match match)
        {
            int blockSize = default(TBlock).Size;
            byte* probe = target + candidateStart;
            byte firstByte = *probe;
            long forwardLimit = targetEnd - candidateStart;
            long backwardLimit = candidateStart - targetStart;
            int remaining = WordHashMatcher.CandidateLimit(blockSize);

            for (uint entry = heads[Bucket(probe)]; entry != 0 && remaining-- > 0; entry = links[entry - 1])
            {
                long offset = (long)(entry - 1) * blockSize;
                if (source[offset] != firstByte)
                {
                    continue;
                }

                long right = WordHashMatcher.MatchForward(probe, source + offset, Math.Min(forwardLimit, sourceLength - offset));
                long left = 0;
                if (backwardLimit > 0 && offset > 0 && probe[-1] == source[offset - 1])
                {
                    left = WordHashMatcher.MatchBackward(probe, source + offset, Math.Min(backwardLimit, offset));
                }

                match.ReplaceIfBetterMatch(left + right, offset - left, backwardLimit - left);
                if (match.size == targetEnd - targetStart)
                {
                    break;
                }
            }
        }

        public void Dispose()
        {
            if (!disposed)
            {
                index.Dispose();
                disposed = true;
            }
            GC.SuppressFinalize(this);
        }

        ~WordHashMatcher()
        {
            Dispose();
        }
    }
}
