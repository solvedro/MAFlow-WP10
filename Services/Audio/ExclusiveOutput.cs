using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.Media.Devices;
using Windows.Storage;

namespace MAFlow.Services.Audio
{
    /// <summary>
    /// Plays one FLAC track straight to the sound device, in the file's own sample rate and bit
    /// depth, bypassing the Windows mixer ("exclusive mode"). Nothing is resampled or converted,
    /// and no other program can use the device meanwhile. Windows allows this on a PC and refuses
    /// it on a phone; <see cref="Allowed"/> says which.
    /// </summary>
    public sealed class ExclusiveOutput : IDisposable
    {
        public enum Outcome { Ended, CouldNotStart, FailedWhilePlaying }

        private const int Exclusive = 1;
        private const int NotAllowed = unchecked((int)0x8889000E);        // AUDCLNT_E_EXCLUSIVE_MODE_NOT_ALLOWED
        private const int BufferNotAligned = unchecked((int)0x88890019);  // AUDCLNT_E_BUFFER_SIZE_NOT_ALIGNED
        private const long BufferDuration = 2000000;                      // 200 ms, in 100 ns units

        // ------------------------------------------------------- The setting

        /// <summary>Whether Windows lets this app take a sound device for itself. Set by <see cref="CheckAllowedAsync"/>.</summary>
        public static bool Allowed { get; private set; }

        /// <summary>The user's choice, kept across launches.</summary>
        public static bool Enabled
        {
            get => ApplicationData.Current.LocalSettings.Values["exclusive_output"] is bool on && on;
            set => ApplicationData.Current.LocalSettings.Values["exclusive_output"] = value;
        }

        /// <summary>
        /// Send FLAC to Bluetooth headphones as LDAC instead of the sound device: through the LdacCast
        /// program on a PC, through the engine in this app and a USB Bluetooth adapter on the phone.
        /// Kept across launches.
        /// </summary>
        public static bool ToLdacCast
        {
            get => ApplicationData.Current.LocalSettings.Values["ldaccast_output"] is bool on && on;
            set => ApplicationData.Current.LocalSettings.Values["ldaccast_output"] = value;
        }

        /// <summary>Whether FLAC is played by this class at all, to a device or to LdacCast.</summary>
        public static bool Active => ToLdacCast || (Enabled && Allowed);

        private static bool _watching;

        /// <summary>
        /// Asks the default output whether exclusive use is permitted at all, and asks again whenever the default
        /// output changes: a remote desktop session's sound device refuses it, the DAC it gives way to does not.
        /// </summary>
        public static async Task CheckAllowedAsync()
        {
            if (!_watching)
            {
                _watching = true;
                Windows.Media.Devices.MediaDevice.DefaultAudioRenderDeviceChanged += (s, e) => { var again = CheckAllowedAsync(); };
            }
            try
            {
                var client = await ActivateAsync();
                IntPtr format = Format(2, 48000, 16);
                try { Allowed = client.IsFormatSupported(Exclusive, format, IntPtr.Zero) != NotAllowed; }
                finally { Marshal.FreeHGlobal(format); Marshal.ReleaseComObject(client); }
            }
            catch { Allowed = false; }
        }

        // ---------------------------------------------------------- One track

        private readonly StreamBuffer _source = new StreamBuffer();
        private readonly CancellationTokenSource _cancel = new CancellationTokenSource();
        // Never set: waiting on it is this platform's way to sleep on a thread.
        private readonly ManualResetEventSlim _idle = new ManualResetEventSlim(false);
        private volatile bool _paused;
        private volatile bool _stop;
        private double _seekTo = -1;
        private long _positionFrames;
        private int _rate;
        /// <summary>The stream's own sample rate and bit depth, once the header is read; 0 before.</summary>
        public int SourceRate => _rate;
        public int SourceBits { get; private set; }
        private long _totalFrames;

        /// <summary>Raised once, on the playback thread, when the track ends or the output fails.</summary>
        public event Action<Outcome> Finished;
        /// <summary>Raised when <see cref="FormatText"/> becomes known.</summary>
        public event Action Changed;

        /// <summary>What is being sent to the device, e.g. "24-bit / 96 kHz"; empty until it is open.</summary>
        public string FormatText { get; private set; } = "";

        /// <summary>
        /// LDAC only: what the headphones get, as the engine reports it, e.g. "LDAC · 24-bit / 96 kHz · 660 kbps";
        /// empty until it reports (or an older LdacCast that does not). Changes raise <see cref="LinkChanged"/>.
        /// </summary>
        public string LinkText { get; private set; } = "";
        public event Action LinkChanged;
        public string Error { get; private set; } = "";
        private volatile float _gain = 1f;

        /// <summary>
        /// The player volume from the server, 0..1. Exclusive output bypasses the Windows mixer, so the
        /// engine scales the samples itself; at 1 nothing is touched and the output stays bit-perfect.
        /// </summary>
        public double Gain { get => _gain; set => _gain = (float)Math.Max(0, Math.Min(1, value)); }

        public double PositionSec => _rate > 0 ? Interlocked.Read(ref _positionFrames) / (double)_rate : 0;
        public double DurationSec => _rate > 0 ? _totalFrames / (double)_rate : 0;

        /// <summary>
        /// Plays the FLAC stream that <paramref name="open"/> returns. The caller opens it, so the
        /// server's authorization and the WireGuard tunnel apply exactly as for the normal player.
        /// </summary>
        public void Start(Func<CancellationToken, Task<Stream>> open)
        {
            ViaLdacCast = ToLdacCast;
            var ignored = FillAsync(open);
            var thread = new Task(ViaLdacCast ? (Action)RunLdacCast : Run, TaskCreationOptions.LongRunning);
            thread.Start();
        }

        /// <summary>True when this track goes to LDAC rather than a sound device.</summary>
        public bool ViaLdacCast { get; private set; }

        // ------------------------------------------------------- To LDAC

        private const int LdacCastPort = 48100;
        // What the LDAC side holds before the headphones play it; position and the end of a track allow for it.
        private const double LdacCastLatencySec = 0.5;

        /// <summary>Where the LDAC path's PCM goes: the LdacCast program (PC), or the engine in this app (phone).</summary>
        private interface ILdacSink : IDisposable
        {
            /// <summary>False when the sink dropped this audio on purpose (an interrupt); go on.</summary>
            bool Write(byte[] data, int count);
            /// <summary>The LDAC rate (Hz) and bitrate (kbps) the headphones get now; false when not known.</summary>
            bool Link(out int rate, out int kbps);
        }

        /// <summary>
        /// The LdacCast program over 127.0.0.1: a 12-byte header ("LDC1", rate, channels, bits), then
        /// little-endian PCM. LdacCast's buffer is small, so the socket paces the decoding.
        /// LdacCast answers on the same socket with lines "LDAC &lt;rate Hz&gt; &lt;kbps&gt;" (0 0 while not streaming).
        /// </summary>
        private sealed class SocketSink : ILdacSink
        {
            private readonly Windows.Networking.Sockets.StreamSocket _socket = new Windows.Networking.Sockets.StreamSocket();

            public SocketSink(int rate, int channels, int bits)
            {
                var header = new byte[12];
                header[0] = (byte)'L'; header[1] = (byte)'D'; header[2] = (byte)'C'; header[3] = (byte)'1';
                BitConverter.GetBytes(rate).CopyTo(header, 4);
                header[8] = (byte)channels;
                header[9] = (byte)bits;
                _socket.Control.NoDelay = true;
                try
                {
                    _socket.ConnectAsync(new Windows.Networking.HostName("127.0.0.1"), LdacCastPort.ToString()).AsTask().GetAwaiter().GetResult();
                    _socket.OutputStream.WriteAsync(header.AsBuffer()).AsTask().GetAwaiter().GetResult();
                    var ignored = ReadLinkAsync();
                }
                catch (Exception ex)
                {
                    _socket.Dispose();
                    throw new InvalidOperationException("LdacCast is not running, or MAFlow is not allowed to reach it (" + ex.Message.Trim() + ")");
                }
            }

            public bool Write(byte[] data, int count)
            {
                _socket.OutputStream.WriteAsync(data.AsBuffer(0, count)).AsTask().GetAwaiter().GetResult();
                return true;
            }

            private volatile int _linkRate, _linkKbps;

            public bool Link(out int rate, out int kbps)
            {
                rate = _linkRate;
                kbps = _linkKbps;
                return rate > 0;
            }

            private async Task ReadLinkAsync()
            {
                try
                {
                    using (var reader = new StreamReader(_socket.InputStream.AsStreamForRead(), System.Text.Encoding.ASCII))
                    {
                        string line;
                        while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) != null)
                        {
                            var parts = line.Split(' ');
                            if (parts.Length == 3 && parts[0] == "LDAC"
                                && int.TryParse(parts[1], out int rate) && int.TryParse(parts[2], out int kbps))
                            {
                                _linkKbps = kbps;
                                _linkRate = rate;
                            }
                        }
                    }
                }
                catch (Exception) { }   // the socket closed with the track
            }

            public void Dispose() => _socket.Dispose();
        }

        private sealed class PhoneSink : ILdacSink
        {
            private readonly LdacPhone.Feed _feed;
            public PhoneSink(int rate, int channels, int bits) { _feed = new LdacPhone.Feed(rate, channels, bits); }
            public bool Write(byte[] data, int count) => _feed.Write(data, count);
            public bool Link(out int rate, out int kbps) => LdacPhone.Link(out rate, out kbps);
            public void Dispose() => _feed.Dispose();
        }

        /// <summary>
        /// On the phone, Windows keeps an app running with the screen off only while it plays through the
        /// phone's own audio. The LDAC path plays nothing there, so this renders silence (shared mode, as
        /// music) while the track plays; it stops while paused, like the other paths.
        /// </summary>
        private sealed class SilentKeepAlive : IDisposable
        {
            private readonly ExclusiveOutput _owner;
            private volatile bool _done;

            public SilentKeepAlive(ExclusiveOutput owner)
            {
                _owner = owner;
                new Task(Run, TaskCreationOptions.LongRunning).Start();
            }

            private void Run()
            {
                IAudioClient client = null;
                IAudioRenderClient render = null;
                IntPtr mix = IntPtr.Zero;
                try
                {
                    client = ActivateAsync().GetAwaiter().GetResult();
                    SetMediaCategory(client);
                    Marshal.ThrowExceptionForHR(client.GetMixFormat(out mix));
                    Marshal.ThrowExceptionForHR(client.Initialize(0 /* shared */, 0, 5000000 /* 0.5 s */, 0, mix, IntPtr.Zero));
                    Marshal.ThrowExceptionForHR(client.GetBufferSize(out uint bufferFrames));
                    Marshal.ThrowExceptionForHR(client.GetService(new Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), out object service));
                    render = (IAudioRenderClient)service;
                    bool running = false;
                    while (!_done && !_owner._stop)
                    {
                        if (_owner._paused)
                        {
                            if (running) { client.Stop(); running = false; }
                        }
                        else
                        {
                            if (client.GetCurrentPadding(out uint padding) == 0 && bufferFrames > padding)
                            {
                                uint n = bufferFrames - padding;
                                if (render.GetBuffer(n, out IntPtr _) == 0) render.ReleaseBuffer(n, 2 /* AUDCLNT_BUFFERFLAGS_SILENT */);
                            }
                            if (!running) { client.Start(); running = true; }
                        }
                        _owner._idle.Wait(100);
                    }
                    if (running) client.Stop();
                }
                catch { }   // without it playback still works, only not with the screen off
                finally
                {
                    if (mix != IntPtr.Zero) Marshal.FreeCoTaskMem(mix);
                    try { if (render != null) Marshal.FinalReleaseComObject(render); } catch { }
                    try { if (client != null) Marshal.FinalReleaseComObject(client); } catch { }
                }
            }

            public void Dispose() => _done = true;
        }

        private static string Khz(int rate)
        {
            double khz = rate / 1000.0;
            return khz == Math.Floor(khz) ? khz.ToString("0") : khz.ToString("0.0");
        }

        private void UpdateLink(ILdacSink sink, int bits)
        {
            string text = sink != null && sink.Link(out int rate, out int kbps)
                ? $"LDAC · {bits}-bit / {Khz(rate)} kHz · {kbps} kbps"
                : "";
            if (text == LinkText) return;
            LinkText = text;
            LinkChanged?.Invoke();
        }

        private static ILdacSink OpenSink(int rate, int channels, int bits) =>
            LdacPhone.Available ? new PhoneSink(rate, channels, bits) : (ILdacSink)new SocketSink(rate, channels, bits);

        /// <summary>
        /// Decodes the stream and sends it to LDAC. Pausing and seeking open the sink again, which drops
        /// what it still holds; on the phone they also interrupt a write waiting for room.
        /// </summary>
        private void RunLdacCast()
        {
            ILdacSink sink = null;
            SilentKeepAlive keepAlive = LdacPhone.Available ? new SilentKeepAlive(this) : null;
            bool everStarted = false;
            try
            {
                var decoder = new FlacDecoder(_source);
                decoder.ReadHeader();
                _rate = decoder.SampleRate;
                SourceBits = decoder.BitsPerSample;
                _totalFrames = decoder.TotalSamples;
                int channels = decoder.Channels;
                if (channels > 2) throw new NotSupportedException("LDAC takes mono or stereo music");
                int bits = decoder.BitsPerSample <= 16 ? 16 : decoder.BitsPerSample <= 24 ? 24 : 32;
                int shift = bits - decoder.BitsPerSample;
                int bytesPerFrame = channels * bits / 8;

                sink = OpenSink(_rate, channels, bits);
                FormatText = $"LDAC · {bits}-bit / {Khz(_rate)} kHz";
                Changed?.Invoke();
                // LDAC carries up to 24 bits; LdacCast keeps the music's own depth below that
                int linkBits = Math.Min(decoder.BitsPerSample, 24);
                int linkTick = 0;

                byte[] pack = new byte[0];
                long baseFrame = 0, written = 0, skip = 0;
                bool pauseSeen = false;
                long latencyFrames = (long)(LdacCastLatencySec * _rate);

                while (!_stop)
                {
                    double seek = Interlocked.Exchange(ref _seekTo, -1);
                    if (seek >= 0)
                    {
                        long target = (long)(seek * _rate);
                        if (_totalFrames > 0) target = Math.Min(target, Math.Max(0, _totalFrames - 1));
                        long frameStart = decoder.SeekToSample(target);
                        skip = target - frameStart;
                        baseFrame = target;
                        written = 0;
                        Interlocked.Exchange(ref _positionFrames, baseFrame);
                        sink.Dispose();
                        sink = null;
                        sink = OpenSink(_rate, channels, bits);    // drops what was held from before
                    }

                    if (_paused)
                    {
                        // Stop at what was heard, not at what was sent: go back there, which also silences the headphones.
                        if (!pauseSeen) { pauseSeen = true; Interlocked.Exchange(ref _seekTo, PositionSec); continue; }
                        _idle.Wait(30);
                        continue;
                    }
                    pauseSeen = false;

                    if (++linkTick % 32 == 0) UpdateLink(sink, linkBits);

                    if (!decoder.ReadFrame()) break;
                    int count = decoder.BlockSize;
                    int from = 0;
                    if (skip > 0) { from = (int)Math.Min(skip, count); skip -= from; }
                    int n = count - from;
                    if (n <= 0) continue;

                    if (pack.Length < n * bytesPerFrame) pack = new byte[count * bytesPerFrame];
                    Pack(decoder.Samples, from, n, channels, bits, shift, pack, _gain);
                    if (!sink.Write(pack, n * bytesPerFrame))
                    {
                        // Interrupted (pause, seek, stop). If that was handled already and the new feed got
                        // the interrupt, reopen where we are rather than decode into a dead feed.
                        Interlocked.CompareExchange(ref _seekTo, (baseFrame + written) / (double)_rate, -1);
                        continue;
                    }
                    written += n;
                    everStarted = true;
                    Interlocked.Exchange(ref _positionFrames, baseFrame + Math.Max(0, written - latencyFrames));
                }

                // Let the headphones play what is still held before the next track starts.
                for (int waited = 0; !_stop && waited < (int)(LdacCastLatencySec * 1000); waited += 20)
                {
                    _idle.Wait(20);
                    Interlocked.Exchange(ref _positionFrames, baseFrame + Math.Max(0, written - latencyFrames + (long)(waited / 1000.0 * _rate)));
                }
                if (!_stop) Finished?.Invoke(Outcome.Ended);
            }
            catch (Exception ex)
            {
                Error = ex.GetType().Name + ": " + ex.Message;
                if (!_stop) Finished?.Invoke(everStarted ? Outcome.FailedWhilePlaying : Outcome.CouldNotStart);
            }
            finally
            {
                _cancel.Cancel();
                _source.Close();
                sink?.Dispose();
                keepAlive?.Dispose();
            }
        }

        /// <summary>The FLAC bytes received so far; reads past them end instead of waiting.</summary>
        public IByteSource Received => new ReceivedSoFar(_source);

        private sealed class ReceivedSoFar : IByteSource
        {
            private readonly StreamBuffer _inner;
            public ReceivedSoFar(StreamBuffer inner) { _inner = inner; }
            public long Available => _inner.Available;
            public int Read(long position, byte[] buffer, int offset, int count) =>
                position >= _inner.Available ? 0 : _inner.Read(position, buffer, offset, count);
        }

        public void Pause()
        {
            _paused = true;
            InterruptPhoneFeed();
        }

        public void Resume() => _paused = false;

        public void Seek(double seconds)
        {
            Interlocked.Exchange(ref _seekTo, Math.Max(0, seconds));
            InterruptPhoneFeed();
        }

        // On the phone a write can wait for room (e.g. before the headphones connect); release it.
        private void InterruptPhoneFeed()
        {
            if (ViaLdacCast && LdacPhone.Available) LdacPhone.Feed.Interrupt();
        }

        public void Dispose()
        {
            _stop = true;
            InterruptPhoneFeed();
            _cancel.Cancel();
            _source.Close();
        }

        /// <summary>Brings the stream into memory as it arrives.</summary>
        private async Task FillAsync(Func<CancellationToken, Task<Stream>> open)
        {
            try
            {
                using (var input = await open(_cancel.Token))
                {
                    var chunk = new byte[128 * 1024];
                    while (true)
                    {
                        int n = await input.ReadAsync(chunk, 0, chunk.Length, _cancel.Token);
                        if (n <= 0) break;
                        _source.Append(chunk, n);
                    }
                }
                _source.Complete();
            }
            catch (Exception ex)
            {
                _source.Complete(ex);
            }
        }

        // One engine at a time owns the device.
        private static readonly SemaphoreSlim DeviceGate = new SemaphoreSlim(1, 1);

        private const int DeviceInUse = unchecked((int)0x8889000A);

        private void Run()
        {
            bool holdsDevice = false;
            IAudioClient client = null;
            IAudioRenderClient render = null;
            IntPtr format = IntPtr.Zero;
            bool everStarted = false;
            try
            {
                var decoder = new FlacDecoder(_source);
                decoder.ReadHeader();
                _rate = decoder.SampleRate;
                SourceBits = decoder.BitsPerSample;
                _totalFrames = decoder.TotalSamples;
                int channels = decoder.Channels;

                // The file's own depth first; a wider one holds the same samples exactly.
                // The track before this one may still be letting go of the device; taking it too early
                // is refused as "in use".
                if (!DeviceGate.Wait(4000)) throw new TimeoutException("The sound device was not released");
                holdsDevice = true;
                client = ActivateAsync().GetAwaiter().GetResult();
                int container = 0;
                foreach (int bits in new[] { 16, 24, 32 })
                {
                    if (bits < decoder.BitsPerSample) continue;
                    IntPtr candidate = Format(channels, _rate, bits);
                    if (client.IsFormatSupported(Exclusive, candidate, IntPtr.Zero) == 0) { container = bits; format = candidate; break; }
                    Marshal.FreeHGlobal(candidate);
                }
                if (container == 0)
                    throw new NotSupportedException($"The device does not take {decoder.BitsPerSample}-bit / {_rate} Hz, {channels} channels");

                SetMediaCategory(client);
                int hr = client.Initialize(Exclusive, 0, BufferDuration, 0, format, IntPtr.Zero);
                // Windows lets go of a device a moment after its last user does: ask again for a short while.
                for (int attempt = 0; hr == DeviceInUse && attempt < 15 && !_stop; attempt++)
                {
                    _idle.Wait(150);
                    hr = client.Initialize(Exclusive, 0, BufferDuration, 0, format, IntPtr.Zero);
                }
                if (hr == BufferNotAligned)
                {
                    // The device wants a whole number of its own blocks: ask how many fit and say that.
                    client.GetBufferSize(out uint aligned);
                    Marshal.ReleaseComObject(client);
                    client = ActivateAsync().GetAwaiter().GetResult();
                    SetMediaCategory(client);
                    hr = client.Initialize(Exclusive, 0, (long)(10000000.0 * aligned / _rate + 0.5), 0, format, IntPtr.Zero);
                }
                Marshal.ThrowExceptionForHR(hr);
                Marshal.ThrowExceptionForHR(client.GetBufferSize(out uint bufferFrames));
                Marshal.ThrowExceptionForHR(client.GetService(new Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), out object service));
                render = (IAudioRenderClient)service;

                double khz = _rate / 1000.0;
                FormatText = $"{container}-bit / {(khz == Math.Floor(khz) ? khz.ToString("0") : khz.ToString("0.0"))} kHz";
                Changed?.Invoke();

                int bytesPerFrame = channels * container / 8;
                int shift = container - decoder.BitsPerSample;
                byte[] pending = new byte[0];
                int pendingOffset = 0, pendingFrames = 0;
                long baseFrame = 0, written = 0, skip = 0;
                bool started = false, endOfFile = false;

                while (!_stop)
                {
                    double seek = Interlocked.Exchange(ref _seekTo, -1);
                    if (seek >= 0)
                    {
                        if (started) { client.Stop(); started = false; }
                        client.Reset();
                        long target = (long)(seek * _rate);
                        if (_totalFrames > 0) target = Math.Min(target, Math.Max(0, _totalFrames - 1));
                        long frameStart = decoder.SeekToSample(target);
                        skip = target - frameStart;
                        baseFrame = target;
                        written = 0;
                        pendingFrames = 0;
                        endOfFile = false;
                        Interlocked.Exchange(ref _positionFrames, baseFrame);
                    }

                    if (_paused)
                    {
                        if (started) { client.Stop(); started = false; }
                        _idle.Wait(30);
                        continue;
                    }

                    Marshal.ThrowExceptionForHR(client.GetCurrentPadding(out uint padding));
                    uint free = bufferFrames - padding;
                    while (free > 0 && !_stop)
                    {
                        if (pendingFrames == 0)
                        {
                            if (endOfFile || !decoder.ReadFrame()) { endOfFile = true; break; }
                            int count = decoder.BlockSize;
                            int from = 0;
                            if (skip > 0) { from = (int)Math.Min(skip, count); skip -= from; }
                            pendingFrames = count - from;
                            pendingOffset = 0;
                            if (pending.Length < pendingFrames * bytesPerFrame) pending = new byte[count * bytesPerFrame];
                            Pack(decoder.Samples, from, pendingFrames, channels, container, shift, pending, _gain);
                            if (pendingFrames == 0) continue;
                        }
                        uint n = (uint)Math.Min(free, (uint)pendingFrames);
                        Marshal.ThrowExceptionForHR(render.GetBuffer(n, out IntPtr data));
                        Marshal.Copy(pending, pendingOffset, data, (int)n * bytesPerFrame);
                        Marshal.ThrowExceptionForHR(render.ReleaseBuffer(n, 0));
                        pendingOffset += (int)n * bytesPerFrame;
                        pendingFrames -= (int)n;
                        written += n;
                        free -= n;
                    }

                    if (!started && written > 0)
                    {
                        Marshal.ThrowExceptionForHR(client.Start());
                        started = everStarted = true;
                    }
                    client.GetCurrentPadding(out padding);
                    Interlocked.Exchange(ref _positionFrames, baseFrame + written - padding);
                    if (endOfFile && padding == 0) break;
                    _idle.Wait(20);
                }

                if (started) client.Stop();
                if (!_stop) Finished?.Invoke(Outcome.Ended);
            }
            catch (Exception ex)
            {
                Error = ex.GetType().Name + ": " + ex.Message;
                if (!_stop) Finished?.Invoke(everStarted ? Outcome.FailedWhilePlaying : Outcome.CouldNotStart);
            }
            finally
            {
                _cancel.Cancel();
                _source.Close();
                if (format != IntPtr.Zero) Marshal.FreeHGlobal(format);
                try { if (render != null) Marshal.FinalReleaseComObject(render); } catch { }
                try { if (client != null) Marshal.FinalReleaseComObject(client); } catch { }
                // The activation leaves further references to the device behind; without this the
                // device stays taken until the next collection, and the next track is refused.
                render = null; client = null;
                GC.Collect();
                GC.WaitForPendingFinalizers();
                if (holdsDevice) DeviceGate.Release();
            }
        }

        /// <summary>Interleaves the channels as little-endian integers of <paramref name="bits"/> each.</summary>
        private static void Pack(long[][] samples, int from, int frames, int channels, int bits, int shift, byte[] target, float gain)
        {
            int at = 0;
            for (int i = from; i < from + frames; i++)
                for (int c = 0; c < channels; c++)
                {
                    long value = samples[c][i] << shift;
                    if (gain < 1f) value = (long)(value * gain);
                    target[at++] = (byte)value;
                    target[at++] = (byte)(value >> 8);
                    if (bits >= 24) target[at++] = (byte)(value >> 16);
                    if (bits == 32) target[at++] = (byte)(value >> 24);
                }
        }

        // ------------------------------------------------------------ Windows

        /// <summary>A WAVEFORMATEXTENSIBLE for integer PCM; free it with Marshal.FreeHGlobal.</summary>
        private static IntPtr Format(int channels, int rate, int bits)
        {
            var w = new byte[40];
            int align = channels * bits / 8;
            BitConverter.GetBytes((ushort)0xFFFE).CopyTo(w, 0);
            BitConverter.GetBytes((ushort)channels).CopyTo(w, 2);
            BitConverter.GetBytes(rate).CopyTo(w, 4);
            BitConverter.GetBytes(rate * align).CopyTo(w, 8);
            BitConverter.GetBytes((ushort)align).CopyTo(w, 12);
            BitConverter.GetBytes((ushort)bits).CopyTo(w, 14);
            BitConverter.GetBytes((ushort)22).CopyTo(w, 16);
            BitConverter.GetBytes((ushort)bits).CopyTo(w, 18);
            BitConverter.GetBytes(channels == 1 ? 4 : channels == 2 ? 3 : 0).CopyTo(w, 20);
            new Guid("00000001-0000-0010-8000-00aa00389b71").ToByteArray().CopyTo(w, 24);
            IntPtr p = Marshal.AllocHGlobal(w.Length);
            Marshal.Copy(w, 0, p, w.Length);
            return p;
        }

        /// <summary>Marks the stream as music, which is what lets it keep playing with the app in the background.</summary>
        private static void SetMediaCategory(IAudioClient client)
        {
            try
            {
                var properties = new AudioClientProperties { Size = 16, IsOffload = 0, Category = 11 /* Media */, Options = 0 };
                ((IAudioClient2)client).SetClientProperties(ref properties);
            }
            catch { }
        }

        private static Task<IAudioClient> ActivateAsync()
        {
            var handler = new ActivationHandler();
            string device = MediaDevice.GetDefaultAudioRenderId(AudioDeviceRole.Default);
            ActivateAudioInterfaceAsync(device, new Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), IntPtr.Zero, handler, out _);
            return handler.Result.Task;
        }

        private sealed class ActivationHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
        {
            public readonly TaskCompletionSource<IAudioClient> Result =
                new TaskCompletionSource<IAudioClient>(TaskCreationOptions.RunContinuationsAsynchronously);

            public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation)
            {
                try
                {
                    operation.GetActivateResult(out int hr, out object unknown);
                    Marshal.ThrowExceptionForHR(hr);
                    Result.TrySetResult((IAudioClient)unknown);
                }
                catch (Exception ex) { Result.TrySetException(ex); }
            }
        }

        [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = false)]
        private static extern void ActivateAudioInterfaceAsync(
            [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
            [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
            IntPtr activationParams,
            IActivateAudioInterfaceCompletionHandler completionHandler,
            out IActivateAudioInterfaceAsyncOperation activationOperation);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct AudioClientProperties
    {
        public uint Size;
        public int IsOffload;
        public int Category;
        public int Options;
    }

    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IActivateAudioInterfaceCompletionHandler
    {
        void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation);
    }

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IActivateAudioInterfaceAsyncOperation
    {
        void GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
    }

    [ComImport, Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAgileObject
    {
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint frames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, IntPtr closestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr handle);
        [PreserveSig] int GetService([MarshalAs(UnmanagedType.LPStruct)] Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("726778CD-F60A-4EDA-82DE-E47610CD78AA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioClient2
    {
        [PreserveSig] int Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint frames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, IntPtr closestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr handle);
        [PreserveSig] int GetService([MarshalAs(UnmanagedType.LPStruct)] Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
        [PreserveSig] int IsOffloadCapable(int category, out int offloadCapable);
        [PreserveSig] int SetClientProperties(ref AudioClientProperties properties);
        [PreserveSig] int GetBufferSizeLimits(IntPtr format, int eventDriven, out long minimumDuration, out long maximumDuration);
    }

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioRenderClient
    {
        [PreserveSig] int GetBuffer(uint frames, out IntPtr data);
        [PreserveSig] int ReleaseBuffer(uint frames, uint flags);
    }
}
