using System;
using System.IO;
using System.Text;
using MAFlow.Services;
using Xunit;

namespace MAFlow.Tests
{
    public class SlimProtocolTests
    {
        [Theory]
        [InlineData("192.168.1.10", 8095, "192.168.1.10", 8095)]
        [InlineData("http://192.168.1.10:8096/ws", 8095, "192.168.1.10", 8096)]
        [InlineData("ws://ma.local:9000/api", 8095, "ma.local", 9000)]
        [InlineData("https://music.example.com/", 8095, "music.example.com", 8095)]
        [InlineData("", 8095, "", 8095)]
        [InlineData("  10.0.0.5:abc  ", 8095, "10.0.0.5", 8095)]
        public void ParseServerAddress_ParsesExpectedHostAndPort(string raw, int defaultPort, string expectedHost, int expectedPort)
        {
            var res = SlimProtocol.ParseServerAddress(raw, defaultPort);
            Assert.Equal(expectedHost, res.Host);
            Assert.Equal(expectedPort, res.Port);
        }

        [Theory]
        [InlineData(-5, "0:00")]
        [InlineData(0, "0:00")]
        [InlineData(7, "0:07")]
        [InlineData(65, "1:05")]
        [InlineData(3661, "61:01")]
        public void FormatTime_FormatsMinutesAndSeconds(int seconds, string expected)
        {
            Assert.Equal(expected, SlimProtocol.FormatTime(seconds));
        }

        [Fact]
        public void BuildHeloPayload_EncodesSqueezePlayHeaderMacAndCodecs()
        {
            byte[] mac = { 0x02, 0xAA, 0xBB, 0xCC, 0xDD, 0xEE };
            byte[] payload = SlimProtocol.BuildHeloPayload(mac, "Lumia950XL");

            Assert.True(payload.Length > 36);
            Assert.Equal(12, payload[0]); // SqueezePlay devId
            Assert.Equal(0, payload[1]);  // revision
            Assert.Equal(mac, new[] { payload[2], payload[3], payload[4], payload[5], payload[6], payload[7] });

            string caps = Encoding.UTF8.GetString(payload, 36, payload.Length - 36);
            Assert.Contains("ModelName=Lumia950XL", caps);
            Assert.Contains("flc", caps);
            Assert.Contains("pcm", caps);
            Assert.Contains("mp3", caps);
            Assert.Contains("aac", caps);
            // Hi-res must reach the player at its own rate, not be resampled to 48 kHz by the server.
            Assert.Contains("MaxSampleRate=192000", caps);
        }

        [Fact]
        public void BuildStatPayload_ProducesExact51BytesInBigEndian()
        {
            byte[] stat = SlimProtocol.BuildStatPayload("STMt", 0x11223344u, 65432u, 0xAABBCCDDu);

            Assert.Equal(51, stat.Length);
            Assert.Equal("STMt", Encoding.ASCII.GetString(stat, 0, 4));
            // Signal strength (bytes 23..24) = 100 (0x0064)
            Assert.Equal(0x00, stat[23]);
            Assert.Equal(0x64, stat[24]);
            // Jiffies (bytes 25..28) = 0x11223344
            Assert.Equal(new byte[] { 0x11, 0x22, 0x33, 0x44 }, new[] { stat[25], stat[26], stat[27], stat[28] });
            // Elapsed seconds (bytes 37..40) = 65s (0x00000041)
            Assert.Equal(new byte[] { 0x00, 0x00, 0x00, 0x41 }, new[] { stat[37], stat[38], stat[39], stat[40] });
            // Elapsed milliseconds (bytes 43..46) = 65432 (0x0000FF98)
            Assert.Equal(new byte[] { 0x00, 0x00, 0xFF, 0x98 }, new[] { stat[43], stat[44], stat[45], stat[46] });
            // Server heartbeat timestamp (bytes 47..50) = 0xAABBCCDD
            Assert.Equal(new byte[] { 0xAA, 0xBB, 0xCC, 0xDD }, new[] { stat[47], stat[48], stat[49], stat[50] });
        }

        [Fact]
        public void ParseStrmStart_ExtractsFlacAndRewritesLoopbackHost()
        {
            byte[] header = new byte[24];
            header[0] = (byte)'s';
            header[2] = (byte)'f'; // FLAC
            header[3] = (byte)'3'; // 24-bit
            header[4] = (byte)'9'; // 96kHz
            header[5] = (byte)'2'; // 2ch
            header[6] = (byte)'0'; // big endian
            header[11] = 0x00;     // http
            header[18] = 0x1F;     // port 8097 high byte (0x1FA1)
            header[19] = 0xA1;

            string http = "GET /slimproto/stream/abc.flac HTTP/1.1\r\nHost: 127.0.0.1:8097\r\nAuthorization: Bearer tok123\r\n\r\n";
            byte[] reqBytes = Encoding.UTF8.GetBytes(http);
            byte[] packet = new byte[header.Length + reqBytes.Length];
            Array.Copy(header, 0, packet, 0, header.Length);
            Array.Copy(reqBytes, 0, packet, header.Length, reqBytes.Length);

            var parsed = SlimProtocol.ParseStrmStart(packet, "192.168.1.10", 8095);

            Assert.NotNull(parsed);
            Assert.Equal('f', parsed.FormatChar);
            Assert.Equal(24, parsed.BitsPerSample);
            Assert.Equal(96000, parsed.SampleRate);
            Assert.Equal(2, parsed.Channels);
            Assert.True(parsed.BigEndian);
            Assert.Equal("Bearer tok123", parsed.AuthHeader);
            Assert.Equal("http://192.168.1.10:8097/slimproto/stream/abc.flac", parsed.StreamUrl);
        }

        [Fact]
        public void ParseStrmStart_HonorsHttpsFlagAndExplicitExternalHost()
        {
            byte[] header = new byte[24];
            header[0] = (byte)'s';
            header[2] = (byte)'p'; // PCM
            header[3] = (byte)'1'; // 16-bit
            header[4] = (byte)'4'; // 48kHz
            header[5] = (byte)'1'; // mono
            header[6] = (byte)'1'; // little endian
            header[11] = 0x20;     // https flag
            header[18] = 0x00;     // port 0 -> fallback port

            string http = "GET /audio.pcm HTTP/1.1\r\nHost: 192.168.1.20\r\n\r\n";
            byte[] reqBytes = Encoding.UTF8.GetBytes(http);
            byte[] packet = new byte[header.Length + reqBytes.Length];
            Array.Copy(header, 0, packet, 0, header.Length);
            Array.Copy(reqBytes, 0, packet, header.Length, reqBytes.Length);

            var parsed = SlimProtocol.ParseStrmStart(packet, "192.168.1.10", 8095);

            Assert.NotNull(parsed);
            Assert.Equal('p', parsed.FormatChar);
            Assert.Equal(16, parsed.BitsPerSample);
            Assert.Equal(48000, parsed.SampleRate);
            Assert.Equal(1, parsed.Channels);
            Assert.False(parsed.BigEndian);
            Assert.Equal("https://192.168.1.20:8095/audio.pcm", parsed.StreamUrl);
        }

        [Fact]
        public void ConvertBigEndianPcmToLittleEndian_Swaps16BitAnd24BitFrames()
        {
            byte[] pcm16 = { 0x12, 0x34, 0x56, 0x78 };
            SlimProtocol.ConvertBigEndianPcmToLittleEndian(pcm16, 4, 16);
            Assert.Equal(new byte[] { 0x34, 0x12, 0x78, 0x56 }, pcm16);

            byte[] pcm24 = { 0xAA, 0xBB, 0xCC, 0x11, 0x22, 0x33 };
            SlimProtocol.ConvertBigEndianPcmToLittleEndian(pcm24, 6, 24);
            Assert.Equal(new byte[] { 0xCC, 0xBB, 0xAA, 0x33, 0x22, 0x11 }, pcm24);
        }

        [Fact]
        public void ComputeStreamOffsetSeconds_SyncsMidTrackResumeAndGuardsSeekAndSkip()
        {
            // Resumed track on server at 95s while local HTTP audio stream just opened (1.5s played)
            double resumedOffset = SlimProtocol.ComputeStreamOffsetSeconds(
                currentOffsetSec: 0.0,
                localMediaPosSec: 1.5,
                serverElapsedSec: 95.0,
                recentExplicitSeek: false,
                recentTrackSkip: false);
            Assert.Equal(93.5, resumedOffset);

            // Already aligned within tolerance (93.5 + 2.0 = 95.5 vs server 95.0) -> keeps current offset cleanly
            double alignedOffset = SlimProtocol.ComputeStreamOffsetSeconds(
                currentOffsetSec: 93.5,
                localMediaPosSec: 2.0,
                serverElapsedSec: 95.0,
                recentExplicitSeek: false,
                recentTrackSkip: false);
            Assert.Equal(93.5, alignedOffset);

            // Explicit user seek to 140s is preserved even if server still reports stale 95s
            double seekOffset = SlimProtocol.ComputeStreamOffsetSeconds(
                currentOffsetSec: 140.0,
                localMediaPosSec: 0.0,
                serverElapsedSec: 95.0,
                recentExplicitSeek: true,
                recentTrackSkip: false);
            Assert.Equal(140.0, seekOffset);

            // Explicit Next/Previous resets stream offset cleanly to 0
            double skipOffset = SlimProtocol.ComputeStreamOffsetSeconds(
                currentOffsetSec: 93.5,
                localMediaPosSec: 10.0,
                serverElapsedSec: 95.0,
                recentExplicitSeek: false,
                recentTrackSkip: true);
            Assert.Equal(0.0, skipOffset);
        }

        [Fact]
        public void EscapeXmlAndStableHash_SanitizeAndHashDeterministically()
        {
            Assert.Equal("AT&amp;T &lt;Live&gt; &quot;Rock&quot; &apos;99", SlimProtocol.EscapeXml("AT&T <Live> \"Rock\" '99"));
            uint h1 = SlimProtocol.ComputeStableHash("http://192.168.1.10:8095/imageproxy/a");
            uint h2 = SlimProtocol.ComputeStableHash("http://192.168.1.10:8095/imageproxy/a");
            uint h3 = SlimProtocol.ComputeStableHash("http://192.168.1.10:8095/imageproxy/b");
            Assert.Equal(h1, h2);
            Assert.NotEqual(h1, h3);
        }

        [Theory]
        [InlineData("Excep_FromHResult 0x80072EFE", true)]
        [InlineData("Excep_FromHResult 0x800072EFE", true)]
        [InlineData("Not connected to server", true)]
        [InlineData("Connection closed", true)]
        [InlineData("Invalid search query", false)]
        [InlineData("", false)]
        public void IsTransientConnectionError_DetectsSocketAborts(string error, bool expected)
        {
            Assert.Equal(expected, SlimProtocol.IsTransientConnectionError(error));
        }

        [Fact]
        public void ComputeCoverFlowCardLayout_IsSymmetricAndHidesFarCards()
        {
            var center = SlimProtocol.ComputeCoverFlowCardLayout(0.0, 200.0);
            Assert.True(center.Visible);
            Assert.Equal(0.0, center.TranslateX);
            Assert.Equal(0.0, center.RotationY);
            Assert.Equal(1.0, center.Scale);
            Assert.Equal(0.0, center.ZOffset);
            Assert.Equal(100, center.ZIndex);

            var left = SlimProtocol.ComputeCoverFlowCardLayout(-1.0, 200.0);
            var right = SlimProtocol.ComputeCoverFlowCardLayout(1.0, 200.0);
            Assert.True(left.Visible);
            Assert.True(right.Visible);
            Assert.Equal(-left.TranslateX, right.TranslateX);
            Assert.Equal(-left.RotationY, right.RotationY);
            Assert.Equal(left.Scale, right.Scale);
            Assert.True(left.ZIndex < center.ZIndex);

            var far = SlimProtocol.ComputeCoverFlowCardLayout(5.0, 200.0);
            Assert.False(far.Visible);
        }

        [Fact]
        public void ComputeCoverFlowFlipFrame_SwapsAtMidpointAndExpandsBackFace()
        {
            var start = SlimProtocol.ComputeCoverFlowFlipFrame(0.0, 200.0, 640.0, 360.0);
            Assert.False(start.ShowBackFace);
            Assert.Equal(0.0, start.RotationY);
            Assert.Equal(200.0, start.Width);

            var edge = SlimProtocol.ComputeCoverFlowFlipFrame(0.5, 200.0, 640.0, 360.0);
            Assert.False(edge.ShowBackFace);
            Assert.Equal(90.0, edge.RotationY);

            var backHalf = SlimProtocol.ComputeCoverFlowFlipFrame(0.75, 200.0, 640.0, 360.0);
            Assert.True(backHalf.ShowBackFace);
            Assert.True(backHalf.RotationY < 0.0);
            Assert.True(backHalf.Width > 200.0);

            var done = SlimProtocol.ComputeCoverFlowFlipFrame(1.0, 200.0, 640.0, 360.0);
            Assert.True(done.ShowBackFace);
            Assert.Equal(0.0, done.RotationY);
            Assert.True(done.Width >= 400.0);
            Assert.True(done.Height >= 250.0);
        }
    }
}
