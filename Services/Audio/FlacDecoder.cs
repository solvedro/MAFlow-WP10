using System;
using System.IO;
using System.Threading;

namespace MAFlow.Services.Audio
{
    /// <summary>Bytes the decoder reads at any position; blocks until they are there.</summary>
    public interface IByteSource
    {
        /// <summary>Bytes that can be read without waiting (the whole length for a file).</summary>
        long Available { get; }
        /// <returns>The bytes copied; 0 at the end of the file.</returns>
        int Read(long position, byte[] buffer, int offset, int count);
    }

    /// <summary>
    /// A file that may still be downloading: one side appends, the other reads at any position
    /// and waits for bytes that have not arrived yet.
    /// </summary>
    public sealed class StreamBuffer : IByteSource
    {
        private readonly object _gate = new object();
        private byte[] _data = new byte[1 << 20];
        private int _length;
        private bool _complete;
        private bool _closed;
        private Exception _error;

        /// <summary>Bytes received so far.</summary>
        public long Available { get { lock (_gate) return _length; } }
        public bool IsComplete { get { lock (_gate) return _complete; } }

        /// <summary>Reserves room when the size is known up front, to avoid regrowing.</summary>
        public void Expect(long totalLength)
        {
            lock (_gate)
                if (totalLength > _data.Length && totalLength < int.MaxValue) Array.Resize(ref _data, (int)totalLength);
        }

        public void Append(byte[] bytes, int count)
        {
            lock (_gate)
            {
                if (_length + count > _data.Length) Array.Resize(ref _data, Math.Max(_data.Length * 2, _length + count));
                Buffer.BlockCopy(bytes, 0, _data, _length, count);
                _length += count;
                Monitor.PulseAll(_gate);
            }
        }

        /// <summary>No more bytes will come; with an error, readers that run past the end get it.</summary>
        public void Complete(Exception error = null)
        {
            lock (_gate) { _complete = true; _error = error; Monitor.PulseAll(_gate); }
        }

        /// <summary>Makes every waiting and future read fail, to stop a reader thread.</summary>
        public void Close()
        {
            lock (_gate) { _closed = true; Monitor.PulseAll(_gate); }
        }

        /// <returns>The bytes copied; 0 at the end of the file.</returns>
        public int Read(long position, byte[] buffer, int offset, int count)
        {
            lock (_gate)
            {
                while (position >= _length && !_complete && !_closed) Monitor.Wait(_gate, 250);
                if (_closed) throw new OperationCanceledException();
                if (position >= _length)
                {
                    if (_error != null) throw new IOException("The download failed", _error);
                    return 0;
                }
                int n = (int)Math.Min(count, _length - position);
                Buffer.BlockCopy(_data, (int)position, buffer, offset, n);
                return n;
            }
        }
    }

    /// <summary>
    /// Decodes FLAC to the exact samples that were encoded. Written for the exclusive output path,
    /// where the samples go to the sound device without Windows touching them.
    /// </summary>
    public sealed class FlacDecoder
    {
        private readonly IByteSource _src;
        private readonly byte[] _buf = new byte[64 * 1024];
        private long _pos;          // file position of the byte after the buffered ones
        private int _bufLen, _bufPos;
        private ulong _bits;
        private int _bitCount;

        private int _fixedBlockSize;
        private long _audioStart;
        private long[][] _samples = new long[0][];

        public int SampleRate { get; private set; }
        public int Channels { get; private set; }
        public int BitsPerSample { get; private set; }
        /// <summary>Samples per channel in the whole file; 0 when the file does not say.</summary>
        public long TotalSamples { get; private set; }

        /// <summary>The frame last read: one array per channel, <see cref="BlockSize"/> samples each.</summary>
        public long[][] Samples => _samples;
        public int BlockSize { get; private set; }
        /// <summary>Position in the file, in samples, of the first sample of the frame last read.</summary>
        public long FrameSample { get; private set; }

        public FlacDecoder(IByteSource source)
        {
            _src = source;
        }

        // ------------------------------------------------------------ Bits

        private void SetPosition(long position)
        {
            _pos = position;
            _bufLen = _bufPos = 0;
            _bits = 0;
            _bitCount = 0;
        }

        /// <summary>File position of the next unread byte; only meaningful on a byte boundary.</summary>
        private long BytePosition => _pos - (_bufLen - _bufPos) - _bitCount / 8;

        private int ReadByte()
        {
            if (_bufPos >= _bufLen)
            {
                _bufLen = _src.Read(_pos, _buf, 0, _buf.Length);
                _bufPos = 0;
                if (_bufLen <= 0) { _bufLen = 0; return -1; }
                _pos += _bufLen;
            }
            return _buf[_bufPos++];
        }

        /// <param name="n">0 to 32.</param>
        private uint ReadUint(int n)
        {
            while (_bitCount < n)
            {
                int b = ReadByte();
                if (b < 0) throw new EndOfStreamException();
                _bits = (_bits << 8) | (uint)b;
                _bitCount += 8;
            }
            _bitCount -= n;
            return (uint)((_bits >> _bitCount) & ((1UL << n) - 1));
        }

        /// <param name="n">1 to 33; the side channel of a 32-bit file needs 33.</param>
        private long ReadSigned(int n)
        {
            ulong raw = n <= 32 ? ReadUint(n) : ((ulong)ReadUint(n - 32) << 32) | ReadUint(32);
            return (long)(raw << (64 - n)) >> (64 - n);
        }

        private void Skip(long bytes) => SetPosition(BytePosition + bytes);

        // ---------------------------------------------------------- Header

        /// <summary>Reads up to the first audio frame. Throws when the data is not FLAC.</summary>
        public void ReadHeader()
        {
            SetPosition(0);
            uint magic = ReadUint(32);
            if ((magic >> 8) == 0x494433) // "ID3": a tag some tools put in front
            {
                ReadUint(16);
                uint size = 0;
                for (int i = 0; i < 4; i++) size = (size << 7) | (ReadUint(8) & 0x7F);
                Skip(size);
                magic = ReadUint(32);
            }
            if (magic != 0x664C6143) throw new InvalidDataException("Not a FLAC file");

            bool last = false, haveInfo = false;
            while (!last)
            {
                last = ReadUint(1) == 1;
                uint type = ReadUint(7);
                uint length = ReadUint(24);
                if (type == 0)
                {
                    _fixedBlockSize = (int)ReadUint(16);
                    ReadUint(16);
                    ReadUint(24);
                    ReadUint(24);
                    SampleRate = (int)ReadUint(20);
                    Channels = (int)ReadUint(3) + 1;
                    BitsPerSample = (int)ReadUint(5) + 1;
                    TotalSamples = ((long)ReadUint(4) << 32) | ReadUint(32);
                    Skip(16);
                    haveInfo = true;
                }
                else Skip(length);
            }
            if (!haveInfo || SampleRate == 0) throw new InvalidDataException("FLAC file without stream information");
            _audioStart = BytePosition;
        }

        // ---------------------------------------------------------- Frames

        private struct FrameHeader
        {
            public int BlockSize, ChannelAssignment, Depth;
            public long Sample;
        }

        /// <returns>False at a clean end of file.</returns>
        private bool ReadFrameHeader(out FrameHeader header, bool verify)
        {
            header = default(FrameHeader);
            long start = BytePosition;
            int first = ReadByte();
            if (first < 0) return false;
            if (((first << 6) | (int)ReadUint(6)) != 0x3FFE) throw new InvalidDataException("Lost FLAC frame sync");
            ReadUint(1);
            bool variable = ReadUint(1) == 1;
            int blockCode = (int)ReadUint(4);
            int rateCode = (int)ReadUint(4);
            header.ChannelAssignment = (int)ReadUint(4);
            int depthCode = (int)ReadUint(3);
            if (ReadUint(1) != 0 || rateCode == 15 || blockCode == 0) throw new InvalidDataException("Bad FLAC frame header");

            // The frame or sample number, in the variable-length form UTF-8 uses.
            uint lead = ReadUint(8);
            long number = lead;
            if (lead >= 0x80)
            {
                int extra = 0;
                while ((lead & (0x80 >> extra)) != 0) extra++;
                if (extra < 2 || extra > 7) throw new InvalidDataException("Bad FLAC frame number");
                number = lead & (0x7Fu >> extra);
                for (int i = 1; i < extra; i++) number = (number << 6) | (ReadUint(8) & 0x3F);
            }

            if (blockCode == 1) header.BlockSize = 192;
            else if (blockCode <= 5) header.BlockSize = 576 << (blockCode - 2);
            else if (blockCode == 6) header.BlockSize = (int)ReadUint(8) + 1;
            else if (blockCode == 7) header.BlockSize = (int)ReadUint(16) + 1;
            else header.BlockSize = 256 << (blockCode - 8);

            if (rateCode == 12) ReadUint(8);
            else if (rateCode == 13 || rateCode == 14) ReadUint(16);

            switch (depthCode)
            {
                case 0: header.Depth = BitsPerSample; break;
                case 1: header.Depth = 8; break;
                case 2: header.Depth = 12; break;
                case 4: header.Depth = 16; break;
                case 5: header.Depth = 20; break;
                case 6: header.Depth = 24; break;
                case 7: header.Depth = 32; break;
                default: throw new InvalidDataException("Bad FLAC sample size");
            }
            header.Sample = variable ? number : number * _fixedBlockSize;

            long end = BytePosition;
            uint crc = ReadUint(8);
            if (verify)
            {
                // Only when looking for a frame in the middle of the file, to reject look-alikes.
                var raw = new byte[(int)(end - start)];
                int got = 0;
                while (got < raw.Length)
                {
                    int n = _src.Read(start + got, raw, got, raw.Length - got);
                    if (n <= 0) throw new EndOfStreamException();
                    got += n;
                }
                uint sum = 0;
                foreach (byte b in raw)
                {
                    sum ^= b;
                    for (int i = 0; i < 8; i++) sum = (sum & 0x80) != 0 ? ((sum << 1) ^ 0x07) & 0xFF : (sum << 1) & 0xFF;
                }
                if (sum != crc) throw new InvalidDataException("FLAC frame header checksum");
                if (header.ChannelAssignment > 10 || (TotalSamples > 0 && header.Sample >= TotalSamples))
                    throw new InvalidDataException("Implausible FLAC frame");
            }
            return true;
        }

        /// <summary>Decodes the next frame into <see cref="Samples"/>. False at the end of the file.</summary>
        public bool ReadFrame()
        {
            if (!ReadFrameHeader(out var header, false)) return false;

            int channels = header.ChannelAssignment <= 7 ? header.ChannelAssignment + 1 : 2;
            if (header.ChannelAssignment > 10) throw new InvalidDataException("Reserved FLAC channel assignment");
            if (_samples.Length != channels || _samples[0].Length < header.BlockSize)
            {
                _samples = new long[channels][];
                for (int c = 0; c < channels; c++) _samples[c] = new long[Math.Max(header.BlockSize, 4096)];
            }
            int n = header.BlockSize;

            if (header.ChannelAssignment <= 7)
            {
                for (int c = 0; c < channels; c++) DecodeSubframe(_samples[c], n, header.Depth);
            }
            else
            {
                long[] a = _samples[0], b = _samples[1];
                DecodeSubframe(a, n, header.Depth + (header.ChannelAssignment == 9 ? 1 : 0));
                DecodeSubframe(b, n, header.Depth + (header.ChannelAssignment == 9 ? 0 : 1));
                if (header.ChannelAssignment == 8)        // left, side
                    for (int i = 0; i < n; i++) b[i] = a[i] - b[i];
                else if (header.ChannelAssignment == 9)   // side, right
                    for (int i = 0; i < n; i++) a[i] += b[i];
                else                                      // mid, side
                    for (int i = 0; i < n; i++)
                    {
                        long side = b[i];
                        long right = a[i] - (side >> 1);
                        b[i] = right;
                        a[i] = right + side;
                    }
            }

            _bitCount -= _bitCount % 8;   // padding to the byte boundary
            ReadUint(16);                 // frame checksum, not verified
            BlockSize = n;
            FrameSample = header.Sample;
            return true;
        }

        private static readonly int[][] FixedCoefficients =
        {
            new int[0], new[] { 1 }, new[] { 2, -1 }, new[] { 3, -3, 1 }, new[] { 4, -6, 4, -1 }
        };

        private readonly int[] _coefficients = new int[32];

        private void DecodeSubframe(long[] result, int n, int depth)
        {
            if (ReadUint(1) != 0) throw new InvalidDataException("Bad FLAC subframe");
            int type = (int)ReadUint(6);
            int wasted = (int)ReadUint(1);
            if (wasted == 1)
                while (ReadUint(1) == 0) wasted++;
            depth -= wasted;

            if (type == 0)
            {
                long value = ReadSigned(depth);
                for (int i = 0; i < n; i++) result[i] = value;
            }
            else if (type == 1)
            {
                for (int i = 0; i < n; i++) result[i] = ReadSigned(depth);
            }
            else if (type >= 8 && type <= 12)
            {
                int order = type - 8;
                for (int i = 0; i < order; i++) result[i] = ReadSigned(depth);
                DecodeResiduals(result, n, order);
                Restore(result, n, FixedCoefficients[order], order, 0);
            }
            else if (type >= 32)
            {
                int order = type - 31;
                for (int i = 0; i < order; i++) result[i] = ReadSigned(depth);
                int precision = (int)ReadUint(4) + 1;
                int shift = (int)ReadSigned(5);
                if (shift < 0) throw new InvalidDataException("Negative FLAC predictor shift");
                for (int i = 0; i < order; i++) _coefficients[i] = (int)ReadSigned(precision);
                DecodeResiduals(result, n, order);
                Restore(result, n, _coefficients, order, shift);
            }
            else throw new InvalidDataException("Reserved FLAC subframe type");

            if (wasted > 0)
                for (int i = 0; i < n; i++) result[i] <<= wasted;
        }

        private void DecodeResiduals(long[] result, int n, int warmup)
        {
            uint method = ReadUint(2);
            if (method >= 2) throw new InvalidDataException("Reserved FLAC residual coding");
            int paramBits = method == 0 ? 4 : 5;
            uint escape = method == 0 ? 0xFu : 0x1Fu;

            int partitionOrder = (int)ReadUint(4);
            int partitions = 1 << partitionOrder;
            if (n % partitions != 0) throw new InvalidDataException("Bad FLAC partition order");

            int index = warmup;
            for (int p = 0; p < partitions; p++)
            {
                int count = (n >> partitionOrder) - (p == 0 ? warmup : 0);
                uint param = ReadUint(paramBits);
                if (param < escape)
                {
                    for (int i = 0; i < count; i++)
                    {
                        long value = 0;
                        while (ReadUint(1) == 0) value++;
                        value = (value << (int)param) | ReadUint((int)param);
                        result[index++] = (value >> 1) ^ -(value & 1);
                    }
                }
                else
                {
                    int bits = (int)ReadUint(5);
                    for (int i = 0; i < count; i++) result[index++] = bits == 0 ? 0 : ReadSigned(bits);
                }
            }
        }

        private static void Restore(long[] result, int n, int[] coefficients, int order, int shift)
        {
            for (int i = order; i < n; i++)
            {
                long sum = 0;
                for (int j = 0; j < order; j++) sum += result[i - 1 - j] * coefficients[j];
                result[i] += sum >> shift;
            }
        }

        // --------------------------------------------------------- Seeking

        /// <summary>
        /// Moves to the last frame that starts at or before <paramref name="target"/>, as far as the
        /// file has arrived. The next <see cref="ReadFrame"/> returns that frame.
        /// </summary>
        /// <returns>The sample position that frame starts at.</returns>
        public long SeekToSample(long target)
        {
            long low = _audioStart, high = _src.Available;
            long bestPosition = _audioStart, bestSample = 0;
            for (int i = 0; i < 40 && high - low > 1; i++)
            {
                long middle = (low + high) / 2;
                if (FindFrame(middle, high, out long position, out long sample) && sample <= target)
                {
                    bestPosition = position;
                    bestSample = sample;
                    low = position + 1;
                }
                else high = middle;
            }
            SetPosition(bestPosition);
            return bestSample;
        }

        /// <summary>The first frame that starts in [from, limit).</summary>
        private bool FindFrame(long from, long limit, out long position, out long sample)
        {
            position = sample = 0;
            var chunk = new byte[32 * 1024];
            long at = from;
            while (at < limit)
            {
                int want = (int)Math.Min(chunk.Length, limit - at);
                int got = _src.Read(at, chunk, 0, want);
                if (got < 2) return false;
                for (int i = 0; i + 1 < got; i++)
                {
                    if (chunk[i] != 0xFF || (chunk[i + 1] & 0xFE) != 0xF8) continue;
                    try
                    {
                        SetPosition(at + i);
                        if (ReadFrameHeader(out var header, true))
                        {
                            position = at + i;
                            sample = header.Sample;
                            return true;
                        }
                    }
                    catch (InvalidDataException) { }
                    catch (EndOfStreamException) { }
                }
                at += got - 1; // keep one byte, for a sync code split across chunks
                if (got < want) return false;
            }
            return false;
        }
    }
}
