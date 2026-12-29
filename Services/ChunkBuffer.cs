using System;
using System.Collections.Generic;

namespace MAFlow.Services
{
    /// <summary>
    /// A growing byte store kept in fixed-size pieces. A hi-res song (24-bit / 192 kHz FLAC runs to
    /// 200 MB) in one MemoryStream needs a single block that doubles as it grows, 256 MB plus the old
    /// copy at once, which a 32-bit phone app may not find in one piece. Not thread-safe: callers lock.
    /// </summary>
    public sealed class ChunkBuffer
    {
        private const int ChunkSize = 1 << 20;   // 1 MB
        private readonly List<byte[]> _chunks = new List<byte[]>();

        public long Length { get; private set; }

        public void Append(byte[] source, int offset, int count)
        {
            while (count > 0)
            {
                int inChunk = (int)(Length % ChunkSize);
                if (inChunk == 0 && Length / ChunkSize == _chunks.Count) _chunks.Add(new byte[ChunkSize]);
                int n = Math.Min(count, ChunkSize - inChunk);
                Buffer.BlockCopy(source, offset, _chunks[(int)(Length / ChunkSize)], inChunk, n);
                Length += n;
                offset += n;
                count -= n;
            }
        }

        /// <returns>The bytes copied from <paramref name="position"/>; 0 at or past the end.</returns>
        public int Read(long position, byte[] destination, int offset, int count)
        {
            if (position < 0 || position >= Length) return 0;
            count = (int)Math.Min(count, Length - position);
            int done = 0;
            while (done < count)
            {
                long at = position + done;
                int inChunk = (int)(at % ChunkSize);
                int n = Math.Min(count - done, ChunkSize - inChunk);
                Buffer.BlockCopy(_chunks[(int)(at / ChunkSize)], inChunk, destination, offset + done, n);
                done += n;
            }
            return done;
        }

        public void Clear()
        {
            _chunks.Clear();
            Length = 0;
        }
    }
}
