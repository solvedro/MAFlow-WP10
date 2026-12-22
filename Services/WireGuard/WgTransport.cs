using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MAFlow.Services.WireGuard
{
    /// <summary>
    /// Minimal RFC 6455 WebSocket client running over any System.IO.Stream (e.g., UserspaceTcpStream).
    /// </summary>
    public sealed class WgWebSocketClient : IDisposable
    {
        private readonly Stream _stream;
        private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);
        private bool _disposed;

        public WgWebSocketClient(Stream stream)
        {
            _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        }

        public async Task HandshakeAsync(string hostHeader, string path, CancellationToken ct = default)
        {
            var keyBytes = WireGuardCrypto.RandomBytes(16);
            string secKey = Convert.ToBase64String(keyBytes);
            string req =
                $"GET {path} HTTP/1.1\r\n" +
                $"Host: {hostHeader}\r\n" +
                "Upgrade: websocket\r\n" +
                "Connection: Upgrade\r\n" +
                $"Sec-WebSocket-Key: {secKey}\r\n" +
                "Sec-WebSocket-Version: 13\r\n\r\n";

            byte[] reqBytes = Encoding.ASCII.GetBytes(req);
            await _stream.WriteAsync(reqBytes, 0, reqBytes.Length, ct);

            // Read byte-by-byte until \r\n\r\n so we never over-read the first WebSocket frame!
            var hdrBuf = new List<byte>(256);
            var one = new byte[1];
            int match = 0;
            while (match < 4)
            {
                int r = await _stream.ReadAsync(one, 0, 1, ct);
                if (r <= 0) throw new IOException("WebSocket upgrade closed prematurely.");
                byte b = one[0];
                hdrBuf.Add(b);
                if ((match == 0 && b == '\r') ||
                    (match == 1 && b == '\n') ||
                    (match == 2 && b == '\r') ||
                    (match == 3 && b == '\n'))
                {
                    match++;
                }
                else
                {
                    match = (b == '\r') ? 1 : 0;
                }
                if (hdrBuf.Count > 16384) throw new IOException("HTTP upgrade header too large.");
            }

            string hdrText = Encoding.ASCII.GetString(hdrBuf.ToArray());
            if (!hdrText.StartsWith("HTTP/1.1 101", StringComparison.OrdinalIgnoreCase) &&
                !hdrText.Contains("101 Switching Protocols"))
            {
                throw new IOException("WebSocket upgrade rejected: " + hdrText.Split('\n')[0].Trim());
            }
        }

        public Task SendTextAsync(string text, CancellationToken ct = default)
        {
            byte[] payload = Encoding.UTF8.GetBytes(text ?? "");
            return SendFrameAsync(0x81, payload, ct); // FIN + Text
        }

        private async Task SendFrameAsync(byte firstByte, byte[] payload, CancellationToken ct)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(WgWebSocketClient));
            await _sendLock.WaitAsync(ct);
            try
            {
                int len = payload?.Length ?? 0;
                int hdrLen = 2 + (len >= 126 ? (len <= 65535 ? 2 : 8) : 0) + 4;
                var frame = new byte[hdrLen + len];
                frame[0] = firstByte;

                int p = 2;
                if (len < 126)
                {
                    frame[1] = (byte)(0x80 | len);
                }
                else if (len <= 65535)
                {
                    frame[1] = 0x80 | 126;
                    frame[2] = (byte)(len >> 8);
                    frame[3] = (byte)(len & 0xFF);
                    p = 4;
                }
                else
                {
                    frame[1] = 0x80 | 127;
                    ulong ulen = (ulong)len;
                    for (int i = 0; i < 8; i++)
                        frame[2 + i] = (byte)((ulen >> (56 - i * 8)) & 0xFF);
                    p = 10;
                }

                var mask = WireGuardCrypto.RandomBytes(4);
                Buffer.BlockCopy(mask, 0, frame, p, 4);
                p += 4;
                for (int i = 0; i < len; i++)
                    frame[p + i] = (byte)(payload[i] ^ mask[i & 3]);

                await _stream.WriteAsync(frame, 0, frame.Length, ct);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        public async Task<string> ReceiveTextAsync(CancellationToken ct = default)
        {
            var msgBuf = new MemoryStream();
            while (true)
            {
                var h2 = await ReadExactAsync(_stream, 2, ct);
                if (h2 == null) return null;

                bool fin = (h2[0] & 0x80) != 0;
                int opcode = h2[0] & 0x0F;
                bool masked = (h2[1] & 0x80) != 0;
                ulong len = (ulong)(h2[1] & 0x7F);

                if (len == 126)
                {
                    var ext = await ReadExactAsync(_stream, 2, ct);
                    if (ext == null) return null;
                    len = (ulong)((ext[0] << 8) | ext[1]);
                }
                else if (len == 127)
                {
                    var ext = await ReadExactAsync(_stream, 8, ct);
                    if (ext == null) return null;
                    len = 0;
                    for (int i = 0; i < 8; i++) len = (len << 8) | ext[i];
                }

                byte[] maskKey = masked ? await ReadExactAsync(_stream, 4, ct) : null;
                if (len > 32 * 1024 * 1024) throw new IOException("WebSocket frame exceeds 32MB limit.");

                var payload = len > 0 ? await ReadExactAsync(_stream, (int)len, ct) : Array.Empty<byte>();
                if (payload == null) return null;

                if (masked && maskKey != null)
                {
                    for (int i = 0; i < payload.Length; i++)
                        payload[i] ^= maskKey[i & 3];
                }

                if (opcode == 0x8) // Close
                {
                    try { await SendFrameAsync(0x88, Array.Empty<byte>(), ct); } catch { }
                    return null;
                }
                if (opcode == 0x9) // Ping -> reply Pong
                {
                    try { await SendFrameAsync(0x8A, payload, ct); } catch { }
                    continue;
                }
                if (opcode == 0xA) // Pong
                {
                    continue;
                }

                if (payload.Length > 0)
                    msgBuf.Write(payload, 0, payload.Length);

                if (fin)
                    return Encoding.UTF8.GetString(msgBuf.ToArray());
            }
        }

        private static async Task<byte[]> ReadExactAsync(Stream s, int count, CancellationToken ct)
        {
            var buf = new byte[count];
            int off = 0;
            while (off < count)
            {
                int r = await s.ReadAsync(buf, off, count - off, ct);
                if (r <= 0) return null;
                off += r;
            }
            return buf;
        }

        public void Dispose()
        {
            _disposed = true;
            try { _stream.Dispose(); } catch { }
        }
    }

    public sealed class WgHttpResponse : IDisposable
    {
        public int StatusCode { get; set; }
        public long ContentLength { get; set; } = -1;
        public string ContentType { get; set; } = "";
        public Stream BodyStream { get; set; }
        public Stream UnderlyingStream { get; set; }

        public void Dispose()
        {
            try { BodyStream?.Dispose(); } catch { }
            try { UnderlyingStream?.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// Minimal HTTP/1.1 client operating over any System.IO.Stream (UserspaceTcpStream).
    /// Supports Content-Length, Connection-close, and Transfer-Encoding: chunked responses.
    /// </summary>
    public static class WgHttpClient
    {
        public static async Task<WgHttpResponse> SendGetAsync(
            Stream stream,
            string hostHeader,
            string pathAndQuery,
            string authHeader = null,
            string rangeHeader = null,
            CancellationToken ct = default)
        {
            var sb = new StringBuilder();
            sb.Append($"GET {pathAndQuery} HTTP/1.1\r\n");
            sb.Append($"Host: {hostHeader}\r\n");
            sb.Append("Connection: close\r\n");
            if (!string.IsNullOrEmpty(authHeader))
                sb.Append($"Authorization: {authHeader}\r\n");
            if (!string.IsNullOrEmpty(rangeHeader))
                sb.Append($"Range: {rangeHeader}\r\n");
            sb.Append("\r\n");

            byte[] reqBytes = Encoding.ASCII.GetBytes(sb.ToString());
            await stream.WriteAsync(reqBytes, 0, reqBytes.Length, ct);

            // Buffer initial bytes carefully to find \r\n\r\n without losing body prefix bytes
            var hdrBuf = new List<byte>(512);
            var tmp = new byte[1024];
            int hdrEnd = -1;
            while (hdrEnd < 0)
            {
                int r = await stream.ReadAsync(tmp, 0, tmp.Length, ct);
                if (r <= 0) throw new IOException("HTTP connection closed before headers.");
                int oldLen = hdrBuf.Count;
                for (int i = 0; i < r; i++) hdrBuf.Add(tmp[i]);

                int scanFrom = Math.Max(0, oldLen - 3);
                for (int i = scanFrom; i <= hdrBuf.Count - 4; i++)
                {
                    if (hdrBuf[i] == '\r' && hdrBuf[i + 1] == '\n' && hdrBuf[i + 2] == '\r' && hdrBuf[i + 3] == '\n')
                    {
                        hdrEnd = i + 4;
                        break;
                    }
                }
                if (hdrBuf.Count > 32768) throw new IOException("HTTP response header too large.");
            }

            string hdrText = Encoding.ASCII.GetString(hdrBuf.GetRange(0, hdrEnd - 4).ToArray());
            var lines = hdrText.Replace("\r\n", "\n").Split('\n');
            int status = 200;
            if (lines.Length > 0)
            {
                var parts = lines[0].Split(' ');
                if (parts.Length >= 2) int.TryParse(parts[1], out status);
            }

            long contentLength = -1;
            bool isChunked = false;
            string contentType = "";
            for (int i = 1; i < lines.Length; i++)
            {
                int c = lines[i].IndexOf(':');
                if (c <= 0) continue;
                string k = lines[i].Substring(0, c).Trim().ToLowerInvariant();
                string v = lines[i].Substring(c + 1).Trim();
                if (k == "content-length") long.TryParse(v, out contentLength);
                else if (k == "content-type") contentType = v;
                else if (k == "transfer-encoding" && v.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0) isChunked = true;
            }

            int leftoverLen = hdrBuf.Count - hdrEnd;
            byte[] leftover = leftoverLen > 0 ? hdrBuf.GetRange(hdrEnd, leftoverLen).ToArray() : Array.Empty<byte>();
            Stream bodySource = new PrefixedStream(leftover, stream);
            if (isChunked) bodySource = new ChunkedStream(bodySource);
            else if (contentLength >= 0) bodySource = new BoundedStream(bodySource, contentLength);

            return new WgHttpResponse
            {
                StatusCode = status,
                ContentLength = contentLength,
                ContentType = contentType,
                BodyStream = bodySource,
                UnderlyingStream = stream
            };
        }

        public static async Task<byte[]> ReadAllBytesAsync(WgHttpResponse resp, CancellationToken ct = default)
        {
            using (var ms = new MemoryStream())
            {
                byte[] buf = new byte[8192];
                while (true)
                {
                    int r = await resp.BodyStream.ReadAsync(buf, 0, buf.Length, ct);
                    if (r <= 0) break;
                    ms.Write(buf, 0, r);
                }
                return ms.ToArray();
            }
        }

        private sealed class PrefixedStream : Stream
        {
            private readonly byte[] _prefix;
            private int _prefixPos;
            private readonly Stream _inner;

            public PrefixedStream(byte[] prefix, Stream inner)
            {
                _prefix = prefix ?? Array.Empty<byte>();
                _inner = inner;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                if (_prefixPos < _prefix.Length)
                {
                    int n = Math.Min(count, _prefix.Length - _prefixPos);
                    Buffer.BlockCopy(_prefix, _prefixPos, buffer, offset, n);
                    _prefixPos += n;
                    return Task.FromResult(n);
                }
                return _inner.ReadAsync(buffer, offset, count, cancellationToken);
            }
        }

        private sealed class BoundedStream : Stream
        {
            private readonly Stream _inner;
            private long _remaining;

            public BoundedStream(Stream inner, long length) { _inner = inner; _remaining = length; }
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                if (_remaining <= 0) return 0;
                int toRead = (int)Math.Min(count, _remaining);
                int r = await _inner.ReadAsync(buffer, offset, toRead, cancellationToken);
                if (r > 0) _remaining -= r;
                return r;
            }
        }

        private sealed class ChunkedStream : Stream
        {
            private readonly Stream _inner;
            private int _chunkRem = 0;
            private bool _needCrLf = false;
            private bool _eof = false;

            public ChunkedStream(Stream inner) { _inner = inner; }
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                if (_eof || count <= 0) return 0;
                if (_chunkRem == 0)
                {
                    if (_needCrLf)
                    {
                        await ReadLineAsync(cancellationToken);
                        _needCrLf = false;
                    }
                    string sizeLine = await ReadLineAsync(cancellationToken);
                    if (sizeLine == null) { _eof = true; return 0; }
                    int semi = sizeLine.IndexOf(';');
                    if (semi >= 0) sizeLine = sizeLine.Substring(0, semi);
                    if (!int.TryParse(sizeLine.Trim(), System.Globalization.NumberStyles.HexNumber, null, out int sz) || sz <= 0)
                    {
                        _eof = true;
                        return 0;
                    }
                    _chunkRem = sz;
                }

                int n = await _inner.ReadAsync(buffer, offset, Math.Min(count, _chunkRem), cancellationToken);
                if (n <= 0) { _eof = true; return 0; }
                _chunkRem -= n;
                if (_chunkRem == 0) _needCrLf = true;
                return n;
            }

            private async Task<string> ReadLineAsync(CancellationToken ct)
            {
                var bytes = new List<byte>(16);
                var b = new byte[1];
                while (true)
                {
                    int r = await _inner.ReadAsync(b, 0, 1, ct);
                    if (r <= 0) return bytes.Count == 0 ? null : Encoding.ASCII.GetString(bytes.ToArray());
                    if (b[0] == '\n') break;
                    if (b[0] != '\r') bytes.Add(b[0]);
                }
                return Encoding.ASCII.GetString(bytes.ToArray());
            }
        }
    }
}
