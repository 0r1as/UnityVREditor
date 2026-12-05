using System;
using UnityEditor;

namespace MystaCloud.VREditor
{
    /// <summary>
    /// Start VR automatically when the editor opens (handy for scripted restarts). Either:
    ///   Unity -projectPath P -force-vulkan -executeMethod MystaCloud.VREditor.VREditorLauncher.StartVR
    ///   Unity -projectPath P -force-vulkan -vreditor
    /// The session starts once the editor has finished loading/compiling, and is restarted
    /// after domain reloads until the user picks VR Editor/Stop (or the editor quits).
    /// </summary>
    [InitializeOnLoad]
    public static class VREditorLauncher
    {
        public const string CommandLineFlag = "-vreditor";
        const string k_AutoStartKey = "MystaCloud.VREditor.AutoStart";
        const double k_SettleSeconds = 1.0;

        static double s_ReadySince = -1;

        static VREditorLauncher()
        {
            if (Array.IndexOf(Environment.GetCommandLineArgs(), CommandLineFlag) >= 0 && !SessionState.GetBool(k_AutoStartKey + ".Consumed", false))
            {
                SessionState.SetBool(k_AutoStartKey + ".Consumed", true); // only the first domain reads the flag
                SessionState.SetBool(k_AutoStartKey, true);
                VRLog.Info($"{CommandLineFlag} on command line: VR will start when the editor is ready");
            }
            if (SessionState.GetBool(k_AutoStartKey, false)) Arm();
        }

        /// <summary>For -executeMethod.</summary>
        public static void StartVR()
        {
            SessionState.SetBool(k_AutoStartKey, true);
            Arm();
            VRLog.Info("StartVR requested: VR will start when the editor is ready");
        }

        /// <summary>Called on a deliberate user Stop so reloads don't bring VR back.</summary>
        internal static void CancelAutoStart()
        {
            SessionState.SetBool(k_AutoStartKey, false);
            EditorApplication.update -= WaitThenStart;
        }

        static void Arm()
        {
            s_ReadySince = -1;
            EditorApplication.update -= WaitThenStart;
            EditorApplication.update += WaitThenStart;
        }

        // Starting too early would be undone by the startup scene opening (scene-change stops the
        // session) or by a pending script compile, so wait for a short quiet period.
        static void WaitThenStart()
        {
            if (VREditorSession.IsRunning) { EditorApplication.update -= WaitThenStart; return; }

            bool busy = EditorApplication.isCompiling || EditorApplication.isUpdating || EditorApplication.isPlayingOrWillChangePlaymode;
            if (busy) { s_ReadySince = -1; return; }

            double now = EditorApplication.timeSinceStartup;
            if (s_ReadySince < 0) { s_ReadySince = now; return; }
            if (now - s_ReadySince < k_SettleSeconds) return;

            EditorApplication.update -= WaitThenStart;
            VREditorSession.Start();
            if (!VREditorSession.IsRunning)
            {
                // Don't retry on every reload; the reason is already logged by Start().
                SessionState.SetBool(k_AutoStartKey, false);
                VRLog.Error("Automatic VR start failed; fix the error above and use VR Editor/Start");
            }
        }
    }
}
