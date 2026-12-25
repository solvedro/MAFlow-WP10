using System;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MAFlow.Services.WireGuard;
using Xunit;

namespace MAFlow.Tests
{
    public class WireGuardTests
    {
        private static string ToHex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();
        private static byte[] FromHex(string hex) => Convert.FromHexString(hex.Replace(" ", ""));

        [Fact]
        public void Blake2s_MatchesRfc7693TestVectors()
        {
            // RFC 7693 Appendix B: BLAKE2s-256("abc")
            var hashAbc = WireGuardCrypto.Blake2sHash(Encoding.ASCII.GetBytes("abc"));
            Assert.Equal("508c5e8c327c14e2e1a72ba34eeb452f37458b209ed63a294d999b4c86675982", ToHex(hashAbc));

            // Empty input
            var hashEmpty = WireGuardCrypto.Blake2sHash(Array.Empty<byte>());
            Assert.Equal("69217a3079908094e11121d042354a7c1f55b6482ca1a51e1b250dfd1ed0eef9", ToHex(hashEmpty));
        }

        [Fact]
        public void X25519_MatchesRfc7748TestVectors()
        {
            // RFC 7748 Section 6.1 vector 1
            var alicePriv = FromHex("77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a");
            var alicePub = WireGuardCrypto.PublicFromPrivate(alicePriv);
            Assert.Equal("8520f0098930a754748b7ddcb43ef75a0dbf3a0d26381af4eba4a98eaa9b4e6a", ToHex(alicePub));

            var bobPriv = FromHex("5dab087e624a8a4b79e17f8b83800ee66f3bb1292618b6fd1c2f8b27ff88e0eb");
            var bobPub = WireGuardCrypto.PublicFromPrivate(bobPriv);
            Assert.Equal("de9edb7d7b7dc1b4d35b61c2ece435373f8343c85b78674dadfc7e146f882b4f", ToHex(bobPub));

            var shared1 = WireGuardCrypto.X25519(alicePriv, bobPub);
            var shared2 = WireGuardCrypto.X25519(bobPriv, alicePub);
            Assert.Equal("4a5d9d5ba4ce2de1728e3bf480350f25e07e21c947d19e3376f09b3c1e161742", ToHex(shared1));
            Assert.Equal(shared1, shared2);
        }

        [Fact]
        public void ChaCha20Poly1305_MatchesRfc8439TestVector()
        {
            // RFC 8439 Section 2.8.2 test vector
            var key = FromHex("808182838485868788898a8b8c8d8e8f909192939495969798999a9b9c9d9e9f");
            var nonce = FromHex("070000004041424344454647");
            var aad = FromHex("50515253c0c1c2c3c4c5c6c7");
            var pt = Encoding.ASCII.GetBytes("Ladies and Gentlemen of the class of '99: If I could offer you only one tip for the future, sunscreen would be it.");

            var sealedBytes = WireGuardCrypto.ChaCha20Poly1305Encrypt(key, nonce, pt, aad);
            var expectedCt = "d31a8d34648e60db7b86afbc53ef7ec2a4aded51296e08fea9e2b5a736ee62d63dbea45e8ca9671282fafb69da92728b1a71de0a9e060b2905d6a5b67ecd3b3692ddbd7f2d778b8c9803aee328091b58fab324e4fad675945585808b4831d7bc3ff4def08e4b7a9de576d26586cec64b6116";
            var expectedTag = "1ae10b594f09e26a7e902ecbd0600691";

            Assert.Equal(expectedCt + expectedTag, ToHex(sealedBytes));
            Assert.True(WireGuardCrypto.ChaCha20Poly1305Decrypt(key, nonce, sealedBytes, out var opened, aad));
            Assert.Equal(pt, opened);

            // Tamper check
            sealedBytes[0] ^= 0x01;
            Assert.False(WireGuardCrypto.ChaCha20Poly1305Decrypt(key, nonce, sealedBytes, out _, aad));
        }

        [Fact]
        public void XAead_RoundTripsCookiePayload()
        {
            var key = WireGuardCrypto.RandomBytes(32);
            var nonce = WireGuardCrypto.RandomBytes(24);
            var aad = WireGuardCrypto.RandomBytes(16);
            var msg = WireGuardCrypto.RandomBytes(16);

            var enc = WireGuardCrypto.XAeadEncrypt(key, nonce, msg, aad);
            Assert.True(WireGuardCrypto.XAeadDecrypt(key, nonce, enc, out var dec, aad));
            Assert.Equal(msg, dec);
        }

        [Fact]
        public void WireGuardConfig_ParsesStandardConfAndMatchesAllowedIps()
        {
            var priv = Convert.ToBase64String(WireGuardCrypto.GeneratePrivateKey());
            var peerPub = Convert.ToBase64String(WireGuardCrypto.PublicFromPrivate(WireGuardCrypto.GeneratePrivateKey()));
            string conf = $@"
[Interface]
PrivateKey = {priv}
Address = 10.66.66.5/24, fd42:42:42::5/64
MTU = 1380
DNS = 1.1.1.1

[Peer]
PublicKey = {peerPub}
Endpoint = home.example.com:51820
AllowedIPs = 192.168.1.0/24, 10.66.66.0/24
PersistentKeepalive = 25
";
            var cfg = WireGuardConfig.Parse(conf);
            Assert.True(cfg.IsValid, cfg.ValidationError);
            Assert.Equal("10.66.66.5", cfg.LocalIpString);
            Assert.Equal(1380, cfg.Mtu);
            Assert.Equal("home.example.com", cfg.EndpointHost);
            Assert.Equal(51820, cfg.EndpointPort);
            Assert.Equal(25, cfg.PersistentKeepaliveSec);
            Assert.True(cfg.MatchesAllowedIp("192.168.1.10"));
            Assert.True(cfg.MatchesAllowedIp("10.66.66.1"));
            Assert.False(cfg.MatchesAllowedIp("8.8.8.8"));
            // A name is tunnelled until it is resolved; an IPv6 address never is.
            Assert.True(cfg.MatchesAllowedIp("music.home.arpa"));
            Assert.False(cfg.MatchesAllowedIp("fd42:42:42::9"));
            Assert.False(cfg.MatchesAllowedIp("[fd42:42:42::9]"));
        }

        [Theory]
        [InlineData(1420, 1280)]
        [InlineData(1500, 1280)]
        [InlineData(1280, 1240)]
        [InlineData(576, 536)]
        public void UserspaceTcpStack_CapsSegmentSizeForNarrowLinks(int mtu, int expected)
        {
            using (var stack = new UserspaceTcpStack(0x0A000002, mtu, _ => { }))
                Assert.Equal(expected, stack.MaxSegmentSize);
        }

        [Fact]
        public void WireGuardSession_CompletesHandshakeEncryptsTrafficAndBlocksReplay()
        {
            var initPriv = WireGuardCrypto.GeneratePrivateKey();
            var initPub = WireGuardCrypto.PublicFromPrivate(initPriv);
            var respPriv = WireGuardCrypto.GeneratePrivateKey();
            var respPub = WireGuardCrypto.PublicFromPrivate(respPriv);
            var psk = WireGuardCrypto.RandomBytes(32);

            var initiator = new WireGuardSession(initPriv, respPub, psk);
            var responder = new WireGuardSession(respPriv, initPub, psk);

            byte[] msg1 = initiator.CreateInitiationPacket();
            Assert.Equal(148, msg1.Length);
            Assert.True(responder.TryAcceptInitiationAndCreateResponse(msg1, out byte[] msg2));
            Assert.Equal(92, msg2.Length);
            Assert.True(initiator.ProcessHandshakeResponse(msg2));
            Assert.True(initiator.HasActiveSession);
            Assert.True(responder.HasActiveSession);

            // Fake IPv4 packet (28 bytes)
            byte[] ipPkt = new byte[28];
            ipPkt[0] = 0x45;
            ipPkt[2] = 0;
            ipPkt[3] = 28;
            ipPkt[20] = 0xDE;
            ipPkt[27] = 0xAD;

            byte[] enc = initiator.EncryptDataPacket(ipPkt);
            Assert.NotNull(enc);
            Assert.True(responder.DecryptDataPacket(enc, out byte[] dec));
            Assert.Equal(ipPkt, dec);

            // Replay of exact same packet must be rejected
            Assert.False(responder.DecryptDataPacket(enc, out _));

            // Keepalive (empty) bidirectional test
            byte[] ka = responder.EncryptDataPacket(Array.Empty<byte>());
            Assert.True(initiator.DecryptDataPacket(ka, out byte[] decKa));
            Assert.Empty(decKa);
        }

        [Fact]
        public async Task UserspaceTcpStack_TransfersDataAndHandlesOutOfOrderOverWireGuard()
        {
            var clientPriv = WireGuardCrypto.GeneratePrivateKey();
            var clientPub = WireGuardCrypto.PublicFromPrivate(clientPriv);
            var serverPriv = WireGuardCrypto.GeneratePrivateKey();
            var serverPub = WireGuardCrypto.PublicFromPrivate(serverPriv);

            var wgClient = new WireGuardSession(clientPriv, serverPub);
            var wgServer = new WireGuardSession(serverPriv, clientPub);
            byte[] m1 = wgClient.CreateInitiationPacket();
            Assert.True(wgServer.TryAcceptInitiationAndCreateResponse(m1, out byte[] m2));
            Assert.True(wgClient.ProcessHandshakeResponse(m2));

            uint clientIp = 0x0A080002u; // 10.8.0.2
            uint serverIp = 0xC0A8010Au; // 192.168.1.10
            ushort serverPort = 8095;

            var serverReceivedApp = new List<byte>();
            uint serverSeq = 50000;
            uint clientIsn = 0;
            bool synHandled = false;

            UserspaceTcpStack tcpStack = null;
            tcpStack = new UserspaceTcpStack(clientIp, 1420, rawIp =>
            {
                // Client IP -> WireGuard Encrypt -> WireGuard Decrypt -> Simulated Server TCP
                byte[] wire = wgClient.EncryptDataPacket(rawIp);
                Assert.True(wgServer.DecryptDataPacket(wire, out byte[] srvIp));

                int ihl = (srvIp[0] & 0x0F) * 4;
                ushort srcPort = (ushort)((srvIp[ihl] << 8) | srvIp[ihl + 1]);
                uint seq = UserspaceTcpStack.ReadBeUInt32(srvIp, ihl + 4);
                int dataOff = ((srvIp[ihl + 12] >> 4) & 0x0F) * 4;
                byte flags = srvIp[ihl + 13];
                int payLen = srvIp.Length - (ihl + dataOff);

                if ((flags & 0x02) != 0 && !synHandled)
                {
                    synHandled = true;
                    clientIsn = seq + 1;
                    // Build SYN+ACK back through WireGuard
                    byte[] synAck = BuildTestTcpIpPacket(serverIp, serverPort, clientIp, srcPort, serverSeq, clientIsn, 0x12, Array.Empty<byte>());
                    serverSeq++;
                    byte[] wireBack = wgServer.EncryptDataPacket(synAck);
                    Assert.True(wgClient.DecryptDataPacket(wireBack, out byte[] cliIp));
                    tcpStack.OnIncomingIpPacket(cliIp);
                }
                else if (payLen > 0)
                {
                    for (int k = 0; k < payLen; k++) serverReceivedApp.Add(srvIp[ihl + dataOff + k]);
                    uint ackVal = seq + (uint)payLen;
                    // Send out-of-order response chunks (" World!" first, then "Hello,") plus FIN
                    byte[] part2 = Encoding.ASCII.GetBytes(" World!");
                    byte[] part1 = Encoding.ASCII.GetBytes("Hello,");

                    byte[] pkt2 = BuildTestTcpIpPacket(serverIp, serverPort, clientIp, srcPort, serverSeq + (uint)part1.Length, ackVal, 0x19, part2); // PSH+ACK+FIN
                    byte[] pkt1 = BuildTestTcpIpPacket(serverIp, serverPort, clientIp, srcPort, serverSeq, ackVal, 0x18, part1); // PSH+ACK

                    // Deliver part 2 before part 1 intentionally!
                    Assert.True(wgClient.DecryptDataPacket(wgServer.EncryptDataPacket(pkt2), out byte[] cliPkt2));
                    Assert.True(wgClient.DecryptDataPacket(wgServer.EncryptDataPacket(pkt1), out byte[] cliPkt1));
                    tcpStack.OnIncomingIpPacket(cliPkt2);
                    tcpStack.OnIncomingIpPacket(cliPkt1);
                }
            });

            using var _cleanup = tcpStack;
            using var stream = await tcpStack.ConnectAsync(serverIp, serverPort, 3000);
            byte[] req = Encoding.ASCII.GetBytes("GET /ws HTTP/1.1\r\n\r\n");
            await stream.WriteAsync(req, 0, req.Length);

            byte[] rxBuf = new byte[256];
            var allRead = new List<byte>();
            while (true)
            {
                int n = await stream.ReadAsync(rxBuf, 0, rxBuf.Length, new CancellationTokenSource(2000).Token);
                if (n == 0) break;
                for (int i = 0; i < n; i++) allRead.Add(rxBuf[i]);
            }

            Assert.Equal("GET /ws HTTP/1.1\r\n\r\n", Encoding.ASCII.GetString(serverReceivedApp.ToArray()));
            Assert.Equal("Hello, World!", Encoding.ASCII.GetString(allRead.ToArray()));
        }

        [Fact]
        public async Task UserspaceTcpStack_UsesHeldSegmentThatARetransmissionOverlaps()
        {
            uint clientIp = 0x0A080002u, serverIp = 0xC0A8010Au;
            ushort serverPort = 8097, clientPort = 0;
            uint clientIsn = 0, serverSeq = 70000;
            UserspaceTcpStack stack = null;
            stack = new UserspaceTcpStack(clientIp, 1420, ip =>
            {
                if ((ip[33] & 0x02) == 0) return;
                clientPort = (ushort)((ip[20] << 8) | ip[21]);
                clientIsn = UserspaceTcpStack.ReadBeUInt32(ip, 24) + 1;
                stack.OnIncomingIpPacket(BuildTestTcpIpPacket(serverIp, serverPort, clientIp, clientPort, serverSeq, clientIsn, 0x12, Array.Empty<byte>()));
            });
            using var cleanup = stack;
            using var stream = await stack.ConnectAsync(serverIp, serverPort, 3000);
            uint first = serverSeq + 1;

            byte[] data = Encoding.ASCII.GetBytes("0123456789abcdefghij");
            // Bytes 10..19 arrive early and are held; then bytes 0..14 arrive, overlapping them.
            stack.OnIncomingIpPacket(BuildTestTcpIpPacket(serverIp, serverPort, clientIp, clientPort, first + 10, clientIsn, 0x10, data.Skip(10).ToArray()));
            stack.OnIncomingIpPacket(BuildTestTcpIpPacket(serverIp, serverPort, clientIp, clientPort, first, clientIsn, 0x10, data.Take(15).ToArray()));

            var got = new List<byte>();
            var buf = new byte[64];
            while (got.Count < data.Length)
            {
                int n = await stream.ReadAsync(buf, 0, buf.Length, new CancellationTokenSource(2000).Token);
                Assert.True(n > 0);
                got.AddRange(buf.Take(n));
            }
            Assert.Equal("0123456789abcdefghij", Encoding.ASCII.GetString(got.ToArray()));
        }

        private static byte[] BuildTestTcpIpPacket(uint srcIp, ushort srcPort, uint dstIp, ushort dstPort, uint seq, uint ack, byte flags, byte[] payload)
        {
            int total = 40 + payload.Length;
            var p = new byte[total];
            p[0] = 0x45;
            p[2] = (byte)(total >> 8);
            p[3] = (byte)(total & 0xFF);
            p[8] = 64;
            p[9] = 6;
            UserspaceTcpStack.WriteBeUInt32(p, 12, srcIp);
            UserspaceTcpStack.WriteBeUInt32(p, 16, dstIp);
            p[20] = (byte)(srcPort >> 8);
            p[21] = (byte)(srcPort & 0xFF);
            p[22] = (byte)(dstPort >> 8);
            p[23] = (byte)(dstPort & 0xFF);
            UserspaceTcpStack.WriteBeUInt32(p, 24, seq);
            UserspaceTcpStack.WriteBeUInt32(p, 28, ack);
            p[32] = 0x50;
            p[33] = flags;
            p[34] = 0xFF;
            p[35] = 0xFF;
            Buffer.BlockCopy(payload, 0, p, 40, payload.Length);
            return p;
        }

        [Fact]
        public async Task WgHttpClient_ReadsChunkedResponseAccurately()
        {
            string rawHttp =
                "HTTP/1.1 200 OK\r\n" +
                "Content-Type: text/plain\r\n" +
                "Transfer-Encoding: chunked\r\n\r\n" +
                "5\r\nHello\r\n" +
                "8\r\n, MAFlow\r\n" +
                "0\r\n\r\n";

            using var pipe = new BidirectionalTestStream(Encoding.ASCII.GetBytes(rawHttp));
            using var resp = await WgHttpClient.SendGetAsync(pipe, "192.168.1.10:8095", "/test");
            Assert.Equal(200, resp.StatusCode);
            Assert.Equal("text/plain", resp.ContentType);

            byte[] body = await WgHttpClient.ReadAllBytesAsync(resp);
            Assert.Equal("Hello, MAFlow", Encoding.ASCII.GetString(body));
            Assert.Contains("GET /test HTTP/1.1", Encoding.ASCII.GetString(pipe.WrittenBytes));
        }

        [Fact]
        public async Task WgWebSocketClient_UpgradesSendsMaskedAndReceivesFrames()
        {
            byte[] greeting = Encoding.UTF8.GetBytes("{\"server_version\":\"2.10.9\"}");
            byte[] wsFrame = new byte[2 + greeting.Length];
            wsFrame[0] = 0x81; // FIN + Text
            wsFrame[1] = (byte)greeting.Length;
            Buffer.BlockCopy(greeting, 0, wsFrame, 2, greeting.Length);

            byte[] upgradeResp = Encoding.ASCII.GetBytes("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n\r\n");
            byte[] rxBytes = new byte[upgradeResp.Length + wsFrame.Length];
            Buffer.BlockCopy(upgradeResp, 0, rxBytes, 0, upgradeResp.Length);
            Buffer.BlockCopy(wsFrame, 0, rxBytes, upgradeResp.Length, wsFrame.Length);

            using var pipe = new BidirectionalTestStream(rxBytes);
            using var ws = new WgWebSocketClient(pipe);
            await ws.HandshakeAsync("192.168.1.10:8095", "/ws");

            string received = await ws.ReceiveTextAsync();
            Assert.Equal("{\"server_version\":\"2.10.9\"}", received);

            await ws.SendTextAsync("{\"command\":\"players/all\"}");
            byte[] tx = pipe.WrittenBytes;
            string reqPart = Encoding.ASCII.GetString(tx);
            Assert.Contains("GET /ws HTTP/1.1", reqPart);
            // Check masked client frame starts after \r\n\r\n
            int hdrEnd = reqPart.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4;
            Assert.Equal(0x81, tx[hdrEnd]);
            Assert.Equal(0x80 | 25, tx[hdrEnd + 1]); // MASK bit set + 25 byte JSON
        }

        [Theory]
        [InlineData("\r")]   // what a UWP TextBox returns after the QR text is pasted into it
        [InlineData("\r\n")]
        [InlineData("\n")]
        public void WireGuardConfig_ParsesAnyLineEnding(string eol)
        {
            var priv = Convert.ToBase64String(WireGuardCrypto.GeneratePrivateKey());
            var peerPub = Convert.ToBase64String(WireGuardCrypto.PublicFromPrivate(WireGuardCrypto.GeneratePrivateKey()));
            string conf = string.Join(eol, "[Interface]", $"PrivateKey = {priv}", "Address = 10.6.0.2/24", "",
                "[Peer]", $"PublicKey = {peerPub}", "Endpoint = pivpn.home.arpa:51820", "AllowedIPs = 0.0.0.0/0", "");

            var cfg = WireGuardConfig.Parse(conf);
            Assert.True(cfg.IsValid, cfg.ValidationError);
        }

        [Fact]
        public void WgQrHelper_DecodesPiVpnWireGuardConfigFromBgraPixels()
        {
            var priv = Convert.ToBase64String(WireGuardCrypto.GeneratePrivateKey());
            var peerPub = Convert.ToBase64String(WireGuardCrypto.PublicFromPrivate(WireGuardCrypto.GeneratePrivateKey()));
            string conf = $"[Interface]\nPrivateKey = {priv}\nAddress = 10.6.0.2/24\nDNS = 10.6.0.1\n\n[Peer]\nPublicKey = {peerPub}\nEndpoint = pivpn.home.arpa:51820\nAllowedIPs = 0.0.0.0/0, ::/0\n";

            var writer = new ZXing.BarcodeWriterPixelData
            {
                Format = ZXing.BarcodeFormat.QR_CODE,
                Options = new ZXing.Common.EncodingOptions { Width = 320, Height = 320, Margin = 4 }
            };
            var pixelData = writer.Write(conf);

            string decoded = WgQrHelper.DecodeQrFromBgra32(pixelData.Pixels, pixelData.Width, pixelData.Height);
            Assert.Equal(conf, decoded);

            var parsed = WireGuardConfig.Parse(decoded);
            Assert.True(parsed.IsValid, parsed.ValidationError);
            Assert.Equal("10.6.0.2", parsed.LocalIpString);
            Assert.Equal("pivpn.home.arpa", parsed.EndpointHost);
        }

        private sealed class BidirectionalTestStream : Stream
        {
            private readonly MemoryStream _rx;
            private readonly MemoryStream _tx = new MemoryStream();
            public BidirectionalTestStream(byte[] incoming) { _rx = new MemoryStream(incoming); }
            public byte[] WrittenBytes => _tx.ToArray();
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => _rx.Length;
            public override long Position { get => _rx.Position; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => _rx.Read(buffer, offset, count);
            public override void Write(byte[] buffer, int offset, int count) => _tx.Write(buffer, offset, count);
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }
    }
}
