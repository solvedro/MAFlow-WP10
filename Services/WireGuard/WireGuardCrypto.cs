using System;
using System.Security.Cryptography;

namespace MAFlow.Services.WireGuard
{
    /// <summary>
    /// Pure portable WireGuard cryptography primitives:
    /// - RFC 7693 BLAKE2s-256 + Noise HMAC/HKDF
    /// - RFC 7748 X25519 (Curve25519 ECDH)
    /// - RFC 8439 ChaCha20-Poly1305 AEAD &amp; XChaCha20-Poly1305
    /// - WireGuard TAI64N monotonic timestamp
    /// </summary>
    public static class WireGuardCrypto
    {
        private static long _lastTaiSec;
        private static uint _lastTaiNano;
        private static readonly object _taiLock = new object();

        public static byte[] RandomBytes(int count)
        {
            var buf = new byte[count];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(buf);
            }
            return buf;
        }

        public static byte[] GeneratePrivateKey()
        {
            var key = RandomBytes(32);
            key[0] &= 248;
            key[31] &= 127;
            key[31] |= 64;
            return key;
        }

        public static byte[] Tai64nNow()
        {
            var now = DateTimeOffset.UtcNow;
            long unixSec = now.ToUnixTimeSeconds();
            uint nano = (uint)((now.UtcTicks % TimeSpan.TicksPerSecond) * 100);

            lock (_taiLock)
            {
                if (unixSec < _lastTaiSec)
                {
                    unixSec = _lastTaiSec;
                    nano = _lastTaiNano + 1;
                }
                else if (unixSec == _lastTaiSec && nano <= _lastTaiNano)
                {
                    nano = _lastTaiNano + 1;
                }
                if (nano >= 1000000000u)
                {
                    unixSec++;
                    nano = 0;
                }
                _lastTaiSec = unixSec;
                _lastTaiNano = nano;
            }

            ulong taiSec = 0x400000000000000AuL + (ulong)unixSec;
            var outBuf = new byte[12];
            WriteBeUInt64(outBuf, 0, taiSec);
            WriteBeUInt32(outBuf, 8, nano);
            return outBuf;
        }

        #region BLAKE2s-256 (RFC 7693) & WireGuard KDF

        private static readonly uint[] Blake2sIv =
        {
            0x6A09E667u, 0xBB67AE85u, 0x3C6EF372u, 0xA54FF53Au,
            0x510E527Fu, 0x9B05688Cu, 0x1F83D9ABu, 0x5BE0CD19u
        };

        private static readonly byte[,] Blake2sSigma =
        {
            { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 },
            { 14, 10, 4, 8, 9, 15, 13, 6, 1, 12, 0, 2, 11, 7, 5, 3 },
            { 11, 8, 12, 0, 5, 2, 15, 13, 10, 14, 3, 6, 7, 1, 9, 4 },
            { 7, 9, 3, 1, 13, 12, 11, 14, 2, 6, 5, 10, 4, 0, 15, 8 },
            { 9, 0, 5, 7, 2, 4, 10, 15, 14, 1, 11, 12, 6, 8, 3, 13 },
            { 2, 12, 6, 10, 0, 11, 8, 3, 4, 13, 7, 5, 15, 14, 1, 9 },
            { 12, 5, 1, 15, 14, 13, 4, 10, 0, 7, 6, 3, 9, 2, 8, 11 },
            { 13, 11, 7, 14, 12, 1, 3, 9, 5, 0, 15, 4, 8, 6, 2, 10 },
            { 6, 15, 14, 9, 11, 3, 0, 8, 12, 2, 13, 7, 1, 4, 10, 5 },
            { 10, 2, 8, 4, 7, 6, 1, 5, 15, 11, 9, 14, 3, 12, 13, 0 }
        };

        public static byte[] Blake2sHash(byte[] data, byte[] key = null, int outLen = 32)
        {
            if (outLen <= 0 || outLen > 32) throw new ArgumentOutOfRangeException(nameof(outLen));
            int keyLen = key?.Length ?? 0;
            if (keyLen > 32) throw new ArgumentOutOfRangeException(nameof(key));

            uint[] h = new uint[8];
            Array.Copy(Blake2sIv, h, 8);
            h[0] ^= (uint)(0x01010000 | (keyLen << 8) | outLen);

            int dataLen = data?.Length ?? 0;
            byte[] block = new byte[64];
            ulong t = 0;

            if (keyLen > 0)
            {
                Array.Copy(key, 0, block, 0, keyLen);
                if (dataLen == 0)
                {
                    t = 64;
                    Blake2sCompress(h, block, t, true);
                    return ExtractBlake2sOut(h, outLen);
                }
                t = 64;
                Blake2sCompress(h, block, t, false);
                Array.Clear(block, 0, 64);
            }

            int offset = 0;
            while (dataLen - offset > 64)
            {
                Array.Copy(data, offset, block, 0, 64);
                t += 64;
                Blake2sCompress(h, block, t, false);
                offset += 64;
            }

            Array.Clear(block, 0, 64);
            int rem = dataLen - offset;
            if (rem > 0) Array.Copy(data, offset, block, 0, rem);
            t += (ulong)rem;
            Blake2sCompress(h, block, t, true);
            return ExtractBlake2sOut(h, outLen);
        }

        public static byte[] Blake2sConcat(params byte[][] chunks)
        {
            int total = 0;
            foreach (var c in chunks) if (c != null) total += c.Length;
            var buf = new byte[total];
            int p = 0;
            foreach (var c in chunks)
            {
                if (c == null || c.Length == 0) continue;
                Buffer.BlockCopy(c, 0, buf, p, c.Length);
                p += c.Length;
            }
            return Blake2sHash(buf, null, 32);
        }

        public static byte[] Blake2sMac(byte[] key, byte[] data, int outLen = 16) =>
            Blake2sHash(data, key, outLen);

        private static byte[] ExtractBlake2sOut(uint[] h, int outLen)
        {
            var outBuf = new byte[outLen];
            for (int i = 0; i < outLen; i++)
                outBuf[i] = (byte)(h[i >> 2] >> (8 * (i & 3)));
            return outBuf;
        }

        private static void Blake2sCompress(uint[] h, byte[] block, ulong t, bool last)
        {
            uint[] v = new uint[16];
            uint[] m = new uint[16];
            for (int i = 0; i < 8; i++) v[i] = h[i];
            for (int i = 0; i < 8; i++) v[i + 8] = Blake2sIv[i];

            v[12] ^= (uint)(t & 0xFFFFFFFFu);
            v[13] ^= (uint)(t >> 32);
            if (last) v[14] = ~v[14];

            for (int i = 0; i < 16; i++)
                m[i] = ReadLeUInt32(block, i * 4);

            for (int r = 0; r < 10; r++)
            {
                G(v, 0, 4, 8, 12, m[Blake2sSigma[r, 0]], m[Blake2sSigma[r, 1]]);
                G(v, 1, 5, 9, 13, m[Blake2sSigma[r, 2]], m[Blake2sSigma[r, 3]]);
                G(v, 2, 6, 10, 14, m[Blake2sSigma[r, 4]], m[Blake2sSigma[r, 5]]);
                G(v, 3, 7, 11, 15, m[Blake2sSigma[r, 6]], m[Blake2sSigma[r, 7]]);
                G(v, 0, 5, 10, 15, m[Blake2sSigma[r, 8]], m[Blake2sSigma[r, 9]]);
                G(v, 1, 6, 11, 12, m[Blake2sSigma[r, 10]], m[Blake2sSigma[r, 11]]);
                G(v, 2, 7, 8, 13, m[Blake2sSigma[r, 12]], m[Blake2sSigma[r, 13]]);
                G(v, 3, 4, 9, 14, m[Blake2sSigma[r, 14]], m[Blake2sSigma[r, 15]]);
            }

            for (int i = 0; i < 8; i++)
                h[i] ^= v[i] ^ v[i + 8];
        }

        private static void G(uint[] v, int a, int b, int c, int d, uint x, uint y)
        {
            v[a] += v[b] + x;
            v[d] = Rotr32(v[d] ^ v[a], 16);
            v[c] += v[d];
            v[b] = Rotr32(v[b] ^ v[c], 12);
            v[a] += v[b] + y;
            v[d] = Rotr32(v[d] ^ v[a], 8);
            v[c] += v[d];
            v[b] = Rotr32(v[b] ^ v[c], 7);
        }

        public static byte[] HmacBlake2s(byte[] key, byte[] data)
        {
            var padKey = new byte[64];
            if (key.Length > 64)
            {
                var hk = Blake2sHash(key);
                Buffer.BlockCopy(hk, 0, padKey, 0, hk.Length);
            }
            else
            {
                Buffer.BlockCopy(key, 0, padKey, 0, key.Length);
            }

            var iPad = new byte[64];
            var oPad = new byte[64];
            for (int i = 0; i < 64; i++)
            {
                iPad[i] = (byte)(padKey[i] ^ 0x36);
                oPad[i] = (byte)(padKey[i] ^ 0x5C);
            }

            var inner = Blake2sConcat(iPad, data ?? Array.Empty<byte>());
            return Blake2sConcat(oPad, inner);
        }

        public static byte[] Kdf1(byte[] key, byte[] input)
        {
            var prk = HmacBlake2s(key, input);
            return HmacBlake2s(prk, new byte[] { 0x01 });
        }

        public static void Kdf2(byte[] key, byte[] input, out byte[] t0, out byte[] t1)
        {
            var prk = HmacBlake2s(key, input);
            t0 = HmacBlake2s(prk, new byte[] { 0x01 });
            var buf1 = new byte[t0.Length + 1];
            Buffer.BlockCopy(t0, 0, buf1, 0, t0.Length);
            buf1[t0.Length] = 0x02;
            t1 = HmacBlake2s(prk, buf1);
        }

        public static void Kdf3(byte[] key, byte[] input, out byte[] t0, out byte[] t1, out byte[] t2)
        {
            Kdf2(key, input, out t0, out t1);
            var prk = HmacBlake2s(key, input);
            var buf2 = new byte[t1.Length + 1];
            Buffer.BlockCopy(t1, 0, buf2, 0, t1.Length);
            buf2[t1.Length] = 0x03;
            t2 = HmacBlake2s(prk, buf2);
        }

        #endregion

        #region X25519 (RFC 7748)

        private static readonly byte[] BasePoint9 =
        {
            9, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0
        };

        public static byte[] PublicFromPrivate(byte[] privateKey)
        {
            return X25519(privateKey, BasePoint9);
        }

        public static byte[] X25519(byte[] scalar, byte[] uCoord)
        {
            if (scalar == null || scalar.Length != 32) throw new ArgumentException("Invalid scalar length");
            if (uCoord == null || uCoord.Length != 32) throw new ArgumentException("Invalid u-coord length");

            byte[] k = new byte[32];
            Buffer.BlockCopy(scalar, 0, k, 0, 32);
            k[0] &= 248;
            k[31] &= 127;
            k[31] |= 64;

            long[] x = new long[16];
            Unpack25519(x, uCoord);
            long[] a = new long[16];
            long[] b = new long[16];
            long[] c = new long[16];
            long[] d = new long[16];
            long[] e = new long[16];
            long[] f = new long[16];
            Array.Copy(x, b, 16);
            a[0] = 1;
            d[0] = 1;

            long[] _121665 = new long[16];
            _121665[0] = 0xDB41;
            _121665[1] = 1;

            for (int i = 254; i >= 0; i--)
            {
                long r = (k[i >> 3] >> (i & 7)) & 1;
                Sel25519(a, b, r);
                Sel25519(c, d, r);
                Add25519(e, a, c);
                Sub25519(a, a, c);
                Add25519(c, b, d);
                Sub25519(b, b, d);
                Mul25519(d, e, e);
                Mul25519(f, a, a);
                Mul25519(a, c, a);
                Mul25519(c, b, e);
                Add25519(e, a, c);
                Sub25519(a, a, c);
                Mul25519(b, a, a);
                Sub25519(c, d, f);
                Mul25519(a, c, _121665);
                Add25519(a, a, d);
                Mul25519(c, c, a);
                Mul25519(a, d, f);
                Mul25519(d, b, x);
                Mul25519(b, e, e);
                Sel25519(a, b, r);
                Sel25519(c, d, r);
            }

            Inv25519(c, c);
            Mul25519(a, a, c);
            var outKey = new byte[32];
            Pack25519(outKey, a);
            return outKey;
        }

        private static void Unpack25519(long[] o, byte[] n)
        {
            for (int i = 0; i < 16; i++)
                o[i] = n[2 * i] + ((long)n[2 * i + 1] << 8);
            o[15] &= 0x7FFF;
        }

        private static void Car25519(long[] o)
        {
            for (int i = 0; i < 16; i++)
            {
                o[i] += 1L << 16;
                long c = o[i] >> 16;
                if (i < 15) o[i + 1] += c - 1;
                else o[0] += 38 * (c - 1);
                o[i] -= c << 16;
            }
        }

        private static void Sel25519(long[] p, long[] q, long b)
        {
            long c = ~(b - 1);
            for (int i = 0; i < 16; i++)
            {
                long t = c & (p[i] ^ q[i]);
                p[i] ^= t;
                q[i] ^= t;
            }
        }

        private static void Pack25519(byte[] o, long[] n)
        {
            long[] t = new long[16];
            long[] m = new long[16];
            Array.Copy(n, t, 16);
            Car25519(t);
            Car25519(t);
            Car25519(t);

            for (int j = 0; j < 2; j++)
            {
                m[0] = t[0] - 0xFFED;
                for (int i = 1; i < 15; i++)
                {
                    m[i] = t[i] - 0xFFFF - ((m[i - 1] >> 16) & 1);
                    m[i - 1] &= 0xFFFF;
                }
                m[15] = t[15] - 0x7FFF - ((m[14] >> 16) & 1);
                long b = (m[15] >> 16) & 1;
                m[14] &= 0xFFFF;
                Sel25519(t, m, 1 - b);
            }

            for (int i = 0; i < 16; i++)
            {
                o[2 * i] = (byte)(t[i] & 0xFF);
                o[2 * i + 1] = (byte)((t[i] >> 8) & 0xFF);
            }
        }

        private static void Add25519(long[] o, long[] a, long[] b)
        {
            for (int i = 0; i < 16; i++) o[i] = a[i] + b[i];
        }

        private static void Sub25519(long[] o, long[] a, long[] b)
        {
            for (int i = 0; i < 16; i++) o[i] = a[i] - b[i];
        }

        private static void Mul25519(long[] o, long[] a, long[] b)
        {
            long[] t = new long[31];
            for (int i = 0; i < 16; i++)
                for (int j = 0; j < 16; j++)
                    t[i + j] += a[i] * b[j];
            for (int i = 0; i < 15; i++)
                t[i] += 38 * t[i + 16];
            for (int i = 0; i < 16; i++)
                o[i] = t[i];
            Car25519(o);
            Car25519(o);
        }

        private static void Inv25519(long[] o, long[] i)
        {
            long[] c = new long[16];
            Array.Copy(i, c, 16);
            for (int a = 253; a >= 0; a--)
            {
                Mul25519(c, c, c);
                if (a != 2 && a != 4) Mul25519(c, c, i);
            }
            Array.Copy(c, o, 16);
        }

        public static bool IsAllZero(byte[] data)
        {
            if (data == null || data.Length == 0) return true;
            int acc = 0;
            for (int i = 0; i < data.Length; i++) acc |= data[i];
            return acc == 0;
        }

        #endregion

        #region ChaCha20-Poly1305 & XChaCha20-Poly1305 (RFC 8439)

        public static byte[] AeadEncrypt(byte[] key, ulong counter, byte[] plaintext, byte[] aad = null)
        {
            var nonce = new byte[12];
            WriteLeUInt64(nonce, 4, counter);
            return ChaCha20Poly1305Encrypt(key, nonce, plaintext, aad);
        }

        public static bool AeadDecrypt(byte[] key, ulong counter, byte[] ciphertextWithTag, out byte[] plaintext, byte[] aad = null)
        {
            var nonce = new byte[12];
            WriteLeUInt64(nonce, 4, counter);
            return ChaCha20Poly1305Decrypt(key, nonce, ciphertextWithTag, out plaintext, aad);
        }

        public static byte[] XAeadEncrypt(byte[] key, byte[] nonce24, byte[] plaintext, byte[] aad = null)
        {
            var subKey = HChaCha20(key, nonce24);
            var subNonce = new byte[12];
            Buffer.BlockCopy(nonce24, 16, subNonce, 4, 8);
            return ChaCha20Poly1305Encrypt(subKey, subNonce, plaintext, aad);
        }

        public static bool XAeadDecrypt(byte[] key, byte[] nonce24, byte[] ciphertextWithTag, out byte[] plaintext, byte[] aad = null)
        {
            var subKey = HChaCha20(key, nonce24);
            var subNonce = new byte[12];
            Buffer.BlockCopy(nonce24, 16, subNonce, 4, 8);
            return ChaCha20Poly1305Decrypt(subKey, subNonce, ciphertextWithTag, out plaintext, aad);
        }

        public static byte[] ChaCha20Poly1305Encrypt(byte[] key, byte[] nonce12, byte[] plaintext, byte[] aad = null)
        {
            plaintext = plaintext ?? Array.Empty<byte>();
            aad = aad ?? Array.Empty<byte>();

            var polyKey = new byte[32];
            var otkBlock = ChaCha20Block(key, 0, nonce12);
            Buffer.BlockCopy(otkBlock, 0, polyKey, 0, 32);

            var outBuf = new byte[plaintext.Length + 16];
            if (plaintext.Length > 0)
                ChaCha20Xor(key, 1, nonce12, plaintext, 0, outBuf, 0, plaintext.Length);

            var tag = ComputePoly1305Tag(polyKey, aad, outBuf, 0, plaintext.Length);
            Buffer.BlockCopy(tag, 0, outBuf, plaintext.Length, 16);
            return outBuf;
        }

        public static bool ChaCha20Poly1305Decrypt(byte[] key, byte[] nonce12, byte[] ciphertextWithTag, out byte[] plaintext, byte[] aad = null)
        {
            plaintext = null;
            if (ciphertextWithTag == null || ciphertextWithTag.Length < 16) return false;
            aad = aad ?? Array.Empty<byte>();

            int ctLen = ciphertextWithTag.Length - 16;
            var otkBlock = ChaCha20Block(key, 0, nonce12);
            var polyKey = new byte[32];
            Buffer.BlockCopy(otkBlock, 0, polyKey, 0, 32);

            var expectedTag = ComputePoly1305Tag(polyKey, aad, ciphertextWithTag, 0, ctLen);
            int diff = 0;
            for (int i = 0; i < 16; i++)
                diff |= expectedTag[i] ^ ciphertextWithTag[ctLen + i];
            if (diff != 0) return false;

            plaintext = new byte[ctLen];
            if (ctLen > 0)
                ChaCha20Xor(key, 1, nonce12, ciphertextWithTag, 0, plaintext, 0, ctLen);
            return true;
        }

        private static byte[] HChaCha20(byte[] key, byte[] nonce16)
        {
            uint[] s = new uint[16];
            s[0] = 0x61707865u;
            s[1] = 0x3320646Eu;
            s[2] = 0x79622D32u;
            s[3] = 0x6B206574u;
            for (int i = 0; i < 8; i++) s[4 + i] = ReadLeUInt32(key, i * 4);
            for (int i = 0; i < 4; i++) s[12 + i] = ReadLeUInt32(nonce16, i * 4);

            for (int i = 0; i < 10; i++)
            {
                Qr(s, 0, 4, 8, 12); Qr(s, 1, 5, 9, 13); Qr(s, 2, 6, 10, 14); Qr(s, 3, 7, 11, 15);
                Qr(s, 0, 5, 10, 15); Qr(s, 1, 6, 11, 12); Qr(s, 2, 7, 8, 13); Qr(s, 3, 4, 9, 14);
            }

            var outKey = new byte[32];
            for (int i = 0; i < 4; i++) WriteLeUInt32(outKey, i * 4, s[i]);
            for (int i = 0; i < 4; i++) WriteLeUInt32(outKey, 16 + i * 4, s[12 + i]);
            return outKey;
        }

        private static byte[] ChaCha20Block(byte[] key, uint counter, byte[] nonce12)
        {
            uint[] st = new uint[16];
            InitChaChaState(st, key, counter, nonce12);
            uint[] w = new uint[16];
            Array.Copy(st, w, 16);
            for (int i = 0; i < 10; i++)
            {
                Qr(w, 0, 4, 8, 12); Qr(w, 1, 5, 9, 13); Qr(w, 2, 6, 10, 14); Qr(w, 3, 7, 11, 15);
                Qr(w, 0, 5, 10, 15); Qr(w, 1, 6, 11, 12); Qr(w, 2, 7, 8, 13); Qr(w, 3, 4, 9, 14);
            }
            var outBuf = new byte[64];
            for (int i = 0; i < 16; i++)
                WriteLeUInt32(outBuf, i * 4, w[i] + st[i]);
            return outBuf;
        }

        private static void ChaCha20Xor(byte[] key, uint counter, byte[] nonce12, byte[] src, int srcOff, byte[] dst, int dstOff, int len)
        {
            int pos = 0;
            uint ctr = counter;
            while (pos < len)
            {
                var block = ChaCha20Block(key, ctr++, nonce12);
                int n = Math.Min(64, len - pos);
                for (int i = 0; i < n; i++)
                    dst[dstOff + pos + i] = (byte)(src[srcOff + pos + i] ^ block[i]);
                pos += n;
            }
        }

        private static void InitChaChaState(uint[] s, byte[] key, uint counter, byte[] nonce12)
        {
            s[0] = 0x61707865u;
            s[1] = 0x3320646Eu;
            s[2] = 0x79622D32u;
            s[3] = 0x6B206574u;
            for (int i = 0; i < 8; i++) s[4 + i] = ReadLeUInt32(key, i * 4);
            s[12] = counter;
            for (int i = 0; i < 3; i++) s[13 + i] = ReadLeUInt32(nonce12, i * 4);
        }

        private static void Qr(uint[] x, int a, int b, int c, int d)
        {
            x[a] += x[b]; x[d] = Rotl32(x[d] ^ x[a], 16);
            x[c] += x[d]; x[b] = Rotl32(x[b] ^ x[c], 12);
            x[a] += x[b]; x[d] = Rotl32(x[d] ^ x[a], 8);
            x[c] += x[d]; x[b] = Rotl32(x[b] ^ x[c], 7);
        }

        private static byte[] ComputePoly1305Tag(byte[] key32, byte[] aad, byte[] ct, int ctOff, int ctLen)
        {
            int aadPad = (16 - (aad.Length & 15)) & 15;
            int ctPad = (16 - (ctLen & 15)) & 15;
            var macInput = new byte[aad.Length + aadPad + ctLen + ctPad + 16];
            int p = 0;
            if (aad.Length > 0) { Buffer.BlockCopy(aad, 0, macInput, p, aad.Length); p += aad.Length; }
            p += aadPad;
            if (ctLen > 0) { Buffer.BlockCopy(ct, ctOff, macInput, p, ctLen); p += ctLen; }
            p += ctPad;
            WriteLeUInt64(macInput, p, (ulong)aad.Length);
            WriteLeUInt64(macInput, p + 8, (ulong)ctLen);

            uint r0 = ReadLeUInt32(key32, 0) & 0x0FFFFFFFu;
            uint r1 = (ReadLeUInt32(key32, 3) >> 2) & 0x0FFFFFFCu;
            uint r2 = (ReadLeUInt32(key32, 6) >> 4) & 0x0FFFFFFCu;
            uint r3 = (ReadLeUInt32(key32, 9) >> 6) & 0x0FFFFFFCu;
            uint r4 = (ReadLeUInt32(key32, 12) >> 8) & 0x0FFFFFFCu;

            // Clamp exact RFC 8439 26-bit limbs (130-bit Donna)
            uint t0 = ReadLeUInt32(key32, 0);
            uint t1 = ReadLeUInt32(key32, 4);
            uint t2 = ReadLeUInt32(key32, 8);
            uint t3 = ReadLeUInt32(key32, 12);
            r0 = t0 & 0x3FFFFFFu;
            r1 = ((t0 >> 26) | (t1 << 6)) & 0x3FFFF03u;
            r2 = ((t1 >> 20) | (t2 << 12)) & 0x3FFC0FFu;
            r3 = ((t2 >> 14) | (t3 << 18)) & 0x3F03FFFu;
            r4 = (t3 >> 8) & 0x00FFFFFu;

            uint s1 = r1 * 5;
            uint s2 = r2 * 5;
            uint s3 = r3 * 5;
            uint s4 = r4 * 5;

            uint h0 = 0, h1 = 0, h2 = 0, h3 = 0, h4 = 0;

            for (int off = 0; off < macInput.Length; off += 16)
            {
                int rem = Math.Min(16, macInput.Length - off);
                byte[] blk = new byte[17];
                Buffer.BlockCopy(macInput, off, blk, 0, rem);
                blk[rem] = 1;

                uint m0 = ReadLeUInt32(blk, 0);
                uint m1 = ReadLeUInt32(blk, 4);
                uint m2 = ReadLeUInt32(blk, 8);
                uint m3 = ReadLeUInt32(blk, 12);

                h0 += m0 & 0x3FFFFFFu;
                h1 += ((m0 >> 26) | (m1 << 6)) & 0x3FFFFFFu;
                h2 += ((m1 >> 20) | (m2 << 12)) & 0x3FFFFFFu;
                h3 += ((m2 >> 14) | (m3 << 18)) & 0x3FFFFFFu;
                h4 += (m3 >> 8) | ((uint)blk[16] << 24);

                ulong d0 = (ulong)h0 * r0 + (ulong)h1 * s4 + (ulong)h2 * s3 + (ulong)h3 * s2 + (ulong)h4 * s1;
                ulong d1 = (ulong)h0 * r1 + (ulong)h1 * r0 + (ulong)h2 * s4 + (ulong)h3 * s3 + (ulong)h4 * s2;
                ulong d2 = (ulong)h0 * r2 + (ulong)h1 * r1 + (ulong)h2 * r0 + (ulong)h3 * s4 + (ulong)h4 * s3;
                ulong d3 = (ulong)h0 * r3 + (ulong)h1 * r2 + (ulong)h2 * r1 + (ulong)h3 * r0 + (ulong)h4 * s4;
                ulong d4 = (ulong)h0 * r4 + (ulong)h1 * r3 + (ulong)h2 * r2 + (ulong)h3 * r1 + (ulong)h4 * r0;

                ulong c;
                c = d0 >> 26; h0 = (uint)d0 & 0x3FFFFFFu; d1 += c;
                c = d1 >> 26; h1 = (uint)d1 & 0x3FFFFFFu; d2 += c;
                c = d2 >> 26; h2 = (uint)d2 & 0x3FFFFFFu; d3 += c;
                c = d3 >> 26; h3 = (uint)d3 & 0x3FFFFFFu; d4 += c;
                c = d4 >> 26; h4 = (uint)d4 & 0x3FFFFFFu; h0 += (uint)(c * 5);
                c = h0 >> 26; h0 &= 0x3FFFFFFu; h1 += (uint)c;
            }

            uint cr;
            cr = h1 >> 26; h1 &= 0x3FFFFFFu; h2 += cr;
            cr = h2 >> 26; h2 &= 0x3FFFFFFu; h3 += cr;
            cr = h3 >> 26; h3 &= 0x3FFFFFFu; h4 += cr;
            cr = h4 >> 26; h4 &= 0x3FFFFFFu; h0 += cr * 5;
            cr = h0 >> 26; h0 &= 0x3FFFFFFu; h1 += cr;

            uint g0 = h0 + 5; cr = g0 >> 26; g0 &= 0x3FFFFFFu;
            uint g1 = h1 + cr; cr = g1 >> 26; g1 &= 0x3FFFFFFu;
            uint g2 = h2 + cr; cr = g2 >> 26; g2 &= 0x3FFFFFFu;
            uint g3 = h3 + cr; cr = g3 >> 26; g3 &= 0x3FFFFFFu;
            uint g4 = h4 + cr - (1u << 26);

            uint mask = (g4 >> 31) - 1;
            g0 &= mask; g1 &= mask; g2 &= mask; g3 &= mask; g4 &= mask;
            mask = ~mask;
            h0 = (h0 & mask) | g0;
            h1 = (h1 & mask) | g1;
            h2 = (h2 & mask) | g2;
            h3 = (h3 & mask) | g3;

            ulong f0 = (h0 | (h1 << 26)) + (ulong)ReadLeUInt32(key32, 16);
            ulong f1 = ((h1 >> 6) | (h2 << 20)) + (ulong)ReadLeUInt32(key32, 20) + (f0 >> 32);
            ulong f2 = ((h2 >> 12) | (h3 << 14)) + (ulong)ReadLeUInt32(key32, 24) + (f1 >> 32);
            ulong f3 = ((h3 >> 18) | (h4 << 8)) + (ulong)ReadLeUInt32(key32, 28) + (f2 >> 32);

            var tag = new byte[16];
            WriteLeUInt32(tag, 0, (uint)f0);
            WriteLeUInt32(tag, 4, (uint)f1);
            WriteLeUInt32(tag, 8, (uint)f2);
            WriteLeUInt32(tag, 12, (uint)f3);
            return tag;
        }

        #endregion

        #region Bit & Endian Helpers

        public static uint ReadLeUInt32(byte[] buf, int off) =>
            (uint)(buf[off] | (buf[off + 1] << 8) | (buf[off + 2] << 16) | (buf[off + 3] << 24));

        public static ulong ReadLeUInt64(byte[] buf, int off) =>
            (ulong)ReadLeUInt32(buf, off) | ((ulong)ReadLeUInt32(buf, off + 4) << 32);

        public static void WriteLeUInt32(byte[] buf, int off, uint val)
        {
            buf[off] = (byte)(val & 0xFF);
            buf[off + 1] = (byte)((val >> 8) & 0xFF);
            buf[off + 2] = (byte)((val >> 16) & 0xFF);
            buf[off + 3] = (byte)((val >> 24) & 0xFF);
        }

        public static void WriteLeUInt64(byte[] buf, int off, ulong val)
        {
            WriteLeUInt32(buf, off, (uint)(val & 0xFFFFFFFFu));
            WriteLeUInt32(buf, off + 4, (uint)(val >> 32));
        }

        public static void WriteBeUInt32(byte[] buf, int off, uint val)
        {
            buf[off] = (byte)((val >> 24) & 0xFF);
            buf[off + 1] = (byte)((val >> 16) & 0xFF);
            buf[off + 2] = (byte)((val >> 8) & 0xFF);
            buf[off + 3] = (byte)(val & 0xFF);
        }

        public static void WriteBeUInt64(byte[] buf, int off, ulong val)
        {
            WriteBeUInt32(buf, off, (uint)(val >> 32));
            WriteBeUInt32(buf, off + 4, (uint)(val & 0xFFFFFFFFu));
        }

        private static uint Rotr32(uint v, int n) => (v >> n) | (v << (32 - n));
        private static uint Rotl32(uint v, int n) => (v << n) | (v >> (32 - n));

        #endregion
    }
}
