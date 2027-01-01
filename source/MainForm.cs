using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace AppAudioToMic
{
    class AppEntry
    {
        public int Pid;
        public string Name;
        public string Title;
        public string Path;
        public string ExeName;

        /// <summary>True if this looks like the same program (used to reconnect after it restarts).</summary>
        public bool SameProgram(AppEntry other)
        {
            if (Path != null && other.Path != null) return string.Equals(Path, other.Path, StringComparison.OrdinalIgnoreCase);
            return string.Equals(ExeName, other.ExeName, StringComparison.OrdinalIgnoreCase);
        }
    }

    public class MainForm : Form
    {
        // left: apps
        readonly TextBox search = new TextBox();
        readonly AppListView list = new AppListView();
        // right: routing
        readonly DarkComboBox outputs = new DarkComboBox();
        readonly LinkLabel cableLink = new LinkLabel();
        readonly DarkCheckBox micCheck = new DarkCheckBox();
        readonly DarkComboBox mics = new DarkComboBox();
        // mixer
        readonly Fader micVolume = new Fader { Text = "MIC" };
        readonly Fader volume = new Fader { Text = "APP" };
        readonly Fader gateLevel = new Fader { Text = "NOISE FILTER", ShowMeter = false, ShowTickNumbers = false };
        readonly Fader mainVolume = new Fader { Text = "MAIN OUTPUT", MeterColumns = 2 };
        readonly DarkCheckBox hear = new DarkCheckBox();
        readonly DarkButton eqButton = new DarkButton();
        EqPanel eq; // the equaliser pop-up
        // control
        readonly DarkButton startStop = new DarkButton();
        readonly Label status = new Label();
        readonly Timer meterTimer = new Timer();
        readonly Timer scanTimer = new Timer();

        readonly AudioRouter router = new AudioRouter();
        readonly MicMonitor monitor; // playback in your headphones
        List<AppEntry> apps = new List<AppEntry>();
        readonly Dictionary<int, ListViewItem> items = new Dictionary<int, ListViewItem>();
        readonly Dictionary<string, Image> iconCache = new Dictionary<string, Image>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, string> nameCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        AppEntry activeApp;      // the app being sent (while running)
        bool waitingForApp;      // active app closed; waiting for it to come back
        bool suppressSelection;  // ignore selection events we caused ourselves
        string outputsSignature = "", micsSignature = "";

        static readonly HashSet<string> SystemNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "explorer", "ApplicationFrameHost", "SystemSettings", "TextInputHost", "ShellExperienceHost",
            "StartMenuExperienceHost", "SearchHost", "SearchApp", "LockApp", "dwm", "csrss", "winlogon",
            "ShellHost", "Widgets", "WidgetBoard", "taskmgr", "CrossDeviceResume", "PhoneExperienceHost"
        };

        public MainForm()
        {
            monitor = new MicMonitor(router);
            Text = "App Audio → Microphone";
            Font = new Font("Segoe UI", 9.5f);
            BackColor = Theme.Back;
            ForeColor = Theme.Text;
            ClientSize = new Size(754, 590);
            AutoScaleMode = AutoScaleMode.None; // we scale it ourselves, below
            StartPosition = FormStartPosition.CenterScreen;

            const AnchorStyles TR = AnchorStyles.Top | AnchorStyles.Right;
            int rx = 328, rw = 412; // right column

            // ---------- left: app list ----------
            var appsLabel = MakeHeading("OPEN APPS", 14, 14);
            appsLabel.Anchor = AnchorStyles.Top | AnchorStyles.Left;

            var searchBox = new DarkPanel { Fill = Theme.Field, Location = new Point(14, 38), Size = new Size(300, 30), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
            search.BorderStyle = BorderStyle.None;
            search.BackColor = Theme.Field;
            search.ForeColor = Theme.Text;
            search.Location = new Point(10, 6);
            search.Width = 280;
            search.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            SetCue(search, "Search apps…");
            search.TextChanged += delegate { UpdateList(); };
            searchBox.Controls.Add(search);

            var listBox = new DarkPanel { Location = new Point(14, 78), Size = new Size(300, 498), Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right };
            list.Location = new Point(2, 5);
            list.Size = new Size(296, 488);
            list.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            list.Sorting = SortOrder.Ascending;
            list.IconFor = item => GetIcon(((AppEntry)item.Tag).Path);
            list.IsLive = item => Sending && activeApp != null && ((AppEntry)item.Tag).Pid == activeApp.Pid;
            list.SelectedIndexChanged += delegate { OnSelectionChanged(); };
            list.DoubleClick += delegate { if (!Sending) StartRouting(); };
            listBox.Controls.Add(list);

            // ---------- right: routing ----------
            var outLabel = MakeHeading("SEND TO", rx, 14);
            outputs.Location = new Point(rx, 38);
            outputs.Width = rw;
            outputs.Anchor = TR;

            cableLink.Location = new Point(rx, 72);
            cableLink.Size = new Size(rw, 36);
            cableLink.Font = Theme.Small;
            cableLink.ForeColor = Theme.Dim;
            cableLink.LinkColor = cableLink.ActiveLinkColor = cableLink.VisitedLinkColor = Theme.Accent;
            cableLink.Anchor = TR;
            cableLink.LinkClicked += delegate { Process.Start("https://vb-audio.com/Cable/"); };

            micCheck.Text = "Mix in my mic:";
            micCheck.Size = new Size(126, 22);
            micCheck.Location = new Point(rx, 115);
            micCheck.Anchor = TR;
            micCheck.CheckedChanged += delegate { UpdateButtons(); };
            mics.Location = new Point(rx + 130, 112);
            mics.Width = rw - 130;
            mics.Anchor = TR;

            // ---------- block: stop me hearing the app ----------
            var blockLabel = MakeLabel("Stop me hearing the app on:", rx, 153);
            blockOn.Location = new Point(rx + 186, 148);
            blockOn.Width = rw - 186;
            blockOn.Anchor = TR;
            blockOn.Items.Add(NothingItem);
            blockOn.SelectedIndex = 0; // always starts on "Nothing"
            blockOn.SelectedIndexChanged += delegate { lastBlockStatus = null; attempts.Clear(); ApplyBlock(); };

            // ---------- mixer ----------
            // Rumble filter and background-noise filter are always on (no checkboxes).
            var mixer = new DarkPanel { Location = new Point(rx, 188), Size = new Size(rw, 288), Anchor = TR };
            var strips = new[] { micVolume, volume, gateLevel, mainVolume };
            for (int i = 0; i < strips.Length; i++)
            {
                strips[i].Location = new Point(4 + i * 101, 2);
                strips[i].Size = new Size(101, 284);
                mixer.Controls.Add(strips[i]);
            }
            micVolume.ValueChanged += delegate { router.MicGain = micVolume.Value / 100f; };
            volume.ValueChanged += delegate { router.Gain = volume.Value / 100f; };
            mainVolume.ValueChanged += delegate { router.MainGain = mainVolume.Value / 100f; };
            // Higher = removes more fan noise and hiss.
            gateLevel.Maximum = 70; gateLevel.Minimum = 20;
            gateLevel.DefaultValue = 50; gateLevel.Value = 50; gateLevel.TickStep = 10;
            gateLevel.Format = v => v >= 58 ? "High" : v >= 42 ? "Medium" : "Low";
            gateLevel.SetFooter("up = less noise", Theme.Off);
            gateLevel.ValueChanged += delegate { ApplyNoise(); };

            eqButton.Text = "Equaliser";
            eqButton.Location = new Point(rx + rw - 126, 481);
            eqButton.Size = new Size(126, 28);
            eqButton.Anchor = TR;
            eq = new EqPanel(ClientSize) { Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right };
            eq.Changed += delegate { ApplyEq(); };
            eq.VisibleChanged += delegate
            {
                CancelButton = eq.Visible ? eq.Back : null; // Esc = Back
                foreach (Control c in Controls) if (c != eq) c.Visible = !eq.Visible;
            };
            eqButton.Click += delegate { eq.Show(); eq.BringToFront(); eq.Back.Focus(); };
            ApplyEq();

            // Always starts off, so your voice never plays by surprise.
            hear.Text = "Hear my whole output (music + mic)";
            hear.Location = new Point(rx, 486);
            hear.Size = new Size(rw - 136, 24);
            hear.Anchor = TR;
            hear.CheckedChanged += delegate { OnHearChanged(); };

            startStop.Location = new Point(rx, 526);
            startStop.Size = new Size(150, 44);
            startStop.Font = new Font("Segoe UI", 11f, FontStyle.Bold);
            startStop.Anchor = TR;
            startStop.Click += delegate { if (Sending) StopRouting(); else StartRouting(); };

            status.Location = new Point(rx + 162, 515);
            status.Size = new Size(rw - 162, 68);
            status.TextAlign = ContentAlignment.MiddleLeft;
            status.Anchor = TR;

            Controls.AddRange(new Control[] { appsLabel, searchBox, listBox,
                outLabel, outputs, cableLink, micCheck, mics, blockLabel, blockOn, mixer, eqButton, hear, startStop, status, eq });

            // Size the whole layout for the screen's zoom, so it's drawn sharp instead of stretched.
            if (Theme.K != 1f) Scale(new SizeF(Theme.K, Theme.K));
            MinimumSize = Size;

            meterTimer.Interval = 50;
            meterTimer.Tick += delegate
            {
                micVolume.SetLevel(router.MicPeak);
                volume.SetLevel(router.AppPeak);
                mainVolume.SetLevel(router.Peak);
                bool showTalk = router.IsRunning && micCheck.Checked;
                micVolume.SetFooter(!showTalk ? "" : router.VoiceActive ? "● talking" : "○ quiet",
                                    router.VoiceActive ? Theme.Accent : Theme.Dim);
            };
            meterTimer.Start();

            scanTimer.Interval = 1500;
            scanTimer.Tick += delegate { Scan(); };
            scanTimer.Start();

            router.Stopped += OnRouterStopped;
            router.Notice += OnRouterNotice;

            ApplySettings();
            Scan();
            var last = apps.FirstOrDefault(a => a.Path != null && string.Equals(a.Path, Setting("app"), StringComparison.OrdinalIgnoreCase));
            if (last != null && items.ContainsKey(last.Pid)) { items[last.Pid].Selected = true; items[last.Pid].EnsureVisible(); }
            UpdateButtons();
            SetStatus(apps.Count + " apps found.");
        }

        Label MakeLabel(string text, int x, int y)
        {
            return new Label { Text = text, AutoSize = true, Location = new Point(x, y), Anchor = AnchorStyles.Top | AnchorStyles.Right };
        }

        void ApplyEq()
        {
            router.EqGains = eq.Gains;
            eqButton.Fill = eq.Active ? Theme.Accent : Theme.FieldHot; // green while it's changing the sound
            eqButton.Invalidate();
        }

        void ApplyNoise() { router.NoiseCut = (gateLevel.Value - gateLevel.Minimum) / (float)(gateLevel.Maximum - gateLevel.Minimum); }

        Label MakeHeading(string text, int x, int y)
        {
            var l = MakeLabel(text, x, y);
            l.Font = new Font("Segoe UI", 9f, FontStyle.Bold);
            return l;
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Theme.DarkTitleBar(Handle);
        }

        // ================= scanning =================

        /// <summary>Runs every 1.5 s: refreshes apps and devices, and keeps the routed app connected.</summary>
        void Scan()
        {
            try { ScanCore(); }
            catch (Exception ex) { SetStatus("Something went wrong (" + ex.Message + "). Still running."); }
        }

        void ScanCore()
        {
            apps = FindApps();
            UpdateList();
            CheckActiveApp();
            if (!Sending) RefreshDevices();
            AutoRestart();
            ApplyBlock();
            ApplyMonitor();
            if (finishing && restores.Count == 0) ExitForReal(); // the app was put back; we can quit now
        }

        List<AppEntry> FindApps()
        {
            int myPid = Process.GetCurrentProcess().Id;
            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var titles = new Dictionary<int, string>();

            EnumWindows((hwnd, lp) =>
            {
                if (!IsWindowVisible(hwnd) || GetWindow(hwnd, 4 /* GW_OWNER */) != IntPtr.Zero) return true;
                if ((GetWindowLong(hwnd, -20 /* GWL_EXSTYLE */) & 0x80 /* WS_EX_TOOLWINDOW */) != 0) return true;
                int cloaked;
                if (DwmGetWindowAttribute(hwnd, 14 /* DWMWA_CLOAKED */, out cloaked, 4) == 0 && cloaked != 0) return true;
                int len = GetWindowTextLength(hwnd);
                if (len == 0) return true;
                int pid;
                GetWindowThreadProcessId(hwnd, out pid);
                if (pid == myPid || titles.ContainsKey(pid)) return true;
                var sb = new StringBuilder(len + 1);
                GetWindowText(hwnd, sb, sb.Capacity);
                titles[pid] = sb.ToString();
                return true;
            }, IntPtr.Zero);

            // Keep the app we're sending even if it hid its window (e.g. minimized to the tray).
            if (Sending && activeApp != null && !titles.ContainsKey(activeApp.Pid) && IsAlive(activeApp.Pid))
                titles[activeApp.Pid] = activeApp.Title;

            var result = new List<AppEntry>();
            foreach (var kv in titles)
            {
                string path = GetProcessPath(kv.Key);
                string exe = path != null ? System.IO.Path.GetFileNameWithoutExtension(path) : ProcessName(kv.Key);
                if (exe == null || SystemNames.Contains(exe) || exe.StartsWith("AppAudioToMic", StringComparison.OrdinalIgnoreCase)) continue;
                if (path != null && path.StartsWith(winDir, StringComparison.OrdinalIgnoreCase)) continue;
                result.Add(new AppEntry { Pid = kv.Key, Title = kv.Value, Path = path, ExeName = exe, Name = FriendlyName(path, exe) });
            }
            return result;
        }

        /// <summary>Updates the list in place, so the selection and scroll position stay put.</summary>
        void UpdateList()
        {
            string q = search.Text.Trim();
            var wanted = new Dictionary<int, AppEntry>();
            foreach (var a in apps)
            {
                bool match = q.Length == 0 || a.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0
                             || a.Title.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0;
                if (match) wanted[a.Pid] = a;
            }

            suppressSelection = true;
            list.BeginUpdate();
            foreach (var pid in items.Keys.Where(p => !wanted.ContainsKey(p)).ToList())
            {
                list.Items.Remove(items[pid]);
                items.Remove(pid);
            }
            foreach (var a in wanted.Values)
            {
                ListViewItem item;
                if (items.TryGetValue(a.Pid, out item))
                {
                    item.Tag = a;
                    if (item.SubItems[1].Text != a.Title) item.SubItems[1].Text = a.Title;
                }
                else
                {
                    item = new ListViewItem(new[] { a.Name, a.Title }) { Tag = a };
                    items[a.Pid] = item;
                    list.Items.Add(item);
                }
            }
            // While sending, keep the active app highlighted.
            if (Sending && activeApp != null && items.ContainsKey(activeApp.Pid) && !items[activeApp.Pid].Selected)
                items[activeApp.Pid].Selected = true;
            list.EndUpdate();
            suppressSelection = false;
            UpdateButtons();
        }

        /// <summary>If the app being sent closed, wait for it to reopen and reconnect automatically.</summary>
        void CheckActiveApp()
        {
            if (!Sending || activeApp == null || IsAlive(activeApp.Pid)) return;

            var again = apps.FirstOrDefault(a => a.SameProgram(activeApp));
            if (again != null)
            {
                if (router.IsRunning) router.SwitchApp(again.Pid);
                activeApp = again;
                attempts.Clear(); // it was reopened, so it can be moved cleanly now
                waitingForApp = false;
                SetStatus("Reconnected to " + again.Name + ".");
                UpdateList();
            }
            else if (!waitingForApp)
            {
                waitingForApp = true;
                SetStatus(activeApp.Name + " closed. It will reconnect when you reopen it" +
                          (micCheck.Checked ? " — your mic is still live." : "."));
            }
        }

        void OnSelectionChanged()
        {
            UpdateButtons();
            if (suppressSelection || !Sending) return;
            var app = SelectedApp;
            if (app == null || (activeApp != null && app.Pid == activeApp.Pid)) return;
            if (router.IsRunning) router.SwitchApp(app.Pid); // swaps the app without stopping the mic or the output
            activeApp = app;
            waitingForApp = false;
            list.Invalidate(); // move the LIVE tag
            SetStatus("Switched to " + app.Name + ".");
        }

        AppEntry SelectedApp
        {
            get { return list.SelectedItems.Count > 0 ? (AppEntry)list.SelectedItems[0].Tag : null; }
        }

        string FriendlyName(string path, string exe)
        {
            if (path == null) return exe;
            string name;
            if (nameCache.TryGetValue(path, out name)) return name;
            name = exe;
            try
            {
                var desc = FileVersionInfo.GetVersionInfo(path).FileDescription;
                if (!string.IsNullOrWhiteSpace(desc)) name = desc.Trim();
            }
            catch { }
            nameCache[path] = name;
            return name;
        }

        Image GetIcon(string path)
        {
            Image img;
            if (path != null && iconCache.TryGetValue(path, out img)) return img;
            img = null;
            img = BigIcon(path); // 64 px, stays sharp at any zoom
            try { if (img == null && path != null) using (var ic = Icon.ExtractAssociatedIcon(path)) img = ic.ToBitmap(); } catch { }
            if (img == null) img = SystemIcons.Application.ToBitmap();
            if (path != null) iconCache[path] = img;
            return img;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int PrivateExtractIcons(string file, int index, int cx, int cy, IntPtr[] icons, int[] ids, int count, int flags);
        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr icon);

        static Image BigIcon(string path)
        {
            if (path == null) return null;
            var h = new IntPtr[1];
            try
            {
                if (PrivateExtractIcons(path, 0, 64, 64, h, new int[1], 1, 0) < 1 || h[0] == IntPtr.Zero) return null;
                using (var ic = Icon.FromHandle(h[0])) return ic.ToBitmap();
            }
            catch { return null; }
            finally { if (h[0] != IntPtr.Zero) DestroyIcon(h[0]); }
        }

        // ================= devices =================

        void RefreshDevices()
        {
            try
            {
                var outs = AudioRouter.GetOutputDevices();
                string sig = string.Join("|", outs.Select(d => d.Id + d.Name));
                if (sig != outputsSignature) { outputsSignature = sig; FillOutputs(outs); }

                var ins = AudioRouter.GetInputDevices()
                    .Where(d => d.Name.IndexOf("CABLE Output", StringComparison.OrdinalIgnoreCase) < 0).ToList(); // can't feed the cable into itself
                sig = string.Join("|", ins.Select(d => d.Id + d.Name));
                if (sig != micsSignature) { bool first = micsSignature == ""; micsSignature = sig; FillMics(ins, first); }
            }
            catch (Exception ex) { SetStatus("Couldn't list audio devices: " + ex.Message); }
        }

        void FillOutputs(List<OutputDevice> devs)
        {
            var prev = outputs.SelectedItem as OutputDevice;
            outputs.Items.Clear();
            OutputDevice cable = null, keep = null;
            foreach (var d in devs)
            {
                outputs.Items.Add(d);
                if (prev != null && d.Id == prev.Id) keep = d;
                if (d.Name.StartsWith("CABLE Input", StringComparison.OrdinalIgnoreCase)) cable = d;
            }
            var saved = devs.FirstOrDefault(d => d.Id == Setting("output"));
            FillBlockList(devs);
            if (keep != null) outputs.SelectedItem = keep;
            else if (saved != null) outputs.SelectedItem = saved;
            else if (cable != null) outputs.SelectedItem = cable;
            else if (outputs.Items.Count > 0) outputs.SelectedIndex = 0;

            if (cable != null)
            {
                cableLink.Text = "Virtual mic ready. In Discord, Zoom, OBS, etc. choose \"CABLE Output\" as your microphone.";
                cableLink.LinkArea = new LinkArea(0, 0);
            }
            else
            {
                cableLink.Text = "No virtual mic found. Install the free VB-Audio Virtual Cable, then pick \"CABLE Input\" here.";
                int i = cableLink.Text.IndexOf("VB-Audio Virtual Cable");
                cableLink.LinkArea = new LinkArea(i, "VB-Audio Virtual Cable".Length);
            }
        }

        void FillMics(List<OutputDevice> devs, bool firstTime)
        {
            var prev = mics.SelectedItem as OutputDevice;
            string defaultId = AudioRouter.GetDefaultInputId();
            mics.Items.Clear();
            OutputDevice keep = null, def = null;
            foreach (var d in devs)
            {
                mics.Items.Add(d);
                if (prev != null && d.Id == prev.Id) keep = d;
                if (d.Id == defaultId) def = d;
            }
            var saved = devs.FirstOrDefault(d => d.Id == Setting("mic"));
            var headset = devs.FirstOrDefault(d => d.Name.IndexOf("Stereo Mix", StringComparison.OrdinalIgnoreCase) < 0 &&
                (d.Name.IndexOf("USB", StringComparison.OrdinalIgnoreCase) >= 0 || d.Name.IndexOf("Headset", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 d.Name.IndexOf("Headphone", StringComparison.OrdinalIgnoreCase) >= 0));
            if (keep != null) mics.SelectedItem = keep;
            else if (saved != null) mics.SelectedItem = saved;
            else if (headset != null) mics.SelectedItem = headset;
            else if (def != null) mics.SelectedItem = def;
            else if (mics.Items.Count > 0) mics.SelectedIndex = 0;
            if (firstTime) micCheck.Checked = mics.Items.Count > 0 && Setting("micOn") != "0";
            UpdateButtons();
        }

        // ================= start / stop =================

        void StartRouting()
        {
            var app = SelectedApp;
            var dev = outputs.SelectedItem as OutputDevice;
            var mic = micCheck.Checked ? mics.SelectedItem as OutputDevice : null;
            if (app == null) { SetStatus("Select an app first."); return; }
            if (dev == null) { SetStatus("Select where to send the audio first."); return; }
            if (micCheck.Checked && mic == null) { SetStatus("Select a microphone first."); return; }

            router.Gain = volume.Value / 100f;
            router.MicGain = micVolume.Value / 100f;
            router.MainGain = mainVolume.Value / 100f;
            router.HighPass = true;
            ApplyNoise();
            try { router.Start(app.Pid, dev.Id, mic != null ? mic.Id : null); }
            catch (Exception ex) { SetStatus("Couldn't start: " + ex.Message); return; }
            wantRunning = true;
            runOutputId = dev.Id;
            runMicId = mic != null ? mic.Id : null;
            activeApp = app;
            waitingForApp = false;
            SetStatus("Sending " + app.Name + (mic != null ? " + your mic" : "") + " → " + dev.Name +
                      ". Click another app to switch.");
            UpdateButtons();
            ApplyBlock();
            ApplyMonitor(); // playback switches from just the mic to the whole output
        }

        void StopRouting()
        {
            wantRunning = false;
            router.Stop();
            activeApp = null;
            UpdateButtons();
            ApplyBlock(); // puts the app back where you can hear it
            ApplyMonitor();
        }

        void OnRouterStopped(string error)
        {
            if (IsDisposed) return;
            BeginInvoke(new Action(() =>
            {
                if (wantRunning)
                {
                    // Not stopped by you, so something broke (device unplugged, driver hiccup...). Reconnect.
                    SetStatus("Audio dropped" + (error != null ? " (" + error + ")" : "") + ". Reconnecting…");
                    restartAt = DateTime.Now.AddSeconds(2);
                    UpdateButtons();
                    return;
                }
                SetStatus(error == null ? "Stopped." : "Stopped: " + error);
                activeApp = null;
                waitingForApp = false;
                UpdateButtons();
                ApplyBlock();
            }));
        }

        void OnRouterNotice(string message)
        {
            if (IsDisposed) return;
            BeginInvoke(new Action(() => SetStatus(message)));
        }

        bool listShowsLive; // so the LIVE tag appears/disappears straight away

        void UpdateButtons()
        {
            bool running = Sending;
            startStop.Text = running ? "■  Stop" : "▶  Start";
            startStop.Fill = running ? Theme.Stop : Theme.Accent;
            startStop.Enabled = running || SelectedApp != null;
            startStop.Invalidate();
            if (running != listShowsLive) { listShowsLive = running; list.Invalidate(); }
            outputs.Enabled = !running;
            micCheck.Enabled = !running && mics.Items.Count > 0;
            mics.Enabled = !running && micCheck.Checked;
        }

        void SetStatus(string s) { status.Text = s; }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!exiting)
            {
                var last = activeApp ?? SelectedApp;
                hear.Checked = false; // stops the mic playback
                wantRunning = false;
                if (router.IsRunning) router.Stop();
                activeApp = null;
                ApplyBlock(); // put a blocked app back where you can hear it
                SaveSettings(last);

                // If an app is still moved away (it was quiet, so Windows wouldn't take the change yet),
                // wait in the tray until it's back, so your music never gets stuck where you can't hear it.
                if (restores.Count > 0 && e.CloseReason == CloseReason.UserClosing)
                {
                    e.Cancel = true;
                    finishing = true;
                    Hide();
                    ShowTray();
                    return;
                }
            }
            exiting = true;
            scanTimer.Stop();
            router.Stopped -= OnRouterStopped;
            router.Notice -= OnRouterNotice;
            if (router.IsRunning) router.Stop();
            if (tray != null) { tray.Visible = false; tray.Dispose(); }
            base.OnFormClosing(e);
        }

        // ================= hear myself =================

        void OnHearChanged()
        {
            ApplyMonitor();
            if (!hear.Checked) { SetStatus("Playback is off."); return; }
            var on = ListenDevice();
            if (!Sending && mics.SelectedItem == null) SetStatus("Select a microphone first.");
            else if (on == null) SetStatus("There are no headphones or speakers to play it on.");
            else if (AlreadyHearing(on)) SetStatus("You're already sending to " + on.Name + ", so you can hear it there.");
            else if (!Sending) SetStatus("Playing your mic. Press Start to hear the music in it too.");
            else if (((OutputDevice)blockOn.SelectedItem).Id != on.Id) SetStatus("Playing your whole output. Music doubled? Set \"Stop me hearing the app on\" to your headphones.");
            else SetStatus("Playing your whole output, just as your friends get it.");
        }

        bool AlreadyHearing(OutputDevice on) { return Sending && on.Id == runOutputId; }

        /// <summary>Starts, stops or moves the mic playback to match the tick box. Called on every scan, so it also reconnects.</summary>
        void ApplyMonitor()
        {
            var mic = mics.SelectedItem as OutputDevice;
            string source = Sending ? null : mic != null ? mic.Id : ""; // null = the whole output
            var on = hear.Checked ? ListenDevice() : null;
            if (source == "" || on == null || AlreadyHearing(on))
            {
                if (monitor.IsRunning) monitor.Stop();
                return;
            }
            if (!monitor.IsRunning || monitor.MicId != source || monitor.OutputId != on.Id) monitor.Start(source, on.Id);
        }

        /// <summary>Where you listen: Windows' default output, but never the virtual cable (your friends would hear you twice).</summary>
        OutputDevice ListenDevice()
        {
            string id = AudioRouter.GetDefaultOutputId();
            var devs = outputs.Items.Cast<OutputDevice>().Where(d => !IsCable(d)).ToList();
            var found = devs.FirstOrDefault(d => d.Id == id);
            if (found != null) return found;
            // The default is the cable: use the headphones that belong to the same headset as the mic.
            string mic = mics.SelectedItem != null ? mics.SelectedItem.ToString() : "";
            int open = mic.IndexOf('(');
            string headset = open >= 0 ? mic.Substring(open) : null;
            return devs.FirstOrDefault(d => headset != null && d.Name.EndsWith(headset, StringComparison.OrdinalIgnoreCase)) ?? devs.FirstOrDefault();
        }

        // ================= reliability =================

        bool wantRunning;          // you pressed Start (and not Stop): keep sending even through errors
        string runOutputId, runMicId;
        DateTime restartAt = DateTime.MaxValue;
        bool finishing, exiting;   // closing, but waiting to put a blocked app back first
        NotifyIcon tray;

        bool Sending { get { return wantRunning || router.IsRunning; } }

        /// <summary>If sending dropped because of an error, start it again once the device is back.</summary>
        void AutoRestart()
        {
            if (!wantRunning || router.IsRunning || DateTime.Now < restartAt) return;
            restartAt = DateTime.Now.AddSeconds(3);
            var outs = AudioRouter.GetOutputDevices();
            var dev = outs.FirstOrDefault(d => d.Id == runOutputId);
            if (dev == null) { SetStatus("Waiting for your output device to come back…"); return; }
            string mic = runMicId != null && AudioRouter.GetInputDevices().Any(d => d.Id == runMicId) ? runMicId : null;
            int pid = activeApp != null && IsAlive(activeApp.Pid) ? activeApp.Pid : 0;
            if (pid == 0 && mic == null) { SetStatus("Waiting for the app to come back…"); return; }
            try
            {
                router.Start(pid, dev.Id, mic);
                restartAt = DateTime.MaxValue;
                SetStatus("Reconnected. Sending to " + dev.Name + ".");
            }
            catch (Exception ex) { SetStatus("Still reconnecting (" + ex.Message + ")…"); }
            UpdateButtons();
        }

        void ShowTray()
        {
            if (tray == null)
            {
                tray = new NotifyIcon { Icon = Icon ?? SystemIcons.Application };
                var menu = new ContextMenuStrip();
                menu.Items.Add("Open App Audio → Microphone", null, delegate { ShowWindow(); });
                menu.Items.Add("Quit now", null, delegate { ExitForReal(); });
                tray.ContextMenuStrip = menu;
                tray.DoubleClick += delegate { ShowWindow(); };
            }
            string names = string.Join(", ", restores.Keys.Select(p => System.IO.Path.GetFileNameWithoutExtension(p)));
            tray.Text = ("Finishing: putting " + names + " back").Length > 63 ? "Finishing up…" : "Finishing: putting " + names + " back";
            tray.Visible = true;
            tray.ShowBalloonTip(5000, "App Audio → Microphone",
                "I'll put " + names + " back on your headphones as soon as it plays, then close.", ToolTipIcon.Info);
        }

        /// <summary>Bring the window back (from the tray, or when the program is opened a second time).</summary>
        public void ShowWindow()
        {
            finishing = false;
            if (tray != null) tray.Visible = false;
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
        }

        void ExitForReal()
        {
            exiting = true;
            Close();
        }

        // ================= settings =================

        readonly Dictionary<string, string> settings = new Dictionary<string, string>();
        static readonly string SettingsFile = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AppAudioToMic", "settings.txt");

        string Setting(string key) { string v; return settings.TryGetValue(key, out v) ? v : null; }

        int SettingInt(string key, int def, Fader range)
        {
            int v;
            if (!int.TryParse(Setting(key), out v)) return def;
            return Math.Max(range.Minimum, Math.Min(range.Maximum, v));
        }

        void ApplySettings()
        {
            try
            {
                if (System.IO.File.Exists(SettingsFile))
                    foreach (var line in System.IO.File.ReadAllLines(SettingsFile))
                    {
                        int i = line.IndexOf('=');
                        if (i > 0) settings[line.Substring(0, i)] = line.Substring(i + 1);
                    }
            }
            catch { }
            // MIC, APP and MAIN OUTPUT aren't remembered on purpose: they start at 100% every time.
            eq.Saved = Setting("eq");
            gateLevel.Value = SettingInt("gateLevel", 50, gateLevel);
            // apps we moved away and still need to put back (e.g. the program was closed while the app was quiet)
            restores.Clear();
            foreach (var entry in (Setting("restore") ?? "").Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int i = entry.IndexOf('*');
                if (i > 0) restores[entry.Substring(0, i)] = entry.Substring(i + 1);
            }
        }

        void SaveSettings(AppEntry app)
        {
            var o = outputs.SelectedItem as OutputDevice;
            var m = mics.SelectedItem as OutputDevice;
            if (o != null) settings["output"] = o.Id;
            if (m != null) settings["mic"] = m.Id;
            if (app != null && app.Path != null) settings["app"] = app.Path;
            settings["micOn"] = micCheck.Checked ? "1" : "0";
            settings["eq"] = eq.Saved;
            settings["gateLevel"] = gateLevel.Value.ToString();
            settings.Remove("duck");
            settings["restore"] = string.Join("|", restores.Select(kv => kv.Key + "*" + kv.Value));
            foreach (var k in new[] { "micVol", "appVol", "mainVol" }) settings.Remove(k); // from older versions
            settings.Remove("highPass");
            settings.Remove("gate");
            try
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(SettingsFile));
                System.IO.File.WriteAllLines(SettingsFile, settings.Select(kv => kv.Key + "=" + kv.Value));
            }
            catch { }
        }

        // ================= block: stop me hearing the app =================
        //
        // Muting the app in Windows would also silence what we capture, so instead the app is moved to an
        // output nobody listens to (your Epson projector audio). We still capture it from there.
        // Every scan we CHECK where the app is really playing and keep fixing it until it's right,
        // and when blocking ends we put it back (and check that too).

        readonly DarkComboBox blockOn = new DarkComboBox();
        static readonly OutputDevice NothingItem = new OutputDevice { Id = null, Name = "Nothing (I can hear the app)" };
        readonly Dictionary<string, string> restores = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // app path -> output to put it back on
        readonly Dictionary<string, int> attempts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        const int MaxMoves = 2;
        DateTime nextMove;
        string lastBlockStatus;

        void FillBlockList(List<OutputDevice> devs)
        {
            var prev = blockOn.SelectedItem as OutputDevice;
            blockOn.Items.Clear();
            blockOn.Items.Add(NothingItem);
            OutputDevice keep = null;
            foreach (var d in devs)
            {
                if (IsCable(d)) continue;
                blockOn.Items.Add(d);
                if (prev != null && prev.Id != null && d.Id == prev.Id) keep = d;
            }
            blockOn.SelectedItem = keep ?? NothingItem;
        }

        static bool IsCable(OutputDevice d)
        {
            return d.Name.IndexOf("VB-Audio", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   d.Name.IndexOf("CABLE", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>A quiet place to move the app to: not the device you listen on, not the virtual cable.</summary>
        OutputDevice PickSink(string listenId, string sendId)
        {
            string defaultId = AudioRouter.GetDefaultOutputId();
            OutputDevice best = null;
            int bestScore = -1;
            foreach (OutputDevice d in outputs.Items)
            {
                if (d.Id == listenId || d.Id == sendId || IsCable(d)) continue;
                int score = 1;
                if (d.Id != defaultId) score += 1;
                if (d.Name.IndexOf("Epson", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    d.Name.IndexOf("Projection", StringComparison.OrdinalIgnoreCase) >= 0) score += 2;
                if (score > bestScore) { best = d; bestScore = score; }
            }
            return best;
        }

        string DeviceName(string id)
        {
            foreach (OutputDevice d in outputs.Items) if (d.Id == id) return d.Name;
            return "your usual output";
        }

        List<string> AllOutputIds()
        {
            return outputs.Items.Cast<OutputDevice>().Select(d => d.Id).ToList();
        }

        /// <summary>
        /// Points the app at <paramref name="target"/>. Windows sometimes ignores a repeat of the same setting,
        /// so the second try flips it to <paramref name="via"/> first (the same as changing it by hand twice).
        /// </summary>
        void MoveWithRetry(int pid, string path, string target, string via)
        {
            // Every move can cut the sound for a moment, so: two tries, a few seconds apart, then leave it alone.
            int n;
            attempts.TryGetValue(path, out n);
            if (n >= MaxMoves || (n > 0 && DateTime.Now < nextMove)) return;
            nextMove = DateTime.Now.AddSeconds(5);
            attempts[path] = n + 1;
            if (n % 2 == 1 && via != null && via != target) AppBlocker.MoveApp(pid, path, via);
            AppBlocker.MoveApp(pid, path, target);
        }

        /// <summary>While the app is quiet: set where it should play next, but only if Windows doesn't have that saved already.</summary>
        static void PrepareMove(int pid, string path, string target)
        {
            if (pid > 0)
            {
                string saved = AppBlocker.GetSavedOutput(pid);
                if (saved != null && saved.IndexOf(target, StringComparison.OrdinalIgnoreCase) >= 0) return;
            }
            AppBlocker.MoveApp(pid, path, target);
        }

        /// <summary>Runs on every scan and whenever something changes. Safe to call any time.</summary>
        void ApplyBlock()
        {
            try { ApplyBlockCore(); }
            catch (Exception ex) { SetBlockStatus("Blocking hit a problem (" + ex.Message + "). Trying again…"); }
        }

        void ApplyBlockCore()
        {
            var listen = blockOn.SelectedItem as OutputDevice;
            bool want = Sending && activeApp != null && activeApp.Path != null && listen != null && listen.Id != null;
            bool changed = false;
            var ids = AllOutputIds();

            if (want)
            {
                var send = outputs.SelectedItem as OutputDevice;
                var sink = PickSink(listen.Id, send != null ? send.Id : null);
                string path = activeApp.Path;
                if (sink == null)
                {
                    SetBlockStatus("Can't block: there's no spare output to move " + activeApp.Name + " to.");
                }
                else
                {
                    var playing = AppBlocker.DevicesPlaying(activeApp.Pid, path, ids);
                    if (!restores.ContainsKey(path))
                    {
                        string current = playing.FirstOrDefault(id => id != sink.Id);
                        restores[path] = current ?? AudioRouter.GetDefaultOutputId() ?? listen.Id;
                        changed = true;
                    }
                    var wrong = playing.Where(id => id != sink.Id).ToList();
                    if (playing.Count == 0)
                    {
                        PrepareMove(activeApp.Pid, path, sink.Id); // only works once it plays; we keep trying
                        SetBlockStatus(activeApp.Name + " is quiet right now. It will be blocked as soon as it plays.");
                    }
                    else if (wrong.Count == 0)
                    {
                        attempts.Remove(path);
                        SetBlockStatus("✓ Blocked: you won't hear " + activeApp.Name + ". It's still going to the mic.");
                    }
                    else
                    {
                        MoveWithRetry(activeApp.Pid, path, sink.Id, restores[path]);
                        SetBlockStatus(attempts[path] >= MaxMoves && DateTime.Now >= nextMove
                            ? activeApp.Name + " won't switch while it's playing. Close and reopen " + activeApp.Name + " once and it will stay blocked."
                            : "Blocking " + activeApp.Name + "…");
                    }
                }
            }

            // Put back every app we moved that shouldn't be blocked any more, and check it worked.
            foreach (var kv in restores.ToList())
            {
                if (want && string.Equals(kv.Key, activeApp.Path, StringComparison.OrdinalIgnoreCase)) continue;
                var playing = AppBlocker.DevicesPlaying(0, kv.Key, ids);
                string name = System.IO.Path.GetFileNameWithoutExtension(kv.Key);
                if (playing.Count > 0 && playing.All(id => id == kv.Value))
                {
                    restores.Remove(kv.Key);
                    attempts.Remove(kv.Key);
                    changed = true;
                    SetBlockStatus("✓ " + name + " is back on " + DeviceName(kv.Value) + ".");
                }
                else if (playing.Count == 0)
                {
                    PrepareMove(0, kv.Key, kv.Value); // only works once it plays; we keep trying
                }
                else
                {
                    MoveWithRetry(0, kv.Key, kv.Value, playing.FirstOrDefault(id => id != kv.Value));
                    SetBlockStatus(attempts[kv.Key] >= MaxMoves && DateTime.Now >= nextMove
                        ? name + " won't switch back while it's playing. Close and reopen " + name + " once to hear it again."
                        : "Putting " + name + " back on " + DeviceName(kv.Value) + "…");
                }
            }
            if (changed) SaveSettings(activeApp ?? SelectedApp);
            if (!want && restores.Count == 0 && lastBlockStatus != null && !lastBlockStatus.StartsWith("✓ ") ) lastBlockStatus = null;
        }

        void SetBlockStatus(string message)
        {
            if (message == lastBlockStatus) return; // only show changes, so other messages aren't overwritten every scan
            lastBlockStatus = message;
            SetStatus(message);
        }
        // ================= native helpers =================

        delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr hwnd, int cmd);
        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hwnd, int index);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextLength(IntPtr hwnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr hwnd, StringBuilder sb, int max);
        [DllImport("user32.dll")] static extern int GetWindowThreadProcessId(IntPtr hwnd, out int pid);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int value, int size);
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(int access, bool inherit, int pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder name, ref int size);
        [DllImport("kernel32.dll")] static extern bool GetExitCodeProcess(IntPtr h, out int code);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wp, string lp);

        const int PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        static string GetProcessPath(int pid)
        {
            IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return null;
            try
            {
                var sb = new StringBuilder(1024);
                int size = sb.Capacity;
                return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString() : null;
            }
            finally { CloseHandle(h); }
        }

        static bool IsAlive(int pid)
        {
            IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero)
            {
                try
                {
                    using (var p = Process.GetProcessById(pid)) // throws if it's gone
                    {
                        try { return !p.HasExited; } catch { return true; } // exists, but we may not query it
                    }
                }
                catch { return false; }
            }
            try { int code; return GetExitCodeProcess(h, out code) && code == 259 /* STILL_ACTIVE */; }
            finally { CloseHandle(h); }
        }

        static string ProcessName(int pid)
        {
            try { using (var p = Process.GetProcessById(pid)) return p.ProcessName; } catch { return null; }
        }

        static void SetCue(TextBox tb, string cue)
        {
            tb.HandleCreated += delegate { SendMessage(tb.Handle, 0x1501 /* EM_SETCUEBANNER */, (IntPtr)1, cue); };
        }
    }

    static class Program
    {
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main()
        {
            // Only one copy: opening it again just brings the existing window forward.
            bool first;
            using (var mutex = new System.Threading.Mutex(true, "AppAudioToMic_SingleInstance", out first))
            using (var showSignal = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.AutoReset, "AppAudioToMic_Show"))
            {
                if (!first) { showSignal.Set(); return; }
                SetProcessDPIAware(); // draw at the screen's real resolution (must come before any window)

                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += (s, e) => Log(e.Exception);
                AppDomain.CurrentDomain.UnhandledException += (s, e) => Log(e.ExceptionObject as Exception);

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                var form = new MainForm();
                var listener = new System.Threading.Thread(() =>
                {
                    while (true)
                    {
                        showSignal.WaitOne();
                        try { form.BeginInvoke(new Action(form.ShowWindow)); } catch { return; }
                    }
                });
                listener.IsBackground = true;
                listener.Start();
                Application.Run(form);
                GC.KeepAlive(mutex);
            }
        }

        /// <summary>Errors go to %APPDATA%\AppAudioToMic\error.log instead of crashing the program.</summary>
        static void Log(Exception ex)
        {
            try
            {
                string dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AppAudioToMic");
                System.IO.Directory.CreateDirectory(dir);
                System.IO.File.AppendAllText(System.IO.Path.Combine(dir, "error.log"), DateTime.Now + "  " + ex + Environment.NewLine + Environment.NewLine);
            }
            catch { }
        }
    }
}