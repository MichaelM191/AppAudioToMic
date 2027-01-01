// Removes steady background noise (computer fans, hiss, hum) from the mic, also while you're talking.
// It splits the sound into narrow bands, learns how loud the steady noise is in each one,
// and turns down only the bands that hold nothing but noise. It never shuts the mic off.
using System;

namespace AppAudioToMic
{
    class NoiseRemover
    {
        const int N = 1024, Hop = 256, Bins = N / 2 + 1;     // 21 ms blocks, so about 21 ms delay
        const int Parts = 8, PartFrames = 40;                // remembers the quietest moments of the last ~1.7 s
        const double Smooth = 0.85, Bias = 1.8;              // the quietest moments are a bit below the real average

        static readonly double[] window = MakeWindow();
        readonly double[] input = new double[N], output = new double[N];
        readonly double[] re = new double[N], im = new double[N];
        readonly double[] power = new double[Bins], noise = new double[Bins], now = new double[Bins], lastClean = new double[Bins], gain = new double[Bins];
        readonly double[][] lows = new double[Parts][];
        int filled, part, partCount;
        int sinceDead = N;                                   // samples since the mic last sent pure silence
        int deadRun;
        bool started;

        public NoiseRemover()
        {
            for (int p = 0; p < Parts; p++) { lows[p] = new double[Bins]; Fill(lows[p], double.MaxValue); }
        }

        static double[] MakeWindow()
        {
            var w = new double[N];
            for (int i = 0; i < N; i++) w[i] = Math.Sqrt(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / N));
            return w;
        }

        static void Fill(double[] a, double v) { for (int i = 0; i < a.Length; i++) a[i] = v; }

        /// <param name="strength">0 = gentle, 1 = strong.</param>
        /// <param name="dead">The mic sent exactly zero: it is muted, or its own gate is closed.</param>
        public float Process(float x, float strength, bool dead)
        {
            // A single zero is normal sound; a run of them is a closed mic. Never learn that as "the noise",
            // or the real noise comes straight through when the mic opens again.
            deadRun = dead ? deadRun + 1 : 0;
            if (deadRun >= 24) sinceDead = 0; else if (sinceDead < N) sinceDead++;
            input[N - Hop + filled] = x;
            float y = (float)output[filled];
            if (++filled == Hop)
            {
                filled = 0;
                Block(strength);
            }
            return y;
        }

        void Block(float strength)
        {
            double energy = 0;
            for (int i = 0; i < N; i++) { re[i] = input[i] * window[i]; im[i] = 0; energy += input[i] * input[i]; }
            Array.Copy(input, Hop, input, 0, N - Hop);
            Array.Copy(output, Hop, output, 0, N - Hop);
            Array.Clear(output, N - Hop, Hop);
            if (energy < 1e-12) return; // the mic isn't delivering anything yet: don't learn that as "the noise"

            Fft(re, im, false);

            for (int k = 0; k < Bins; k++)
            {
                now[k] = re[k] * re[k] + im[k] * im[k];
                if (sinceDead >= N) power[k] = started ? Smooth * power[k] + (1 - Smooth) * now[k] : now[k];
            }
            if (sinceDead >= N) LearnNoise(); // only from blocks where the mic was open all the way through

            double floor = Math.Pow(10, -(10 + 24 * strength) / 20), over = 1 + strength;
            for (int k = 0; k < Bins; k++)
            {
                double n = Math.Max(noise[k] * over, 1e-20);
                double above = Math.Max(now[k] / n - 1, 0);
                double snr = 0.96 * lastClean[k] / n + 0.04 * above; // steady estimate, so what's left doesn't "twinkle"
                if (above > snr) snr += (above - snr) * 0.25;        // but let the start of a word through at once
                gain[k] = Math.Max(floor, snr / (1 + snr));
                lastClean[k] = gain[k] * gain[k] * now[k];
            }

            for (int k = 0; k < Bins; k++)
            {
                // blend with the neighbours, which also softens any leftover sparkle
                double g = k == 0 || k == Bins - 1 ? gain[k] : 0.25 * gain[k - 1] + 0.5 * gain[k] + 0.25 * gain[k + 1];
                re[k] *= g; im[k] *= g;
                if (k > 0 && k < N / 2) { re[N - k] = re[k]; im[N - k] = -im[k]; }
            }

            Fft(re, im, true);
            for (int i = 0; i < N; i++) output[i] += re[i] * window[i] * 0.5; // the overlapping windows add up to 2
        }

        void LearnNoise()
        {
            var current = lows[part];
            for (int k = 0; k < Bins; k++) if (power[k] < current[k]) current[k] = power[k];
            for (int k = 0; k < Bins; k++)
            {
                double low = double.MaxValue;
                for (int p = 0; p < Parts; p++) if (lows[p][k] < low) low = lows[p][k];
                double target = low * Bias;
                noise[k] = started ? noise[k] + (target - noise[k]) * 0.1 : target;
            }
            started = true;
            if (++partCount == PartFrames)
            {
                partCount = 0;
                part = (part + 1) % Parts;
                Fill(lows[part], double.MaxValue);
            }
        }

        static readonly double[] cos = Table(true), sin = Table(false);
        static double[] Table(bool c)
        {
            var t = new double[N / 2];
            for (int i = 0; i < t.Length; i++) t[i] = c ? Math.Cos(2 * Math.PI * i / N) : Math.Sin(2 * Math.PI * i / N);
            return t;
        }

        static void Fft(double[] re, double[] im, bool inverse)
        {
            for (int i = 1, j = 0; i < N; i++)
            {
                int bit = N >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j) { double t = re[i]; re[i] = re[j]; re[j] = t; t = im[i]; im[i] = im[j]; im[j] = t; }
            }
            for (int len = 2; len <= N; len <<= 1)
            {
                int half = len / 2, step = N / len;
                for (int i = 0; i < N; i += len)
                    for (int k = 0; k < half; k++)
                    {
                        double c = cos[k * step], s = inverse ? sin[k * step] : -sin[k * step];
                        int a = i + k, b = a + half;
                        double tr = re[b] * c - im[b] * s, ti = re[b] * s + im[b] * c;
                        re[b] = re[a] - tr; im[b] = im[a] - ti;
                        re[a] += tr; im[a] += ti;
                    }
            }
            if (inverse) for (int i = 0; i < N; i++) { re[i] /= N; im[i] /= N; }
        }
    }
}
