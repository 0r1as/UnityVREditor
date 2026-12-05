using System;
using System.Runtime.InteropServices;

namespace MystaCloud.VREditor
{
    /// <summary>Bindings for libvreditor.so (Native/src/vreditor.cpp).</summary>
    static class VREditorNative
    {
        const string k_Lib = "vreditor";

        public const int EventPrepare = 0; // offsets from VRE_GetEventBase()
        public const int EventSubmit = 1;

        public enum Result
        {
            Ok = 0,
            NoVulkan = 1,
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
        }

        [DllImport(k_Lib)] public static extern int VRE_Init();
        [DllImport(k_Lib)] public static extern void VRE_SetEyeTextures(IntPtr left, IntPtr right, int flipY);
        [DllImport(k_Lib)] public static extern void VRE_QueueFramePose(ref Valve.VR.HmdMatrix34_t pose);
        [DllImport(k_Lib)] public static extern int VRE_GetEventBase();
        [DllImport(k_Lib)] public static extern IntPtr VRE_GetRenderEventFunc();
        [DllImport(k_Lib)] public static extern void VRE_GetStats(out Stats stats);
        [DllImport(k_Lib)] public static extern void VRE_Shutdown();
    }
}
