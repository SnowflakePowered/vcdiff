using System;
using System.IO;
using System.IO.Compression;
using SharpCompress.Compressors.BZip2;
using SharpCompress.Compressors.Lzw;
using SharpCompress.Compressors.Xz;
using VCDiff.Decoders;

namespace VCDiff.Shared
{
    internal static class ExternalDecompression
    {
        private static readonly byte[] GzipMagic = { 0x1F, 0x8B };
        private static readonly byte[] Bzip2Magic = { (byte)'B', (byte)'Z', (byte)'h' };
        private static readonly byte[] CompressMagic = { 0x1F, 0x9D };
        private static readonly byte[] XzMagic = { 0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00 };

        public static Stream? DecompressToTemporaryFile(Stream source, ExternalCompression compression)
        {
            byte[]? magic = compression switch
            {
                ExternalCompression.Gzip => GzipMagic,
                ExternalCompression.Bzip2 => Bzip2Magic,
                ExternalCompression.Compress => CompressMagic,
                ExternalCompression.Xz => XzMagic,
                _ => null
            };

            if (magic == null || !StartsWith(source, magic))
            {
                return null;
            }

            var output = new FileStream(Path.GetTempFileName(), FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
            try
            {
                source.Position = 0;
                Stream decompressor = compression switch
                {
                    ExternalCompression.Gzip => new GZipStream(source, CompressionMode.Decompress, true),
                    ExternalCompression.Bzip2 => BZip2Stream.Create(source, SharpCompress.Compressors.CompressionMode.Decompress, true, true),
                    ExternalCompression.Compress => new LzwStream(source) { IsStreamOwner = false },
                    _ => new XZStream(source)
                };
                decompressor.CopyTo(output, 81920);
                if (compression != ExternalCompression.Xz)
                {
                    decompressor.Dispose();
                }
                output.Position = 0;
                return output;
            }
            catch
            {
                output.Dispose();
                throw;
            }
        }

        private static bool StartsWith(Stream source, byte[] magic)
        {
            if (source.Length < magic.Length)
            {
                return false;
            }

            source.Position = 0;
            var prefix = new byte[magic.Length];
            int filled = 0;
            while (filled < prefix.Length)
            {
                int read = source.Read(prefix, filled, prefix.Length - filled);
                if (read == 0)
                {
                    break;
                }
                filled += read;
            }
            source.Position = 0;
            return filled == magic.Length && prefix.AsSpan().SequenceEqual(magic);
        }
    }
}
