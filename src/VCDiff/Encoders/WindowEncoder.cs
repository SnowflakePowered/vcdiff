using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using VCDiff.Includes;
using VCDiff.Shared;

namespace VCDiff.Encoders
{
    internal class WindowEncoder : IDisposable
    {
        private int maxMode;
        private readonly long maxSourceSegmentLength;
        private bool hasSourceSegment;
        private long sourceSegmentStart;
        private long sourceSegmentEnd;
        private long targetLength;
        private CodeTable table;
        private int lastOpcodeIndex;
        private AddressCache addrCache;
        private InstructionMap instrMap;
        private MemoryStream instructionAndSizes;
        private MemoryStream dataForAddAndRun;
        private MemoryStream addressForCopy;
        private readonly MemoryStream pendingData = new MemoryStream();
        private readonly List<PendingInstruction> pendingInstructions = new List<PendingInstruction>();

        public ChecksumFormat ChecksumFormat { get; }

        public bool IsInterleaved { get; }

        public uint Checksum { get; set; }

        //This is a window encoder for the VCDIFF format
        //if you are not including a checksum simply pass 0 to checksum
        //it will be ignored
        public WindowEncoder(long maxSourceSegmentLength, ChecksumFormat checksumFormat, bool interleaved)
        {
            this.ChecksumFormat = checksumFormat;
            this.IsInterleaved = interleaved;
            this.maxSourceSegmentLength = maxSourceSegmentLength;

            // The encoder currently doesn't support encoding with a custom table
            // will be added in later since it will be easy as decoding is already implemented
            maxMode = AddressCache.DefaultLast;
            table = CodeTable.DefaultTable;
            addrCache = new AddressCache();
            targetLength = 0;
            lastOpcodeIndex = -1;
            instrMap = InstructionMap.Instance;

            //Separate buffers for each type if not interleaved
            if (!interleaved)
            {
                instructionAndSizes = new MemoryStream();
                dataForAddAndRun = new MemoryStream();
                addressForCopy = new MemoryStream();
            }
            else
            {
                instructionAndSizes = dataForAddAndRun = addressForCopy = new MemoryStream();
            }
        }

#if NETCOREAPP3_1 || NET5_0 || NET5_0_OR_GREATER
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
#endif
        private void EncodeInstruction(VCDiffInstructionType inst, int size, byte mode = 0)
        {
            if (lastOpcodeIndex >= 0)
            {
                int lastOp = instructionAndSizes.GetBuffer()[lastOpcodeIndex];

                int compoundOp;
                if (size <= byte.MaxValue)
                {
                    compoundOp = instrMap.LookSecondOpcode((byte)lastOp, (byte)inst, (byte)size, mode);
                    if (compoundOp != CodeTable.kNoOpcode)
                    {
                        instructionAndSizes.GetBuffer()[lastOpcodeIndex] = (byte)compoundOp;
                        lastOpcodeIndex = -1;
                        return;
                    }
                }

                compoundOp = instrMap.LookSecondOpcode((byte)lastOp, (byte)inst, 0, mode);
                if (compoundOp != CodeTable.kNoOpcode)
                {
                    instructionAndSizes.GetBuffer()[lastOpcodeIndex] = (byte)compoundOp;
                    //append size to instructionAndSizes
                    VarIntBE.AppendInt32(size, instructionAndSizes);
                    lastOpcodeIndex = -1;
                }
            }

            int opcode;
            if (size <= byte.MaxValue)
            {
                opcode = instrMap.LookFirstOpcode((byte)inst, (byte)size, mode);

                if (opcode != CodeTable.kNoOpcode)
                {
                    instructionAndSizes.WriteByte((byte)opcode);
                    lastOpcodeIndex = (int)instructionAndSizes.Length - 1;
                    return;
                }
            }
            opcode = instrMap.LookFirstOpcode((byte)inst, 0, mode);
            if (opcode == CodeTable.kNoOpcode)
            {
                return;
            }

            instructionAndSizes.WriteByte((byte)opcode);
            lastOpcodeIndex = (int)instructionAndSizes.Length - 1;
            VarIntBE.AppendInt32(size, instructionAndSizes);
        }

        public void Add(ReadOnlySpan<byte> data)
        {
            pendingInstructions.Add(new PendingInstruction(VCDiffInstructionType.ADD, data.Length, pendingData.Length));
            pendingData.Write(data);
            targetLength += data.Length;
        }

        public bool CanCopy(long offset, long length)
        {
            if (!hasSourceSegment)
            {
                return length <= maxSourceSegmentLength;
            }

            long start = Math.Min(sourceSegmentStart, offset);
            long end = Math.Max(sourceSegmentEnd, offset + length);
            return end - start <= maxSourceSegmentLength;
        }

        public void Copy(long offset, int length)
        {
            if (!hasSourceSegment)
            {
                sourceSegmentStart = offset;
                sourceSegmentEnd = offset + length;
                hasSourceSegment = true;
            }
            else
            {
                sourceSegmentStart = Math.Min(sourceSegmentStart, offset);
                sourceSegmentEnd = Math.Max(sourceSegmentEnd, offset + length);
            }

            pendingInstructions.Add(new PendingInstruction(VCDiffInstructionType.COPY, length, offset));
            targetLength += length;
        }

        public void Run(int size, byte b)
        {
            pendingInstructions.Add(new PendingInstruction(VCDiffInstructionType.RUN, size, b));
            targetLength += size;
        }

#if NET5_0 || NET5_0_OR_GREATER
        [SkipLocalsInit]
#endif
        private void EmitPendingInstructions(long segmentStart, long segmentLength)
        {
            byte[] data = pendingData.GetBuffer();
            long here = segmentLength;

            foreach (var instruction in pendingInstructions)
            {
                switch (instruction.Type)
                {
                    case VCDiffInstructionType.ADD:
                        EncodeInstruction(VCDiffInstructionType.ADD, instruction.Size);
                        dataForAddAndRun.Write(data, (int)instruction.Value, instruction.Size);
                        break;

                    case VCDiffInstructionType.RUN:
                        EncodeInstruction(VCDiffInstructionType.RUN, instruction.Size);
                        dataForAddAndRun.WriteByte((byte)instruction.Value);
                        break;

                    case VCDiffInstructionType.COPY:
                        byte mode = addrCache.EncodeAddress(instruction.Value - segmentStart, here, out long encodedAddr);
                        EncodeInstruction(VCDiffInstructionType.COPY, instruction.Size, mode);
                        if (addrCache.WriteAddressAsVarint(mode))
                        {
                            VarIntBE.AppendInt64(encodedAddr, addressForCopy);
                        }
                        else
                        {
                            addressForCopy.WriteByte((byte)encodedAddr);
                        }
                        break;

                    default:
                        throw new InvalidOperationException($"Unexpected pending instruction {instruction.Type}.");
                }

                here += instruction.Size;
            }

            pendingInstructions.Clear();
            pendingData.SetLength(0);
        }

        private int CalculateLengthOfTheDeltaEncoding()
        {
            if (IsInterleaved)
            {
                return VarIntBE.CalcInt32Length((int)targetLength) +
                1 +
                VarIntBE.CalcInt32Length(0) +
                VarIntBE.CalcInt32Length((int)instructionAndSizes.Length) +
                VarIntBE.CalcInt32Length(0) +
                0 +
                (int)instructionAndSizes.Length
                // interleaved implies SDCH checksum if any.
                + (this.ChecksumFormat == ChecksumFormat.SDCH ? VarIntBE.CalcInt64Length(Checksum) : 0);
            }

            int lengthOfDelta = VarIntBE.CalcInt32Length((int)targetLength) +
            1 +
            VarIntBE.CalcInt32Length((int)dataForAddAndRun.Length) +
            VarIntBE.CalcInt32Length((int)instructionAndSizes.Length) +
            VarIntBE.CalcInt32Length((int)addressForCopy.Length) +
            (int)dataForAddAndRun.Length +
            (int)instructionAndSizes.Length +
            (int)addressForCopy.Length;

            if (this.ChecksumFormat == ChecksumFormat.SDCH)
            {
                lengthOfDelta += VarIntBE.CalcInt64Length(Checksum);
            }
            else if (this.ChecksumFormat == ChecksumFormat.Xdelta3)
            {
                lengthOfDelta += 4;
            }

            return lengthOfDelta;

        }

        public void Output(Stream outputStream)
        {
            long segmentStart = hasSourceSegment ? sourceSegmentStart : 0;
            long segmentLength = hasSourceSegment ? sourceSegmentEnd - sourceSegmentStart : 0;
            EmitPendingInstructions(segmentStart, segmentLength);

            int lengthOfDelta = CalculateLengthOfTheDeltaEncoding();

            byte winIndicator = hasSourceSegment ? (byte)VCDiffWindowFlags.VCDSOURCE : (byte)0;

            //Google's Checksum Implementation Support
            if (this.ChecksumFormat != ChecksumFormat.None)
            {
                winIndicator |= (byte)VCDiffWindowFlags.VCDCHECKSUM;
            }
            outputStream.WriteByte(winIndicator);

            if (hasSourceSegment)
            {
                VarIntBE.AppendInt64(segmentLength, outputStream);
                VarIntBE.AppendInt64(segmentStart, outputStream);
            }

            VarIntBE.AppendInt32(lengthOfDelta, outputStream); //length of delta

            //begin of delta encoding
            long sizeBeforeDelta = outputStream.Position;
            VarIntBE.AppendInt32((int)targetLength, outputStream); //final target length after decoding
            outputStream.WriteByte(0x00); // uncompressed

            // [Here is where a secondary compressor would be used
            //  if the encoder and decoder supported that feature.]

            //non interleaved then it is separeat areas for each type
            if (!IsInterleaved)
            {
                VarIntBE.AppendInt32((int)dataForAddAndRun.Length, outputStream); //length of add/run
                VarIntBE.AppendInt32((int)instructionAndSizes.Length, outputStream); //length of instructions and sizes
                VarIntBE.AppendInt32((int)addressForCopy.Length, outputStream); //length of addresses for copys

                switch (this.ChecksumFormat)
                {
                    //Google Checksum Support
                    case ChecksumFormat.SDCH:
                        VarIntBE.AppendInt64(this.Checksum, outputStream);
                        break;
                    // Xdelta checksum support.
                    case ChecksumFormat.Xdelta3:
                    {
                        Span<byte> checksumBytes = stackalloc [] {
                            (byte)(this.Checksum >> 24), (byte)(this.Checksum >> 16), (byte)(this.Checksum >> 8), (byte)(this.Checksum & 0x000000FF) };
                        outputStream.Write(checksumBytes);
                        break;
                    }
                }

                outputStream.Write(dataForAddAndRun.GetBuffer().AsSpanFast((int)dataForAddAndRun.Length)); //data section for adds and runs
                outputStream.Write(instructionAndSizes.GetBuffer().AsSpanFast((int)instructionAndSizes.Length)); //data for instructions and sizes
                outputStream.Write(addressForCopy.GetBuffer().AsSpanFast((int)addressForCopy.Length)); //data for addresses section copys
            }
            else
            {
                //interleaved everything is woven in and out in one block
                VarIntBE.AppendInt32(0, outputStream); //length of add/run
                VarIntBE.AppendInt32((int)instructionAndSizes.Length, outputStream); //length of instructions and sizes + other data for interleaved
                VarIntBE.AppendInt32(0, outputStream); //length of addresses for copys

                //Google Checksum Support
                if (this.ChecksumFormat == ChecksumFormat.SDCH)
                {
                    VarIntBE.AppendInt64(Checksum, outputStream);
                }

                outputStream.Write(instructionAndSizes.GetBuffer().AsSpan(0, (int)instructionAndSizes.Length)); //data for instructions and sizes, in interleaved it is everything
            }

            //end of delta encoding

            long sizeAfterDelta = outputStream.Position;
            if (lengthOfDelta != sizeAfterDelta - sizeBeforeDelta)
            {
                throw new IOException("Delta output length does not match");
            }
            dataForAddAndRun.SetLength(0);
            instructionAndSizes.SetLength(0);
            addressForCopy.SetLength(0);
            if (targetLength == 0)
            {
                throw new IOException("Empty target window");
            }
        }

        public void Dispose()
        {
            instructionAndSizes.Dispose();
            dataForAddAndRun.Dispose();
            addressForCopy.Dispose();
            pendingData.Dispose();
        }

        private readonly struct PendingInstruction : IEquatable<PendingInstruction>
        {
            public readonly VCDiffInstructionType Type;
            public readonly int Size;
            public readonly long Value;

            public PendingInstruction(VCDiffInstructionType type, int size, long value)
            {
                Type = type;
                Size = size;
                Value = value;
            }

            public bool Equals(PendingInstruction other) => Type == other.Type && Size == other.Size && Value == other.Value;

            public override bool Equals(object? obj) => obj is PendingInstruction other && Equals(other);

            public override int GetHashCode() => ((int)Type * 397 ^ Size) * 397 ^ Value.GetHashCode();
        }
    }
}