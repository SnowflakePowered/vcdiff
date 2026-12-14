using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using VCDiff.Includes;
using VCDiff.Shared;

namespace VCDiff.Decoders
{
    internal class BodyDecoder<TWindowDecoderByteBuffer, TSourceBuffer, TDeltaBuffer> : IDisposable 
        where TWindowDecoderByteBuffer : IByteBuffer
        where TSourceBuffer : IByteBuffer
        where TDeltaBuffer : IByteBuffer
    {
        private WindowDecoder<TWindowDecoderByteBuffer> window;
        private Stream outputStream;
        private TSourceBuffer source;
        private TDeltaBuffer delta;
        private AddressCache addressCache;
        private MemoryStream targetData;
        private byte[] target;
        private CustomCodeTableDecoder? customTable;
        private readonly bool disableChecksums;

        //the total bytes decoded
        public long TotalBytesDecoded { get; private set; }

        /// <summary>
        /// The main decoder loop for the data
        /// </summary>
        /// <param name="w">the window decoder</param>
        /// <param name="source">The source dictionary data</param>
        /// <param name="delta">The delta</param>
        /// <param name="decodedTarget">the out stream</param>
        /// <param name="customTable">custom table if any. Default is null.</param>
        public BodyDecoder(WindowDecoder<TWindowDecoderByteBuffer> w, TSourceBuffer source, TDeltaBuffer delta, Stream decodedTarget, CustomCodeTableDecoder? customTable = null, bool disableChecksums = false)
        {
            if (customTable != null)
            {
                this.customTable = customTable;
                addressCache = new AddressCache(customTable.NearSize, customTable.SameSize);
            }
            else
            {
                addressCache = new AddressCache();
            }
            window = w;
            this.outputStream = decodedTarget;
            this.source = source;
            this.delta = delta;
            this.targetData = Pool.MemoryStreamManager.GetStream(nameof(BodyDecoder<TWindowDecoderByteBuffer, TSourceBuffer, TDeltaBuffer>), (int) w.TargetWindowLength, true);
            this.target = targetData.GetBuffer();
            this.disableChecksums = disableChecksums;
        }

        private VCDiffResult DecodeInterleaveCore()
        {
            VCDiffResult result = VCDiffResult.SUCCESS;
            //since interleave expected then the last point that was most likely decoded was the lengths section
            //so following is all data for the add run copy etc
            long interleaveLength = window.InstructionAndSizesLength;
            using var previous = Pool.MemoryStreamManager.GetStream(nameof(BodyDecoder<TWindowDecoderByteBuffer, TSourceBuffer, TDeltaBuffer>), (int) interleaveLength);
            int lastDecodedSize = 0;
            VCDiffInstructionType lastDecodedInstruction = VCDiffInstructionType.NOOP;

            while (interleaveLength > 0)
            {
                if (!delta.CanRead)
                {
                    return VCDiffResult.EOD;
                }
                //read in
                var didBreakBeforeComplete = false;

                //try to read in all interleaved bytes
                //if not then it will buffer for next time
                previous.Write(delta.ReadBytesAsSpan((int)interleaveLength));
                using ByteBuffer incoming = new ByteBuffer(previous.GetBuffer().AsMemory(0, (int)previous.Length));
                previous.SetLength(0);
                long initialLength = incoming.Length;

                InstructionDecoder instrDecoder = new InstructionDecoder(incoming, customTable);

                while (incoming.CanRead && TotalBytesDecoded < window.TargetWindowLength)
                {
                    int decodedSize = 0;
                    byte mode = 0;
                    VCDiffInstructionType instruction = VCDiffInstructionType.NOOP;

                    if (lastDecodedSize > 0 && lastDecodedInstruction != VCDiffInstructionType.NOOP)
                    {
                        decodedSize = lastDecodedSize;
                        instruction = lastDecodedInstruction;
                    }
                    else
                    {
                        instruction = instrDecoder.Next(out decodedSize, out mode);

                        switch (instruction)
                        {
                            case VCDiffInstructionType.EOD:
                                didBreakBeforeComplete = true;
                                break;

                            case VCDiffInstructionType.ERROR:
                                return VCDiffResult.ERROR;
                        }
                    }

                    //if instruction is EOD then decodedSize will be 0 as well
                    //the last part of the buffer containing the instruction will be
                    //buffered for the next loop
                    lastDecodedInstruction = instruction;
                    lastDecodedSize = decodedSize;

                    if (didBreakBeforeComplete)
                    {
                        //we don't have all the data so store this pointer into a temporary list to resolve next loop
                        didBreakBeforeComplete = true;
                        interleaveLength -= incoming.Position;

                        if (initialLength - incoming.Position > 0)
                        {
                            previous.Write(incoming.ReadBytesAsSpan((int)(initialLength - incoming.Position)));
                        }

                        break;
                    }

                    switch (instruction)
                    {
                        case VCDiffInstructionType.ADD:
                            result = DecodeAdd(decodedSize, incoming);
                            break;

                        case VCDiffInstructionType.RUN:
                            result = DecodeRun(decodedSize, incoming);
                            break;

                        case VCDiffInstructionType.COPY:
                            result = DecodeCopy(decodedSize, mode, incoming);
                            break;

                        default:
                            return VCDiffResult.ERROR;
                    }

                    if (result == VCDiffResult.ERROR)
                    {
                        return result;
                    }

                    if (result == VCDiffResult.EOD)
                    {
                        //we don't have all the data so store this pointer into a temporary list to resolve next loop
                        didBreakBeforeComplete = true;
                        interleaveLength -= incoming.Position;

                        if (initialLength - incoming.Position > 0)
                        {
                            previous.Write(incoming.ReadBytesAsSpan((int)(initialLength - incoming.Position)));
                        }

                        break;
                    }

                    //reset these as we have successfully used them
                    lastDecodedInstruction = VCDiffInstructionType.NOOP;
                    lastDecodedSize = 0;
                }

                if (!didBreakBeforeComplete)
                {
                    interleaveLength -= initialLength;
                }
            }

            return Verify();
        }
        
        /// <summary>
        /// Decode if as expecting interleave
        /// </summary>
        /// <returns></returns>
        public VCDiffResult DecodeInterleave()
        {
            var result = DecodeInterleaveCore();
            if (result == VCDiffResult.SUCCESS)
            {
                outputStream.Write(target, 0, (int)TotalBytesDecoded);
            }
            return result;
        }

        /// <summary>
        /// Decode if as expecting interleave
        /// </summary>
        /// <returns></returns>
        public async Task<VCDiffResult> DecodeInterleaveAsync(CancellationToken token = default)
        {
            var result = DecodeInterleaveCore();
            if (result == VCDiffResult.SUCCESS)
            {
                await outputStream.WriteAsync(target, 0, (int)TotalBytesDecoded, token);
            }
            return result;
        }

        private VCDiffResult DecodeCore()
        {
            using ByteBuffer instructionBuffer = new ByteBuffer(window.InstructionsAndSizesData.AsSpanOrDefault());
            using ByteBuffer addressBuffer = new ByteBuffer(window.AddressesForCopyData.AsSpanOrDefault());
            using ByteBuffer addRunBuffer = new ByteBuffer(window.AddRunData.AsSpanOrDefault());

            InstructionDecoder instrDecoder = new InstructionDecoder(instructionBuffer, customTable);

            VCDiffResult result = VCDiffResult.SUCCESS;

            while (this.TotalBytesDecoded < window.TargetWindowLength)
            {
                VCDiffInstructionType instruction = instrDecoder.Next(out int decodedSize, out byte mode);

                switch (instruction)
                {
                    case VCDiffInstructionType.EOD:
                        return VCDiffResult.EOD;

                    case VCDiffInstructionType.ERROR:
                        return VCDiffResult.ERROR;
                }

                switch (instruction)
                {
                    case VCDiffInstructionType.ADD:
                        result = DecodeAdd(decodedSize, addRunBuffer);
                        break;

                    case VCDiffInstructionType.RUN:
                        result = DecodeRun(decodedSize, addRunBuffer);
                        break;

                    case VCDiffInstructionType.COPY:
                        result = DecodeCopy(decodedSize, mode, addressBuffer);
                        break;

                    default:
                        return VCDiffResult.ERROR;
                }

                if (result != VCDiffResult.SUCCESS)
                {
                    return result;
                }
            }

            return Verify();
        }

        private VCDiffResult Verify()
        {
            if (TotalBytesDecoded != window.TargetWindowLength)
            {
                return VCDiffResult.ERROR;
            }

            if (disableChecksums)
            {
                return VCDiffResult.SUCCESS;
            }

            if (window.ChecksumFormat == ChecksumFormat.SDCH)
            {
                uint adler = Checksum.ComputeGoogleAdler32(target.AsSpan(0, (int)TotalBytesDecoded));
                return adler == window.Checksum ? VCDiffResult.SUCCESS : VCDiffResult.ERROR;
            }

            if (window.ChecksumFormat == ChecksumFormat.Xdelta3)
            {
                uint adler = Checksum.ComputeXdelta3Adler32(target.AsSpan(0, (int)TotalBytesDecoded));
                return adler == window.Checksum ? VCDiffResult.SUCCESS : VCDiffResult.ERROR;
            }

            return VCDiffResult.SUCCESS;
        }

        private bool FitsInWindow(int size)
        {
            return size >= 0 && size <= window.TargetWindowLength - TotalBytesDecoded;
        }
        
        /// <summary>
        /// Decode normally
        /// </summary>
        /// <returns></returns>
        public VCDiffResult Decode()
        {
            var result = this.DecodeCore();
            if (result == VCDiffResult.SUCCESS)
            {
                outputStream.Write(target, 0, (int)TotalBytesDecoded);
            }
            return result;
        }

        /// <summary>
        /// Decode normally
        /// </summary>
        /// <returns></returns>
        public async Task<VCDiffResult> DecodeAsync(CancellationToken token = default)
        {
            var result = this.DecodeCore();
            if (result == VCDiffResult.SUCCESS)
            {
                await outputStream.WriteAsync(target, 0, (int)TotalBytesDecoded, token);
            }
            return result;
        }

        private VCDiffResult DecodeCopy(int size, byte mode, ByteBuffer addresses)
        {
            if (!FitsInWindow(size))
            {
                return VCDiffResult.ERROR;
            }

            long hereAddress = window.SourceSegmentLength + this.TotalBytesDecoded;
            long decodedAddress = addressCache.DecodeAddress(hereAddress, mode, addresses);
            if (decodedAddress == (long)VCDiffResult.EOD)
            {
                return VCDiffResult.EOD;
            }

            if (decodedAddress < 0 || decodedAddress > hereAddress)
            {
                return VCDiffResult.ERROR;
            }

            if (decodedAddress < window.SourceSegmentLength)
            {
                int fromSource = (int)Math.Min(size, window.SourceSegmentLength - decodedAddress);
                source.Position = decodedAddress + window.SourceSegmentOffset;
                Span<byte> destination = NextBytes(fromSource);
                while (!destination.IsEmpty)
                {
                    int count = source.ReadBytesToSpan(destination).Length;
                    if (count == 0)
                    {
                        return VCDiffResult.ERROR;
                    }
                    destination = destination.Slice(count);
                }

                TotalBytesDecoded += fromSource;
                size -= fromSource;
                decodedAddress += fromSource;
            }

            decodedAddress -= window.SourceSegmentLength;
            while (size > 0)
            {
                int count = (int)Math.Min(size, TotalBytesDecoded - decodedAddress);
                target.AsSpan((int)decodedAddress, count).CopyTo(NextBytes(count));
                TotalBytesDecoded += count;
                size -= count;
            }

            return VCDiffResult.SUCCESS;
        }

        private Span<byte> NextBytes(int size) => target.AsSpan((int)TotalBytesDecoded, size);

        private VCDiffResult DecodeRun(int size, ByteBuffer addRun)
        {
            if (!FitsInWindow(size))
            {
                return VCDiffResult.ERROR;
            }

            if (addRun.Position + 1 > addRun.Length)
            {
                return VCDiffResult.EOD;
            }

            if (!addRun.CanRead)
            {
                return VCDiffResult.EOD;
            }

            NextBytes(size).Fill(addRun.ReadByte());

            TotalBytesDecoded += size;

            return VCDiffResult.SUCCESS;
        }

        private VCDiffResult DecodeAdd(int size, ByteBuffer addRun)
        {
            if (!FitsInWindow(size))
            {
                return VCDiffResult.ERROR;
            }

            if (addRun.Position + size > addRun.Length)
            {
                return VCDiffResult.EOD;
            }

            if (!addRun.CanRead)
            {
                return VCDiffResult.EOD;
            }
            
            addRun.ReadBytesAsSpan(size).CopyTo(NextBytes(size));
            TotalBytesDecoded += size;
            return VCDiffResult.SUCCESS;
        }

        public void Dispose()
        {
            targetData.Dispose();
        }
    }
}
