using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace MAFlow.Services.WireGuard
{
    /// <summary>
    /// Minimal RFC 793 IPv4 + TCP client stack operating over raw IPv4 packets
    /// carried inside the in-app WireGuard tunnel.
    /// </summary>
    public sealed class UserspaceTcpStack : IDisposable
    {
        private readonly uint _localIp;
        private readonly int _mtu;
        private readonly Action<byte[]> _sendIpPacket;
        private readonly ConcurrentDictionary<string, UserspaceTcpStream> _sockets = new ConcurrentDictionary<string, UserspaceTcpStream>();
        private int _nextPort = 42000;
        private int _ipId = 1;
        private readonly Timer _retransmitTimer;
        private bool _disposed;

        public UserspaceTcpStack(uint localIpHostOrder, int mtu, Action<byte[]> sendIpPacket)
        {
            _localIp = localIpHostOrder;
            _mtu = Math.Max(576, Math.Min(1500, mtu));
            _sendIpPacket = sendIpPacket ?? throw new ArgumentNullException(nameof(sendIpPacket));
            _retransmitTimer = new Timer(_ => CheckRetransmits(), null, 150, 150);
        }

        /// <summary>
        /// The segment size announced to the server and used for sending. Capped at 1280 so that
        /// the encrypted packets also fit mobile and PPPoE links, where a larger one is dropped
        /// without notice and the connection stalls.
        /// </summary>
        public ushort MaxSegmentSize => (ushort)Math.Max(536, Math.Min(_mtu - 40, 1280));

        public async Task<UserspaceTcpStream> ConnectAsync(uint remoteIpHostOrder, ushort remotePort, int timeoutMs = 10000, CancellationToken ct = default)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(UserspaceTcpStack));
            ushort localPort = AllocatePort();
            string key = SocketKey(localPort, remoteIpHostOrder, remotePort);
            var stream = new UserspaceTcpStream(this, key, _localIp, localPort, remoteIpHostOrder, remotePort, MaxSegmentSize);
            _sockets[key] = stream;

            try
            {
                await stream.ConnectInternalAsync(timeoutMs, ct);
                return stream;
            }
            catch
            {
                _sockets.TryRemove(key, out _);
                throw;
            }
        }

        public void OnIncomingIpPacket(byte[] ipPacket)
        {
            if (ipPacket == null || ipPacket.Length < 20) return;
            if ((ipPacket[0] >> 4) != 4) return;
            int ihl = (ipPacket[0] & 0x0F) * 4;
            if (ihl < 20 || ipPacket.Length < ihl + 20) return;
            if (ipPacket[9] != 6) return; // Only TCP (protocol 6)

            int totalLen = (ipPacket[2] << 8) | ipPacket[3];
            if (totalLen < ihl + 20 || totalLen > ipPacket.Length) totalLen = ipPacket.Length;

            uint srcIp = ReadBeUInt32(ipPacket, 12);
            uint dstIp = ReadBeUInt32(ipPacket, 16);
            if (_localIp != 0 && dstIp != _localIp) return;

            int tcpLen = totalLen - ihl;
            ushort remotePort = (ushort)((ipPacket[ihl] << 8) | ipPacket[ihl + 1]);
            ushort localPort = (ushort)((ipPacket[ihl + 2] << 8) | ipPacket[ihl + 3]);

            string key = SocketKey(localPort, srcIp, remotePort);
            if (_sockets.TryGetValue(key, out var stream))
            {
                stream.HandleIncomingTcpSegment(ipPacket, ihl, tcpLen);
            }
        }

        internal void SendTcpSegment(
            uint dstIp,
            ushort srcPort,
            ushort dstPort,
            uint seq,
            uint ack,
            byte flags,
            ushort window,
            byte[] payload,
            int payloadOff,
            int payloadLen,
            byte[] options = null)
        {
            if (_disposed) return;
            int optLen = options?.Length ?? 0;
            int tcpHdrLen = 20 + optLen;
            int totalLen = 20 + tcpHdrLen + payloadLen;
            var pkt = new byte[totalLen];

            // IPv4 Header
            pkt[0] = 0x45;
            pkt[1] = 0x00;
            pkt[2] = (byte)(totalLen >> 8);
            pkt[3] = (byte)(totalLen & 0xFF);
            ushort id = (ushort)Interlocked.Increment(ref _ipId);
            pkt[4] = (byte)(id >> 8);
            pkt[5] = (byte)(id & 0xFF);
            pkt[6] = 0x40; // DF
            pkt[7] = 0x00;
            pkt[8] = 64;   // TTL
            pkt[9] = 6;    // TCP
            WriteBeUInt32(pkt, 12, _localIp);
            WriteBeUInt32(pkt, 16, dstIp);
            ushort ipCsum = ComputeChecksum(pkt, 0, 20, 0);
            pkt[10] = (byte)(ipCsum >> 8);
            pkt[11] = (byte)(ipCsum & 0xFF);

            // TCP Header
            int t = 20;
            pkt[t] = (byte)(srcPort >> 8);
            pkt[t + 1] = (byte)(srcPort & 0xFF);
            pkt[t + 2] = (byte)(dstPort >> 8);
            pkt[t + 3] = (byte)(dstPort & 0xFF);
            WriteBeUInt32(pkt, t + 4, seq);
            WriteBeUInt32(pkt, t + 8, ack);
            pkt[t + 12] = (byte)((tcpHdrLen / 4) << 4);
            pkt[t + 13] = flags;
            pkt[t + 14] = (byte)(window >> 8);
            pkt[t + 15] = (byte)(window & 0xFF);

            if (optLen > 0)
                Buffer.BlockCopy(options, 0, pkt, t + 20, optLen);
            if (payloadLen > 0 && payload != null)
                Buffer.BlockCopy(payload, payloadOff, pkt, t + tcpHdrLen, payloadLen);

            // TCP Pseudo-Header Checksum
            uint pseudoSum = 0;
            pseudoSum += (_localIp >> 16) + (_localIp & 0xFFFF);
            pseudoSum += (dstIp >> 16) + (dstIp & 0xFFFF);
            pseudoSum += 6u; // TCP
            pseudoSum += (uint)(tcpHdrLen + payloadLen);
            ushort tcpCsum = ComputeChecksum(pkt, t, tcpHdrLen + payloadLen, pseudoSum);
            pkt[t + 16] = (byte)(tcpCsum >> 8);
            pkt[t + 17] = (byte)(tcpCsum & 0xFF);

            _sendIpPacket(pkt);
        }

        internal void UnregisterSocket(string key) => _sockets.TryRemove(key, out _);

        private void CheckRetransmits()
        {
            foreach (var kv in _sockets)
                kv.Value.CheckRetransmit();
        }

        private ushort AllocatePort()
        {
            int p = Interlocked.Increment(ref _nextPort);
            return (ushort)(40000 + (Math.Abs(p) % 24000));
        }

        private static string SocketKey(ushort localPort, uint remoteIp, ushort remotePort) =>
            $"{localPort}:{remoteIp}:{remotePort}";

        private static ushort ComputeChecksum(byte[] buf, int off, int len, uint initialSum)
        {
            uint sum = initialSum;
            int i = 0;
            while (i + 1 < len)
            {
                sum += (uint)((buf[off + i] << 8) | buf[off + i + 1]);
                i += 2;
            }
            if (i < len)
                sum += (uint)(buf[off + i] << 8);
            while ((sum >> 16) != 0)
                sum = (sum & 0xFFFF) + (sum >> 16);
            return (ushort)(~sum & 0xFFFF);
        }

        internal static uint ReadBeUInt32(byte[] buf, int off) =>
            ((uint)buf[off] << 24) | ((uint)buf[off + 1] << 16) | ((uint)buf[off + 2] << 8) | buf[off + 3];

        internal static void WriteBeUInt32(byte[] buf, int off, uint val)
        {
            buf[off] = (byte)((val >> 24) & 0xFF);
            buf[off + 1] = (byte)((val >> 16) & 0xFF);
            buf[off + 2] = (byte)((val >> 8) & 0xFF);
            buf[off + 3] = (byte)(val & 0xFF);
        }

        public void Dispose()
        {
            _disposed = true;
            _retransmitTimer.Dispose();
            foreach (var kv in _sockets) kv.Value.Dispose();
            _sockets.Clear();
        }
    }

    public sealed class UserspaceTcpStream : Stream
    {
        private const byte FlagFin = 0x01;
        private const byte FlagSyn = 0x02;
        private const byte FlagRst = 0x04;
        private const byte FlagPsh = 0x08;
        private const byte FlagAck = 0x10;

        private sealed class TxSegment
        {
            public uint Seq;
            public byte[] Payload;
            public byte Flags;
            public DateTime LastSentUtc;
            public int Retries;
        }

        private readonly UserspaceTcpStack _stack;
        private readonly string _key;
        private readonly uint _localIp;
        private readonly ushort _localPort;
        private readonly uint _remoteIp;
        private readonly ushort _remotePort;
        private readonly ushort _localMss;

        private readonly object _lock = new object();
        private readonly Queue<byte> _rxQueue = new Queue<byte>();
        private readonly SortedDictionary<uint, byte[]> _ooo = new SortedDictionary<uint, byte[]>();
        private readonly LinkedList<TxSegment> _txUnacked = new LinkedList<TxSegment>();
        private SemaphoreSlim _rxAvailable = new SemaphoreSlim(0);

        private uint _sndUna;
        private uint _sndNext;
        private uint _rcvNext;
        private ushort _peerMss = 1360;
        private ushort _localWindow = 65535;
        private bool _established;
        private bool _peerFinReceived;
        private uint? _peerFinSeq;
        private bool _closed;
        private bool _reset;
        private TaskCompletionSource<bool> _connectTcs;

        internal UserspaceTcpStream(
            UserspaceTcpStack stack,
            string key,
            uint localIp,
            ushort localPort,
            uint remoteIp,
            ushort remotePort,
            ushort localMss)
        {
            _stack = stack;
            _key = key;
            _localIp = localIp;
            _localPort = localPort;
            _remoteIp = remoteIp;
            _remotePort = remotePort;
            _localMss = localMss;
            _sndNext = (uint)(BitConverter.ToUInt32(WireGuardCrypto.RandomBytes(4), 0) & 0x7FFFFFFFu);
            _sndUna = _sndNext;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        internal async Task ConnectInternalAsync(int timeoutMs, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            byte[] synOpts = { 0x02, 0x04, (byte)(_localMss >> 8), (byte)(_localMss & 0xFF) };

            lock (_lock)
            {
                _connectTcs = tcs;
                uint seq = _sndNext;
                _sndNext += 1;
                _txUnacked.AddLast(new TxSegment { Seq = seq, Flags = FlagSyn, Payload = synOpts, LastSentUtc = DateTime.UtcNow });
                _stack.SendTcpSegment(_remoteIp, _localPort, _remotePort, seq, 0, FlagSyn, _localWindow, null, 0, 0, synOpts);
            }

            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                cts.CancelAfter(timeoutMs);
                cts.Token.Register(() => tcs.TrySetException(new TimeoutException("TCP connect over WireGuard timed out.")));
                await tcs.Task;
            }
        }

        internal void HandleIncomingTcpSegment(byte[] pkt, int tcpOff, int tcpLen)
        {
            if (tcpLen < 20) return;
            uint seq = UserspaceTcpStack.ReadBeUInt32(pkt, tcpOff + 4);
            uint ack = UserspaceTcpStack.ReadBeUInt32(pkt, tcpOff + 8);
            int dataOff = ((pkt[tcpOff + 12] >> 4) & 0x0F) * 4;
            if (dataOff < 20 || dataOff > tcpLen) return;

            byte flags = pkt[tcpOff + 13];
            int payloadOff = tcpOff + dataOff;
            int payloadLen = tcpLen - dataOff;

            bool notifyRx = false;
            TaskCompletionSource<bool> connectToComplete = null;
            bool connectSuccess = false;

            lock (_lock)
            {
                if ((flags & FlagRst) != 0)
                {
                    _reset = true;
                    _peerFinReceived = true;
                    if (_connectTcs != null && !_established)
                    {
                        connectToComplete = _connectTcs;
                        _connectTcs = null;
                        connectSuccess = false;
                    }
                    notifyRx = true;
                }
                else
                {
                    if ((flags & FlagAck) != 0)
                    {
                        if (SeqGt(ack, _sndUna) && SeqLe(ack, _sndNext))
                        {
                            _sndUna = ack;
                            while (_txUnacked.Count > 0)
                            {
                                var head = _txUnacked.First.Value;
                                uint segAdvance = (uint)(head.Flags == FlagSyn || head.Flags == FlagFin ? 1 : (head.Payload?.Length ?? 0));
                                if (SeqLe(head.Seq + segAdvance, _sndUna))
                                    _txUnacked.RemoveFirst();
                                else
                                    break;
                            }
                        }
                    }

                    if (!_established && (flags & (FlagSyn | FlagAck)) == (FlagSyn | FlagAck))
                    {
                        ParseMssOption(pkt, tcpOff + 20, dataOff - 20);
                        _rcvNext = seq + 1;
                        _established = true;
                        _stack.SendTcpSegment(_remoteIp, _localPort, _remotePort, _sndNext, _rcvNext, FlagAck, _localWindow, null, 0, 0);
                        connectToComplete = _connectTcs;
                        _connectTcs = null;
                        connectSuccess = true;
                    }
                    else if (_established)
                    {
                        if (payloadLen > 0)
                        {
                            if (seq == _rcvNext)
                            {
                                EnqueueRx(pkt, payloadOff, payloadLen);
                                _rcvNext += (uint)payloadLen;
                                DrainOutOfOrder();
                                notifyRx = true;
                            }
                            else if (SeqGt(seq + (uint)payloadLen, _rcvNext) && !SeqGt(seq, _rcvNext))
                            {
                                int trim = (int)(_rcvNext - seq);
                                EnqueueRx(pkt, payloadOff + trim, payloadLen - trim);
                                _rcvNext += (uint)(payloadLen - trim);
                                DrainOutOfOrder();
                                notifyRx = true;
                            }
                            else if (SeqGt(seq, _rcvNext) && _ooo.Count < 64)
                            {
                                var copy = new byte[payloadLen];
                                Buffer.BlockCopy(pkt, payloadOff, copy, 0, payloadLen);
                                _ooo[seq] = copy;
                            }
                        }

                        if ((flags & FlagFin) != 0)
                            _peerFinSeq = seq + (uint)payloadLen;

                        if (_peerFinSeq.HasValue && _peerFinSeq.Value == _rcvNext && !_peerFinReceived)
                        {
                            _rcvNext += 1;
                            _peerFinReceived = true;
                            notifyRx = true;
                        }

                        if (payloadLen > 0 || (flags & FlagFin) != 0)
                        {
                            _stack.SendTcpSegment(_remoteIp, _localPort, _remotePort, _sndNext, _rcvNext, FlagAck, _localWindow, null, 0, 0);
                        }
                    }
                }
            }

            if (connectToComplete != null)
            {
                if (connectSuccess) connectToComplete.TrySetResult(true);
                else connectToComplete.TrySetException(new IOException("Remote peer refused WireGuard TCP connection (RST)."));
            }

            if (notifyRx)
                _rxAvailable.Release();
        }

        internal void CheckRetransmit()
        {
            lock (_lock)
            {
                if (_closed || _reset || _txUnacked.Count == 0) return;
                var now = DateTime.UtcNow;
                var seg = _txUnacked.First.Value;
                int timeoutMs = 400 * (1 << Math.Min(seg.Retries, 4));
                if ((now - seg.LastSentUtc).TotalMilliseconds < timeoutMs) return;

                if (seg.Retries >= 6)
                {
                    _reset = true;
                    _peerFinReceived = true;
                    _connectTcs?.TrySetException(new TimeoutException("WireGuard TCP connection timed out."));
                    _connectTcs = null;
                    _rxAvailable.Release();
                    return;
                }

                seg.Retries++;
                seg.LastSentUtc = now;
                if (seg.Flags == FlagSyn)
                    _stack.SendTcpSegment(_remoteIp, _localPort, _remotePort, seg.Seq, 0, FlagSyn, _localWindow, null, 0, 0, seg.Payload);
                else if (seg.Flags == FlagFin)
                    _stack.SendTcpSegment(_remoteIp, _localPort, _remotePort, seg.Seq, _rcvNext, (byte)(FlagFin | FlagAck), _localWindow, null, 0, 0);
                else
                    _stack.SendTcpSegment(_remoteIp, _localPort, _remotePort, seg.Seq, _rcvNext, seg.Flags, _localWindow, seg.Payload, 0, seg.Payload.Length);
            }
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (count <= 0) return 0;
            while (true)
            {
                lock (_lock)
                {
                    if (_rxQueue.Count > 0)
                    {
                        int n = Math.Min(count, _rxQueue.Count);
                        for (int i = 0; i < n; i++) buffer[offset + i] = _rxQueue.Dequeue();
                        return n;
                    }
                    if (_peerFinReceived || _closed) return 0;
                    if (_reset) throw new IOException("Connection reset by peer.");
                }
                await _rxAvailable.WaitAsync(cancellationToken);
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (count <= 0) return Task.CompletedTask;
            lock (_lock)
            {
                if (_closed || _reset) throw new IOException("Socket is closed.");
                if (!_established) throw new InvalidOperationException("Socket not connected.");

                int pos = 0;
                int mss = Math.Max(256, (int)Math.Min(_peerMss, _localMss));
                while (pos < count)
                {
                    int n = Math.Min(mss, count - pos);
                    var chunk = new byte[n];
                    Buffer.BlockCopy(buffer, offset + pos, chunk, 0, n);
                    uint seq = _sndNext;
                    _sndNext += (uint)n;
                    byte flags = (pos + n >= count) ? (byte)(FlagAck | FlagPsh) : FlagAck;
                    _txUnacked.AddLast(new TxSegment { Seq = seq, Flags = flags, Payload = chunk, LastSentUtc = DateTime.UtcNow });
                    _stack.SendTcpSegment(_remoteIp, _localPort, _remotePort, seq, _rcvNext, flags, _localWindow, chunk, 0, n);
                    pos += n;
                }
            }
            return Task.CompletedTask;
        }

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();
        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        private void EnqueueRx(byte[] src, int off, int len)
        {
            for (int i = 0; i < len; i++) _rxQueue.Enqueue(src[off + i]);
        }

        /// <summary>
        /// Moves held-back segments that are now in order into the receive queue. A held segment
        /// can start before _rcvNext when a retransmission overlapped it: its new part is used and
        /// the entry is dropped, so stale entries never fill the 64 slots.
        /// </summary>
        private void DrainOutOfOrder()
        {
            while (_ooo.Count > 0)
            {
                uint key = 0;
                bool found = false;
                foreach (uint k in _ooo.Keys)
                {
                    if (!SeqGt(k, _rcvNext)) { key = k; found = true; break; }
                }
                if (!found) return;

                byte[] seg = _ooo[key];
                _ooo.Remove(key);
                int skip = (int)(_rcvNext - key);
                if (skip < seg.Length)
                {
                    EnqueueRx(seg, skip, seg.Length - skip);
                    _rcvNext += (uint)(seg.Length - skip);
                }
            }
        }

        private void ParseMssOption(byte[] buf, int off, int len)
        {
            int i = 0;
            while (i < len)
            {
                byte kind = buf[off + i];
                if (kind == 0) break;
                if (kind == 1) { i++; continue; }
                if (i + 1 >= len) break;
                byte optLen = buf[off + i + 1];
                if (optLen < 2 || i + optLen > len) break;
                if (kind == 2 && optLen == 4)
                {
                    ushort mss = (ushort)((buf[off + i + 2] << 8) | buf[off + i + 3]);
                    if (mss >= 256) _peerMss = mss;
                }
                i += optLen;
            }
        }

        private static bool SeqGt(uint a, uint b) => (int)(a - b) > 0;
        private static bool SeqLe(uint a, uint b) => (int)(a - b) <= 0;

        protected override void Dispose(bool disposing)
        {
            bool sendFin = false;
            uint seq = 0, ack = 0;
            lock (_lock)
            {
                if (!_closed)
                {
                    _closed = true;
                    if (_established && !_reset)
                    {
                        sendFin = true;
                        seq = _sndNext;
                        _sndNext += 1;
                        ack = _rcvNext;
                    }
                    _rxAvailable.Release();
                }
            }
            if (sendFin)
                _stack.SendTcpSegment(_remoteIp, _localPort, _remotePort, seq, ack, (byte)(FlagFin | FlagAck), _localWindow, null, 0, 0);
            _stack.UnregisterSocket(_key);
            base.Dispose(disposing);
        }
    }
}
