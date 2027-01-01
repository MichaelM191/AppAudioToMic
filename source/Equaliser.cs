// The 10-band equaliser: the sound part (EqFilter) and the pop-up (EqPanel).
using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace AppAudioToMic
{
    /// <summary>Ten peaking filters in a row, for stereo sound. Changes glide, so moving a fader doesn't click.</summary>
    class EqFilter
    {
        public const int Bands = 10;
        public static readonly float[] Freqs = { 31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000 };
        const double Q = 1.41;            // about one octave wide
        const int StepFrames = 240;       // move the gains every 5 ms...
        const float StepDb = 0.5f;        // ...by at most this much

        readonly float[] gain = new float[Bands];
        readonly double[] b0 = new double[Bands], b1 = new double[Bands], b2 = new double[Bands], a1 = new double[Bands], a2 = new double[Bands];
        // history for each band and channel
        readonly double[] x1 = new double[Bands * 2], x2 = new double[Bands * 2], y1 = new double[Bands * 2], y2 = new double[Bands * 2];
        int untilStep;
        bool idle = true;
        double room = 1, roomTarget = 1; // turns the music down by as much as the loudest boost, so boosting never overloads it

        public EqFilter() { for (int b = 0; b < Bands; b++) SetBand(b); }

        void SetBand(int b)
        {
            double A = Math.Pow(10, gain[b] / 40), w = 2 * Math.PI * Freqs[b] / AudioRouter.SampleRate;
            double alpha = Math.Sin(w) / (2 * Q), cos = Math.Cos(w), a0 = 1 + alpha / A;
            b0[b] = (1 + alpha * A) / a0; b1[b] = -2 * cos / a0; b2[b] = (1 - alpha * A) / a0;
            a1[b] = -2 * cos / a0; a2[b] = (1 - alpha / A) / a0;
        }

        /// <summary>Call once per frame, before Run.</summary>
        public void Glide(float[] target)
        {
            if (--untilStep > 0) return;
            untilStep = StepFrames;
            bool changed = false, flat = true;
            for (int b = 0; b < Bands; b++) if (target[b] != 0 || gain[b] != 0) flat = false;
            if (flat && room > 0.9999) { room = 1; idle = true; return; }
            if (idle)
            {
                foreach (var h in new[] { x1, x2, y1, y2 }) Array.Clear(h, 0, h.Length);
                idle = false;
            }
            for (int b = 0; b < Bands; b++)
            {
                float d = target[b] - gain[b];
                if (d == 0) continue;
                gain[b] = Math.Abs(d) <= StepDb ? target[b] : gain[b] + Math.Sign(d) * StepDb;
                SetBand(b);
                changed = true;
            }
            if (changed) roomTarget = 1 / LoudestBoost();
            room += (roomTarget - room) * 0.15;
        }

        /// <summary>The highest point of the whole curve (neighbouring bands add up), as a gain of 1 or more.</summary>
        double LoudestBoost()
        {
            double top = 1;
            for (double f = 25; f < 20000; f *= 1.12)
            {
                double w = 2 * Math.PI * f / AudioRouter.SampleRate, c1 = Math.Cos(w), s1 = Math.Sin(w), c2 = Math.Cos(2 * w), s2 = Math.Sin(2 * w), g = 1;
                for (int b = 0; b < Bands; b++)
                {
                    if (gain[b] == 0) continue;
                    double nr = b0[b] + b1[b] * c1 + b2[b] * c2, ni = b1[b] * s1 + b2[b] * s2;
                    double dr = 1 + a1[b] * c1 + a2[b] * c2, di = a1[b] * s1 + a2[b] * s2;
                    g *= Math.Sqrt((nr * nr + ni * ni) / (dr * dr + di * di));
                }
                if (g > top) top = g;
            }
            return top;
        }

        public float Run(int channel, float input)
        {
            if (idle) return input; // all faders at 0: the sound isn't touched at all
            double x = input * room;
            for (int b = 0, i = channel; b < Bands; b++, i += 2)
            {
                double y = b0[b] * x + b1[b] * x1[i] + b2[b] * x2[i] - a1[b] * y1[i] - a2[b] * y2[i];
                if (Math.Abs(y) < 1e-20) y = 0; // vanishingly small numbers are slow to calculate with
                x2[i] = x1[i]; x1[i] = x; y2[i] = y1[i]; y1[i] = y;
                x = y;
            }
            return (float)x;
        }
    }

    /// <summary>The equaliser pop-up. Covers the window until you press Back (or Esc).</summary>
    class EqPanel : Panel
    {
        const int Range = 12; // dB up or down

        static readonly string[] Names = { "31", "62", "125", "250", "500", "1K", "2K", "4K", "8K", "16K" };
        static readonly string[] Hints = { "deep bass", "bass", "punch", "warmth", "body", "voice", "clarity", "bite", "treble", "sparkle" };

        readonly Fader[] bands = new Fader[EqFilter.Bands];
        readonly DarkCheckBox on = new DarkCheckBox { Text = "Equaliser on", Checked = true };
        public readonly DarkButton Back = new DarkButton { Text = "←  Back", Fill = Theme.FieldHot };
        public event EventHandler Changed;
        bool loading;

        public EqPanel(Size size)
        {
            DoubleBuffered = true;
            BackColor = Theme.Back;
            Size = size;
            Visible = false;

            // Everything sits on one block that stays centred if the window is made bigger.
            var block = new Panel { Size = new Size(726, 562), Location = new Point((size.Width - 726) / 2, (size.Height - 562) / 2), Anchor = AnchorStyles.None, BackColor = Theme.Back };
            Controls.Add(block);

            Back.Bounds = new Rectangle(0, 0, 110, 36);
            Back.Font = new Font("Segoe UI", 10f, FontStyle.Bold);
            Back.Click += delegate { Visible = false; };
            var title = new Label { Text = "EQUALISER", Font = new Font("Segoe UI", 13f, FontStyle.Bold), AutoSize = true, Location = new Point(124, 6) };
            on.Bounds = new Rectangle(606, 7, 120, 24);
            on.CheckedChanged += delegate { Raise(); };
            var hint = new Label { Text = "Changes how the app sounds to your friends. Your mic, and what you hear yourself, stay the same.", Font = Theme.Small, ForeColor = Theme.Dim, AutoSize = true, Location = new Point(0, 48) };
            block.Controls.AddRange(new Control[] { Back, title, on, hint });

            AddPreset(block, 0, "Flat (normal)", new[] { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 });
            AddPreset(block, 1, "Bass boost", new[] { 8, 7, 5, 2, 0, 0, 0, 0, 0, 0 });
            AddPreset(block, 2, "Treble boost", new[] { 0, 0, 0, 0, 0, 0, 2, 4, 6, 6 });
            AddPreset(block, 3, "Clear vocals", new[] { -4, -3, -2, 0, 2, 4, 4, 2, 0, 0 });
            AddPreset(block, 4, "Party", new[] { 6, 5, 3, 0, -2, -1, 1, 3, 5, 5 });

            var box = new DarkPanel { Location = new Point(0, 126), Size = new Size(726, 436) };
            for (int i = 0; i < bands.Length; i++)
            {
                var f = new Fader { Text = Names[i], ShowMeter = false, ShowTickNumbers = false, TickStep = 6, DefaultValue = 0, Bounds = new Rectangle(3 + i * 72, 2, 72, 432) };
                f.Minimum = -Range; f.Maximum = Range; f.Value = 0;
                f.Format = v => v > 0 ? "+" + v : v.ToString();
                f.SetFooter(Hints[i], Theme.Dim);
                f.ValueChanged += delegate { Raise(); };
                bands[i] = f;
                box.Controls.Add(f);
            }
            block.Controls.Add(box);
        }

        void AddPreset(Control block, int index, string name, int[] values)
        {
            var b = new DarkButton { Text = name, Fill = Theme.FieldHot, Bounds = new Rectangle(index * 148, 76, 134, 36) };
            b.Click += delegate { on.Checked = true; Set(values); };
            block.Controls.Add(b);
        }

        void Set(int[] values)
        {
            loading = true;
            for (int i = 0; i < bands.Length; i++) bands[i].Value = values[i];
            loading = false;
            Raise();
        }

        void Raise()
        {
            var h = Changed;
            if (!loading && h != null) h(this, EventArgs.Empty);
        }

        /// <summary>What the sound engine should use right now (all zero when switched off).</summary>
        public float[] Gains { get { return bands.Select(f => on.Checked ? (float)f.Value : 0f).ToArray(); } }
        public bool Active { get { return Gains.Any(g => g != 0); } }

        /// <summary>For the settings file: on/off, then the ten bands.</summary>
        public string Saved
        {
            get { return (on.Checked ? "1" : "0") + "," + string.Join(",", bands.Select(f => f.Value)); }
            set
            {
                var parts = (value ?? "").Split(',');
                int n;
                if (parts.Length != bands.Length + 1 || !parts.All(p => int.TryParse(p, out n))) return;
                on.Checked = parts[0] == "1";
                Set(parts.Skip(1).Select(int.Parse).ToArray());
            }
        }
    }
}
