// Stops you hearing an app by moving it to an output you don't listen to
// (the same thing as Windows Settings > Sound > Volume mixer > app > Output device).
// The app is still captured and sent to the virtual mic, because capture works on any output.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace AppAudioToMic
{
    #region Interop

    // Windows' per-app output device setting (undocumented; used by the Settings app). Windows 10 21H2 and later.
    [Guid("ab3d4648-e242-459f-b02f-541c70306324"), InterfaceType(ComInterfaceType.InterfaceIsIInspectable)]
    interface IAudioPolicyConfigFactory
    {
        int __add_CtxVolumeChange();
        int __remove_CtxVolumeChanged();
        int __add_RingerVibrateStateChanged();
        int __remove_RingerVibrateStateChange();
        int __SetVolumeGroupGainForId();
        int __GetVolumeGroupGainForId();
        int __GetActiveVolumeGroupForEndpointId();
        int __GetVolumeGroupsForEndpoint();
        int __GetCurrentVolumeContext();
        int __SetVolumeGroupMuteForId();
        int __GetVolumeGroupMuteForId();
        int __SetRingerVibrateState();
        int __GetRingerVibrateState();
        int __SetPreferredChatApplication();
        int __ResetPreferredChatApplication();
        int __GetPreferredChatApplication();
        int __GetCurrentChatApplications();
        int __add_ChatContextChanged();
        int __remove_ChatContextChanged();
        [PreserveSig] int SetPersistedDefaultAudioEndpoint(int processId, int flow, int role, IntPtr deviceId);
        [PreserveSig] int GetPersistedDefaultAudioEndpoint(int processId, int flow, int role, out IntPtr deviceId);
        [PreserveSig] int ClearAllPersistedApplicationDefaultEndpoints();
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionManager2
    {
        void GetAudioSessionControl(IntPtr sessionGuid, int flags, out IntPtr control);
        void GetSimpleAudioVolume(IntPtr sessionGuid, int flags, out IntPtr volume);
        void GetSessionEnumerator(out IAudioSessionEnumerator sessions);
        void RegisterSessionNotification(IntPtr n);
        void UnregisterSessionNotification(IntPtr n);
        void RegisterDuckNotification([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr n);
        void UnregisterDuckNotification(IntPtr n);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionEnumerator
    {
        void GetCount(out int count);
        void GetSession(int index, out IAudioSessionControl2 session);
    }

    [ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionControl2
    {
        void GetState(out int state);
        void GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string name);
        void SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr ctx);
        void GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string path);
        void SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string path, IntPtr ctx);
        void GetGroupingParam(out Guid g);
        void SetGroupingParam(ref Guid g, IntPtr ctx);
        void RegisterAudioSessionNotification(IntPtr n);
        void UnregisterAudioSessionNotification(IntPtr n);
        void GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
        void GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
        void GetProcessId(out int pid);
        [PreserveSig] int IsSystemSoundsSession();
        void SetDuckingPreference(bool optOut);
    }

    #endregion

    public static class AppBlocker
    {
        const string DeviceInterfacePrefix = @"\\?\SWD#MMDEVAPI#";
        const string RenderInterfaceSuffix = "#{e6327cad-dcec-4949-ae8a-991e976a79d2}";
        static readonly Guid IID_IAudioSessionManager2 = new Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");

        [DllImport("combase.dll", PreserveSig = true)]
        static extern int RoGetActivationFactory(IntPtr classId, ref Guid iid, [MarshalAs(UnmanagedType.IInspectable)] out object factory);
        [DllImport("combase.dll", CharSet = CharSet.Unicode)]
        static extern int WindowsCreateString(string s, int length, out IntPtr hstring);
        [DllImport("combase.dll")]
        static extern int WindowsDeleteString(IntPtr hstring);

        static IAudioPolicyConfigFactory factory;

        /// <summary>The output Windows has saved for this process, or null for "Default".</summary>
        public static string GetSavedOutput(int pid)
        {
            IntPtr hs;
            int hr = Factory.GetPersistedDefaultAudioEndpoint(pid, 0, 1, out hs);
            if (hr < 0 || hs == IntPtr.Zero) return null;
            int len;
            IntPtr buf = WindowsGetStringRawBuffer(hs, out len);
            string s = Marshal.PtrToStringUni(buf, len);
            WindowsDeleteString(hs);
            return s;
        }

        [DllImport("combase.dll")]
        static extern IntPtr WindowsGetStringRawBuffer(IntPtr hstring, out int length);

        static IAudioPolicyConfigFactory Factory
        {
            get
            {
                if (factory != null) return factory;
                IntPtr name;
                const string cls = "Windows.Media.Internal.AudioPolicyConfig";
                WindowsCreateString(cls, cls.Length, out name);
                try
                {
                    Guid iid = typeof(IAudioPolicyConfigFactory).GUID;
                    object f;
                    int hr = RoGetActivationFactory(name, ref iid, out f);
                    if (hr < 0) Marshal.ThrowExceptionForHR(hr);
                    factory = (IAudioPolicyConfigFactory)f;
                    return factory;
                }
                finally { WindowsDeleteString(name); }
            }
        }

        /// <summary>
        /// Sets which output the app (and its child processes) plays on. Pass null to put it back on the Windows default.
        /// Returns false if Windows refused.
        /// </summary>
        public static bool MoveApp(int rootPid, string appPath, string deviceId)
        {
            IntPtr hs = IntPtr.Zero;
            try
            {
                if (deviceId != null)
                {
                    string full = DeviceInterfacePrefix + deviceId + RenderInterfaceSuffix;
                    WindowsCreateString(full, full.Length, out hs);
                }
                bool ok = false;
                foreach (int pid in Family(rootPid, appPath))
                {
                    // roles: 0 = console, 1 = multimedia (2 = communications is left alone)
                    int hr1 = Factory.SetPersistedDefaultAudioEndpoint(pid, 0 /* render */, 0, hs);
                    int hr2 = Factory.SetPersistedDefaultAudioEndpoint(pid, 0, 1, hs);
                    if (hr1 >= 0 && hr2 >= 0) ok = true;
                }
                return ok;
            }
            catch { return false; }
            finally { if (hs != IntPtr.Zero) WindowsDeleteString(hs); }
        }

        /// <summary>Which of these outputs the app is actually playing sound on right now.</summary>
        public static List<string> DevicesPlaying(int rootPid, string appPath, IEnumerable<string> deviceIds)
        {
            var family = Family(rootPid, appPath);
            var result = new List<string>();
            foreach (var id in deviceIds)
                if (CountSessions(id, family) > 0) result.Add(id);
            return result;
        }

        /// <summary>How many of the app's playing volume-mixer entries are on this device.</summary>
        public static int CountSessions(string deviceId, int rootPid, string appPath)
        {
            return CountSessions(deviceId, Family(rootPid, appPath));
        }

        static int CountSessions(string deviceId, HashSet<int> family)
        {
            int matched = 0;
            IMMDeviceEnumerator enumerator = null;
            IMMDevice dev = null;
            IAudioSessionManager2 mgr = null;
            IAudioSessionEnumerator sessions = null;
            try
            {
                enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                enumerator.GetDevice(deviceId, out dev);
                Guid iid = IID_IAudioSessionManager2;
                object o;
                dev.Activate(ref iid, 0x17, IntPtr.Zero, out o);
                mgr = (IAudioSessionManager2)o;
                mgr.GetSessionEnumerator(out sessions);
                int count;
                sessions.GetCount(out count);
                for (int i = 0; i < count; i++)
                {
                    IAudioSessionControl2 s;
                    sessions.GetSession(i, out s);
                    try
                    {
                        int pid, state;
                        s.GetProcessId(out pid);
                        s.GetState(out state);
                        if (state == 1 /* active */ && family.Contains(pid)) matched++;
                    }
                    catch { }
                    finally { Marshal.ReleaseComObject(s); }
                }
            }
            catch { }
            finally
            {
                foreach (object c in new object[] { sessions, mgr, dev, enumerator })
                    if (c != null) try { Marshal.ReleaseComObject(c); } catch { }
            }
            return matched;
        }

        // ---------- process helpers ----------

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct PROCESSENTRY32
        {
            public int dwSize, cntUsage, th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public int th32ModuleID, cntThreads, th32ParentProcessID, pcPriClassBase, dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr CreateToolhelp32Snapshot(int flags, int pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32FirstW(IntPtr snap, ref PROCESSENTRY32 e);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32NextW(IntPtr snap, ref PROCESSENTRY32 e);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(int access, bool inherit, int pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder name, ref int size);

        /// <summary>The process, its descendants, and any other process run from the same program file.</summary>
        static HashSet<int> Family(int rootPid, string appPath)
        {
            var children = new Dictionary<int, List<int>>();
            var all = new List<int>();
            IntPtr snap = CreateToolhelp32Snapshot(0x2 /* TH32CS_SNAPPROCESS */, 0);
            if (snap != new IntPtr(-1))
            {
                try
                {
                    var e = new PROCESSENTRY32 { dwSize = Marshal.SizeOf(typeof(PROCESSENTRY32)) };
                    for (bool ok = Process32FirstW(snap, ref e); ok; ok = Process32NextW(snap, ref e))
                    {
                        all.Add(e.th32ProcessID);
                        List<int> l;
                        if (!children.TryGetValue(e.th32ParentProcessID, out l)) children[e.th32ParentProcessID] = l = new List<int>();
                        if (e.th32ProcessID != e.th32ParentProcessID) l.Add(e.th32ProcessID);
                    }
                }
                finally { CloseHandle(snap); }
            }

            var result = new HashSet<int>();
            if (rootPid > 0)
            {
                result.Add(rootPid);
                var stack = new Stack<int>();
                stack.Push(rootPid);
                while (stack.Count > 0)
                {
                    List<int> l;
                    if (children.TryGetValue(stack.Pop(), out l))
                        foreach (var c in l) if (result.Add(c)) stack.Push(c);
                }
            }
            if (appPath != null)
                foreach (int pid in all)
                    if (!result.Contains(pid) && string.Equals(ProcessPath(pid), appPath, StringComparison.OrdinalIgnoreCase))
                        result.Add(pid);
            return result;
        }

        static string ProcessPath(int pid)
        {
            IntPtr h = OpenProcess(0x1000, false, pid);
            if (h == IntPtr.Zero) return null;
            try
            {
                var sb = new StringBuilder(1024);
                int size = sb.Capacity;
                return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString() : null;
            }
            finally { CloseHandle(h); }
        }
    }
}
