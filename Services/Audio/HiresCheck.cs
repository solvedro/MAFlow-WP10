using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using MAFlow.Models;

namespace MAFlow.Services.Audio
{
    /// <summary>
    /// Tells whether the song this device is playing really holds the resolution it claims. Decodes up
    /// to a minute of the FLAC stream Music Assistant is sending, around where playback is, averages its
    /// spectrum, and looks for the steep cliff a resampling filter leaves at about 21-22 kHz (a 44.1 kHz
    /// source) or 23-24 kHz (a 48 kHz source), with nothing above it. Genuine hi-res has music past
    /// 25 kHz. Same rules as PlxFlow and the PC tool (tools/hires-check/cutoff.py). For 24-bit streams it
    /// also tells padded 16-bit audio from real 24-bit.
    /// </summary>
    public static class HiresCheck
    {
        private const int N = 4096;
        private const int Seconds = 60;

        private const double CliffDb = 8.0;     // drop within ~1 kHz that marks a resampling filter
        private const double AfterDb = 8.0;     // 2-11 kHz above the cliff, no more than this over the floor
        private const double ContentDb = 6.0;   // 25-32 kHz this far over the floor: real content
        private const double MarginDb = 12.0;   // "music" = this far over the floor

        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        /// <summary>
        /// A readable report. <paramref name="stream"/> holds the bytes received so far and never waits
        /// for more; <paramref name="atSec"/> is where playback is in it; <paramref name="file"/> is the
        /// format Music Assistant reports for the file, or null. Runs on the calling thread.
        /// </summary>
        public static string Check(IByteSource stream, double atSec, AudioFormatInfo file)
        {
            try
            {
                var dec = new FlacDecoder(stream);
                dec.ReadHeader();
                int rate = dec.SampleRate, channels = dec.Channels, bits = dec.BitsPerSample;
                long wanted = (long)rate * Seconds;
                // From half a minute before where playback is; the rest is what has already arrived.
                long target = Math.Max(0, (long)((atSec - Seconds / 2.0) * rate));
                long skip = target > 0 ? target - dec.SeekToSample(target) : 0;
                var spectrum = new Spectrum();
                double scale = 1.0 / (1L << (bits - 1));
                long lowBits = 0;
                long lowMask = bits > 16 ? (1L << (bits - 16)) - 1 : 0;
                try
                {
                    while (spectrum.Samples < wanted && dec.ReadFrame())
                    {
                        int n = dec.BlockSize;
                        int from = (int)Math.Min(skip, n);
                        skip -= from;
                        for (int i = from; i < n; i++)
                        {
                            long sum = 0;
                            for (int c = 0; c < channels; c++)
                            {
                                long v = dec.Samples[c][i];
                                lowBits |= v & lowMask;
                                sum += v;
                            }
                            spectrum.Add(sum * scale / channels);
                        }
                    }
                }
                catch (EndOfStreamException) { }   // the last frame received so far is cut off
                if (spectrum.Frames < 20) return "Too little of the song has arrived yet. Try again in a few seconds.";
                double seconds = spectrum.Samples / (double)rate;
                return Report(rate, bits, file, spectrum.Rows(), (double)rate / N, bits > 16 ? lowBits == 0 : (bool?)null, seconds) +
                       $"\nDecoder: MAFlow FLAC · {bits}-bit · {channels} ch";
            }
            catch (InvalidDataException)
            {
                return "The stream is not readable FLAC.";
            }
            catch (Exception ex)
            {
                return "The check failed: " + ex.Message;
            }
        }

        private static string F1(double v) => v.ToString("0.0", Inv);

        private static string Report(int rate, int bits, AudioFormatInfo file, double[] rows, double hz, bool? padded16, double seconds)
        {
            var lines = new List<string>();
            lines.Add($"Music Assistant sends: FLAC {bits}-bit / {AudioFormatInfo.RateText(rate)}");
            if (file != null) lines.Add("The file: " + file.Describe());
            double end = CutoffHz(rows, hz);
            if (end > 0) lines.Add($"Music reaches {F1(end / 1000)} kHz.");
            lines.Add("");

            bool fileRateKnown = file != null && file.SampleRate > 0;
            int fileRate = fileRateKnown ? file.SampleRate : rate;
            if (fileRate <= 48000)
            {
                lines.Add("Not hi-res by sample rate, so there is no upsampling to check.");
            }
            else if (rate <= 48000)
            {
                lines.Add($"Music Assistant converts the file to {AudioFormatInfo.RateText(rate)} for this device, so what lies above {F1(rate / 2000.0)} kHz cannot be checked here.");
            }
            else
            {
                string kind = Classify(rows, hz, rate, out double at);
                switch (kind)
                {
                    case "44.1": lines.Add($"Upsampled from a 44.1 kHz (CD-rate) source: a filter cuts the music off at {F1(at / 1000)} kHz and nothing is above it. The higher sample rate adds nothing."); break;
                    case "48": lines.Add($"Upsampled from a 48 kHz source: a filter cuts the music off at {F1(at / 1000)} kHz and nothing is above it."); break;
                    case "genuine": lines.Add("Genuine hi-res: the music continues past 25 kHz."); break;
                    default: lines.Add("Unclear: no resampling cutoff, but nothing clearly above 25 kHz either."); break;
                }
                if (fileRateKnown && fileRate != rate)
                    lines.Add($"Note: Music Assistant converts the file from {AudioFormatInfo.RateText(fileRate)}, and its converter's filter can look like a cutoff.");
            }
            if (file != null && file.BitDepth > 0 && file.BitDepth <= 16 && bits > 16)
                lines.Add($"The file is {file.BitDepth}-bit; Music Assistant sends it as {bits}-bit.");
            else if (padded16 == true) lines.Add($"16-bit audio padded to {bits} bits.");
            else if (padded16 == false) lines.Add($"Real {bits}-bit audio as sent. Volume normalization or DSP in Music Assistant would also fill the low bits.");
            lines.Add("");
            lines.Add($"Checked: {Math.Round(seconds):0} seconds of the song around where it is playing, not the whole song.");
            lines.Add("The verdict is an estimate read from the sound's frequencies, not a certainty: a song can change partway through, and some recordings mislead the check.");
            lines.Add(Details(rows, hz, rate));
            return string.Join("\n", lines);
        }

        /// <summary>The measured numbers behind the verdict, for comparing with the PC tool.</summary>
        private static string Details(double[] rows, double hz, int rate)
        {
            var sm = Smooth(rows);
            double floor = FloorOf(rows);
            double nyquist = rate / 2.0;
            double best = Cliff(sm, hz, nyquist, out double at);
            string s = "Details: floor " + floor.ToString("0", Inv) + " dB";
            if (at > 0)
                s += $" · drop {F1(best)} dB at {F1(at / 1000)} kHz · above it +{F1(Band(sm, hz, at + 2000, Math.Min(at + 11000, nyquist - 1000)) - floor)} dB";
            if (nyquist > 33000) s += $" · 25-32 kHz +{F1(Band(sm, hz, 25000, 32000) - floor)} dB";
            return s;
        }

        // ------------------------------------------------------------ Analysis

        private static double[] Smooth(double[] rows)
        {
            var sm = new double[rows.Length];
            for (int i = 0; i < rows.Length; i++)
            {
                int a = Math.Max(0, i - 1), b = Math.Min(rows.Length - 1, i + 1);
                double s = 0;
                for (int j = a; j <= b; j++) s += rows[j];
                sm[i] = s / (b - a + 1);
            }
            return sm;
        }

        private static double Band(double[] sm, double hz, double lo, double hi)
        {
            int a = Math.Max(0, (int)(lo / hz)), b = Math.Min(sm.Length - 1, (int)(hi / hz));
            if (b < a) return sm[Math.Min(a, sm.Length - 1)];
            double s = 0;
            for (int j = a; j <= b; j++) s += sm[j];
            return s / (b - a + 1);
        }

        private static double FloorOf(double[] rows)
        {
            var top = rows.Skip((int)(rows.Length * 0.85)).OrderBy(v => v).ToArray();
            return top[top.Length / 2];
        }

        /// <summary>Highest frequency still MarginDb over the floor (the top 15% of the spectrum).</summary>
        private static double CutoffHz(double[] rows, double hz)
        {
            double floor = FloorOf(rows);
            var sm = Smooth(rows);
            for (int i = sm.Length - 1; i >= 0; i--) if (sm[i] > floor + MarginDb) return (i + 1) * hz;
            return 0;
        }

        /// <summary>The steepest drop between 17 and 25 kHz, and where it is.</summary>
        private static double Cliff(double[] sm, double hz, double nyquist, out double at)
        {
            double best = 0; at = 0;
            for (double f = 17000; f <= Math.Min(25000, nyquist - 2000); f += hz)
            {
                double drop = Band(sm, hz, f - 800, f - 200) - Band(sm, hz, f + 300, f + 900);
                if (drop > best) { best = drop; at = f; }
            }
            return best;
        }

        private static string Classify(double[] rows, double hz, int rate, out double at)
        {
            var sm = Smooth(rows);
            double floor = FloorOf(rows);
            double nyquist = rate / 2.0;
            double best = Cliff(sm, hz, nyquist, out at);
            // "Nothing above" is measured clear of the filter's own slope, which ends about 2 kHz up.
            if (at > 0 && best >= CliffDb && Band(sm, hz, at + 2000, Math.Min(at + 11000, nyquist - 1000)) - floor <= AfterDb)
                return at < 22600 ? "44.1" : "48";
            double end = CutoffHz(rows, hz);
            if (nyquist > 33000 && end > 25000 && Band(sm, hz, 25000, 32000) - floor >= ContentDb) { at = end; return "genuine"; }
            at = 0;
            return "unclear";
        }

        /// <summary>Mean level in dB per frequency bin over all frames (Blackman-Harris window, N-point FFT).</summary>
        private sealed class Spectrum
        {
            private readonly double[] _window = new double[N];
            private readonly double[] _re = new double[N];
            private readonly double[] _im = new double[N];
            private readonly double[] _sum = new double[N / 2];
            private readonly double _full = 20 * Math.Log10(N * 0.35875 / 2);   // a full-scale sine reads 0 dB
            private int _fill;
            public int Frames { get; private set; }
            public long Samples { get; private set; }

            public Spectrum()
            {
                for (int n = 0; n < N; n++)
                {
                    double x = 2 * Math.PI * n / (N - 1);
                    _window[n] = 0.35875 - 0.48829 * Math.Cos(x) + 0.14128 * Math.Cos(2 * x) - 0.01168 * Math.Cos(3 * x);
                }
            }

            public void Add(double v)
            {
                _re[_fill++] = v; Samples++;
                if (_fill == N) { Frame(); _fill = 0; }
            }

            private void Frame()
            {
                for (int i = 0; i < N; i++) { _re[i] *= _window[i]; _im[i] = 0; }
                Fft(_re, _im);
                for (int k = 0; k < N / 2; k++)
                {
                    double db = 10 * Math.Log10(_re[k] * _re[k] + _im[k] * _im[k] + 1e-30) - _full;
                    _sum[k] += double.IsNaN(db) || db < -160 ? -160 : db;   // silence would otherwise swamp the average
                }
                Frames++;
            }

            public double[] Rows() => _sum.Select(s => s / Frames).ToArray();

            private static void Fft(double[] re, double[] im)
            {
                int n = re.Length;
                for (int i = 1, j = 0; i < n; i++)
                {
                    int bit = n >> 1;
                    for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                    j ^= bit;
                    if (i < j)
                    {
                        double t = re[i]; re[i] = re[j]; re[j] = t;
                        t = im[i]; im[i] = im[j]; im[j] = t;
                    }
                }
                for (int len = 2; len <= n; len <<= 1)
                {
                    double ang = -2 * Math.PI / len;
                    double wr = Math.Cos(ang), wi = Math.Sin(ang);
                    for (int i = 0; i < n; i += len)
                    {
                        double cr = 1, ci = 0;
                        for (int k = 0; k < len / 2; k++)
                        {
                            int a = i + k, b = a + len / 2;
                            double xr = re[b] * cr - im[b] * ci;
                            double xi = re[b] * ci + im[b] * cr;
                            re[b] = re[a] - xr; im[b] = im[a] - xi;
                            re[a] += xr; im[a] += xi;
                            double ncr = cr * wr - ci * wi;
                            ci = cr * wi + ci * wr;
                            cr = ncr;
                        }
                    }
                }
            }
        }
    }
}
