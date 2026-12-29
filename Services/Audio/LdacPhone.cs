using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Windows.ApplicationModel;
using Windows.Storage;

namespace MAFlow.Services.Audio
{
    /// <summary>
    /// The LDAC engine inside MAFlow on the phone (ldaccast_phone.dll, built from LdacCast-Desktop):
    /// BTstack drives a USB Bluetooth adapter on WinUSB and streams to the headphones as LDAC. On a PC
    /// the same engine runs as the LdacCast program instead, reached over 127.0.0.1.
    /// </summary>
    public static class LdacPhone
    {
        private const string Dll = "ldaccast_phone.dll";

        [DllImport(Dll, CharSet = CharSet.Unicode)] private static extern int LdacStart(string data, string firmware, int pair);
        [DllImport(Dll)] private static extern void LdacStop();
        [DllImport(Dll)] private static extern void LdacPair();
        [DllImport(Dll)] private static extern void LdacSetVolume(int percent);
        [DllImport(Dll)] private static extern IntPtr LdacFeedBegin(int rate, int channels, int bits);
        [DllImport(Dll)] private static extern int LdacFeedWrite(IntPtr feed, byte[] data, int size);
        [DllImport(Dll)] private static extern void LdacFeedEnd(IntPtr feed);
        [DllImport(Dll)] private static extern void LdacInterrupt();
        [DllImport(Dll)] private static extern void LdacRead(byte[] status, int statusSize, byte[] log, int logSize);
        [DllImport(Dll)] private static extern int LdacDevices(byte[] list, int size);
        [DllImport(Dll, CharSet = CharSet.Ansi)] private static extern void LdacConnect(string address);
        [DllImport(Dll)] private static extern void LdacLink(out int rate, out int kbps);

        /// <summary>What the headphones get now: LDAC sample rate (Hz) and bitrate (kbps); false when not streaming.</summary>
        public static bool Link(out int rate, out int kbps)
        {
            rate = kbps = 0;
            if (!_running) return false;
            try { LdacLink(out rate, out kbps); }
            catch (Exception) { }     // an engine from before 1.1.51 has no LdacLink
            return rate > 0;
        }

        /// <summary>A Bluetooth device the adapter saw while searching.</summary>
        public sealed class Device
        {
            public string Address;
            public string Name;
            public bool Audio;   // its class says headphones or speaker
            public override string ToString() => (string.IsNullOrEmpty(Name) ? "(no name)" : Name) + "  " + Address;
        }

        /// <summary>The devices seen since the last search started, audio devices first.</summary>
        public static System.Collections.Generic.List<Device> Devices()
        {
            var list = new System.Collections.Generic.List<Device>();
            if (!_running) return list;
            var buffer = new byte[4096];
            LdacDevices(buffer, buffer.Length);
            foreach (var line in Text(buffer).Split('\n'))
            {
                var parts = line.Split('\t');
                if (parts.Length < 3) continue;
                list.Add(new Device { Address = parts[0], Audio = parts[1] == "1", Name = parts[2] });
            }
            list.Sort((a, b) => a.Audio == b.Audio ? 0 : a.Audio ? -1 : 1);
            return list;
        }

        /// <summary>Stops searching and connects to this device; it is remembered from then on.</summary>
        public static void Connect(string address, string name = null)
        {
            if (!_running) return;
            if (!string.IsNullOrEmpty(name)) ApplicationData.Current.LocalSettings.Values["ldac_name_" + address] = name;
            LdacConnect(address);
        }

        [DllImport(Dll)] private static extern void LdacPaired(byte[] list, int size);
        [DllImport(Dll, CharSet = CharSet.Ansi)] private static extern void LdacForget(string address);

        /// <summary>A device the adapter has a pairing with.</summary>
        public sealed class Paired
        {
            public string Address;
            public string Name;          // as it was when picked from the search list; may be empty
            public bool Current;         // the one the engine connects to
            public bool Connected;
        }

        public static System.Collections.Generic.List<Paired> PairedDevices()
        {
            var list = new System.Collections.Generic.List<Paired>();
            if (!_running) return list;
            var buffer = new byte[1024];
            LdacPaired(buffer, buffer.Length);
            foreach (var line in Text(buffer).Split('\n'))
            {
                var parts = line.Split('\t');
                if (parts.Length < 2) continue;
                list.Add(new Paired
                {
                    Address = parts[0],
                    Name = ApplicationData.Current.LocalSettings.Values["ldac_name_" + parts[0]] as string ?? "",
                    Current = parts[1] != "0",
                    Connected = parts[1] == "2",
                });
            }
            return list;
        }

        /// <summary>Deletes the pairing; if those are the headphones in use, disconnects them.</summary>
        public static void Forget(string address)
        {
            if (!_running) return;
            LdacForget(address);
            ApplicationData.Current.LocalSettings.Values.Remove("ldac_name_" + address);
        }

        private static readonly object Gate = new object();
        private static bool _running;
        private static readonly StringBuilder History = new StringBuilder();

        /// <summary>
        /// Only a phone (ARM) package built with the engine carries it (it is not in git; see native\build.cmd);
        /// a PC uses the LdacCast program.
        /// </summary>
        public static bool Available => _available ?? (_available = Package.Current.Id.Architecture == Windows.System.ProcessorArchitecture.Arm
            && File.Exists(Path.Combine(Package.Current.InstalledLocation.Path, Dll))).Value;
        private static bool? _available;

        /// <summary>MAFlow's own LDAC volume, 0-100 %; 50 % until set, so full-volume headphones don't blast.</summary>
        public static int Volume
        {
            get => ApplicationData.Current.LocalSettings.Values["ldac_volume"] is int v ? v : 50;
            set
            {
                ApplicationData.Current.LocalSettings.Values["ldac_volume"] = value;
                if (_running) LdacSetVolume(value);
            }
        }

        /// <summary>Starts the engine, or powers the adapter on again. Returns null, or why it could not.</summary>
        public static string Start(bool pair = false)
        {
            if (!Available) return "LDAC through a USB adapter works only on the phone";
            lock (Gate)
            {
                string data = Path.Combine(ApplicationData.Current.LocalFolder.Path, "ldaccast");
                Directory.CreateDirectory(data);
                string firmware = Path.Combine(Package.Current.InstalledLocation.Path, "LdacCast");
                LdacSetVolume(Volume);
                int code = LdacStart(data, firmware, pair ? 1 : 0);
                if (code != 0) return "Could not start the LDAC engine (error " + code + ")";
                _running = true;
                return null;
            }
        }

        /// <summary>Disconnects the headphones and powers the adapter off.</summary>
        public static void Stop()
        {
            lock (Gate)
            {
                if (_running) LdacStop();
                _running = false;
            }
        }

        public static void Pair()
        {
            if (!_running) Start(pair: true);
            else LdacPair();
        }

        /// <summary>The engine's one-line state and its recent log (newest last).</summary>
        public static string Read(out string log)
        {
            var status = new byte[128];
            var lines = new byte[8192];
            if (Available) LdacRead(status, status.Length, lines, lines.Length);
            lock (History)
            {
                string added = Text(lines);
                if (added.Length > 0) History.Append(added);
                if (History.Length > 4000) History.Remove(0, History.Length - 4000);
                log = History.ToString();
            }
            return Available ? Text(status) : "off";
        }

        private static string Text(byte[] zeroTerminated)
        {
            int n = Array.IndexOf(zeroTerminated, (byte)0);
            return Encoding.UTF8.GetString(zeroTerminated, 0, n < 0 ? zeroTerminated.Length : n);
        }

        /// <summary>
        /// One track's PCM into the engine (the phone side of ExclusiveOutput's LDAC path). A write waits
        /// while the engine's half second of buffer is full, which paces the decoder.
        /// </summary>
        public sealed class Feed : IDisposable
        {
            private IntPtr _feed;

            public Feed(int rate, int channels, int bits)
            {
                if (!_running)
                {
                    string error = Start();
                    if (error != null) throw new InvalidOperationException(error);
                }
                _feed = LdacFeedBegin(rate, channels, bits);
                if (_feed == IntPtr.Zero) throw new NotSupportedException($"The headphones do not take LDAC at {rate} Hz");
            }

            /// <summary>False once the feed was interrupted (pause, seek, stop).</summary>
            public bool Write(byte[] data, int count) => LdacFeedWrite(_feed, data, count) != 0;

            /// <summary>From any thread: silences the headphones at once and releases a waiting Write.</summary>
            public static void Interrupt() => LdacInterrupt();

            public void Dispose()
            {
                if (_feed == IntPtr.Zero) return;
                LdacFeedEnd(_feed);
                _feed = IntPtr.Zero;
            }
        }
    }
}
