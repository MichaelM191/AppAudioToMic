// The black look: colours, mixer faders with level meters, and dark versions of the standard controls.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AppAudioToMic
{
    static class Theme
    {
        static Theme() { } // keeps .NET from reading the screen zoom before the program has asked for full resolution

        public static readonly Color Back = Color.Black;
        public static readonly Color Panel = Color.FromArgb(14, 14, 16);
        public static readonly Color Field = Color.FromArgb(24, 24, 27);
        public static readonly Color FieldHot = Color.FromArgb(38, 38, 42);
        public static readonly Color Border = Color.FromArgb(58, 58, 64);
        public static readonly Color Text = Color.White;
        public static readonly Color Dim = Color.FromArgb(165, 165, 172);
        public static readonly Color Off = Color.FromArgb(105, 105, 112);
        public static readonly Color Accent = Color.FromArgb(60, 230, 120);
        public static readonly Color Warn = Color.FromArgb(255, 200, 50);
        public static readonly Color Stop = Color.FromArgb(235, 60, 70);

        public static readonly Font Small = new Font("Segoe UI", 8f);
        public static readonly Font SmallBold = new Font("Segoe UI", 8.25f, FontStyle.Bold);
        public static readonly Font Readout = new Font("Segoe UI", 12f, FontStyle.Bold);

        /// <summary>Screen zoom: 1 = 100%, 1.25 = 125%... Everything is drawn at this size, so nothing gets stretched.</summary>
        public static readonly float K = ReadScale();
        public static int S(float v) { return (int)Math.Round(v * K); }

        static float ReadScale() { using (var g = Graphics.FromHwnd(IntPtr.Zero)) return g.DpiX / 96f; }

        public static GraphicsPath Round(RectangleF r, float radius)
        {
            float d = radius * 2;
            var p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static void Box(Graphics g, Rectangle r, float radius, Color fill, Color border)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = Round(new RectangleF(r.X + 0.5f, r.Y + 0.5f, r.Width - 1, r.Height - 1), radius * K))
            using (var b = new SolidBrush(fill))
            using (var p = new Pen(border))
            {
                g.FillPath(b, path);
                g.DrawPath(p, path);
            }
        }

        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)] static extern int SetWindowTheme(IntPtr hwnd, string app, string ids);

        /// <summary>Black title bar with white text (Windows 11; older versions just ignore it).</summary>
        public static void DarkTitleBar(IntPtr hwnd)
        {
            int on = 1, black = 0x000000, white = 0xFFFFFF;
            DwmSetWindowAttribute(hwnd, 20 /* dark mode */, ref on, 4);
            DwmSetWindowAttribute(hwnd, 35 /* caption colour */, ref black, 4);
            DwmSetWindowAttribute(hwnd, 36 /* caption text */, ref white, 4);
        }

        public static void DarkScrollBars(IntPtr hwnd) { SetWindowTheme(hwnd, "DarkMode_Explorer", null); }
    }

    /// <summary>
    /// One mixer channel: name, value, a vertical fader and (optionally) a level meter.
    /// Drag the cap, click the track, use the wheel or arrow keys. Double-click resets it.
    /// </summary>
    class Fader : Control
    {
        const int TrackTop = 62, TrackBottomGap = 38, CapW = 34, CapH = 20;

        int minimum, maximum = 200, value = 100;
        bool dragging, hot;
        int grabOffset;
        float level, hold;
        int holdTicks;
        string footer = "";
        Color footerColor = Theme.Dim;

        public int DefaultValue = 100;
        public int TickStep = 50;
        public bool ShowMeter = true;
        public int MeterColumns = 1;
        public bool ShowTickNumbers = true;
        public Func<int, string> Format = v => v + "%";
        public event EventHandler ValueChanged;

        public Fader()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
                     ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            // A double-click is handled in OnMouseDown, so a quick second grab still drags.
            BackColor = Theme.Panel;
            ForeColor = Theme.Text;
            Cursor = Cursors.Hand;
        }

        public int Minimum { get { return minimum; } set { minimum = value; Value = this.value; Invalidate(); } }
        public int Maximum { get { return maximum; } set { maximum = value; Value = this.value; Invalidate(); } }

        public int Value
        {
            get { return value; }
            set
            {
                int v = Math.Max(minimum, Math.Min(maximum, value));
                if (v == this.value) return;
                this.value = v;
                Invalidate();
                var h = ValueChanged;
                if (h != null) h(this, EventArgs.Empty);
            }
        }

        /// <summary>Meter level, 0..1. Call regularly: it also animates the peak-hold line.</summary>
        public void SetLevel(float peak)
        {
            float shown = (float)Math.Sqrt(Math.Max(0, Math.Min(1, peak))); // so quiet sounds are visible too
            if (shown < 0.01f) shown = 0;
            float newHold = hold;
            if (shown >= hold) { newHold = shown; holdTicks = 20; }
            else if (holdTicks > 0) holdTicks--;
            else newHold = Math.Max(shown, hold - 0.03f);
            if (shown == level && newHold == hold) return;
            level = shown;
            hold = newHold;
            Invalidate();
        }

        public void SetFooter(string text, Color color)
        {
            if (footer == text && footerColor == color) return;
            footer = text; footerColor = color;
            Invalidate();
        }

        // Everything in here is measured at 100% zoom; painting and the mouse convert to real pixels.
        int W { get { return (int)Math.Round(Width / Theme.K); } }
        int H { get { return (int)Math.Round(Height / Theme.K); } }
        static int U(int px) { return (int)Math.Round(px / Theme.K); }

        static void Write(Graphics g, string text, Font font, Rectangle r, Color c, TextFormatFlags flags)
        {
            TextRenderer.DrawText(g, text, font, new Rectangle(Theme.S(r.X), Theme.S(r.Y), Theme.S(r.Width), Theme.S(r.Height)), c, flags);
        }

        int TrackBottom { get { return H - TrackBottomGap; } }
        int TrackX { get { return ShowMeter ? W / 2 - 4 : ShowTickNumbers ? W / 2 + 8 : W / 2; } }

        int YFromValue(int v)
        {
            return TrackBottom - (int)Math.Round((v - minimum) / (double)Math.Max(1, maximum - minimum) * (TrackBottom - TrackTop));
        }

        int ValueFromY(int y)
        {
            return minimum + (int)Math.Round((TrackBottom - y) / (double)Math.Max(1, TrackBottom - TrackTop) * (maximum - minimum));
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            Focus();
            if (e.Clicks == 2) { Value = DefaultValue; return; }
            int capY = YFromValue(value);
            bool onCap = Math.Abs(U(e.Y) - capY) <= CapH / 2 && Math.Abs(U(e.X) - TrackX) <= CapW / 2;
            if (!onCap && (U(e.Y) < TrackTop - CapH || U(e.Y) > TrackBottom + CapH)) return; // the labels aren't part of the track
            grabOffset = onCap ? U(e.Y) - capY : 0;
            dragging = true;
            if (!onCap) Value = ValueFromY(U(e.Y));
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (dragging) Value = ValueFromY(U(e.Y) - grabOffset);
        }

        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); dragging = false; Invalidate(); }
        protected override void OnMouseCaptureChanged(EventArgs e) { base.OnMouseCaptureChanged(e); if (!Capture) dragging = false; }
        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hot = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hot = false; Invalidate(); }
        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            Value += Math.Sign(e.Delta) * Math.Max(1, (maximum - minimum) / 40);
        }

        protected override bool IsInputKey(Keys k)
        {
            return k == Keys.Up || k == Keys.Down || k == Keys.PageUp || k == Keys.PageDown || k == Keys.Home || k == Keys.End || base.IsInputKey(k);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            int big = Math.Max(1, (maximum - minimum) / 10);
            switch (e.KeyCode)
            {
                case Keys.Up: Value += 1; break;
                case Keys.Down: Value -= 1; break;
                case Keys.PageUp: Value += big; break;
                case Keys.PageDown: Value -= big; break;
                case Keys.Home: Value = maximum; break;
                case Keys.End: Value = minimum; break;
                default: return;
            }
            e.Handled = true;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.ScaleTransform(Theme.K, Theme.K);
            const TextFormatFlags center = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;

            Write(g, Text, Theme.SmallBold, new Rectangle(0, 8, W, 16), Theme.Dim, center);
            Write(g, Format(value), Theme.Readout, new Rectangle(0, 24, W, 26), Theme.Text, center);
            if (footer.Length > 0)
                Write(g, footer, Theme.Small, new Rectangle(0, H - 24, W, 18), footerColor, center);

            PaintFader(g);
            if (ShowMeter) PaintMeter(g);
        }

        void PaintFader(Graphics g)
        {
            int x = TrackX, top = TrackTop, bottom = TrackBottom;

            // scale
            using (var tick = new Pen(Theme.Border))
                for (int v = minimum; v <= maximum; v += TickStep)
                {
                    int ty = YFromValue(v);
                    g.DrawLine(tick, x - 15, ty, x - 6, ty);
                    g.DrawLine(tick, x + 6, ty, x + 13, ty);
                    if (ShowTickNumbers)
                        Write(g, v.ToString(), Theme.Small, new Rectangle(x - 48, ty - 8, 29, 16), Theme.Off,
                            TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                }

            // slot, lit up to the cap
            int y = YFromValue(value);
            using (var slot = Theme.Round(new RectangleF(x - 2.5f, top - 4, 5, bottom - top + 8), 2.5f))
            using (var b = new SolidBrush(Color.FromArgb(44, 44, 49))) g.FillPath(b, slot);
            if (bottom - y > 2)
                using (var lit = Theme.Round(new RectangleF(x - 2.5f, y, 5, bottom - y + 4), 2.5f))
                using (var b = new SolidBrush(Theme.Accent)) g.FillPath(b, lit);

            // cap
            var cap = new RectangleF(x - CapW / 2f, y - CapH / 2f, CapW, CapH);
            using (var shadow = Theme.Round(new RectangleF(cap.X, cap.Y + 2, cap.Width, cap.Height), 4))
            using (var b = new SolidBrush(Color.FromArgb(150, 0, 0, 0))) g.FillPath(b, shadow);
            using (var path = Theme.Round(cap, 4))
            using (var b = new LinearGradientBrush(new RectangleF(cap.X, cap.Y - 1, cap.Width, cap.Height + 2),
                       hot || dragging ? Color.FromArgb(250, 250, 252) : Color.FromArgb(225, 225, 230),
                       hot || dragging ? Color.FromArgb(160, 160, 168) : Color.FromArgb(125, 125, 133), 90f))
            using (var edge = new Pen(Focused ? Theme.Accent : Color.FromArgb(30, 30, 33), Focused ? 2f : 1f))
            {
                g.FillPath(b, path);
                g.DrawPath(edge, path);
            }
            using (var groove = new Pen(Color.FromArgb(70, 0, 0, 0)))
            {
                g.DrawLine(groove, cap.X + 6, y - 5, cap.Right - 6, y - 5);
                g.DrawLine(groove, cap.X + 6, y + 5, cap.Right - 6, y + 5);
            }
            using (var line = new Pen(Color.Black, 2)) g.DrawLine(line, cap.X + 3, y, cap.Right - 3, y);
        }

        void PaintMeter(Graphics g)
        {
            // Segmented LED meter: green, then yellow, then red.
            int w = 9, gap = 3;
            int x = TrackX + CapW / 2 + (MeterColumns > 1 ? 6 : 9);
            // whole pixels only, so every light is the same size and sharp
            g.ResetTransform();
            x = Theme.S(x); w = Theme.S(w); gap = Theme.S(gap);
            int top = Theme.S(TrackTop - 4), bottom = Theme.S(TrackBottom + 4);
            int seg = Theme.S(5), dark = Math.Max(1, Theme.S(1.6f));
            int count = (bottom - top) / seg;
            g.SmoothingMode = SmoothingMode.None;
            for (int i = 0; i < count; i++)
            {
                float at = (i + 1) / (float)count;
                Color c = at > 0.92f ? Theme.Stop : at > 0.75f ? Theme.Warn : Theme.Accent;
                bool lit = level > 0 && at <= level + 0.5f / count;
                bool held = hold > 0.02f && Math.Abs(at - hold) <= 0.5f / count;
                using (var b = new SolidBrush(lit || held ? c : Color.FromArgb(c.R / 7 + 8, c.G / 7 + 8, c.B / 7 + 8)))
                    for (int k = 0; k < MeterColumns; k++)
                        g.FillRectangle(b, x + k * (w + gap), bottom - (i + 1) * seg, w, seg - dark);
            }
            g.SmoothingMode = SmoothingMode.AntiAlias;
        }
    }

    /// <summary>Panel with a thin rounded border.</summary>
    class DarkPanel : Panel
    {
        public Color Fill = Theme.Panel;
        public DarkPanel()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Back;
        }
        protected override void OnPaint(PaintEventArgs e) { Theme.Box(e.Graphics, ClientRectangle, 6, Fill, Theme.Border); }
    }

    class DarkButton : Button
    {
        bool hot, down;
        public Color Fill = Theme.Accent;

        public DarkButton()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
            Cursor = Cursors.Hand;
        }
        protected override void OnMouseEnter(EventArgs e) { hot = true; base.OnMouseEnter(e); Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { hot = false; base.OnMouseLeave(e); Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e) { down = true; base.OnMouseDown(e); Invalidate(); }
        protected override void OnMouseUp(MouseEventArgs e) { down = false; base.OnMouseUp(e); Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Theme.Back);
            Color fill = !Enabled ? Theme.Field : down ? ControlPaint.Dark(Fill, 0.05f) : hot ? ControlPaint.Light(Fill, 0.4f) : Fill;
            Theme.Box(e.Graphics, ClientRectangle, 6, fill, Focused && Enabled ? Color.White : Enabled ? fill : Theme.Border);
            Color text = !Enabled ? Theme.Off : Fill == Theme.Accent ? Color.Black : Color.White;
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, text,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
    }

    class DarkCheckBox : CheckBox
    {
        public DarkCheckBox()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
            Cursor = Cursors.Hand;
        }
        public override Size GetPreferredSize(Size proposed)
        {
            var s = TextRenderer.MeasureText(Text, Font);
            return new Size(s.Width + Theme.S(26), Math.Max(Theme.S(22), s.Height + 2));
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Theme.Back);
            int side = Theme.S(17);
            float k = Theme.K;
            var box = new Rectangle(1, (Height - side) / 2, side, side);
            Color fill = Checked ? (Enabled ? Theme.Accent : Theme.Border) : Theme.Field;
            Theme.Box(g, box, 4, fill, Focused ? Color.White : Checked ? fill : Theme.Off);
            if (Checked)
                using (var p = new Pen(Color.Black, 2.2f * k) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    g.DrawLines(p, new[] { new PointF(box.X + 4 * k, box.Y + 9 * k), new PointF(box.X + 7.2f * k, box.Y + 12 * k), new PointF(box.X + 13 * k, box.Y + 5.5f * k) });
            TextRenderer.DrawText(g, Text, Font, new Rectangle(Theme.S(24), 0, Width - Theme.S(24), Height), Enabled ? Theme.Text : Theme.Dim,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPadding);
        }
    }

    /// <summary>Drop-down list, painted dark in every state (Windows paints disabled ones light grey).</summary>
    class DarkComboBox : ComboBox
    {
        bool hot;
        public DarkComboBox()
        {
            DropDownStyle = ComboBoxStyle.DropDownList;
            DrawMode = DrawMode.OwnerDrawFixed;
            FlatStyle = FlatStyle.Flat;
            ItemHeight = Theme.S(22);
            BackColor = Theme.Field;
            ForeColor = Theme.Text;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        }
        protected override void OnMouseEnter(EventArgs e) { hot = true; base.OnMouseEnter(e); Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { hot = false; base.OnMouseLeave(e); Invalidate(); }
        protected override void OnSelectedIndexChanged(EventArgs e) { base.OnSelectedIndexChanged(e); Invalidate(); }
        protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }
        protected override void OnDropDownClosed(EventArgs e) { base.OnDropDownClosed(e); Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Theme.Back);
            Theme.Box(g, ClientRectangle, 5, !Enabled ? Theme.Panel : hot ? Theme.FieldHot : Theme.Field, Focused && Enabled ? Theme.Accent : Theme.Border);
            Color c = Enabled ? Theme.Text : Theme.Dim;
            TextRenderer.DrawText(g, SelectedItem != null ? SelectedItem.ToString() : "", Font, new Rectangle(Theme.S(8), 0, Width - Theme.S(34), Height), c,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            float k = Theme.K, ax = Width - 17 * k, ay = Height / 2f;
            using (var p = new Pen(Enabled ? Theme.Text : Theme.Off, 1.6f * k))
                g.DrawLines(p, new[] { new PointF(ax - 4 * k, ay - 2 * k), new PointF(ax, ay + 2 * k), new PointF(ax + 4 * k, ay - 2 * k) });
        }

        protected override void OnDrawItem(DrawItemEventArgs e)
        {
            if (e.Index < 0) return;
            bool sel = (e.State & DrawItemState.Selected) != 0;
            using (var b = new SolidBrush(sel ? Theme.Accent : Theme.Field)) e.Graphics.FillRectangle(b, e.Bounds);
            var r = new Rectangle(e.Bounds.X + Theme.S(6), e.Bounds.Y, e.Bounds.Width - Theme.S(8), e.Bounds.Height);
            TextRenderer.DrawText(e.Graphics, Items[e.Index].ToString(), Font, r, sel ? Color.Black : Theme.Text,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }

    /// <summary>App list: icon, name, and window title in grey underneath.</summary>
    class AppListView : ListView
    {
        public Func<ListViewItem, Image> IconFor;
        public Func<ListViewItem, bool> IsLive; // the app being sent right now

        public AppListView()
        {
            View = View.Details;
            OwnerDraw = true;
            FullRowSelect = true;
            MultiSelect = false;
            HideSelection = false;
            HeaderStyle = ColumnHeaderStyle.None;
            BorderStyle = BorderStyle.None;
            BackColor = Theme.Panel;
            ForeColor = Theme.Text;
            DoubleBuffered = true;
            SmallImageList = new ImageList { ImageSize = new Size(1, Theme.S(46)) }; // only used to set the row height
            Columns.Add("App", 100);
        }

        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Theme.DarkScrollBars(Handle); FitColumn(); }
        protected override void OnClientSizeChanged(EventArgs e) { base.OnClientSizeChanged(e); FitColumn(); }
        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            if (Width > 2 && Height > 0) Region = new Region(new Rectangle(0, 0, Width - 2, Height)); // hides Windows' column line
        }
        void FitColumn() { if (Columns.Count > 0 && ClientSize.Width > 0 && Columns[0].Width != ClientSize.Width) Columns[0].Width = ClientSize.Width; }

        // Windows paints its own blue hover block between these two calls, so the row is drawn again on top of it.
        protected override void OnDrawSubItem(DrawListViewSubItemEventArgs e) { if (e.ColumnIndex == 0) PaintRow(e.Graphics, e.Item); }
        protected override void OnDrawItem(DrawListViewItemEventArgs e) { PaintRow(e.Graphics, e.Item); }

        void PaintRow(Graphics g, ListViewItem item)
        {
            var bounds = item.Bounds;
            var r = new Rectangle(bounds.X, bounds.Y, ClientSize.Width, bounds.Height);
            using (var b = new SolidBrush(BackColor)) g.FillRectangle(b, r);
            bool live = IsLive != null && IsLive(item);
            if (item.Selected)
            {
                Theme.Box(g, new Rectangle(r.X + Theme.S(4), r.Y + Theme.S(2), r.Width - Theme.S(8), r.Height - Theme.S(4)), 6, Theme.FieldHot, live ? Theme.Accent : Theme.Border);
            }

            var icon = IconFor != null ? IconFor(item) : null;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            if (icon != null) g.DrawImage(icon, new Rectangle(r.X + Theme.S(14), r.Y + Theme.S(11), Theme.S(24), Theme.S(24)));

            const TextFormatFlags flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
            int left = Theme.S(46), right = Theme.S(live ? 60 : 12);
            TextRenderer.DrawText(g, item.Text, Font, new Rectangle(r.X + left, r.Y + Theme.S(5), r.Width - left - right, Theme.S(19)), Theme.Text, flags);
            string title = item.SubItems.Count > 1 ? item.SubItems[1].Text : "";
            TextRenderer.DrawText(g, title, Theme.Small, new Rectangle(r.X + left, r.Y + Theme.S(23), r.Width - left - right, Theme.S(17)), Theme.Dim, flags);
            if (live)
                TextRenderer.DrawText(g, "● LIVE", Theme.SmallBold, new Rectangle(r.Right - Theme.S(62), r.Y, Theme.S(52), r.Height), Theme.Accent,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }
    }
}
