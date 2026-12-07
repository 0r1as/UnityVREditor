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
    }
}
