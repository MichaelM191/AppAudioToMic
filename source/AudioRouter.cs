// Per-application audio capture (Windows process loopback), optionally mixed with a microphone,
// cleaned up and sent to an output device. Send it to "CABLE Input" (VB-Audio Virtual Cable) and
// other apps can use "CABLE Output" as a microphone.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace AppAudioToMic
{
    public class OutputDevice
    {
        public string Id;
        public string Name;
        public override string ToString() { return Name; }
    }

    public class AudioRouter
    {
        const int DEVICE_STATE_ACTIVE = 1;
        const int eRender = 0;
        const int eCapture = 1;
        const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
        const uint AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000;
        internal const uint AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = 0x80000000;
        internal const uint AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;
        const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x2;
        internal const int CLSCTX_ALL = 0x17;

        internal const int SampleRate = 48000;
        internal const int Channels = 2;
        const int TargetLatencyFrames = SampleRate * 40 / 1000; // how far ahead we keep the output filled

        internal static readonly Guid IID_IAudioClient = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
        static readonly Guid IID_IAudioCaptureClient = new Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
        internal static readonly Guid IID_IAudioRenderClient = new Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
        static PropertyKey PKEY_Device_FriendlyName = new PropertyKey(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 14);
        internal static readonly IntPtr Format = AllocFormat(); // 48 kHz stereo float, shared by every stream; lives for the process

        Thread thread;
        volatile bool stopRequested;

        // ---- live settings (safe to change while running) ----
        public volatile float Gain = 1.0f;          // app volume
        public volatile float MicGain = 1.0f;       // mic volume
        public volatile float[] EqGains = new float[EqFilter.Bands]; // app equaliser, dB per band (swap the whole array to change it)
        public volatile float MainGain = 1.0f;      // main volume: app and mic together
        public volatile bool HighPass = true;       // remove low rumble/hum from the mic
        public volatile float NoiseCut = 0.5f;      // how strongly fan noise and hiss are removed, 0..1

        // ---- live readouts ----
        public volatile float Peak;                 // mixed output, 0..1
        public volatile float MicPeak;              // mic after cleanup, 0..1
        public volatile float AppPeak;              // app after its volume, 0..1
        public volatile bool VoiceActive;           // you're talking
        public volatile string LastError;
        internal readonly OutputCopy Copy = new OutputCopy(); // what is being sent, for playback in your headphones

        /// <summary>Raised (on a background thread) when the router stops; argument is the error, or null.</summary>
        public event Action<string> Stopped;
        /// <summary>Raised (on a background thread) for non-fatal events, e.g. the mic was unplugged.</summary>
        public event Action<string> Notice;

        public bool IsRunning { get { return thread != null && thread.IsAlive; } }

        // App captures opened in the background and handed to the audio thread.
        readonly object swapLock = new object();
        AppCapture pending;
        int pendingSeq, switchSeq;
        bool acceptingSwaps;

        // ================= devices =================

        public static List<OutputDevice> GetOutputDevices() { return GetDevices(eRender); }
        public static List<OutputDevice> GetInputDevices() { return GetDevices(eCapture); }

        /// <summary>Id of the default communications microphone, or null.</summary>
        public static string GetDefaultInputId()
        {
            try
            {
                var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                IMMDevice dev;
                enumerator.GetDefaultAudioEndpoint(eCapture, 2 /* eCommunications */, out dev);
                string id;
                dev.GetId(out id);
                Marshal.ReleaseComObject(dev);
                Marshal.ReleaseComObject(enumerator);
                return id;
            }
            catch { return null; }
        }

        /// <summary>Id of the Windows default output (multimedia), or null.</summary>
        public static string GetDefaultOutputId()
        {
            try
            {
                var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                IMMDevice dev;
                enumerator.GetDefaultAudioEndpoint(eRender, 1 /* eMultimedia */, out dev);
                string id;
                dev.GetId(out id);
                Marshal.ReleaseComObject(dev);
                Marshal.ReleaseComObject(enumerator);
                return id;
            }
            catch { return null; }
        }

        static List<OutputDevice> GetDevices(int flow)
        {
            var list = new List<OutputDevice>();
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            IMMDeviceCollection coll;
            enumerator.EnumAudioEndpoints(flow, DEVICE_STATE_ACTIVE, out coll);
            int count;
            coll.GetCount(out count);
            for (int i = 0; i < count; i++)
            {
                IMMDevice dev;
                coll.Item(i, out dev);
                string id;
                dev.GetId(out id);
                list.Add(new OutputDevice { Id = id, Name = GetFriendlyName(dev) });
                Marshal.ReleaseComObject(dev);
            }
            Marshal.ReleaseComObject(coll);
            Marshal.ReleaseComObject(enumerator);
            return list;
        }

        static string GetFriendlyName(IMMDevice dev)
        {
            try
            {
                IPropertyStore store;
                dev.OpenPropertyStore(0, out store);
                PropVariant pv;
                store.GetValue(ref PKEY_Device_FriendlyName, out pv);
                string name = pv.vt == 31 ? Marshal.PtrToStringUni(pv.p1) : "(unknown device)";
                Native.PropVariantClear(ref pv);
                Marshal.ReleaseComObject(store);
                return name;
            }
            catch { return "(unknown device)"; }
        }

        // ================= control =================

        /// <param name="micDeviceId">Microphone to mix in, or null/empty for app audio only.</param>
        public void Start(int processId, string outputDeviceId, string micDeviceId)
        {
            if (IsRunning) throw new InvalidOperationException("Already running.");
            stopRequested = false;
            LastError = null;
            lock (swapLock) { acceptingSwaps = true; pending = null; }
            thread = new Thread(() => Run(processId, outputDeviceId, string.IsNullOrEmpty(micDeviceId) ? null : micDeviceId));
            thread.IsBackground = true;
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
        }

        public void Stop()
        {
            stopRequested = true;
            if (thread != null) thread.Join(3000);
        }

        /// <summary>Switch to another app without stopping the output or the mic.</summary>
        public void SwitchApp(int processId)
        {
            int seq = Interlocked.Increment(ref switchSeq);
            var t = new Thread(() =>
            {
                AppCapture ac = null;
                try { ac = AppCapture.Open(processId); }
                catch (Exception ex) { RaiseNotice("Couldn't connect to the app: " + ex.Message); return; }
                AppCapture old = null;
                lock (swapLock)
                {
                    if (acceptingSwaps && seq > pendingSeq) { old = pending; pending = ac; pendingSeq = seq; ac = null; }
                }
                if (old != null) old.Dispose();
                if (ac != null) ac.Dispose(); // router stopped, or a newer switch already won
            });
            t.IsBackground = true;
            t.SetApartmentState(ApartmentState.MTA);
            t.Start();
        }

        void RaiseNotice(string s) { var h = Notice; if (h != null) h(s); }

        // ================= streams =================

        static IntPtr AllocFormat()
        {
            var fmt = new WaveFormatEx
            {
                wFormatTag = 3, // IEEE float
                nChannels = Channels,
                nSamplesPerSec = SampleRate,
                wBitsPerSample = 32,
                nBlockAlign = (ushort)(Channels * 4),
                nAvgBytesPerSec = (uint)(SampleRate * Channels * 4),
                cbSize = 0
            };
            IntPtr p = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(WaveFormatEx)));
            Marshal.StructureToPtr(fmt, p, false);
            return p;
        }

        static IAudioClient ActivateProcessLoopback(int processId)
        {
            // AUDIOCLIENT_ACTIVATION_PARAMS { ActivationType = PROCESS_LOOPBACK(1), TargetProcessId, Mode = INCLUDE_TARGET_PROCESS_TREE(0) }
            IntPtr blob = Marshal.AllocHGlobal(12);
            IntPtr propVar = Marshal.AllocHGlobal(8 + 2 * IntPtr.Size);
            try
            {
                Marshal.WriteInt32(blob, 0, 1);
                Marshal.WriteInt32(blob, 4, processId);
                Marshal.WriteInt32(blob, 8, 0);

                for (int i = 0; i < 8 + 2 * IntPtr.Size; i++) Marshal.WriteByte(propVar, i, 0);
                Marshal.WriteInt16(propVar, 0, 65);                  // VT_BLOB
                Marshal.WriteInt32(propVar, 8, 12);                  // blob.cbSize
                Marshal.WriteIntPtr(propVar, 8 + IntPtr.Size, blob); // blob.pBlobData

                var handler = new ActivationHandler();
                Guid iid = IID_IAudioClient;
                IActivateAudioInterfaceAsyncOperation op;
                Native.ActivateAudioInterfaceAsync("VAD\\Process_Loopback", ref iid, propVar, handler, out op);
                if (!handler.Done.WaitOne(5000)) throw new TimeoutException("Timed out connecting to the app's audio.");
                if (handler.Result < 0) Marshal.ThrowExceptionForHR(handler.Result);
                return (IAudioClient)handler.Interface;
            }
            finally
            {
                Marshal.FreeHGlobal(propVar);
                Marshal.FreeHGlobal(blob);
            }
        }

        /// <summary>A capture stream: one app (with its child processes), or one microphone.</summary>
        internal class AppCapture : IDisposable
        {
            public IAudioClient Client;
            public IAudioCaptureClient Capture;
            public readonly AutoResetEvent Event = new AutoResetEvent(false);

            public static AppCapture Open(int processId)
            {
                var c = new AppCapture();
                try
                {
                    c.Client = ActivateProcessLoopback(processId);
                    c.Init(AUDCLNT_STREAMFLAGS_LOOPBACK | AUDCLNT_STREAMFLAGS_EVENTCALLBACK | AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM);
                    return c;
                }
                catch { c.Dispose(); throw; }
            }

            public static AppCapture OpenDevice(string deviceId)
            {
                var c = new AppCapture();
                IMMDeviceEnumerator enumerator = null;
                IMMDevice dev = null;
                try
                {
                    enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                    enumerator.GetDevice(deviceId, out dev);
                    Guid iid = IID_IAudioClient;
                    object o;
                    dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out o);
                    c.Client = (IAudioClient)o;
                    c.Init(AUDCLNT_STREAMFLAGS_EVENTCALLBACK | AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY);
                    return c;
                }
                catch { c.Dispose(); throw; }
                finally
                {
                    if (dev != null) Marshal.ReleaseComObject(dev);
                    if (enumerator != null) Marshal.ReleaseComObject(enumerator);
                }
            }

            void Init(uint flags)
            {
                Client.Initialize(0, flags, 2000000 /* 200 ms */, 0, Format, IntPtr.Zero);
                Client.SetEventHandle(Event.SafeWaitHandle.DangerousGetHandle());
                Guid cid = IID_IAudioCaptureClient;
                object o;
                Client.GetService(ref cid, out o);
                Capture = (IAudioCaptureClient)o;
                Client.Start();
            }

            /// <summary>Moves every waiting packet into the FIFO.</summary>
            public void Drain(SampleFifo fifo, ref float[] scratch)
            {
                uint packet;
                Capture.GetNextPacketSize(out packet);
                while (packet > 0)
                {
                    IntPtr data; uint frames, flags; ulong dp, qp;
                    Capture.GetBuffer(out data, out frames, out flags, out dp, out qp);
                    int n = (int)frames * Channels;
                    if (scratch.Length < n) scratch = new float[n];
                    if ((flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0) Array.Clear(scratch, 0, n);
                    else Marshal.Copy(data, scratch, 0, n);
                    Capture.ReleaseBuffer(frames);
                    fifo.Write(scratch, n);
                    Capture.GetNextPacketSize(out packet);
                }
            }

            public void Dispose()
            {
                try { if (Client != null) Client.Stop(); } catch { }
                try { if (Capture != null) Marshal.ReleaseComObject(Capture); } catch { }
                try { if (Client != null) Marshal.ReleaseComObject(Client); } catch { }
                Capture = null; Client = null;
                Event.Dispose();
            }
        }

        // ================= audio thread =================

        void Run(int processId, string outputDeviceId, string micDeviceId)
        {
            string error = null;
            IMMDeviceEnumerator enumerator = null;
            IMMDevice outDev = null;
            IAudioClient renderClient = null;
            IAudioRenderClient render = null;
            AppCapture app = null, mic = null;
            IntPtr boost = AudioPriority.Begin();
            try
            {
                // Output
                object o;
                enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                enumerator.GetDevice(outputDeviceId, out outDev);
                Guid iid = IID_IAudioClient;
                outDev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out o);
                renderClient = (IAudioClient)o;
                renderClient.Initialize(0, AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY,
                    1000000 /* 100 ms */, 0, Format, IntPtr.Zero);
                uint renderBufferFrames;
                renderClient.GetBufferSize(out renderBufferFrames);
                Guid rid = IID_IAudioRenderClient;
                renderClient.GetService(ref rid, out o);
                render = (IAudioRenderClient)o;

                // Sources
                try { app = AppCapture.Open(processId); }
                catch (Exception ex)
                {
                    if (micDeviceId == null) throw;
                    RaiseNotice("Couldn't connect to the app (" + ex.Message + "). Mic is still live.");
                }
                if (micDeviceId != null)
                {
                    try { mic = AppCapture.OpenDevice(micDeviceId); }
                    catch (Exception ex)
                    {
                        if (app == null) throw;
                        RaiseNotice("Couldn't open the microphone: " + ex.Message);
                    }
                }

                renderClient.Start();

                var appFifo = new SampleFifo();
                var micFifo = new SampleFifo();
                var appReader = new JitterReader(40, 200, 60); // a bigger cushion for music: a little delay is fine, gaps aren't
                var micReader = new JitterReader();
                var fx = new Effects();
                float[] scratch = new float[SampleRate * Channels];
                int maxFrames = (int)renderBufferFrames;
                float[] appBuf = new float[maxFrames * Channels];
                float[] micBuf = new float[maxFrames * Channels];
                float[] outBuf = new float[maxFrames * Channels];
                var handles = new List<WaitHandle>(2);

                while (!stopRequested)
                {
                    // Pick up an app switch prepared in the background.
                    AppCapture swap = null;
                    lock (swapLock) { if (pending != null) { swap = pending; pending = null; } }
                    if (swap != null)
                    {
                        if (app != null) app.Dispose();
                        app = swap;
                        appFifo.Clear();
                        appReader.Reset();
                    }

                    handles.Clear();
                    if (app != null) handles.Add(app.Event);
                    if (mic != null) handles.Add(mic.Event);
                    if (handles.Count > 0) WaitHandle.WaitAny(handles.ToArray(), 5);
                    else Thread.Sleep(5);

                    if (app != null)
                    {
                        try { app.Drain(appFifo, ref scratch); }
                        catch (Exception ex) { app.Dispose(); app = null; appFifo.Clear(); RaiseNotice("Lost the app's audio: " + ex.Message); }
                    }
                    if (mic != null)
                    {
                        try { mic.Drain(micFifo, ref scratch); }
                        catch { mic.Dispose(); mic = null; micFifo.Clear(); RaiseNotice("Microphone disconnected. App audio is still going."); }
                    }

                    // Keep the output ~40 ms ahead; everything else waits in the FIFOs.
                    uint padding;
                    renderClient.GetCurrentPadding(out padding);
                    int frames = Math.Min(TargetLatencyFrames - (int)padding, maxFrames);
                    if (frames <= 0) continue;

                    appReader.Read(appFifo, appBuf, frames);
                    if (mic != null) micReader.Read(micFifo, micBuf, frames);
                    float peak, micPeak, appPeak; bool voice;
                    fx.Process(this, appBuf, micBuf, outBuf, frames, mic != null, out peak, out micPeak, out appPeak, out voice);

                    IntPtr dst;
                    render.GetBuffer((uint)frames, out dst);
                    Marshal.Copy(outBuf, 0, dst, frames * Channels);
                    render.ReleaseBuffer((uint)frames, 0);
                    Copy.Write(outBuf, frames * Channels);

                    Peak = Math.Max(peak, Peak * 0.9f);
                    MicPeak = mic != null ? Math.Max(micPeak, MicPeak * 0.9f) : 0f;
                    AppPeak = Math.Max(appPeak, AppPeak * 0.9f);
                    VoiceActive = voice;
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
            finally
            {
                lock (swapLock)
                {
                    acceptingSwaps = false;
                    if (pending != null) { pending.Dispose(); pending = null; }
                }
                if (app != null) app.Dispose();
                if (mic != null) mic.Dispose();
                try { if (renderClient != null) renderClient.Stop(); } catch { }
                foreach (object c in new object[] { render, renderClient, outDev, enumerator })
                    if (c != null) try { Marshal.ReleaseComObject(c); } catch { }
                Peak = 0; MicPeak = 0; AppPeak = 0; VoiceActive = false;
                AudioPriority.End(boost);
            }
            LastError = error;
            var h = Stopped;
            if (h != null) h(error);
        }
    }

    /// <summary>FIFO of interleaved float samples.</summary>
    class SampleFifo
    {
        readonly float[] buf = new float[AudioRouter.SampleRate * AudioRouter.Channels * 2];
        int read, count;
        public int Count { get { return count; } }

        public void Clear() { read = 0; count = 0; }

        public void Write(float[] src, int n)
        {
            int offset = 0;
            if (n > buf.Length) { offset = n - buf.Length; n = buf.Length; }
            if (count + n > buf.Length) Discard(count + n - buf.Length);
            int w = (read + count) % buf.Length;
            int first = Math.Min(n, buf.Length - w);
            Array.Copy(src, offset, buf, w, first);
            Array.Copy(src, offset + first, buf, 0, n - first);
            count += n;
        }

        public int Read(float[] dst, int n)
        {
            n = Math.Min(n, count);
            int first = Math.Min(n, buf.Length - read);
            Array.Copy(buf, read, dst, 0, first);
            Array.Copy(buf, 0, dst, first, n - first);
            read = (read + n) % buf.Length;
            count -= n;
            return n;
        }

        public void Discard(int n)
        {
            n = Math.Min(n, count);
            read = (read + n) % buf.Length;
            count -= n;
        }
    }

    /// <summary>Hands a copy of the finished sound to the playback thread. Costs nothing while nobody is listening.</summary>
    class OutputCopy
    {
        readonly object gate = new object();
        readonly SampleFifo fifo = new SampleFifo();
        volatile bool listening;
        public readonly AutoResetEvent Ready = new AutoResetEvent(false);

        public void Listen(bool on) { lock (gate) { fifo.Clear(); listening = on; } }

        public void Write(float[] src, int n)
        {
            if (!listening) return;
            lock (gate) fifo.Write(src, n);
            Ready.Set();
        }

        /// <summary>Moves everything that is waiting into another FIFO.</summary>
        public void Drain(SampleFifo to, float[] scratch)
        {
            lock (gate)
            {
                int n;
                while ((n = fifo.Read(scratch, scratch.Length)) > 0) to.Write(scratch, n);
            }
        }
    }

    /// <summary>
    /// Smooths out uneven packet timing: waits for a small cushion before playing a source,
    /// fades in/out instead of cutting (no clicks), and trims backlog caused by clock drift.
    /// </summary>
    class JitterReader
    {
        const int Ch = AudioRouter.Channels;
        const int FadeFrames = 96;                                       // 2 ms
        readonly int PrimeSamples, MaxBacklog, TrimTo;
        public int RanDry;
        bool primed;
        int fadeIn;

        public JitterReader(int cushionMs = 20, int maxBacklogMs = 150, int trimToMs = 40)
        {
            PrimeSamples = AudioRouter.SampleRate * cushionMs / 1000 * Ch;
            MaxBacklog = AudioRouter.SampleRate * maxBacklogMs / 1000 * Ch;
            TrimTo = AudioRouter.SampleRate * trimToMs / 1000 * Ch;
        }

        public void Reset() { primed = false; }

        public void Read(SampleFifo fifo, float[] dst, int frames)
        {
            int n = frames * Ch;
            float[] skipped = null;
            if (primed && fifo.Count > MaxBacklog && n >= FadeFrames * Ch)
            {
                skipped = new float[FadeFrames * Ch]; // blend from where we were to where we jump to, so it doesn't click
                fifo.Read(skipped, skipped.Length);
            }
            if (fifo.Count > MaxBacklog) fifo.Discard(fifo.Count - TrimTo);
            if (!primed)
            {
                if (fifo.Count < PrimeSamples) { Array.Clear(dst, 0, n); return; }
                primed = true;
                fadeIn = FadeFrames;
            }

            int got = fifo.Read(dst, n);
            got -= got % Ch;
            if (skipped != null)
                for (int i = 0; i < skipped.Length && i < got; i++)
                {
                    float g = (i / Ch) / (float)FadeFrames;
                    dst[i] = dst[i] * g + skipped[i] * (1 - g);
                }
            for (int i = 0; fadeIn > 0 && i < got; i += Ch, fadeIn--)
            {
                float g = 1f - fadeIn / (float)FadeFrames;
                for (int c = 0; c < Ch; c++) dst[i + c] *= g;
            }

            if (got < n) // ran dry: fade out what we have, then silence until the cushion refills
            {
                int gotFrames = got / Ch;
                int fade = Math.Min(FadeFrames, gotFrames);
                for (int k = 0; k < fade; k++)
                {
                    float g = 1f - (k + 1) / (float)fade;
                    int i = (gotFrames - fade + k) * Ch;
                    for (int c = 0; c < Ch; c++) dst[i + c] *= g;
                }
                Array.Clear(dst, got, n - got);
                primed = false;
                RanDry++;
            }
        }
    }

    /// <summary>
    /// Keeps peaks under a ceiling without distortion: it sees each peak a few milliseconds early
    /// and glides the volume down before it arrives, then back up slowly.
    /// </summary>
    class Limiter
    {
        readonly float ceiling, release;
        readonly int n;                    // look-ahead, in frames
        readonly float[] dl, dr, need, avg; // delayed sound, gain each frame needs, recent gains
        int pos;
        float env = 1f;
        double sum;

        public Limiter(float ceiling, float lookAheadMs, float releaseMs)
        {
            this.ceiling = ceiling;
            n = (int)(AudioRouter.SampleRate * lookAheadMs / 1000);
            release = (float)(1 - Math.Exp(-1000.0 / (releaseMs * AudioRouter.SampleRate)));
            dl = new float[n]; dr = new float[n]; need = new float[n]; avg = new float[n];
            for (int i = 0; i < n; i++) { need[i] = 1f; avg[i] = 1f; }
            sum = n;
        }

        float lowest = 1f;
        int lowestAge;

        public void Process(ref float L, ref float R)
        {
            float p = Math.Max(Math.Abs(L), Math.Abs(R));
            float g = p > ceiling ? ceiling / p : 1f;

            // lowest gain needed by anything still in the delay line
            need[pos] = g;
            if (g <= lowest) { lowest = g; lowestAge = 0; }
            else if (++lowestAge >= n)
            {
                lowest = 1f; lowestAge = 0;
                for (int k = 0; k < n; k++) // oldest is k = n-1
                {
                    float v = need[(pos - k + n) % n];
                    if (v < lowest) { lowest = v; lowestAge = k; }
                }
            }
            if (lowest < env) env = lowest; else env += (lowest - env) * release;

            // averaging turns the steps into a glide that is finished exactly when the peak comes out
            sum += env - avg[pos];
            avg[pos] = env;
            float gain = (float)(sum / n);

            float outL = dl[pos], outR = dr[pos];
            dl[pos] = L; dr[pos] = R;
            pos = (pos + 1) % n;
            L = outL * gain; R = outR * gain;
        }
    }

    /// <summary>Asks Windows to treat this thread as pro audio, so a game using the whole CPU can't make it crackle.</summary>
    static class AudioPriority
    {
        [DllImport("avrt.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr AvSetMmThreadCharacteristics(string task, ref int index);
        [DllImport("avrt.dll")] static extern bool AvRevertMmThreadCharacteristics(IntPtr handle);

        public static IntPtr Begin()
        {
            try { Thread.CurrentThread.Priority = ThreadPriority.Highest; int i = 0; return AvSetMmThreadCharacteristics("Pro Audio", ref i); }
            catch { return IntPtr.Zero; }
        }
        public static void End(IntPtr handle) { try { if (handle != IntPtr.Zero) AvRevertMmThreadCharacteristics(handle); } catch { } }
    }

    /// <summary>Mic cleanup (rumble filter, noise remover), equaliser, mixing and a limiter.</summary>
    class Effects
    {
        const int Ch = AudioRouter.Channels;
        const float Fs = AudioRouter.SampleRate;

        // 2nd-order Butterworth high-pass at 90 Hz
        readonly double b0, b1, b2, a1, a2;
        readonly double[] x1 = new double[Ch], x2 = new double[Ch], y1 = new double[Ch], y2 = new double[Ch];

        readonly NoiseRemover noise = new NoiseRemover();
        float env;
        int hold;
        // The voice has its own limiter, so shouting doesn't drag the music down with it.
        readonly Limiter micLimiter = new Limiter(MicCeiling, 2, 120);
        readonly Limiter mainLimiter = new Limiter(Ceiling, 4, 300);
        readonly EqFilter eq = new EqFilter();

        static float Coef(float ms) { return (float)(1 - Math.Exp(-1.0 / (ms * 0.001 * Fs))); }
        static readonly float EnvAttack = Coef(2), EnvRelease = Coef(60);
        static readonly int HoldFrames = (int)(Fs * 0.3); // "talking" stays on 300 ms after you stop

        const float TalkLevel = 0.006f;  // only for the "talking" light: nothing is cut off below it
        const float MicCeiling = 0.9f;
        const float Ceiling = 1f;        // full scale: music on its own passes through untouched

        public Effects()
        {
            double w0 = 2 * Math.PI * 90 / Fs, cos = Math.Cos(w0), alpha = Math.Sin(w0) / (2 * 0.7071);
            double a0 = 1 + alpha;
            b0 = (1 + cos) / 2 / a0; b1 = -(1 + cos) / a0; b2 = (1 + cos) / 2 / a0;
            a1 = -2 * cos / a0; a2 = (1 - alpha) / a0;
        }

        float HighPass(int c, float x)
        {
            double y = b0 * x + b1 * x1[c] + b2 * x2[c] - a1 * y1[c] - a2 * y2[c];
            x2[c] = x1[c]; x1[c] = x; y2[c] = y1[c]; y1[c] = y;
            return (float)y;
        }

        public void Process(AudioRouter s, float[] app, float[] mic, float[] output, int frames, bool hasMic,
                            out float peak, out float micPeak, out float appPeak, out bool voice)
        {
            float appG = s.Gain, micG = s.MicGain, mainG = s.MainGain;
            float[] eqGains = s.EqGains;
            bool hp = s.HighPass;
            float cut = s.NoiseCut;
            peak = 0; micPeak = 0; appPeak = 0; voice = false;

            for (int f = 0; f < frames; f++)
            {
                int i = f * Ch;
                float mL = 0, mR = 0;
                if (hasMic)
                {
                    mL = mic[i]; mR = mic[i + 1];
                    bool dead = mL == 0 && mR == 0;
                    if (hp) { mL = HighPass(0, mL); mR = HighPass(1, mR); }
                    mL = mR = noise.Process((mL + mR) * 0.5f, cut, dead);

                    float a = Math.Max(Math.Abs(mL), Math.Abs(mR));
                    env += (a - env) * (a > env ? EnvAttack : EnvRelease);
                    if (env > TalkLevel) hold = HoldFrames; else if (hold > 0) hold--;
                    bool talking = hold > 0;
                    if (talking) voice = true;

                    mL *= micG; mR *= micG;
                    micLimiter.Process(ref mL, ref mR);
                    float ma = Math.Max(Math.Abs(mL), Math.Abs(mR));
                    if (ma > micPeak) micPeak = ma;
                }

                float ag = appG; // the app goes straight through: only its fader and the equaliser touch it
                eq.Glide(eqGains);
                float aL = eq.Run(0, app[i]) * ag, aR = eq.Run(1, app[i + 1]) * ag;
                float aa = Math.Max(Math.Abs(aL), Math.Abs(aR));
                if (aa > appPeak) appPeak = aa;
                float L = (aL + mL) * mainG, R = (aR + mR) * mainG; // before the limiter, so turning it up never distorts

                mainLimiter.Process(ref L, ref R);
                if (L > 1f) L = 1f; else if (L < -1f) L = -1f;
                if (R > 1f) R = 1f; else if (R < -1f) R = -1f;

                output[i] = L; output[i + 1] = R;
                float op = Math.Max(Math.Abs(L), Math.Abs(R));
                if (op > peak) peak = op;
            }
        }
    }
}
