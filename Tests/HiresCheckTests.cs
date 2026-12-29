using System;
using System.IO;
using MAFlow.Services.Audio;
using Xunit;

namespace MAFlow.Tests
{
    /// <summary>
    /// The hi-res check against real files, which are not in the repository: set HIRES_TEST_UPSAMPLED
    /// to a hi-res FLAC upsampled from 44.1 kHz and HIRES_TEST_GENUINE to a genuine one. Without them
    /// these tests pass without checking anything.
    /// </summary>
    public class HiresCheckTests
    {
        private sealed class FileSource : IByteSource
        {
            private readonly byte[] _data;
            private readonly long _limit;
            public FileSource(byte[] data, long limit) { _data = data; _limit = Math.Min(limit, data.Length); }
            public long Available => _limit;
            public int Read(long position, byte[] buffer, int offset, int count)
            {
                if (position >= _limit) return 0;
                int n = (int)Math.Min(count, _limit - position);
                Buffer.BlockCopy(_data, (int)position, buffer, offset, n);
                return n;
            }
        }

        private static string Check(string env, double atSec, double receivedShare = 1.0)
        {
            string path = Environment.GetEnvironmentVariable(env);
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            var data = File.ReadAllBytes(path);
            return HiresCheck.Check(new FileSource(data, (long)(data.Length * receivedShare)), atSec, null);
        }

        [Fact]
        public void UpsampledFileIsCaught()
        {
            string report = Check("HIRES_TEST_UPSAMPLED", 120);
            if (report == null) return;
            Assert.Contains("Upsampled from a 44.1 kHz", report);
        }

        [Fact]
        public void GenuineFileIsGenuine()
        {
            string report = Check("HIRES_TEST_GENUINE", 120);
            if (report == null) return;
            Assert.Contains("Genuine hi-res", report);
            Assert.Contains("Real 24-bit audio", report);
        }

        [Fact]
        public void PartlyReceivedStreamIsCheckedWithoutWaiting()
        {
            // Playback near the start, a third of the file here: the check reads what has arrived.
            string report = Check("HIRES_TEST_GENUINE", 10, 0.33);
            if (report == null) return;
            Assert.Contains("Genuine hi-res", report);
        }
    }
}
