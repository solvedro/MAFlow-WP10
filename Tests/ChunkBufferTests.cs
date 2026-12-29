using System;
using MAFlow.Services;
using Xunit;

namespace MAFlow.Tests
{
    public class ChunkBufferTests
    {
        [Fact]
        public void ReadsBackAcrossChunkBoundaries()
        {
            var data = new byte[3 * (1 << 20) + 12345];
            new Random(7).NextBytes(data);
            var buffer = new ChunkBuffer();
            // Uneven appends, as network reads arrive.
            for (int at = 0; at < data.Length;)
            {
                int n = Math.Min(16384 - (at % 7), data.Length - at);
                buffer.Append(data, at, n);
                at += n;
            }
            Assert.Equal(data.Length, buffer.Length);

            foreach (long position in new long[] { 0, (1 << 20) - 5, 2 * (1 << 20), data.Length - 100 })
            {
                var back = new byte[300];
                int got = buffer.Read(position, back, 0, back.Length);
                Assert.Equal((int)Math.Min(300, data.Length - position), got);
                for (int i = 0; i < got; i++) Assert.Equal(data[position + i], back[i]);
            }
        }

        [Fact]
        public void ReadAtOrPastTheEndGivesNothing()
        {
            var buffer = new ChunkBuffer();
            buffer.Append(new byte[] { 1, 2, 3 }, 0, 3);
            Assert.Equal(0, buffer.Read(3, new byte[4], 0, 4));
            Assert.Equal(2, buffer.Read(1, new byte[4], 0, 4));
            buffer.Clear();
            Assert.Equal(0, buffer.Length);
        }
    }
}
