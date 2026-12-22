using System;
using System.Text;

namespace MAFlow.Services.WireGuard
{
    public sealed class WireGuardKeypair
    {
        public uint LocalIndex { get; set; }
        public uint RemoteIndex { get; set; }
        public byte[] SendKey { get; set; }
        public byte[] RecvKey { get; set; }
        public ulong SendCounter;
        public ulong RecvMaxCounter;
        public ulong RecvBitmap;
        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    }

    /// <summary>
    /// Pure Noise_IKpsk2 WireGuard protocol state machine (Type 1..4 messages).
    /// Independent of sockets so it can be unit-tested deterministically.
    /// </summary>
    public sealed class WireGuardSession
    {
        private static readonly byte[] ConstructionBytes = Encoding.ASCII.GetBytes("Noise_IKpsk2_25519_ChaChaPoly_BLAKE2s");
        private static readonly byte[] IdentifierBytes = Encoding.ASCII.GetBytes("WireGuard v1 zx2c4 Jason@zx2c4.com");
        private static readonly byte[] LabelMac1Bytes = Encoding.ASCII.GetBytes("mac1----");
        private static readonly byte[] LabelCookieBytes = Encoding.ASCII.GetBytes("cookie--");

        private readonly byte[] _localPriv;
        private readonly byte[] _localPub;
        private readonly byte[] _peerPub;
        private readonly byte[] _psk;
        private readonly object _stateLock = new object();

        // In-progress handshake state (Initiator)
        private uint _hsLocalIdx;
        private byte[] _hsEphemeralPriv;
        private byte[] _hsChainingKey;
        private byte[] _hsHash;
        private byte[] _lastMac1Sent;

        // Cookie state (Type 3)
        private byte[] _cookie;
        private DateTime _cookieTimeUtc = DateTime.MinValue;

        // Active & previous keypairs (for smooth rekeying)
        private WireGuardKeypair _current;
        private WireGuardKeypair _previous;

        public WireGuardSession(byte[] localPrivateKey, byte[] peerPublicKey, byte[] presharedKey = null)
        {
            if (localPrivateKey == null || localPrivateKey.Length != 32)
                throw new ArgumentException("Invalid local private key");
            if (peerPublicKey == null || peerPublicKey.Length != 32)
                throw new ArgumentException("Invalid peer public key");

            _localPriv = (byte[])localPrivateKey.Clone();
            _localPub = WireGuardCrypto.PublicFromPrivate(_localPriv);
            _peerPub = (byte[])peerPublicKey.Clone();
            _psk = (presharedKey != null && presharedKey.Length == 32) ? (byte[])presharedKey.Clone() : new byte[32];
        }

        public bool HasActiveSession
        {
            get { lock (_stateLock) return _current != null && (DateTime.UtcNow - _current.CreatedUtc).TotalSeconds < 180; }
        }

        public DateTime LastHandshakeUtc
        {
            get { lock (_stateLock) return _current?.CreatedUtc ?? DateTime.MinValue; }
        }

        public byte[] CreateInitiationPacket()
        {
            lock (_stateLock)
            {
                var ck = WireGuardCrypto.Blake2sHash(ConstructionBytes);
                var h = WireGuardCrypto.Blake2sConcat(ck, IdentifierBytes);
                h = WireGuardCrypto.Blake2sConcat(h, _peerPub);

                var ePriv = WireGuardCrypto.GeneratePrivateKey();
                var ePub = WireGuardCrypto.PublicFromPrivate(ePriv);
                uint localIdx = BitConverter.ToUInt32(WireGuardCrypto.RandomBytes(4), 0);
                if (localIdx == 0) localIdx = 1;

                ck = WireGuardCrypto.Kdf1(ck, ePub);
                h = WireGuardCrypto.Blake2sConcat(h, ePub);

                var es = WireGuardCrypto.X25519(ePriv, _peerPub);
                if (WireGuardCrypto.IsAllZero(es)) throw new InvalidOperationException("Weak peer public key");
                WireGuardCrypto.Kdf2(ck, es, out ck, out var k1);
                var encStatic = WireGuardCrypto.AeadEncrypt(k1, 0, _localPub, h);
                h = WireGuardCrypto.Blake2sConcat(h, encStatic);

                var ss = WireGuardCrypto.X25519(_localPriv, _peerPub);
                WireGuardCrypto.Kdf2(ck, ss, out ck, out var k2);
                var encTimestamp = WireGuardCrypto.AeadEncrypt(k2, 0, WireGuardCrypto.Tai64nNow(), h);
                h = WireGuardCrypto.Blake2sConcat(h, encTimestamp);

                var msg = new byte[148];
                msg[0] = 0x01;
                WireGuardCrypto.WriteLeUInt32(msg, 4, localIdx);
                Buffer.BlockCopy(ePub, 0, msg, 8, 32);
                Buffer.BlockCopy(encStatic, 0, msg, 40, 48);
                Buffer.BlockCopy(encTimestamp, 0, msg, 88, 28);

                var mac1Key = WireGuardCrypto.Blake2sConcat(LabelMac1Bytes, _peerPub);
                var prefix116 = new byte[116];
                Buffer.BlockCopy(msg, 0, prefix116, 0, 116);
                var mac1 = WireGuardCrypto.Blake2sMac(mac1Key, prefix116, 16);
                Buffer.BlockCopy(mac1, 0, msg, 116, 16);

                if (_cookie != null && (DateTime.UtcNow - _cookieTimeUtc).TotalSeconds < 120)
                {
                    var prefix132 = new byte[132];
                    Buffer.BlockCopy(msg, 0, prefix132, 0, 132);
                    var mac2 = WireGuardCrypto.Blake2sMac(_cookie, prefix132, 16);
                    Buffer.BlockCopy(mac2, 0, msg, 132, 16);
                }

                _hsLocalIdx = localIdx;
                _hsEphemeralPriv = ePriv;
                _hsChainingKey = ck;
                _hsHash = h;
                _lastMac1Sent = mac1;
                return msg;
            }
        }

        public bool ProcessHandshakeResponse(byte[] packet)
        {
            if (packet == null || packet.Length != 92 || packet[0] != 0x02) return false;
            lock (_stateLock)
            {
                if (_hsEphemeralPriv == null || _hsChainingKey == null || _hsHash == null) return false;

                uint remoteIdx = WireGuardCrypto.ReadLeUInt32(packet, 4);
                uint recvIdx = WireGuardCrypto.ReadLeUInt32(packet, 8);
                if (recvIdx != _hsLocalIdx) return false;

                var eRespPub = new byte[32];
                Buffer.BlockCopy(packet, 12, eRespPub, 0, 32);
                var encEmpty = new byte[16];
                Buffer.BlockCopy(packet, 44, encEmpty, 0, 16);

                var ck = WireGuardCrypto.Kdf1(_hsChainingKey, eRespPub);
                var h = WireGuardCrypto.Blake2sConcat(_hsHash, eRespPub);

                var ee = WireGuardCrypto.X25519(_hsEphemeralPriv, eRespPub);
                var se = WireGuardCrypto.X25519(_localPriv, eRespPub);
                if (WireGuardCrypto.IsAllZero(ee) || WireGuardCrypto.IsAllZero(se)) return false;

                ck = WireGuardCrypto.Kdf1(ck, ee);
                ck = WireGuardCrypto.Kdf1(ck, se);
                WireGuardCrypto.Kdf3(ck, _psk, out ck, out var tau, out var k);
                h = WireGuardCrypto.Blake2sConcat(h, tau);

                if (!WireGuardCrypto.AeadDecrypt(k, 0, encEmpty, out var emptyPt, h) || emptyPt.Length != 0)
                    return false;

                h = WireGuardCrypto.Blake2sConcat(h, encEmpty);
                WireGuardCrypto.Kdf2(ck, Array.Empty<byte>(), out var sendKey, out var recvKey);

                _previous = _current;
                _current = new WireGuardKeypair
                {
                    LocalIndex = _hsLocalIdx,
                    RemoteIndex = remoteIdx,
                    SendKey = sendKey,
                    RecvKey = recvKey,
                    CreatedUtc = DateTime.UtcNow
                };

                Array.Clear(_hsEphemeralPriv, 0, _hsEphemeralPriv.Length);
                _hsEphemeralPriv = null;
                _hsChainingKey = null;
                _hsHash = null;
                return true;
            }
        }

        /// <summary>
        /// Responder handshake support (used in unit tests to simulate a real WireGuard server peer).
        /// </summary>
        public bool TryAcceptInitiationAndCreateResponse(byte[] initPacket, out byte[] responsePacket)
        {
            responsePacket = null;
            if (initPacket == null || initPacket.Length != 148 || initPacket[0] != 0x01) return false;

            uint peerSenderIdx = WireGuardCrypto.ReadLeUInt32(initPacket, 4);
            var eInitPub = new byte[32];
            var encStatic = new byte[48];
            var encTimestamp = new byte[28];
            Buffer.BlockCopy(initPacket, 8, eInitPub, 0, 32);
            Buffer.BlockCopy(initPacket, 40, encStatic, 0, 48);
            Buffer.BlockCopy(initPacket, 88, encTimestamp, 0, 28);

            var ck = WireGuardCrypto.Blake2sHash(ConstructionBytes);
            var h = WireGuardCrypto.Blake2sConcat(ck, IdentifierBytes);
            h = WireGuardCrypto.Blake2sConcat(h, _localPub);
            ck = WireGuardCrypto.Kdf1(ck, eInitPub);
            h = WireGuardCrypto.Blake2sConcat(h, eInitPub);

            var es = WireGuardCrypto.X25519(_localPriv, eInitPub);
            WireGuardCrypto.Kdf2(ck, es, out ck, out var k1);
            if (!WireGuardCrypto.AeadDecrypt(k1, 0, encStatic, out var initStaticPub, h) || initStaticPub.Length != 32)
                return false;
            h = WireGuardCrypto.Blake2sConcat(h, encStatic);

            // Verify peer static matches expected peer
            int diff = 0;
            for (int i = 0; i < 32; i++) diff |= initStaticPub[i] ^ _peerPub[i];
            if (diff != 0) return false;

            var ss = WireGuardCrypto.X25519(_localPriv, _peerPub);
            WireGuardCrypto.Kdf2(ck, ss, out ck, out var k2);
            if (!WireGuardCrypto.AeadDecrypt(k2, 0, encTimestamp, out var ts, h) || ts.Length != 12)
                return false;
            h = WireGuardCrypto.Blake2sConcat(h, encTimestamp);

            // Generate response
            var eRespPriv = WireGuardCrypto.GeneratePrivateKey();
            var eRespPub = WireGuardCrypto.PublicFromPrivate(eRespPriv);
            uint localIdx = BitConverter.ToUInt32(WireGuardCrypto.RandomBytes(4), 0);
            if (localIdx == 0) localIdx = 2;

            ck = WireGuardCrypto.Kdf1(ck, eRespPub);
            h = WireGuardCrypto.Blake2sConcat(h, eRespPub);
            ck = WireGuardCrypto.Kdf1(ck, WireGuardCrypto.X25519(eRespPriv, eInitPub));
            ck = WireGuardCrypto.Kdf1(ck, WireGuardCrypto.X25519(eRespPriv, _peerPub));
            WireGuardCrypto.Kdf3(ck, _psk, out ck, out var tau, out var k3);
            h = WireGuardCrypto.Blake2sConcat(h, tau);

            var encEmpty = WireGuardCrypto.AeadEncrypt(k3, 0, Array.Empty<byte>(), h);
            h = WireGuardCrypto.Blake2sConcat(h, encEmpty);
            WireGuardCrypto.Kdf2(ck, Array.Empty<byte>(), out var t0, out var t1);

            responsePacket = new byte[92];
            responsePacket[0] = 0x02;
            WireGuardCrypto.WriteLeUInt32(responsePacket, 4, localIdx);
            WireGuardCrypto.WriteLeUInt32(responsePacket, 8, peerSenderIdx);
            Buffer.BlockCopy(eRespPub, 0, responsePacket, 12, 32);
            Buffer.BlockCopy(encEmpty, 0, responsePacket, 44, 16);

            var mac1Key = WireGuardCrypto.Blake2sConcat(LabelMac1Bytes, _peerPub);
            var prefix60 = new byte[60];
            Buffer.BlockCopy(responsePacket, 0, prefix60, 0, 60);
            var mac1 = WireGuardCrypto.Blake2sMac(mac1Key, prefix60, 16);
            Buffer.BlockCopy(mac1, 0, responsePacket, 60, 16);

            lock (_stateLock)
            {
                _previous = _current;
                _current = new WireGuardKeypair
                {
                    LocalIndex = localIdx,
                    RemoteIndex = peerSenderIdx,
                    SendKey = t1, // Responder swaps send/recv relative to Initiator
                    RecvKey = t0,
                    CreatedUtc = DateTime.UtcNow
                };
            }
            return true;
        }

        public bool ProcessCookieReply(byte[] packet)
        {
            if (packet == null || packet.Length != 64 || packet[0] != 0x03) return false;
            lock (_stateLock)
            {
                if (_lastMac1Sent == null) return false;
                uint recvIdx = WireGuardCrypto.ReadLeUInt32(packet, 4);
                if (recvIdx != _hsLocalIdx) return false;

                var nonce24 = new byte[24];
                var encCookie = new byte[32];
                Buffer.BlockCopy(packet, 8, nonce24, 0, 24);
                Buffer.BlockCopy(packet, 32, encCookie, 0, 32);

                var cookieKey = WireGuardCrypto.Blake2sConcat(LabelCookieBytes, _peerPub);
                if (!WireGuardCrypto.XAeadDecrypt(cookieKey, nonce24, encCookie, out var cookie, _lastMac1Sent) || cookie.Length != 16)
                    return false;

                _cookie = cookie;
                _cookieTimeUtc = DateTime.UtcNow;
                return true;
            }
        }

        public byte[] EncryptDataPacket(byte[] ipPacketOrEmpty)
        {
            lock (_stateLock)
            {
                if (_current == null) return null;
                ulong counter = _current.SendCounter++;

                byte[] padded;
                if (ipPacketOrEmpty == null || ipPacketOrEmpty.Length == 0)
                {
                    padded = Array.Empty<byte>();
                }
                else
                {
                    int paddedLen = (ipPacketOrEmpty.Length + 15) & ~15;
                    padded = new byte[paddedLen];
                    Buffer.BlockCopy(ipPacketOrEmpty, 0, padded, 0, ipPacketOrEmpty.Length);
                }

                var encrypted = WireGuardCrypto.AeadEncrypt(_current.SendKey, counter, padded);
                var packet = new byte[16 + encrypted.Length];
                packet[0] = 0x04;
                WireGuardCrypto.WriteLeUInt32(packet, 4, _current.RemoteIndex);
                WireGuardCrypto.WriteLeUInt64(packet, 8, counter);
                Buffer.BlockCopy(encrypted, 0, packet, 16, encrypted.Length);
                return packet;
            }
        }

        public bool DecryptDataPacket(byte[] packet, out byte[] ipPacket)
        {
            ipPacket = null;
            if (packet == null || packet.Length < 32 || packet[0] != 0x04) return false;

            uint recvIdx = WireGuardCrypto.ReadLeUInt32(packet, 4);
            ulong counter = WireGuardCrypto.ReadLeUInt64(packet, 8);
            var ct = new byte[packet.Length - 16];
            Buffer.BlockCopy(packet, 16, ct, 0, ct.Length);

            lock (_stateLock)
            {
                WireGuardKeypair kp = null;
                if (_current != null && _current.LocalIndex == recvIdx) kp = _current;
                else if (_previous != null && _previous.LocalIndex == recvIdx) kp = _previous;
                if (kp == null) return false;

                if (!CheckReplayWindow(kp, counter, commit: false)) return false;
                if (!WireGuardCrypto.AeadDecrypt(kp.RecvKey, counter, ct, out var padded)) return false;
                CheckReplayWindow(kp, counter, commit: true);

                if (padded.Length == 0)
                {
                    ipPacket = Array.Empty<byte>();
                    return true;
                }

                if (padded.Length < 20 || (padded[0] >> 4) != 4)
                {
                    ipPacket = Array.Empty<byte>();
                    return true;
                }

                int totalLen = (padded[2] << 8) | padded[3];
                if (totalLen <= 0 || totalLen > padded.Length) return false;
                ipPacket = new byte[totalLen];
                Buffer.BlockCopy(padded, 0, ipPacket, 0, totalLen);
                return true;
            }
        }

        private static bool CheckReplayWindow(WireGuardKeypair kp, ulong counter, bool commit)
        {
            const ulong WindowSize = 64;
            if (counter > kp.RecvMaxCounter)
            {
                if (commit)
                {
                    ulong shift = counter - kp.RecvMaxCounter;
                    kp.RecvBitmap = shift >= WindowSize ? 1uL : ((kp.RecvBitmap << (int)shift) | 1uL);
                    kp.RecvMaxCounter = counter;
                }
                return true;
            }

            ulong diff = kp.RecvMaxCounter - counter;
            if (diff >= WindowSize) return false;
            ulong mask = 1uL << (int)diff;
            if ((kp.RecvBitmap & mask) != 0) return false;
            if (commit) kp.RecvBitmap |= mask;
            return true;
        }
    }
}
