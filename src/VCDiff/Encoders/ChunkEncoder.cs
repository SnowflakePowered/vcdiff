using System;
using System.IO;
using VCDiff.Shared;

#if NET5_0 || NET5_0_OR_GREATER
using System.Runtime.CompilerServices;
#endif

namespace VCDiff.Encoders
{
    internal class ChunkEncoder : IDisposable
    {
        private readonly int minBlockSize;

        private BlockHash? dictionary;
        private IWordHashMatcher? wordMatcher;
        private readonly int blockSize;
        private ByteBuffer oldData;
        private WindowEncoder? windowEncoder;
        private RollingHash hasher;
        private bool interleaved;
        private ChecksumFormat checksumFormat;
        private Stream? outputStream;
        private long windowStart;

        /// <summary>
        /// Performs the actual encoding of a chunk of data into the VCDiff format
        /// </summary>
        /// <param name="dictionary">The dictionary hash table</param>
        /// <param name="oldData">The data for the dictionary hash table</param>
        /// <param name="hash">The rolling hash object</param>
        /// <param name="interleaved">Whether to interleave the data or not</param>
        /// <param name="checksumFormat">The format of the checksums for each window.</param>
        /// <param name="minBlockSize">The minimum block size to use. Defaults to 32, and must be a power of 2.
        ///     This value must also be smaller than the block size of the dictionary.</param>
        public ChunkEncoder(BlockHash dictionary, ByteBuffer oldData, 
            RollingHash hash, ChecksumFormat checksumFormat, bool interleaved = false, int minBlockSize = 32)
        {
            this.checksumFormat = checksumFormat;
            this.hasher = hash;
            this.oldData = oldData;
            this.dictionary = dictionary;
            this.minBlockSize = minBlockSize;
            this.interleaved = interleaved;
            this.blockSize = dictionary.blockSize;
        }

        public ChunkEncoder(IWordHashMatcher wordMatcher, int blockSize, ByteBuffer oldData,
            RollingHash hash, ChecksumFormat checksumFormat, bool interleaved, int minBlockSize)
        {
            this.checksumFormat = checksumFormat;
            this.hasher = hash;
            this.oldData = oldData;
            this.wordMatcher = wordMatcher;
            this.blockSize = blockSize;
            this.minBlockSize = minBlockSize;
            this.interleaved = interleaved;
        }

        ~ChunkEncoder()
        {
            Dispose();
        }

        /// <summary>
        /// Encodes the data using the settings from initialization
        /// </summary>
        /// <param name="newData">the target data</param>
        /// <param name="outputStream">the out stream</param>
        public unsafe void EncodeChunk(ByteBuffer newData, Stream outputStream)
        {
            this.outputStream = outputStream;
            windowStart = 0;
            windowEncoder = CreateWindowEncoder(newData);

            oldData.Position = 0;
            newData.Position = 0;

            if (wordMatcher != null)
            {
                EncodeWithWordMatcher(newData);
                return;
            }

            long nextEncode = newData.Position;
            long targetEnd  = newData.Length;
            long startOfLastBlock = targetEnd - this.blockSize;
            long candidatePos = nextEncode;

            // Create the first hash
            ulong hash = hasher.Hash(newData.DangerousGetBytePointerAtCurrentPositionAndIncreaseOffsetAfter(0), this.blockSize);
            byte* newDataPtr = newData.DangerousGetBytePointer();

            // If less than block size exit and then write as an ADD
            while (newData.Length - nextEncode >= this.blockSize)
            {
                //try and encode the copy and add instructions that best match
                var bytesEncoded = EncodeCopyForBestMatch(hash, candidatePos, nextEncode, targetEnd, newDataPtr, newData);

                if (bytesEncoded > 0)
                {
                    nextEncode += bytesEncoded;
                    candidatePos = nextEncode;

                    if (candidatePos > startOfLastBlock)
                        break;

                    newData.Position = candidatePos;
                    //cannot use rolling hash since we skipped so many
                    hash = hasher.Hash(newData.DangerousGetBytePointerAtCurrentPositionAndIncreaseOffsetAfter(this.blockSize), this.blockSize);
                }
                else
                {
                    if (candidatePos + 1 > startOfLastBlock)
                        break;

                    //update hash requires the first byte of the last hash as well as the byte that is first byte pos + blockSize
                    //in order to properly calculate the rolling hash
                    newData.Position = candidatePos;
                    byte peek0 = newData.ReadByte();
                    newData.Position = candidatePos + this.blockSize;
                    byte peek1 = newData.ReadByte();
                    hash = hasher.UpdateHash(hash, peek0, peek1);
                    candidatePos++;
                }
            }

            //Add the rest of the data that was not encoded
            if (nextEncode < newData.Length)
            {
                int len = (int)(newData.Length - nextEncode);
                newData.Position = nextEncode;
                windowEncoder.Add(newData.ReadBytesAsSpan(len));
            }

            //output the final window
            FlushWindow(newData, newData.Length);
        }

        private unsafe void EncodeWithWordMatcher(ByteBuffer newData)
        {
            byte* newDataPtr = newData.DangerousGetBytePointer();
            long targetEnd = newData.Length;
            long nextEncode = 0;
            long candidatePos = 0;

            while (targetEnd - candidatePos >= this.blockSize)
            {
                BlockHash.Match bestMatch = new BlockHash.Match();
                wordMatcher!.FindBestMatch(candidatePos, nextEncode, targetEnd, newDataPtr, ref bestMatch);
                long bytesEncoded = EncodeMatch(ref bestMatch, nextEncode, newData);
                if (bytesEncoded > 0)
                {
                    nextEncode += bytesEncoded;
                    candidatePos = nextEncode;
                }
                else
                {
                    candidatePos++;
                }
            }

            if (nextEncode < targetEnd)
            {
                newData.Position = nextEncode;
                windowEncoder!.Add(newData.ReadBytesAsSpan((int)(targetEnd - nextEncode)));
            }

            FlushWindow(newData, targetEnd);
        }

        private WindowEncoder CreateWindowEncoder(ByteBuffer newData)
        {
            return new WindowEncoder(int.MaxValue - newData.Length, this.checksumFormat, this.interleaved);
        }

        private void FlushWindow(ByteBuffer newData, long windowEnd)
        {
            newData.Position = windowStart;
            var windowBytes = newData.ReadBytesAsSpan((int)(windowEnd - windowStart));

            windowEncoder!.Checksum = this.checksumFormat switch
            {
                ChecksumFormat.SDCH => Checksum.ComputeGoogleAdler32(windowBytes),
                ChecksumFormat.Xdelta3 => Checksum.ComputeXdelta3Adler32(windowBytes),
                _ => 0
            };

            windowEncoder.Output(outputStream!);
            windowEncoder.Dispose();
            windowEncoder = null;
            windowStart = windowEnd;
        }

        //currently does not support looking in target
        //only the dictionary
#if NET5_0 || NET5_0_OR_GREATER
        [SkipLocalsInit]
#endif
        private unsafe long EncodeCopyForBestMatch(ulong hash, long candidateStart, long unencodedStart, long unencodedSize, byte* newDataPtr, ByteBuffer newData)
        {
            BlockHash.Match bestMatch = new BlockHash.Match();

            dictionary!.FindBestMatch(hash, candidateStart, unencodedStart, unencodedSize, newDataPtr, newData, ref bestMatch);
            return EncodeMatch(ref bestMatch, unencodedStart, newData);
        }

        private long EncodeMatch(ref BlockHash.Match bestMatch, long unencodedStart, ByteBuffer newData)
        {
            if (bestMatch.size < minBlockSize)
            {
                return 0;
            }

            if (!windowEncoder!.CanCopy(bestMatch.sOffset, bestMatch.size))
            {
                FlushWindow(newData, unencodedStart);
                windowEncoder = CreateWindowEncoder(newData);
            }

            if (bestMatch.tOffset > 0)
            {
                newData.Position = unencodedStart;
                windowEncoder.Add(newData.ReadBytesAsSpan((int)bestMatch.tOffset));
            }

            windowEncoder.Copy(bestMatch.sOffset, (int)bestMatch.size);

            return bestMatch.size + bestMatch.tOffset;
        }

        public void Dispose()
        {
            dictionary?.Dispose();
            wordMatcher?.Dispose();
            windowEncoder?.Dispose();
            GC.SuppressFinalize(this);
        }
    }
}