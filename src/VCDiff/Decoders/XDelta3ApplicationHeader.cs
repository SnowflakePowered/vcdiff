using System;
using System.Text;

namespace VCDiff.Decoders
{
    public enum ExternalCompression
    {
        None,
        Bzip2,
        Gzip,
        Compress,
        Xz,
        Unknown
    }

    public sealed class XDelta3ApplicationHeader
    {
        private const int DigestLength = 64;

        private XDelta3ApplicationHeader(string text, string[] fields)
        {
            Text = text;
            TargetName = SplitDigest(fields[0], out string? targetDigest);
            TargetDigest = targetDigest;
            TargetCompression = ParseCompression(fields[1], out int? targetLevel);
            TargetCompressionLevel = targetLevel;

            if (fields.Length == 4)
            {
                HasSource = true;
                SourceName = SplitDigest(fields[2], out string? sourceDigest);
                SourceDigest = sourceDigest;
                SourceCompression = ParseCompression(fields[3], out int? sourceLevel);
                SourceCompressionLevel = sourceLevel;
            }
        }

        public string Text { get; }

        public string TargetName { get; }

        public string? TargetDigest { get; }

        public ExternalCompression TargetCompression { get; }

        public int? TargetCompressionLevel { get; }

        public bool HasSource { get; }

        public string? SourceName { get; }

        public string? SourceDigest { get; }

        public ExternalCompression SourceCompression { get; }

        public int? SourceCompressionLevel { get; }

        public static bool TryParse(ReadOnlySpan<byte> header, out XDelta3ApplicationHeader? result)
        {
            string text = Encoding.UTF8.GetString(header.ToArray());
            string[] fields = text.Split(new[] { '/' }, 4);
            if (fields.Length != 2 && fields.Length != 4)
            {
                result = null;
                return false;
            }

            result = new XDelta3ApplicationHeader(text, fields);
            return true;
        }

        private static string SplitDigest(string field, out string? digest)
        {
            int hash = field.LastIndexOf('#');
            if (hash >= 0 && field.Length - hash - 1 == DigestLength && IsLowerHex(field, hash + 1))
            {
                digest = field.Substring(hash + 1);
                return field.Substring(0, hash);
            }

            digest = null;
            return field;
        }

        private static bool IsLowerHex(string text, int start)
        {
            for (int i = start; i < text.Length; i++)
            {
                char c = text[i];
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
                {
                    return false;
                }
            }
            return true;
        }

        private static ExternalCompression ParseCompression(string field, out int? level)
        {
            int identLength = 0;
            while (identLength < field.Length && !char.IsDigit(field[identLength]))
            {
                identLength++;
            }

            level = identLength < field.Length ? field[identLength] - '0' : (int?)null;

            return field.Substring(0, identLength) switch
            {
                "" => ExternalCompression.None,
                "B" => ExternalCompression.Bzip2,
                "G" => ExternalCompression.Gzip,
                "Z" => ExternalCompression.Compress,
                "Y" => ExternalCompression.Xz,
                _ => ExternalCompression.Unknown
            };
        }
    }
}
