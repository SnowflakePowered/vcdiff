using System.Buffers;

namespace VCDiff.Shared
{
    internal static class Pool
    {
        public static readonly ArrayPool<byte> Bytes = ArrayPool<byte>.Create(1 << 30, 4);
    }
}
