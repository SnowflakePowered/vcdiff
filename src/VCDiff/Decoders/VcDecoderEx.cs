using System;
using System.IO;
using System.Threading.Tasks;
using VCDiff.Compressors;
using VCDiff.Includes;
using VCDiff.Shared;

namespace VCDiff.Decoders
{
    /// <summary>
    /// Backwards compatibility shim for VCDiff decoder.
    /// Please use <see cref="VcDecoderEx{TSourceBuffer,TDeltaBuffer}"/> if you wish to use different stream sources.
    /// </summary>
    public class VcDecoder : VcDecoderEx<ByteStreamReader, ByteStreamReader>, IDisposable
    {
        private readonly bool _ownsSources;
        private bool _disposed;
        private Stream? _decompressedSource;

        /// <summary>
        /// Creates a new VCDIFF decoder.
        /// </summary>
        /// <param name="source">The dictionary stream, or the base file.</param>
        /// <param name="delta">The stream containing the VCDIFF delta.</param>
        /// <param name="outputStream">The stream to write the output in.</param>
        /// <param name="maxTargetFileSize">The maximum target file size (and target window size) in bytes</param>
        /// <param name="disableChecksums">Whether to disable checksums when applying the delta. This can be dangerous, but can be useful when the input file differs in ways that the delta does not reference.</param>
        public VcDecoder(Stream source, Stream delta, Stream outputStream, int maxTargetFileSize = WindowDecoderBase.DefaultMaxTargetFileSize, bool disableChecksums = false)
            : base(new ByteStreamReader(source), new ByteStreamReader(delta), outputStream, maxTargetFileSize, disableChecksums)
        {
            _ownsSources = true;
        }

        public VcDecoder(Stream source, Stream delta, Stream outputStream, bool decompressSource, int maxTargetFileSize = WindowDecoderBase.DefaultMaxTargetFileSize, bool disableChecksums = false)
            : this(source, delta, outputStream, maxTargetFileSize, disableChecksums)
        {
            if (!decompressSource)
            {
                return;
            }

            VCDiffResult result = ReadHeader();
            if (result == VCDiffResult.EOD)
            {
                throw new EndOfStreamException("The delta header must be complete to decompress the source.");
            }

            if (result != VCDiffResult.SUCCESS || XDelta3Header == null || !XDelta3Header.HasSource)
            {
                return;
            }

            _decompressedSource = ExternalDecompression.DecompressToTemporaryFile(source, XDelta3Header.SourceCompression);
            if (_decompressedSource != null)
            {
                base.source.Dispose();
                base.source = new ByteStreamReader(_decompressedSource);
            }
        }

        /// <inheritdoc />
        public override void Dispose()
        {
            base.Dispose();
            if (_ownsSources && !_disposed)
            {
                base.delta.Dispose();
                base.source.Dispose();
                _decompressedSource?.Dispose();
                _disposed = true;
            }

            GC.SuppressFinalize(this);
        }
    }

    /// <summary>
    /// A simple VCDIFF decoder class.
    /// </summary>
    /// <typeparam name="TSourceBuffer">Type of <see cref="IByteBuffer"/> used for the source buffer.</typeparam>
    /// <typeparam name="TDeltaBuffer">Type of <see cref="IByteBuffer"/> used for the delta buffer.</typeparam>
    public class VcDecoderEx<TSourceBuffer, TDeltaBuffer> : IDisposable where TSourceBuffer : IByteBuffer
                                                                        where TDeltaBuffer : IByteBuffer
    {
        protected Stream outputStream;
        protected TDeltaBuffer delta;
        protected TSourceBuffer source;
        protected int maxTargetFileSize;
        protected bool disableChecksums;
        private CustomCodeTableDecoder? customTable;
        protected static readonly byte[] MagicBytes = { 0xD6, 0xC3, 0xC4, 0x00, 0x00 };

        /// <summary>
        /// If the provided delta is in Shared-Dictionary Compression over HTTP (Sandwich) protocol.
        /// </summary>
        public bool IsSDCHFormat { get; private set; }

        private byte SecondaryCompressorId { get; set; }

        public byte[]? ApplicationHeader { get; private set; }

        public XDelta3ApplicationHeader? XDelta3Header { get; private set; }

        private ICompressor? secondaryCompressor;

        /// <summary>
        /// If the decoder has been initialized.
        /// </summary>
        protected bool IsInitialized { get; set; }

        /// <summary>
        /// Creates a new VCDIFF decoder.
        /// </summary>
        /// <param name="dict">The dictionary stream, or the base file.</param>
        /// <param name="delta">The stream containing the VCDIFF delta.</param>
        /// <param name="outputStream">The stream to write the output in.</param>
        /// <param name="maxTargetFileSize">The maximum target file size (and target window size) in bytes</param>
        /// <param name="disableChecksums">Whether to disable checksums when applying the delta. This can be dangerous, but can be useful when the input file differs in ways that the delta does not reference.</param>
        public VcDecoderEx(TSourceBuffer dict, TDeltaBuffer delta, Stream outputStream, int maxTargetFileSize = WindowDecoderBase.DefaultMaxTargetFileSize, bool disableChecksums = false)
        {
            this.delta  = delta;
            this.source = dict;
            this.outputStream = outputStream;
            this.maxTargetFileSize = maxTargetFileSize;
            this.disableChecksums = disableChecksums;
            this.IsInitialized = false;
        }

        /// <summary>
        /// Call this before calling decode
        /// This expects at least the header part of the delta file
        /// is available in the stream
        /// </summary>
        /// <returns></returns>
        private VCDiffResult Initialize()
        {
            if (!delta.CanRead) return VCDiffResult.EOD;

            byte V = delta.ReadByte();

            if (!delta.CanRead) return VCDiffResult.EOD;

            byte C = delta.ReadByte();

            if (!delta.CanRead) return VCDiffResult.EOD;

            byte D = delta.ReadByte();

            if (!delta.CanRead) return VCDiffResult.EOD;

            byte version = delta.ReadByte();

            if (!delta.CanRead) return VCDiffResult.EOD;

            byte hdr = delta.ReadByte();

            if (V != MagicBytes[0])
            {
                return VCDiffResult.ERROR;
            }

            if (C != MagicBytes[1])
            {
                return VCDiffResult.ERROR;
            }

            if (D != MagicBytes[2])
            {
                return VCDiffResult.ERROR;
            }

            if (version != 0x00 && version != 'S')
            {
                return VCDiffResult.ERROR;
            }

            // secondary compression
            if ((hdr & (int)VCDiffCodeFlags.VCDDECOMPRESS) != 0)
            {
                if (!delta.CanRead) return VCDiffResult.EOD;

                SecondaryCompressorId = delta.ReadByte();
            }

            //custom code table!
            if ((hdr & (int)VCDiffCodeFlags.VCDCODETABLE) != 0)
            {
                if (!delta.CanRead) return VCDiffResult.EOD;

                //try decoding the custom code table
                //since we don't support the compress the next line should be the length of the code table
                customTable = new CustomCodeTableDecoder();
                VCDiffResult result = customTable.Decode(delta);

                if (result != VCDiffResult.SUCCESS)
                {
                    return result;
                }
            }

            if ((hdr & (int)VCDiffCodeFlags.VCDAPPHEADER) != 0)
            {
                if (!delta.CanRead) return VCDiffResult.EOD;
                
                int headerLength = VarIntBE.ParseInt32(delta);
                if (headerLength < 0)
                {
                    return (VCDiffResult)headerLength;
                }
                if (headerLength > delta.Length - delta.Position)
                {
                    return VCDiffResult.EOD;
                }
                var applicationHeader = new byte[headerLength];
                Span<byte> remaining = applicationHeader;
                while (!remaining.IsEmpty)
                {
                    int read = delta.ReadBytesToSpan(remaining).Length;
                    if (read == 0)
                    {
                        return VCDiffResult.EOD;
                    }
                    remaining = remaining.Slice(read);
                }
                ApplicationHeader = applicationHeader;
                XDelta3ApplicationHeader.TryParse(applicationHeader, out var xdelta3Header);
                XDelta3Header = xdelta3Header;
            }

            secondaryCompressor = CreateCompressor(SecondaryCompressorId);
            this.IsSDCHFormat = version == 'S';

            this.IsInitialized = true;

            return VCDiffResult.SUCCESS;
        }

        /// <summary>
        /// Writes the patched file into the output stream.
        /// </summary>
        /// <param name="bytesWritten">Number of bytes written into the output stream.</param>
        /// <returns></returns>
        public VCDiffResult Decode(out long bytesWritten)
        {
            if (!Decode_Init(out bytesWritten, out var result, out var decodeAsync))
                return result;

            while (delta.CanRead)
            {
                //delta is streamed in order aka not random access
                long windowStart = delta.Position;
                using var w = new WindowDecoder<TDeltaBuffer>(source.Length, delta, secondaryCompressor, maxTargetFileSize);

                if (!w.Decode(this.IsSDCHFormat, this.SecondaryCompressorId))
                {
                    return Rewind((VCDiffResult)w.Result, windowStart);
                }

                using var body = new BodyDecoder<TDeltaBuffer, TSourceBuffer, TDeltaBuffer>(w, source, delta, outputStream, disableChecksums: disableChecksums);
                if (this.IsSDCHFormat && w.AddRunLength == 0 && w.AddressesForCopyLength == 0 && w.InstructionAndSizesLength > 0)
                {
                    //interleaved
                    //decodedinterleave actually has an internal loop for waiting and streaming the incoming rest of the interleaved window
                    result = body.DecodeInterleave();

                    if (result != VCDiffResult.SUCCESS)
                        return Rewind(result, windowStart);

                    bytesWritten += body.TotalBytesDecoded;
                }
                //technically add could be 0 if it is all copy instructions
                //so do an or check on those two
                else if (!this.IsSDCHFormat ||
                         (this.IsSDCHFormat && (w.AddRunLength > 0 || w.AddressesForCopyLength > 0) &&
                          w.InstructionAndSizesLength > 0))
                {
                    //not interleaved
                    //expects the full window to be available
                    //in the stream
                    result = body.Decode();
                    if (result != VCDiffResult.SUCCESS)
                        return Rewind(result, windowStart);

                    bytesWritten += body.TotalBytesDecoded;
                }
                else
                {
                    //invalid file
                    return VCDiffResult.ERROR;
                }
            }


            return result;
        }

        /// <summary>
        /// Writes the patched file into the output stream asynchronously.
        /// This method is only asynchronous for the final step of writing the patched data into the output stream.
        /// For large outputs, this may be beneficial.
        /// </summary>
        /// <returns></returns>
        public async Task<(VCDiffResult result, long bytesWritten)> DecodeAsync()
        {
            if (!Decode_Init(out var bytesWritten, out var result, out var decodeAsync)) 
                return decodeAsync;

            while (delta.CanRead)
            {
                //delta is streamed in order aka not random access
                long windowStart = delta.Position;
                using var w = new WindowDecoder<TDeltaBuffer>(source.Length, delta, secondaryCompressor, maxTargetFileSize);

                if (w.Decode(this.IsSDCHFormat, this.SecondaryCompressorId))
                {
                    using var body = new BodyDecoder<TDeltaBuffer, TSourceBuffer, TDeltaBuffer>(w, source, delta, outputStream, disableChecksums: disableChecksums);
                    if (this.IsSDCHFormat && w.AddRunLength == 0 && w.AddressesForCopyLength == 0 && w.InstructionAndSizesLength > 0)
                    {
                        //interleaved
                        //decodedinterleave actually has an internal loop for waiting and streaming the incoming rest of the interleaved window
                        result = await body.DecodeInterleaveAsync();

                        if (result != VCDiffResult.SUCCESS)
                            return (Rewind(result, windowStart), bytesWritten);

                        bytesWritten += body.TotalBytesDecoded;
                    }
                    //technically add could be 0 if it is all copy instructions
                    //so do an or check on those two
                    else if (!this.IsSDCHFormat || (this.IsSDCHFormat && (w.AddRunLength > 0 || w.AddressesForCopyLength > 0) &&
                                                    w.InstructionAndSizesLength > 0))
                    {
                        //not interleaved
                        //expects the full window to be available
                        //in the stream
                        result = await body.DecodeAsync();

                        if (result != VCDiffResult.SUCCESS)
                            return (Rewind(result, windowStart), bytesWritten);

                        bytesWritten += body.TotalBytesDecoded;
                    }
                    else
                    {
                        //invalid file
                        return (VCDiffResult.ERROR, bytesWritten);
                    }
                }
                else
                {
                    return (Rewind((VCDiffResult)w.Result, windowStart), bytesWritten);
                }
            }

            return (result, bytesWritten);
        }

        private bool Decode_Init(out long bytesWritten, out VCDiffResult result, out (VCDiffResult result, long bytesWritten) decodeAsync)
        {
            bytesWritten = 0;
            if (!this.IsInitialized)
            {
                var initializeResult = ReadHeader();
                if (initializeResult != VCDiffResult.SUCCESS || !this.IsInitialized)
                {
                    decodeAsync = (initializeResult, bytesWritten);
                    result      = initializeResult;
                    return false;
                }
            }

            result = VCDiffResult.SUCCESS;
            if (!delta.CanRead)
            {
                decodeAsync = (VCDiffResult.EOD, bytesWritten);
                return false;
            }

            decodeAsync = default;
            return true;
        }

        public VCDiffResult ReadHeader()
        {
            if (IsInitialized)
            {
                return VCDiffResult.SUCCESS;
            }

            long headerStart = delta.Position;
            return Rewind(Initialize(), headerStart);
        }

        private VCDiffResult Rewind(VCDiffResult result, long position)
        {
            if (result == VCDiffResult.EOD)
            {
                delta.Position = position;
            }
            return result;
        }

        private ICompressor? CreateCompressor(byte secondaryCompressorId)
        {
            return secondaryCompressorId switch
            {
                0 => null,
                // xdelta defines 1 to be "DJW static huffman"
                2 => new XzCompressor(),
                // xdelta defines 16 to be "FGK adaptive huffman" but says it's non-standard
                _ => throw new NotSupportedException($"Secondary compression id '{secondaryCompressorId}' is not supported.")
            };
        }

        /// <summary>
        /// Disposes the decoder
        /// </summary>
        public virtual void Dispose()
        {
            (secondaryCompressor as IDisposable)?.Dispose();
            secondaryCompressor = null;
        }
    }
}