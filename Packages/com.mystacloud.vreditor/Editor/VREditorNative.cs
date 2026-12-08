using System;
using System.Runtime.InteropServices;

namespace MystaCloud.VREditor
{
    /// <summary>Bindings for the native plugin (libvreditor.so / vreditor.dll, Native/src/vreditor.cpp).</summary>
    static class VREditorNative
    {
        const string k_Lib = "vreditor";

        public const int EventPrepare = 0; // offsets from VRE_GetEventBase()
        public const int EventSubmit = 1;

        public enum Result
        {
            Ok = 0,
            NoDevice = 1,   // graphics device not ready, or its API isn't supported
            NoCompositor = 2,
            NoIntercept = 3,
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct Stats
        {
            public int framesSubmitted;
            public int prepareFailures;
            public int submitErrors;
            public int lastSubmitError;     // Valve.VR.EVRCompositorError
            public int lastPrepareFailEye;
            public int loggedImageInfo;
            public int waitErrors;
            public int lastWaitError;       // Valve.VR.EVRCompositorError
            public float maxWaitMs;
            public float submitMsSum;
            public float waitMsSum;
            public int submitTimings;
            public int eventsOnMainThread;
        }

        /// <summary>Must match VRE_GetApiVersion in vreditor.cpp; bump both when the exports change.</summary>
        public const int ApiVersion = 3;

        [DllImport(k_Lib)] static extern int VRE_GetApiVersion();

        /// <summary>
        /// True if the loaded native plugin matches these scripts. Unity loads native plugins once
        /// per editor session, so after a package update the old one stays loaded until a restart.
        /// </summary>
        public static bool CheckLoadedPlugin(out string problem)
        {
            problem = null;
            int version;
            try { version = VRE_GetApiVersion(); }
            catch (EntryPointNotFoundException) { version = 1; } // from before the version check existed
            catch (DllNotFoundException)
            {
                problem = "The VR Editor's native plugin (vreditor) is missing or couldn't load. Reimport the package, then restart Unity.";
                return false;
            }
            if (version == ApiVersion) return true;
            problem = version < ApiVersion
                ? "The VR Editor was updated, but Unity still has the previous version's native plugin loaded (Unity only loads it at startup). Save your work and restart Unity to finish the update."
                : "The VR Editor's native plugin is newer than its scripts. Reimport the package, then restart Unity.";
            return false;
        }

        [DllImport(k_Lib)] public static extern int VRE_Init();
        [DllImport(k_Lib)] public static extern void VRE_SetEyeTextures(IntPtr left, IntPtr right, int flipY);
        [DllImport(k_Lib)] public static extern void VRE_QueueFramePose(ref Valve.VR.HmdMatrix34_t pose);
        [DllImport(k_Lib)] public static extern int VRE_GetEventBase();
        [DllImport(k_Lib)] public static extern IntPtr VRE_GetRenderEventFunc();
        [DllImport(k_Lib)] public static extern void VRE_GetStats(out Stats stats);
        [DllImport(k_Lib)] public static extern void VRE_Shutdown();
        /// <summary>0 while SteamVR's wait for the last frame is still running on the native helper thread (OpenGL).</summary>
        [DllImport(k_Lib)] public static extern int VRE_FrameReady();
        /// <summary>Bracket OpenVR.Init with these, so a SteamVR it launches doesn't inherit Unity's open files (Linux).</summary>
        [DllImport(k_Lib)] public static extern void VRE_BeginChildLaunch();
        [DllImport(k_Lib)] public static extern void VRE_EndChildLaunch();

        // --- Screen capture (Native/src/capture.cpp)

        public enum CaptureState { Unknown = -1, Waiting = 0, Streaming = 1, Ended = 2, Failed = 3 }

        /// <summary>Lines of "source&lt;TAB&gt;title" the VR side can offer (Windows); empty on Linux (the desktop asks).</summary>
        [DllImport(k_Lib)] static extern int VRE_CaptureListSources(byte[] buf, int len);
        /// <summary>Linux: "" (the desktop asks) or "token:..."; Windows: a source from <see cref="CaptureSources"/>.</summary>
        [DllImport(k_Lib)] public static extern int VRE_CaptureStart([MarshalAs(UnmanagedType.LPUTF8Str)] string source);
        [DllImport(k_Lib)] public static extern int VRE_CaptureInfo(int id, out int width, out int height, out ulong serial);
        [DllImport(k_Lib)] public static extern ulong VRE_CaptureCopyFrame(int id, IntPtr dst, int dstBytes, int width, int height, int flipRows);
        [DllImport(k_Lib)] static extern int VRE_CaptureText(int id, int what, byte[] buf, int len);
        [DllImport(k_Lib)] public static extern void VRE_CaptureStop(int id);

        public static string CaptureMessage(int id) => Text((b, n) => VRE_CaptureText(id, 0, b, n));
        public static string CaptureToken(int id) => Text((b, n) => VRE_CaptureText(id, 1, b, n));
        public static string CaptureTitle(int id) => Text((b, n) => VRE_CaptureText(id, 2, b, n));
        public static string CaptureSources() => Text(VRE_CaptureListSources);

        static string Text(Func<byte[], int, int> get)
        {
            int n = get(null, 0);
            if (n <= 0) return "";
            var buf = new byte[n + 1];
            get(buf, buf.Length);
            return System.Text.Encoding.UTF8.GetString(buf, 0, n);
        }

        // --- Virtual gamepad (Native/src/gamepad.cpp)

        [StructLayout(LayoutKind.Sequential)]
        public struct PadState
        {
            public short lx, ly, rx, ry;   // +y = up
            public byte lt, rt;
            public sbyte dpadX, dpadY;     // +y = up
            public uint buttons;           // VRGamepad.Button bits
        }

        /// <summary>1 created, 0 unsupported here (Windows), &lt;0 -errno.</summary>
        [DllImport(k_Lib)] public static extern int VRE_PadCreate();
        [DllImport(k_Lib)] public static extern int VRE_PadSet(ref PadState state);
        [DllImport(k_Lib)] public static extern void VRE_PadDestroy();
    }
}
