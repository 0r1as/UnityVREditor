using System;
using System.Collections;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace MystaCloud.VREditor
{
    /// <summary>
    /// The VR menu's Play button. A VR game (an XR plug-in enabled for Standalone) gets the headset: the VR
    /// Editor lets go of SteamVR and the game's own XR takes over ("vr"). Where that XR can't run (Unity's OpenXR
    /// plug-in has no Linux editor version) the VR Editor runs the game in VR itself ("vrgame", see VRGameXR).
    /// Anything else is a flat game ("flat"): VR restarts in Play Mode as a dark room with the Game view on a big
    /// screen, and the controllers act as a gamepad. Leaving Play Mode brings the VR Editor back where you were.
    /// State lives in SessionState, since entering Play Mode usually reloads every script.
    /// </summary>
    [InitializeOnLoad]
    static class VRPlayMode
    {
        const string k_Mode = "MystaCloud.VREditor.PlayMode";      // "", "flat", "vr" or "vrgame"
        const string k_RigPose = "MystaCloud.VREditor.PlayRigPose"; // rig root before Play, to come back to
        const string k_StartXR = "MystaCloud.VREditor.PlayStartsXR";  // we start (and stop) the game's XR ourselves

        [Serializable] struct Pose { public Vector3 position; public Quaternion rotation; }

        static string Mode
        {
            get => SessionState.GetString(k_Mode, "");
            set => SessionState.SetString(k_Mode, value);
        }

        /// <summary>A flat game is playing (or about to) with VR showing it.</summary>
        public static bool Flat => Mode == "flat";

        /// <summary>The VR Editor shows this Play session in VR (flat game, or VR game run by us).</summary>
        static bool Ours => Mode == "flat" || Mode == "vrgame";

        static VRPlayMode()
        {
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
            // Entering Play Mode reloaded the scripts: pick up where Request left off.
            if (Ours && EditorApplication.isPlayingOrWillChangePlaymode) EditorApplication.delayCall += StartInVR;
        }

        public static void Request()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) return;
            bool vr = IsVRGame(out string why, out bool startsItself, out bool runsHere);
            Mode = !vr ? "flat" : runsHere ? "vr" : "vrgame";
            SessionState.SetBool(k_StartXR, vr && runsHere && !startsItself);
            var root = VREditorSession.RigRoot;
            if (root != null)
                SessionState.SetString(k_RigPose, JsonUtility.ToJson(new Pose { position = root.position, rotation = root.rotation }));
            VRLog.Info(!vr ? $"Play: {why}, so it plays on a screen in VR"
                : runsHere ? $"Play: {why}, so the game gets the headset"
                : $"Play: {why}, so the VR Editor runs it in VR through SteamVR");
            // Not from inside the VR frame that clicked Play: entering Play Mode stops the session at once.
            EditorApplication.delayCall += () =>
            {
                if (!EditorApplication.isPlayingOrWillChangePlaymode) EditorApplication.isPlaying = true; // VREditorSession stops on ExitingEditMode
            };
        }

        static void OnPlayModeChanged(PlayModeStateChange change)
        {
            switch (change)
            {
                case PlayModeStateChange.EnteredPlayMode:
                    if (Ours) StartInVR();
                    else if (Mode == "vr" && SessionState.GetBool(k_StartXR, false) && !XR(true))
                    {
                        // Better our own VR than a black headset.
                        VRLog.Warn("Play: the game's XR didn't start, so the VR Editor runs it in VR through SteamVR instead");
                        Mode = "vrgame";
                        SessionState.SetBool(k_StartXR, false);
                        StartInVR();
                    }
                    break;
                case PlayModeStateChange.ExitingPlayMode:
                    if (Mode != "") VREditorSession.Stop("leaving Play Mode");
                    if (Mode == "vr" && SessionState.GetBool(k_StartXR, false)) XR(false);
                    break;
                case PlayModeStateChange.EnteredEditMode:
                    if (Mode == "") break;
                    Mode = "";
                    EditorApplication.delayCall += Resume;
                    break;
            }
        }

        static void StartInVR()
        {
            if (!Ours || !EditorApplication.isPlaying || VREditorSession.IsRunning) return;
            VREditorSession.Start(play: true, vrGame: Mode == "vrgame");
            if (!VREditorSession.IsRunning) VRLog.Error("Couldn't show Play Mode in VR (see above)");
        }

        // Back to editing, at the spot you pressed Play.
        static void Resume()
        {
            if (VREditorSession.IsRunning || EditorApplication.isPlayingOrWillChangePlaymode) return;
            string json = SessionState.GetString(k_RigPose, "");
            SessionState.EraseString(k_RigPose);
            if (!string.IsNullOrEmpty(json))
            {
                var pose = JsonUtility.FromJson<Pose>(json);
                VRCameraRig.StartPose = Matrix4x4.TRS(pose.position, pose.rotation, Vector3.one);
            }
            VREditorSession.Start();
        }

        /// <summary>
        /// Starts or stops XR through XR Plug-in Management (XRGeneralSettings.Instance.Manager), for VR projects
        /// whose "Initialize XR on Startup" is off: the same thing the game would do itself at startup.
        /// </summary>
        static bool XR(bool start)
        {
            try
            {
                var generalType = Type.GetType("UnityEngine.XR.Management.XRGeneralSettings, Unity.XR.Management");
                var general = generalType?.GetProperty("Instance", BindingFlags.Static | BindingFlags.Public)?.GetValue(null);
                var manager = general?.GetType().GetProperty("Manager")?.GetValue(general);
                if (manager == null || manager.Equals(null)) { VRLog.Warn("Play: couldn't find XR Plug-in Management's settings to start XR"); return false; }
                var t = manager.GetType();
                if (start)
                {
                    t.GetMethod("InitializeLoaderSync", Type.EmptyTypes)?.Invoke(manager, null);
                    var loader = t.GetProperty("activeLoader")?.GetValue(manager);
                    if (loader == null || loader.Equals(null)) { VRLog.Error("Play: XR didn't start (no XR plug-in could initialize; see above)"); return false; }
                    t.GetMethod("StartSubsystems", Type.EmptyTypes)?.Invoke(manager, null);
                    VRLog.Info($"Play: started XR ({loader})");
                    return true;
                }
                else
                {
                    var loader = t.GetProperty("activeLoader")?.GetValue(manager);
                    if (loader == null || loader.Equals(null)) return true;
                    t.GetMethod("StopSubsystems", Type.EmptyTypes)?.Invoke(manager, null);
                    t.GetMethod("DeinitializeLoader", Type.EmptyTypes)?.Invoke(manager, null);
                    VRLog.Info("Play: stopped XR");
                    return true;
                }
            }
            catch (Exception e)
            {
                VRLog.Error($"Play: {(start ? "starting" : "stopping")} XR failed: {(e.InnerException ?? e).Message}");
                return false;
            }
        }

        public static bool IsVRGame(out string why) => IsVRGame(out why, out _, out _);

        /// <summary>
        /// A VR game: XR Plug-in Management with an XR plug-in enabled for Standalone (OpenXR, OpenVR, ...); started
        /// on Play by the game or, with "Initialize XR on Startup" off, by us. Read by reflection (package may be absent).
        /// </summary>
        /// <param name="startsItself">"Initialize XR on Startup" is on; if not, Play starts XR for it.</param>
        /// <param name="runsHere">Its XR plug-in can run in this editor; if not, the VR Editor plays the XR runtime.</param>
        public static bool IsVRGame(out string why, out bool startsItself, out bool runsHere)
        {
            startsItself = false;
            runsHere = true;
            why = "no XR Plug-in Management";
            var perTarget = Type.GetType("UnityEditor.XR.Management.XRGeneralSettingsPerBuildTarget, Unity.XR.Management.Editor");
            var forTarget = perTarget?.GetMethod("XRGeneralSettingsForBuildTarget", BindingFlags.Static | BindingFlags.Public, null, new[] { typeof(BuildTargetGroup) }, null);
            if (forTarget == null) return false;
            object settings;
            try { settings = forTarget.Invoke(null, new object[] { BuildTargetGroup.Standalone }); }
            catch (Exception) { return false; }
            if (settings == null || settings.Equals(null)) { why = "XR isn't set up for Standalone"; return false; }

            var init = settings.GetType().GetProperty("InitManagerOnStart")?.GetValue(settings) as bool?;
            var manager = settings.GetType().GetProperty("Manager")?.GetValue(settings) ?? settings.GetType().GetProperty("AssignedSettings")?.GetValue(settings);
            int loaders = 0, openXR = 0;
            if (manager != null && !manager.Equals(null))
            {
                var list = (manager.GetType().GetProperty("activeLoaders")?.GetValue(manager) ?? manager.GetType().GetProperty("loaders")?.GetValue(manager)) as IEnumerable;
                if (list != null)
                    foreach (var loader in list)
                    {
                        loaders++;
                        if (loader != null && loader.GetType().FullName.StartsWith("UnityEngine.XR.OpenXR.")) openXR++;
                    }
            }
            if (loaders == 0) { why = "no XR plug-in is enabled for Standalone"; return false; }
            // Unity's OpenXR package has no Linux editor plug-in (Windows, macOS and Android only).
            if (openXR == loaders && Application.platform == RuntimePlatform.LinuxEditor)
            {
                runsHere = false;
                why = "an OpenXR VR game, but Unity's OpenXR plug-in has no Linux editor version";
                return true;
            }
            startsItself = init == true;
            why = startsItself ? "XR starts on startup for Standalone" : "an XR plug-in is enabled for Standalone (Play starts XR, as \"Initialize XR on Startup\" is off)";
            return true;
        }
    }
}
