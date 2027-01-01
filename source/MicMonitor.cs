// Playback in your headphones. While sending: a copy of the whole output (app + mic), exactly as it goes out.
// While not sending: just your mic, so you can check it first.
// It has its own output stream, so nothing that goes wrong here can interrupt what your friends hear.
using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace AppAudioToMic
{
    class MicMonitor
    {
        const int Ch = AudioRouter.Channels;
        const int TargetFrames = AudioRouter.SampleRate * 20 / 1000; // short, so your voice doesn't echo much

        readonly AudioRouter settings; // same mic volume, noise filter and main volume as your friends get
        Thread thread;
        volatile bool stopRequested;

        public string MicId { get; private set; }
        public string OutputId { get; private set; }
        public volatile string LastError;
        public volatile int Gaps;      // times the mic sound ran dry (for testing)
        public volatile float Heard;   // loudest mic level before volume and filtering (for testing)
        public bool IsRunning { get { return thread != null && thread.IsAlive; } }

        public MicMonitor(AudioRouter settings) { this.settings = settings; }

        /// <param name="micId">The mic to play, or null to play the whole output that is being sent.</param>
        public void Start(string micId, string outputId)
        {
            Stop();
            MicId = micId; OutputId = outputId;
            LastError = null; Gaps = 0; Heard = 0;
            stopRequested = false;
            thread = new Thread(() => Run(micId, outputId)) { IsBackground = true, Priority = ThreadPriority.AboveNormal };
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
        }

        public void Stop()
        {
            stopRequested = true;
            if (thread != null) thread.Join(2000);
            thread = null;
        }

        void Run(string micId, string outputId)
        {
            AudioRouter.AppCapture mic = null;
            IMMDeviceEnumerator enumerator = null;
            IMMDevice device = null;
            IAudioClient client = null;
            IAudioRenderClient render = null;
            IntPtr boost = AudioPriority.Begin();
            try
            {
                object o;
                enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                enumerator.GetDevice(outputId, out device);
                Guid iid = AudioRouter.IID_IAudioClient;
                device.Activate(ref iid, AudioRouter.CLSCTX_ALL, IntPtr.Zero, out o);
                client = (IAudioClient)o;
                client.Initialize(0, AudioRouter.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AudioRouter.AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY,
                    1000000 /* 100 ms */, 0, AudioRouter.Format, IntPtr.Zero);
                uint bufferFrames;
                client.GetBufferSize(out bufferFrames);
                Guid rid = AudioRouter.IID_IAudioRenderClient;
                client.GetService(ref rid, out o);
                render = (IAudioRenderClient)o;
                bool whole = micId == null;
                if (whole) settings.Copy.Listen(true); else mic = AudioRouter.AppCapture.OpenDevice(micId);
                client.Start();

                var fifo = new SampleFifo();
                var reader = whole ? new JitterReader(40, 200, 60) : new JitterReader(15, 70, 25);
                var fx = new Effects();
                float[] scratch = new float[AudioRouter.SampleRate * Ch];
                float[] silence = new float[bufferFrames * Ch], voice = new float[bufferFrames * Ch], output = new float[bufferFrames * Ch];

                while (!stopRequested)
                {
                    if (whole) { settings.Copy.Ready.WaitOne(5); settings.Copy.Drain(fifo, scratch); }
                    else { mic.Event.WaitOne(5); mic.Drain(fifo, ref scratch); }

                    uint padding;
                    client.GetCurrentPadding(out padding);
                    int frames = Math.Min(TargetFrames - (int)padding, (int)(bufferFrames - padding));
                    if (frames <= 0) continue;

                    reader.Read(fifo, voice, frames);
                    for (int i = 0; i < frames * Ch; i++) if (Math.Abs(voice[i]) > Heard) Heard = Math.Abs(voice[i]);
                    if (whole) Array.Copy(voice, output, frames * Ch); // already finished: play it as it is
                    else
                    {
                        float peak, micPeak, appPeak; bool talking;
                        fx.Process(settings, silence, voice, output, frames, true, out peak, out micPeak, out appPeak, out talking);
                    }

                    IntPtr dst;
                    render.GetBuffer((uint)frames, out dst);
                    Marshal.Copy(output, 0, dst, frames * Ch);
                    render.ReleaseBuffer((uint)frames, 0);
                    Gaps = reader.RanDry;
                }
            }
            catch (Exception ex) { LastError = ex.Message; }
            finally
            {
                AudioPriority.End(boost);
                if (mic != null) mic.Dispose(); else settings.Copy.Listen(false);
                try { if (client != null) client.Stop(); } catch { }
                foreach (object c in new object[] { render, client, device, enumerator })
                    if (c != null) try { Marshal.ReleaseComObject(c); } catch { }
            }
        }
    }
}
