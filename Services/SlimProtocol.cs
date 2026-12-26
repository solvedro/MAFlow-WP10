using System;
using System.IO;
using System.Linq;
using System.Text;

namespace MAFlow.Services
{
    public sealed class ServerAddressInfo
    {
        public string Host { get; set; }
        public int Port { get; set; }
    }

    public sealed class SlimStrmStartInfo
    {
        public char FormatChar { get; set; }
        public string StreamUrl { get; set; }
        public string AuthHeader { get; set; }
        public int SampleRate { get; set; }
        public int Channels { get; set; }
        public int BitsPerSample { get; set; }
        public bool BigEndian { get; set; }
    }

    public sealed class CoverFlowCardLayout
    {
        public bool Visible { get; set; }
        public double TranslateX { get; set; }
        public double Scale { get; set; }
        public double RotationY { get; set; }
        public double ZOffset { get; set; }
        public double Opacity { get; set; }
        public int ZIndex { get; set; }
    }

    public sealed class CoverFlowFlipFrame
    {
        public bool ShowBackFace { get; set; }
        public double RotationY { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
        public double BackdropOpacity { get; set; }
    }

    public static class SlimProtocol
    {
        public static ServerAddressInfo ParseServerAddress(string raw, int defaultPort = 8095)
        {
            string host = (raw ?? "").Trim();
            int port = defaultPort;
            if (host.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) host = host.Substring(7);
            if (host.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) host = host.Substring(8);
            if (host.StartsWith("ws://", StringComparison.OrdinalIgnoreCase)) host = host.Substring(5);
            if (host.StartsWith("wss://", StringComparison.OrdinalIgnoreCase)) host = host.Substring(6);

            int slashIdx = host.IndexOf('/');
            if (slashIdx >= 0) host = host.Substring(0, slashIdx);

            int colonIdx = host.IndexOf(':');
            if (colonIdx >= 0)
            {
                var portPart = host.Substring(colonIdx + 1);
                host = host.Substring(0, colonIdx);
                if (int.TryParse(new string(portPart.Where(char.IsDigit).ToArray()), out int parsed) && parsed > 0 && parsed <= 65535)
                    port = parsed;
            }
            return new ServerAddressInfo
            {
                Host = host.Trim(),
                Port = port
            };
        }

        public static string FormatTime(int seconds)
        {
            if (seconds < 0) seconds = 0;
            return $"{seconds / 60}:{seconds % 60:D2}";
        }

        public static byte[] BuildHeloPayload(byte[] macBytes, string playerName)
        {
            if (macBytes == null || macBytes.Length != 6)
                throw new ArgumentException("MAC address must be 6 bytes", nameof(macBytes));

            using (var ms = new MemoryStream())
            {
                ms.WriteByte(12); // devId: 12 (SqueezePlay)
                ms.WriteByte(0);  // rev
                ms.Write(macBytes, 0, 6);
                byte[] pad = new byte[28];
                ms.Write(pad, 0, pad.Length);
                string name = string.IsNullOrWhiteSpace(playerName) ? "Lumia 950 XL" : playerName;
                // 192 kHz so the server sends hi-res music at its own rate instead of resampling it to 48 kHz;
                // Windows mixes anything the output device cannot take.
                string caps = $"Model=squeezeplay,ModelName={name},Firmware=1.0,MaxSampleRate=192000,aac,mp3,flc,pcm";
                byte[] capBytes = Encoding.UTF8.GetBytes(caps);
                ms.Write(capBytes, 0, capBytes.Length);
                return ms.ToArray();
            }
        }

        public static byte[] BuildStatPayload(string eventCode, uint jiffies, uint totalMs, uint heartbeatId)
        {
            if (string.IsNullOrEmpty(eventCode) || eventCode.Length != 4)
                throw new ArgumentException("Event code must be 4 ASCII chars", nameof(eventCode));

            using (var ms = new MemoryStream(51))
            using (var bw = new BinaryWriter(ms))
            {
                bw.Write(Encoding.ASCII.GetBytes(eventCode), 0, 4);
                bw.Write((byte)0); // num_crlf
                bw.Write((byte)0); // mas_initialized
                bw.Write((byte)0); // mas_mode
                WriteBeUInt32(bw, 0); // rptr
                WriteBeUInt32(bw, 0); // wptr
                WriteBeUInt32(bw, 0); // bytes_received_h
                WriteBeUInt32(bw, 0); // bytes_received_l
                WriteBeUInt16(bw, 100); // signal_strength
                WriteBeUInt32(bw, jiffies);
                WriteBeUInt32(bw, 1024 * 1024); // output_buffer_size
                WriteBeUInt32(bw, 1024 * 1024); // output_buffer_readyness

                uint totalSec = totalMs / 1000u;
                WriteBeUInt32(bw, totalSec);
                WriteBeUInt16(bw, 0); // voltage
                WriteBeUInt32(bw, totalMs);
                WriteBeUInt32(bw, heartbeatId);
                return ms.ToArray();
            }
        }

        public static SlimStrmStartInfo ParseStrmStart(byte[] bytes, string serverHost, int fallbackPort)
        {
            if (bytes == null || bytes.Length < 24 || bytes[0] != (byte)'s')
                return null;

            char formatChar = (char)bytes[2];
            byte sampleSizeCode = bytes[3];
            byte sampleRateCode = bytes[4];
            byte channelsCode = bytes[5];
            byte endianCode = bytes[6];
            byte flags = bytes[11];
            string scheme = (flags & 0x20) != 0 ? "https" : "http";
            int port = (bytes[18] << 8) | bytes[19];

            string httpReq = Encoding.UTF8.GetString(bytes, 24, bytes.Length - 24);
            string path = "/";
            int getIdx = httpReq.IndexOf("GET ", StringComparison.Ordinal);
            if (getIdx >= 0)
            {
                int start = getIdx + 4;
                int end = httpReq.IndexOf(" HTTP/", start, StringComparison.Ordinal);
                if (end > start) path = httpReq.Substring(start, end - start);
            }

            string host = "";
            int hostIdx = httpReq.IndexOf("Host: ", StringComparison.OrdinalIgnoreCase);
            if (hostIdx >= 0)
            {
                int start = hostIdx + 6;
                int end = httpReq.IndexOf("\r\n", start, StringComparison.Ordinal);
                if (end > start) host = httpReq.Substring(start, end - start).Trim();
            }

            string authHeader = "";
            int authIdx = httpReq.IndexOf("Authorization: ", StringComparison.OrdinalIgnoreCase);
            if (authIdx >= 0)
            {
                int start = authIdx + 15;
                int end = httpReq.IndexOf("\r\n", start, StringComparison.Ordinal);
                if (end > start) authHeader = httpReq.Substring(start, end - start).Trim();
            }

            int streamPort = port != 0 ? port : (fallbackPort > 0 ? fallbackPort : 8095);
            string resolvedHost;
            if (!string.IsNullOrEmpty(host) && !host.StartsWith("127.") && !host.StartsWith("0.") && !host.StartsWith("localhost"))
                resolvedHost = host.Contains(":") ? host : $"{host}:{streamPort}";
            else
                resolvedHost = (serverHost ?? "").Contains(":") ? serverHost : $"{serverHost}:{streamPort}";

            if (!path.StartsWith("/")) path = "/" + path;

            return new SlimStrmStartInfo
            {
                FormatChar = formatChar,
                StreamUrl = $"{scheme}://{resolvedHost}{path}",
                AuthHeader = authHeader,
                BitsPerSample = DecodeSampleSize(sampleSizeCode),
                SampleRate = DecodeSampleRate(sampleRateCode),
                Channels = (channelsCode == (byte)'1' || channelsCode == 1) ? 1 : 2,
                BigEndian = (endianCode == (byte)'0' || endianCode == 0)
            };
        }

        public static void ConvertBigEndianPcmToLittleEndian(byte[] buf, int usableBytes, int bitsPerSample)
        {
            if (buf == null || usableBytes <= 0) return;
            if (bitsPerSample == 16)
            {
                for (int i = 0; i + 1 < usableBytes; i += 2)
                {
                    byte tmp = buf[i];
                    buf[i] = buf[i + 1];
                    buf[i + 1] = tmp;
                }
            }
            else if (bitsPerSample == 24)
            {
                for (int i = 0; i + 2 < usableBytes; i += 3)
                {
                    byte tmp = buf[i];
                    buf[i] = buf[i + 2];
                    buf[i + 2] = tmp;
                }
            }
        }

        public static int DecodeSampleSize(byte code)
        {
            switch ((char)code)
            {
                case '0': return 8;
                case '1': return 16;
                case '2': return 20;
                case '3': return 24;
                default: return 16;
            }
        }

        public static int DecodeSampleRate(byte code)
        {
            switch ((char)code)
            {
                case '0': return 11025;
                case '1': return 22050;
                case '2': return 32000;
                case '3': return 44100;
                case '4': return 48000;
                case '5': return 8000;
                case '6': return 12000;
                case '7': return 16000;
                case '8': return 24000;
                case '9': return 96000;
                default: return 44100;
            }
        }

        public static double ComputeStreamOffsetSeconds(
            double currentOffsetSec,
            double localMediaPosSec,
            double serverElapsedSec,
            bool recentExplicitSeek,
            bool recentTrackSkip)
        {
            if (recentExplicitSeek)
                return Math.Max(0.0, currentOffsetSec);
            if (recentTrackSkip)
                return 0.0;

            double safeLocal = Math.Max(0.0, localMediaPosSec);
            double currentTotal = Math.Max(0.0, currentOffsetSec) + safeLocal;
            if (serverElapsedSec > 1.0 && Math.Abs(currentTotal - serverElapsedSec) > 3.0)
                return Math.Max(0.0, serverElapsedSec - safeLocal);

            return Math.Max(0.0, currentOffsetSec);
        }

        public static string EscapeXml(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            return value
                .Replace("&", "&amp;")
                .Replace("<", "&lt;")
                .Replace(">", "&gt;")
                .Replace("\"", "&quot;")
                .Replace("'", "&apos;");
        }

        public static uint ComputeStableHash(string text)
        {
            unchecked
            {
                uint hash = 2166136261u;
                if (!string.IsNullOrEmpty(text))
                {
                    foreach (char c in text)
                    {
                        hash ^= c;
                        hash *= 16777619u;
                    }
                }
                return hash;
            }
        }

        public static bool IsTransientConnectionError(string error)
        {
            if (string.IsNullOrEmpty(error)) return false;
            var lower = error.ToLowerInvariant();
            return lower.Contains("72efe") ||
                   lower.Contains("aborted") ||
                   lower.Contains("connection closed") ||
                   lower.Contains("disconnected") ||
                   lower.Contains("not connected") ||
                   lower.Contains("10053") ||
                   lower.Contains("10054") ||
                   lower.Contains("reset");
        }

        public static CoverFlowCardLayout ComputeCoverFlowCardLayout(double relativeOffset, double cardSize)
        {
            double absD = Math.Abs(relativeOffset);
            if (absD > 4.2 || cardSize <= 0)
                return new CoverFlowCardLayout { Visible = false, Opacity = 0.0, Scale = 0.5 };

            double sign = relativeOffset > 0 ? 1.0 : (relativeOffset < 0 ? -1.0 : 0.0);
            double absClamped = Math.Min(1.0, absD);
            double extra = Math.Max(0.0, absD - 1.0);

            double centerGap = cardSize * 0.68;
            double sideStep = cardSize * 0.27;
            double tx = sign * (absD <= 1.0 ? centerGap * absD : centerGap + extra * sideStep);

            double rotY = -sign * 52.0 * absClamped;
            double scale = Math.Max(0.55, 1.0 - 0.24 * absClamped - 0.04 * extra);
            double zOff = -110.0 * absClamped - 28.0 * extra;
            double opacity = Math.Max(0.0, Math.Min(1.0, 1.0 - 0.14 * absClamped - 0.18 * extra));
            int zIdx = 100 - (int)Math.Round(absD * 15.0);

            return new CoverFlowCardLayout
            {
                Visible = true,
                TranslateX = tx,
                Scale = scale,
                RotationY = rotY,
                ZOffset = zOff,
                Opacity = opacity,
                ZIndex = zIdx
            };
        }

        public static CoverFlowFlipFrame ComputeCoverFlowFlipFrame(double progress, double cardSize, double stageW, double stageH)
        {
            double p = Math.Max(0.0, Math.Min(1.0, progress));
            double targetW = Math.Max(cardSize, Math.Min(stageW * 0.78, 520.0));
            double targetH = Math.Max(cardSize, Math.Min(stageH * 0.84, 340.0));

            if (p <= 0.5)
            {
                double t = p / 0.5;
                double ease = t * t;
                return new CoverFlowFlipFrame
                {
                    ShowBackFace = false,
                    RotationY = 90.0 * ease,
                    Width = cardSize,
                    Height = cardSize,
                    BackdropOpacity = p * 0.9
                };
            }
            else
            {
                double t = (p - 0.5) / 0.5;
                double easeOut = 1.0 - (1.0 - t) * (1.0 - t);
                return new CoverFlowFlipFrame
                {
                    ShowBackFace = true,
                    RotationY = -90.0 * (1.0 - easeOut),
                    Width = cardSize + (targetW - cardSize) * easeOut,
                    Height = cardSize + (targetH - cardSize) * easeOut,
                    BackdropOpacity = 0.45 + 0.45 * easeOut
                };
            }
        }

        private static void WriteBeUInt32(BinaryWriter bw, uint val)
        {
            bw.Write((byte)((val >> 24) & 0xFF));
            bw.Write((byte)((val >> 16) & 0xFF));
            bw.Write((byte)((val >> 8) & 0xFF));
            bw.Write((byte)(val & 0xFF));
        }

        private static void WriteBeUInt16(BinaryWriter bw, ushort val)
        {
            bw.Write((byte)((val >> 8) & 0xFF));
            bw.Write((byte)(val & 0xFF));
        }
    }
}
