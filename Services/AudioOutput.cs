using System;
using System.Threading.Tasks;
using Windows.Devices.Enumeration;
using Windows.Media.Audio;
using Windows.Media.Devices;
using Windows.Media.Render;

namespace MAFlow.Services
{
    /// <summary>
    /// Where the sound goes: the name of the current output (speaker, headphones, a Bluetooth or
    /// USB device) and the format Windows mixes to for it, which is what the device receives.
    /// Windows does not tell apps the codec of a Bluetooth link.
    /// </summary>
    public static class AudioOutput
    {
        // PKEY_AudioEngine_DeviceFormat: the device's mix format, as a WAVEFORMATEX structure.
        private const string FormatKey = "{f19f064d-082c-4e27-bc73-6882a1bb8e4c} 0";

        private static bool _started;

        /// <summary>For example "Headphones · 16-bit / 48 kHz"; empty until first read.</summary>
        public static string Text { get; private set; } = "";

        /// <summary>Raised, on any thread, when the output or its format changes.</summary>
        public static event Action Changed;

        /// <summary>Re-reads the current output now (e.g. after the format was changed).</summary>
        public static void Refresh() { var ignored = RefreshAsync(); }

        public static void Start()
        {
            if (_started) return;
            _started = true;
            try
            {
                MediaDevice.DefaultAudioRenderDeviceChanged += async (s, e) =>
                {
                    if (e.Role != AudioDeviceRole.Default) return;
                    // Re-read now and again shortly after: on a replug the engine settles the new format late.
                    await RefreshAsync();
                    await Task.Delay(1500); await RefreshAsync();
                    await Task.Delay(2500); await RefreshAsync();
                };
            }
            catch { }
            var first = RefreshAsync();
        }

        private static async Task RefreshAsync()
        {
            string text = "";
            try
            {
                string id = MediaDevice.GetDefaultAudioRenderId(AudioDeviceRole.Default);
                if (!string.IsNullOrEmpty(id))
                {
                    var info = await DeviceInformation.CreateFromIdAsync(id, new[] { FormatKey });
                    text = ShortName(info.Name ?? "");
                    string format = "";
                    // Only on an interop-unlocked phone, and only for the output we confirmed we can write:
                    // there the registry holds the format we set and is not cached the way DeviceInformation
                    // can be. Everywhere else this is skipped and the DeviceInformation reading below is used.
                    try
                    {
                        string key = Audio.DacFormat.CurrentOutputKey();
                        if (key != null && Audio.DacFormat.IsControllable(key))
                        {
                            var stored = Audio.DacFormat.Current(key);
                            if (stored != null) format = Describe(stored.Value.Bits, stored.Value.Rate);
                        }
                    }
                    catch { }
                    if (format.Length == 0 && info.Properties.TryGetValue(FormatKey, out object value) && value is byte[] wave && wave.Length >= 16)
                    {
                        int rate = BitConverter.ToInt32(wave, 4);
                        int bits = BitConverter.ToUInt16(wave, 14);
                        // WAVEFORMATEXTENSIBLE carries the bits that are really used.
                        if (BitConverter.ToUInt16(wave, 0) == 0xFFFE && wave.Length >= 20 && BitConverter.ToUInt16(wave, 18) > 0)
                            bits = BitConverter.ToUInt16(wave, 18);
                        format = Describe(bits, rate);
                    }
                    if (format.Length == 0) format = await GraphFormatAsync();
                    if (format.Length > 0) text = text.Length > 0 ? text + " \u00B7 " + format : format;
                }
            }
            catch { }
            Text = text;
            try { Changed?.Invoke(); } catch { }
        }

        /// <summary>Fallback: the sample rate of the system's audio engine for media. Its samples are always float, so no bit depth.</summary>
        private static async Task<string> GraphFormatAsync()
        {
            try
            {
                var result = await AudioGraph.CreateAsync(new AudioGraphSettings(AudioRenderCategory.Media));
                if (result.Status != AudioGraphCreationStatus.Success) return "";
                using (result.Graph) return Describe(0, (int)result.Graph.EncodingProperties.SampleRate);
            }
            catch { return ""; }
        }

        /// <summary>
        /// The phone's own outputs are named with their driver, as in "Headset Earphone (QCAUD Real
        /// Time (WaveRT) Driver for Qualcomm...)". That part is dropped. A name in brackets that is
        /// not a driver, as in "Speakers (USB Audio Device)", says what the device is and stays.
        /// </summary>
        private static string ShortName(string name)
        {
            int bracket = name.IndexOf(" (", StringComparison.Ordinal);
            if (bracket > 0 && name.IndexOf("driver", bracket, StringComparison.OrdinalIgnoreCase) >= 0)
                return name.Substring(0, bracket).Trim();
            return name.Trim();
        }

        private static string Describe(int bits, int rate)
        {
            string khz = rate <= 0 ? "" : (rate % 1000 == 0 ? (rate / 1000).ToString() : (rate / 1000.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)) + " kHz";
            string depth = bits > 0 ? bits + "-bit" : "";
            return depth.Length > 0 && khz.Length > 0 ? depth + " / " + khz : depth + khz;
        }
    }
}
