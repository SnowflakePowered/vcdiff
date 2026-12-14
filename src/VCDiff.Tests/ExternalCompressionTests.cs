using System.IO;
using System.Text;
using System.Threading.Tasks;
using VCDiff.Decoders;
using VCDiff.Includes;
using Xunit;

namespace VCDiff.Tests
{
    public class ExternalCompressionTests
    {
        private static string Patch(string name) => Path.Combine("patches", name);

        [Theory]
        [InlineData("external-gzip.xdelta", "a.test.gz", ExternalCompression.Gzip, 9)]
        [InlineData("external-bzip2.xdelta", "a.test.bz2", ExternalCompression.Bzip2, 9)]
        [InlineData("external-xz.xdelta", "a.test.xz", ExternalCompression.Xz, 6)]
        [InlineData("external-compress.xdelta", "a.test.Z", ExternalCompression.Compress, null)]
        public void DecodesAgainstCompressedSource(string patch, string source, ExternalCompression compression, int? level)
        {
            using var srcStream = File.OpenRead(Patch(source));
            using var deltaStream = File.OpenRead(Patch(patch));
            using var output = new MemoryStream();

            using var decoder = new VcDecoder(srcStream, deltaStream, output, decompressSource: true);
            Assert.Equal(VCDiffResult.SUCCESS, decoder.Decode(out _));

            Assert.Equal(File.ReadAllBytes(Patch("b.test")), output.ToArray());
            var header = decoder.XDelta3Header;
            Assert.NotNull(header);
            Assert.True(header!.HasSource);
            Assert.Equal(source, header.SourceName);
            Assert.Equal(compression, header.SourceCompression);
            Assert.Equal(level, header.SourceCompressionLevel);
            Assert.Equal(compression, header.TargetCompression);
            Assert.Equal(level, header.TargetCompressionLevel);
        }

        [Fact]
        public async Task DecodesAgainstCompressedSourceAsync()
        {
            using var srcStream = File.OpenRead(Patch("a.test.gz"));
            using var deltaStream = File.OpenRead(Patch("external-gzip.xdelta"));
            using var output = new MemoryStream();

            using var decoder = new VcDecoder(srcStream, deltaStream, output, decompressSource: true);
            var (result, _) = await decoder.DecodeAsync();

            Assert.Equal(VCDiffResult.SUCCESS, result);
            Assert.Equal(File.ReadAllBytes(Patch("b.test")), output.ToArray());
        }

        [Fact]
        public void UsesUncompressedSourceAsIs()
        {
            using var srcStream = File.OpenRead(Patch("a.test"));
            using var deltaStream = File.OpenRead(Patch("external-gzip.xdelta"));
            using var output = new MemoryStream();

            using var decoder = new VcDecoder(srcStream, deltaStream, output, decompressSource: true);
            Assert.Equal(VCDiffResult.SUCCESS, decoder.Decode(out _));
            Assert.Equal(File.ReadAllBytes(Patch("b.test")), output.ToArray());
        }

        [Fact]
        public void ReadsHeaderWithoutDecompressing()
        {
            using var srcStream = File.OpenRead(Patch("a.test"));
            using var deltaStream = File.OpenRead(Patch("external-bzip2.xdelta"));
            using var output = new MemoryStream();

            using var decoder = new VcDecoder(srcStream, deltaStream, output);
            Assert.Equal(VCDiffResult.SUCCESS, decoder.ReadHeader());
            Assert.Equal("b.test.bz2/B9/a.test.bz2/B9", Encoding.UTF8.GetString(decoder.ApplicationHeader!));
            Assert.Equal(ExternalCompression.Bzip2, decoder.XDelta3Header!.SourceCompression);

            Assert.Equal(VCDiffResult.SUCCESS, decoder.Decode(out _));
            Assert.Equal(File.ReadAllBytes(Patch("b.test")), output.ToArray());
        }

        [Fact]
        public void ParsesArmoredHeader()
        {
            using var srcStream = File.OpenRead(Patch("a.test"));
            using var deltaStream = File.OpenRead(Patch("armor.xdelta"));
            using var output = new MemoryStream();

            using var decoder = new VcDecoder(srcStream, deltaStream, output, decompressSource: true);
            Assert.Equal(VCDiffResult.SUCCESS, decoder.Decode(out _));
            Assert.Equal(File.ReadAllBytes(Patch("b.test")), output.ToArray());

            var header = decoder.XDelta3Header!;
            Assert.Equal("b.test", header.TargetName);
            Assert.Equal("a.test", header.SourceName);
            Assert.Equal(64, header.TargetDigest!.Length);
            Assert.Equal(64, header.SourceDigest!.Length);
            Assert.Equal(ExternalCompression.None, header.TargetCompression);
            Assert.Equal(ExternalCompression.None, header.SourceCompression);
        }

        [Fact]
        public void ParsesPlainAppHeader()
        {
            using var srcStream = File.OpenRead(Patch("a.test"));
            using var deltaStream = File.OpenRead(Patch("sample_appheader.xdelta"));
            using var output = new MemoryStream();

            using var decoder = new VcDecoder(srcStream, deltaStream, output, decompressSource: true);
            Assert.Equal(VCDiffResult.SUCCESS, decoder.Decode(out _));

            var header = decoder.XDelta3Header!;
            Assert.Equal("b.test", header.TargetName);
            Assert.Null(header.TargetDigest);
            Assert.Equal("a.test", header.SourceName);
            Assert.Equal(ExternalCompression.None, header.SourceCompression);
        }

        [Theory]
        [InlineData("out.gz/G", true, false, ExternalCompression.Gzip)]
        [InlineData("out/Q3/in/", true, true, ExternalCompression.Unknown)]
        [InlineData("name#abc/G/src/", true, true, ExternalCompression.Gzip)]
        [InlineData("just-a-name", false, false, ExternalCompression.None)]
        [InlineData("a/b/c", false, false, ExternalCompression.None)]
        public void ParsesHeaderFields(string text, bool valid, bool hasSource, ExternalCompression targetCompression)
        {
            Assert.Equal(valid, XDelta3ApplicationHeader.TryParse(Encoding.UTF8.GetBytes(text), out var header));
            if (valid)
            {
                Assert.Equal(hasSource, header!.HasSource);
                Assert.Equal(targetCompression, header.TargetCompression);
                Assert.Null(header.TargetDigest);
            }
        }
    }
}
