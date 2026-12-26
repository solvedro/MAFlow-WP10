using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.Devices.Enumeration;
using Windows.Media.Devices;
using Windows.Storage;

namespace MAFlow.Services.Audio
{
    /// <summary>
    /// Reads and sets the shared-mode format of the current sound output in the machine registry, so a
    /// USB DAC can be driven at a track's own bit depth and sample rate. Only works on an interop-unlocked
    /// phone, where an app is allowed to write under HKLM; <see cref="CanControlAsync"/> says whether it does.
    /// A new format takes effect on the next stream that opens after the device has gone idle.
    /// </summary>
    public static class DacFormat
    {
        public struct Fmt
        {
            public int Bits;
            public int Rate;
            public Fmt(int bits, int rate) { Bits = bits; Rate = rate; }
            public bool Equals(Fmt o) => Bits == o.Bits && Rate == o.Rate;
            /// <summary>"24-bit / 96 kHz".</summary>
            public override string ToString()
            {
                double khz = Rate / 1000.0;
                string rate = (khz == Math.Floor(khz) ? khz.ToString("0") : khz.ToString("0.0")) + " kHz";
                return Bits + "-bit / " + rate;
            }
        }

        private const int TypeBinary = 3;
        private const string FormatValue = "{f19f064d-082c-4e27-bc73-6882a1bb8e4c},0";
        private const string SupportedValue = "{a2a3fff4-353f-407c-9d86-1f9dc7d5a606},2";

        // Shipped native helper: the .NET Native compiler strips direct P/Invokes to the registry, so a
        // small library in the package makes the calls instead. Present only in the ARM (phone) build.
        [DllImport("regshim.dll", CharSet = CharSet.Unicode)]
        private static extern int ShimSetMachineValue(string subKey, string name, int type, byte[] data, int size);

        [DllImport("regshim.dll", CharSet = CharSet.Unicode)]
        private static extern int ShimEnumMachineValue(string subKey, int index, [Out] char[] name, ref int nameLength, out int type, [Out] byte[] data, ref int size);

        private static string PropertiesPath(string deviceKey) =>
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render\" + deviceKey + @"\Properties";

        /// <summary>The registry key of the output Windows is playing to now, or null. Cheap and synchronous.</summary>
        public static string CurrentOutputKey()
        {
            try
            {
                string id = MediaDevice.GetDefaultAudioRenderId(AudioDeviceRole.Default);
                int brace = id.LastIndexOf("}.{", StringComparison.Ordinal);
                int end = brace >= 0 ? id.IndexOf('}', brace + 2) : -1;
                return end < 0 ? null : id.Substring(brace + 2, end - brace - 1);
            }
            catch { return null; }
        }

        /// <summary>The output Windows is playing to now: its registry key and friendly name, or null.</summary>
        public static async Task<Tuple<string, string>> CurrentOutputAsync()
        {
            try
            {
                string key = CurrentOutputKey();
                if (key == null) return null;
                string id = MediaDevice.GetDefaultAudioRenderId(AudioDeviceRole.Default);
                var device = await DeviceInformation.CreateFromIdAsync(id);
                return Tuple.Create(key, device.Name);
            }
            catch { return null; }
        }

        private static byte[] ReadValue(string deviceKey, string name)
        {
            // regshim.dll is only in the ARM package, and a non-interop phone may refuse the read; either
            // way return null so callers fall back rather than fail.
            try { return ReadValueCore(deviceKey, name); }
            catch { return null; }
        }

        private static byte[] ReadValueCore(string deviceKey, string name)
        {
            string path = PropertiesPath(deviceKey);
            for (int index = 0; index < 600; index++)
            {
                var nameBuf = new char[256];
                var data = new byte[8192];
                int nameLen = nameBuf.Length, size = data.Length, type;
                int code = ShimEnumMachineValue(path, index, nameBuf, ref nameLen, out type, data, ref size);
                if (code != 0) return null;                       // 259 = no more values
                if (new string(nameBuf, 0, nameLen) == name)
                {
                    var found = new byte[size];
                    Buffer.BlockCopy(data, 0, found, 0, size);
                    return found;
                }
            }
            return null;
        }

        /// <summary>The format the output is set to now, or null if it can't be read.</summary>
        public static Fmt? Current(string deviceKey)
        {
            byte[] v = ReadValue(deviceKey, FormatValue);          // 8-byte header, then WAVEFORMATEXTENSIBLE
            if (v == null || v.Length < 24) return null;
            int rate = BitConverter.ToInt32(v, 12);
            int bits = BitConverter.ToUInt16(v, 22);
            return rate > 0 ? (Fmt?)new Fmt(bits, rate) : null;
        }

        /// <summary>Every stereo format the output's driver says it supports, newest Windows records them all.</summary>
        public static List<Fmt> Supported(string deviceKey)
        {
            var list = new List<Fmt>();
            byte[] b = ReadValue(deviceKey, SupportedValue);
            if (b == null) return list;
            for (int i = 0; i + 22 <= b.Length; i++)
            {
                if (b[i] != 0xFE || b[i + 1] != 0xFF) continue;    // WAVE_FORMAT_EXTENSIBLE tag
                int ch = BitConverter.ToUInt16(b, i + 2);
                int rate = BitConverter.ToInt32(b, i + 4);
                int bits = BitConverter.ToUInt16(b, i + 14);
                int cb = BitConverter.ToUInt16(b, i + 16);
                if (cb != 22 || (ch != 1 && ch != 2 && ch != 6 && ch != 8) || rate <= 0 || bits <= 0) continue;
                var f = new Fmt(bits, rate);
                if (!list.Any(x => x.Equals(f))) list.Add(f);
            }
            return list;
        }

        /// <summary>Writes the output's format: the device value plus the four mixer values, all at one rate.</summary>
        public static int SetFormat(string deviceKey, int rate, int bits)
        {
            int code = Set(deviceKey, FormatValue, Format(rate, bits, bits, false));
            string[] mixer =
            {
                "{e4870e26-3cc5-4cd2-ba46-ca0a9a70ed04},0", "{3d6e1656-2e50-4c4c-8d85-d0acae3c6c68},2",
                "{3d6e1656-2e50-4c4c-8d85-d0acae3c6c68},3", "{624f56de-fd24-473e-814a-de40aacaed16},3"
            };
            foreach (string name in mixer)
                if (code == 0) code = Set(deviceKey, name, Format(rate, 32, 32, true));
            return code;
        }

        private static int Set(string deviceKey, string name, byte[] data) =>
            ShimSetMachineValue(PropertiesPath(deviceKey), name, TypeBinary, data, data.Length);

        private static string _controllableKey;
        private static bool _controllable;

        /// <summary>True only after <see cref="CanControl"/> confirmed this exact output is writable here.</summary>
        public static bool IsControllable(string deviceKey) => _controllable && deviceKey == _controllableKey;

        /// <summary>Whether this phone lets the app write the format back (interop-unlocked). Harmless no-op write.</summary>
        public static bool CanControl(string deviceKey)
        {
            bool ok;
            var now = Current(deviceKey);
            if (now == null) ok = false;
            else { try { ok = SetFormat(deviceKey, now.Value.Rate, now.Value.Bits) == 0; } catch { ok = false; } }
            _controllableKey = deviceKey;
            _controllable = ok;           // remembered so the output line only reads the registry when it's allowed
            return ok;
        }

        /// <summary>The format a track would ideally be sent at, or null when it doesn't matter (lossy) or isn't known yet.</summary>
        /// <summary>
        /// The device format that plays a stream unchanged: its own rate and bit depth. Null for lossy
        /// streams (not worth reconfiguring the device for) and while the format is not known yet.
        /// </summary>
        public static Fmt? IdealFor(int rate, int bits, bool lossless)
        {
            if (!lossless || rate <= 0) return null;
            return new Fmt(bits > 0 ? bits : 16, rate);
        }

        /// <summary>The supported format that best serves <paramref name="ideal"/>: same rate, enough bits.</summary>
        public static Fmt? Match(List<Fmt> supported, Fmt ideal)
        {
            var atRate = supported.Where(f => f.Rate == ideal.Rate).ToList();
            if (atRate.Count == 0) return null;
            var enough = atRate.Where(f => f.Bits >= ideal.Bits).OrderBy(f => f.Bits).ToList();
            return enough.Count > 0 ? enough[0] : atRate.OrderByDescending(f => f.Bits).First();
        }

        /// <summary>Whether to offer a format change during playback (off = the user sets it from settings only).</summary>
        public static bool PromptEnabled
        {
            get
            {
                var v = ApplicationData.Current.LocalSettings.Values["dac_format_prompt"];
                return !(v is bool b) || b;      // default on
            }
            set => ApplicationData.Current.LocalSettings.Values["dac_format_prompt"] = value;
        }

        private static byte[] Format(int rate, int bits, int validBits, bool isFloat)
        {
            int blockAlign = 2 * bits / 8;
            var data = new byte[48];
            data[0] = 0x41; data[4] = 0x01;                               // property-store header
            Put16(data, 8, 0xFFFE); Put16(data, 10, 2);                   // extensible, two channels
            Put32(data, 12, rate); Put32(data, 16, rate * blockAlign);
            Put16(data, 20, blockAlign); Put16(data, 22, bits);
            Put16(data, 24, 22); Put16(data, 26, validBits);
            Put32(data, 28, 3);                                           // front left and right
            byte[] kind = { (byte)(isFloat ? 3 : 1), 0, 0, 0, 0, 0, 0x10, 0, 0x80, 0, 0, 0xAA, 0, 0x38, 0x9B, 0x71 };
            Buffer.BlockCopy(kind, 0, data, 32, 16);
            return data;
        }

        private static void Put16(byte[] b, int at, int v) { b[at] = (byte)v; b[at + 1] = (byte)(v >> 8); }
        private static void Put32(byte[] b, int at, int v) { Put16(b, at, v & 0xFFFF); Put16(b, at + 2, (v >> 16) & 0xFFFF); }
    }
}
