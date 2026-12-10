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
        const double k_HeadsetRetrySeconds = 3.0, k_HeadsetWaitSeconds = 180.0;

        static double s_ReadySince = -1;
        static double s_WaitingSince = -1, s_NextRetry;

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

        /// <summary>VR is running and scripts are about to reload: start it again afterwards, however it was started.</summary>
        internal static void ResumeAfterReload() => SessionState.SetBool(k_AutoStartKey, true);

        /// <summary>Called on a deliberate user Stop so reloads don't bring VR back.</summary>
        internal static void CancelAutoStart()
        {
            SessionState.SetBool(k_AutoStartKey, false);
            EditorApplication.update -= WaitThenStart;
        }

        static void Arm()
        {
            s_ReadySince = -1;
            s_WaitingSince = -1;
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

            if (s_WaitingSince >= 0 && now < s_NextRetry) return;

            VREditorSession.Start(quietIfNoHeadset: true);
            if (VREditorSession.IsRunning)
            {
                if (s_WaitingSince >= 0) VRLog.Info("Headset connected");
                EditorApplication.update -= WaitThenStart;
                return;
            }
            if (VREditorSession.LastStartWaitingForHeadset)
            {
                // SteamVR is up but the headset isn't connected yet (e.g. a wireless headset still
                // pairing after SteamVR started): keep trying quietly for a while.
                if (s_WaitingSince < 0)
                {
                    s_WaitingSince = now;
                    VRLog.Warn("Waiting for the headset to connect to SteamVR; VR starts as soon as it does");
                }
                if (now - s_WaitingSince < k_HeadsetWaitSeconds)
                {
                    s_NextRetry = now + k_HeadsetRetrySeconds;
                    return;
                }
                EditorApplication.update -= WaitThenStart;
                SessionState.SetBool(k_AutoStartKey, false);
                VRLog.Error($"No headset connected to SteamVR after {k_HeadsetWaitSeconds:F0} s. Connect it, then use VR Editor/Start");
                return;
            }
            EditorApplication.update -= WaitThenStart;
            // Don't retry on every reload; the reason is already logged by Start().
            SessionState.SetBool(k_AutoStartKey, false);
            VRLog.Error("Automatic VR start failed; fix the error above and use VR Editor/Start");
        }
    }
}
