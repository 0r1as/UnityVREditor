using System;
using System.Reflection;
using System.Runtime.InteropServices;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using Valve.VR;

namespace MystaCloud.VREditor
{
    /// <summary>
    /// Owns one Edit Mode VR session: OpenVR init/shutdown, the hidden camera rig and the
    /// per-frame tick that renders both eyes and asks the native plugin to submit them.
    /// </summary>
    [InitializeOnLoad]
    static class VREditorSession
    {
        // Unity renders RenderTextures bottom-up on Vulkan; OpenVR expects top-down.
        const bool k_FlipY = true;
        const double k_StatsIntervalSeconds = 2.0;
        const double k_RateIntervalSeconds = 10.0;

        const string k_PrefInteractionMode = "InteractionMode";
        const string k_PrefIdleTime = "ApplicationIdleTime";
        const string k_PrefSavedMode = "MystaCloud.VREditor.SavedInteractionMode";
        const string k_PrefSavedIdle = "MystaCloud.VREditor.SavedApplicationIdleTime";
        const int k_InteractionModeNoThrottling = 1;

        static CVRSystem s_System;
        static VRCameraRig s_Rig;
        static VRInput s_Input;
        static VRLocomotion s_Locomotion;
        static VRVisuals s_Visuals;
        static VRPicking s_Picking;
        static VRManipulator s_Manipulator;
        static VRMap s_Map;
        static VRPanelManager s_Panels;
        static readonly bool[] s_HandFree = new bool[2], s_HandBusy = new bool[2];
        static CommandBuffer s_SubmitCmd;
        static readonly TrackedDevicePose_t[] s_Poses = new TrackedDevicePose_t[OpenVR.k_unMaxTrackedDeviceCount];
        static ulong s_LastVsyncFrame = ulong.MaxValue;
        static float s_DisplayFrequency = 90f;
        static float s_VsyncToPhotons;
        static double s_NextStatsTime;
        static VREditorNative.Stats s_LastStats;
        static bool s_WarnedTracking;
        static double s_RateSince;
        static int s_RateTicks;
        static int s_RateFrames;
        static float s_RateMaxWaitMs;
        static double s_RateGapSumMs, s_RateGapMaxMs, s_RateWorkSumMs, s_RateWorkMaxMs;
        static double s_LastRenderTickTime;
        static HmdMatrix34_t s_RenderPose;
        static bool s_HaveRenderPose;

        public static bool IsRunning => s_System != null;

        static VREditorSession()
        {
            // Anything left from the previous domain (e.g. a failed Stop) is unreachable now: clean it up.
            VRCameraRig.DestroyOrphans();
            RestoreThrottling();

            AssemblyReloadEvents.beforeAssemblyReload += () => Stop("domain reload");
            EditorApplication.quitting += () => Stop("editor quitting");
            EditorApplication.playModeStateChanged += s =>
            {
                if (s == PlayModeStateChange.ExitingEditMode) Stop("entering Play Mode");
            };
            // VR keeps running across scene changes (the rig and panels are HideAndDontSave, outside any scene).
            EditorSceneManager.sceneClosing += (scene, removing) => s_Manipulator?.Release(); // finish a grab's undo step first
            EditorSceneManager.sceneOpened += (scene, mode) => OnScenesChanged();
            EditorSceneManager.newSceneCreated += (scene, setup, mode) => OnScenesChanged();
            EditorSceneManager.activeSceneChangedInEditMode += (from, to) => OnScenesChanged();
        }

        static void OnScenesChanged()
        {
            if (!IsRunning) return;
            s_Manipulator?.Release();
            s_Picking?.Invalidate();
            s_Map?.InvalidateFit();
        }

        public static void Start()
        {
            if (IsRunning) { VRLog.Info("Already running"); return; }
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                VRLog.Error("VR Editor only runs in Edit Mode; exit Play Mode first");
                return;
            }
            if (Application.platform != RuntimePlatform.LinuxEditor)
            {
                VRLog.Error("VR Editor only supports the Linux editor for now; Windows isn't supported yet");
                return;
            }
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Vulkan)
            {
                VRLog.Error($"Graphics API is {SystemInfo.graphicsDeviceType}; VR Editor requires Vulkan (Project Settings > Player > Graphics APIs)");
                return;
            }

            if (!OpenVR.IsRuntimeInstalled())
            {
                VRLog.Error("OpenVR runtime (SteamVR) is not installed");
                return;
            }
            if (!OpenVR.IsHmdPresent())
                VRLog.Warn("OpenVR reports no HMD present; trying to initialise anyway");

            var err = EVRInitError.None;
            var system = OpenVR.Init(ref err, EVRApplicationType.VRApplication_Scene);
            if (err != EVRInitError.None || system == null)
            {
                VRLog.Error($"OpenVR init failed: {err} ({OpenVR.GetStringForHmdError(err)})");
                return;
            }
            if (OpenVR.Compositor == null)
            {
                VRLog.Error("OpenVR initialised but IVRCompositor is unavailable");
                OpenVR.Shutdown();
                return;
            }
            // Must precede the first PollNextEvent. Failure only disables the controls.
            var input = VRInput.Create();

            VREditorNative.Result nativeResult;
            try
            {
                nativeResult = (VREditorNative.Result)VREditorNative.VRE_Init();
            }
            catch (Exception e) when (e is DllNotFoundException || e is EntryPointNotFoundException)
            {
                VRLog.Error($"Native plugin libvreditor.so not loaded ({e.Message}). Run Native/build.sh and restart Unity.");
                OpenVR.Shutdown();
                return;
            }
            if (nativeResult == VREditorNative.Result.NoIntercept)
            {
                VRLog.Info("Native plugin was not preloaded, so no Vulkan extensions were added. Unity 6 already enables the ones SteamVR needs, so this is usually fine; if Submit fails, restart Unity.");
            }
            else if (nativeResult != VREditorNative.Result.Ok)
            {
                VRLog.Error($"Native init failed: {nativeResult} (see previous [VREditor] native log line)");
                OpenVR.Shutdown();
                return;
            }

            var rig = VRCameraRig.Create(system);
            if (rig == null)
            {
                VREditorNative.VRE_Shutdown();
                OpenVR.Shutdown();
                return;
            }

            s_System = system;
            s_Rig = rig;
            s_Input = input;
            s_Picking = new VRPicking();
            s_Manipulator = new VRManipulator(s_Picking);
            s_Locomotion = new VRLocomotion(s_Picking, s_Manipulator.IsHeld);
            s_Map = new VRMap(s_Picking);
            s_Panels = new VRPanelManager(s_Picking);
            s_Visuals = new VRVisuals();
            ReadDisplayTiming();
            VREditorNative.VRE_SetEyeTextures(rig.LeftTexture.GetNativeTexturePtr(), rig.RightTexture.GetNativeTexturePtr(), k_FlipY ? 1 : 0);

            int eventBase = VREditorNative.VRE_GetEventBase();
            IntPtr renderFunc = VREditorNative.VRE_GetRenderEventFunc();
            s_SubmitCmd = new CommandBuffer { name = "VREditor Submit" };
            s_SubmitCmd.IssuePluginEvent(renderFunc, eventBase + VREditorNative.EventPrepare);
            s_SubmitCmd.IssuePluginEvent(renderFunc, eventBase + VREditorNative.EventSubmit);

            s_LastVsyncFrame = ulong.MaxValue;
            s_LastStats = default;
            s_NextStatsTime = EditorApplication.timeSinceStartup + k_StatsIntervalSeconds;
            s_WarnedTracking = false;
            s_RateSince = EditorApplication.timeSinceStartup;
            s_RateTicks = 0;
            s_RateFrames = 0;
            s_RateMaxWaitMs = 0f;
            s_RateGapSumMs = s_RateGapMaxMs = s_RateWorkSumMs = s_RateWorkMaxMs = 0;
            s_LastRenderTickTime = 0;
            s_HaveRenderPose = false;

            DisableThrottling();
            EditorApplication.update += Tick;
            VRLog.Info($"Started ({s_DisplayFrequency:F0} Hz HMD). Put on the headset.");
        }

        public static void Stop(string reason = "user request")
        {
            if (!IsRunning) return;
            VRLog.Info($"Stopping: {reason}");

            EditorApplication.update -= Tick;

            // Finish a grab in progress, so its undo step is complete.
            try { s_Manipulator?.Dispose(); }
            catch (Exception e) { VRLog.Error($"Ending the current grab failed: {e.Message}"); }
            s_Manipulator = null;
            try { s_Panels?.Dispose(); }
            catch (Exception e) { VRLog.Error($"Closing panels failed: {e.Message}"); }
            s_Panels = null;
            s_Map?.Dispose();
            s_Map = null;
            s_Picking?.Dispose();
            s_Picking = null;

            // Order matters: stop render-thread submits, shut down OpenVR (it may reference our
            // images until then), and only then destroy the textures.
            try { VREditorNative.VRE_Shutdown(); }
            catch (Exception e) { VRLog.Error($"Native shutdown failed: {e.Message}"); }

            try { OpenVR.Shutdown(); }
            catch (Exception e) { VRLog.Error($"OpenVR shutdown failed: {e.Message}"); }
            s_System = null;

            s_SubmitCmd?.Release();
            s_SubmitCmd = null;
            s_Visuals?.Destroy();
            s_Visuals = null;
            s_Locomotion = null;
            s_Input = null;
            s_Rig?.Destroy();
            s_Rig = null;

            RestoreThrottling();
        }

        static void Tick()
        {
            if (!IsRunning) return;

            PumpEvents();
            if (!IsRunning) return; // VREvent_Quit

            // Render at most once per HMD vsync. Pacing comes from WaitGetPoses on the render thread.
            float sinceVsync = 0f;
            ulong frame = 0;
            bool haveVsync = s_System.GetTimeSinceLastVsync(ref sinceVsync, ref frame);
            if (haveVsync && frame == s_LastVsyncFrame) return;
            s_LastVsyncFrame = frame;

            double tickStart = EditorApplication.timeSinceStartup;
            float dt = s_LastRenderTickTime > 0 ? Mathf.Min(0.1f, (float)(tickStart - s_LastRenderTickTime)) : 0f;
            if (s_LastRenderTickTime > 0)
            {
                double gapMs = (tickStart - s_LastRenderTickTime) * 1000.0;
                s_RateGapSumMs += gapMs;
                s_RateGapMaxMs = Math.Max(s_RateGapMaxMs, gapMs);
            }
            s_LastRenderTickTime = tickStart;

            float frameDuration = 1f / s_DisplayFrequency;
            float predict = haveVsync ? Mathf.Max(0f, frameDuration - sinceVsync) + s_VsyncToPhotons : frameDuration + s_VsyncToPhotons;
            s_System.GetDeviceToAbsoluteTrackingPose(ETrackingUniverseOrigin.TrackingUniverseStanding, predict, s_Poses);

            var hmd = s_Poses[OpenVR.k_unTrackedDeviceIndex_Hmd];
            if (hmd.bPoseIsValid)
            {
                s_Rig.SetHeadPose(hmd);
                s_RenderPose = hmd.mDeviceToAbsoluteTracking;
                s_HaveRenderPose = true;
                s_WarnedTracking = false;
            }
            else if (!s_WarnedTracking)
            {
                VRLog.Warn($"HMD pose not valid (tracking result {hmd.eTrackingResult}); holding last pose");
                s_WarnedTracking = true;
            }

            if (!s_HaveRenderPose) return; // nothing sensible to show before the first valid pose

            s_Input.Update(predict);
            // Input order: panels, map, locomotion, manipulator; each skips hands an earlier one is using.
            s_HandFree[0] = !s_Manipulator.Holding && !s_Manipulator.Nudging;
            s_HandFree[1] = !s_Manipulator.Holding && !s_Manipulator.Nudging && !s_Locomotion.Aiming;
            s_Panels.Update(dt, s_Input, s_Rig, s_HandFree, s_Map.MenuPose);
            bool leftOnPanel = s_Panels.UsesHand(Hand.Left), rightOnPanel = s_Panels.UsesHand(Hand.Right);
            s_Map.Update(dt, s_Input, s_Rig, s_HandFree[1] && !rightOnPanel);   // may teleport
            s_Locomotion.Update(dt, s_Input, s_Rig, s_Manipulator.UsesStick(s_Input, Hand.Left) || leftOnPanel,
                s_Manipulator.UsesStick(s_Input, Hand.Right) || s_Map.UsesRightHand || rightOnPanel);
            s_HandBusy[0] = leftOnPanel;
            s_HandBusy[1] = s_Locomotion.Aiming || s_Map.UsesRightHand || rightOnPanel;   // moves the rig
            s_Manipulator.Update(dt, s_Input, s_Rig, s_HandBusy);   // after, so held objects move with the user
            s_Rig.UpdateCameras(s_System);
            s_Visuals.Draw(s_Rig, s_Input, s_Locomotion, s_Manipulator, s_Picking, s_Map, s_Panels);
            s_Rig.Render();
            // Exactly one pose per queued SUBMIT event, so the native side can pair them in order.
            VREditorNative.VRE_QueueFramePose(ref s_RenderPose);
            Graphics.ExecuteCommandBuffer(s_SubmitCmd);
            s_RateTicks++;
            double workMs = (EditorApplication.timeSinceStartup - tickStart) * 1000.0;
            s_RateWorkSumMs += workMs;
            s_RateWorkMaxMs = Math.Max(s_RateWorkMaxMs, workMs);

            EditorApplication.QueuePlayerLoopUpdate();
            ReportStats();
        }

        static void PumpEvents()
        {
            var ev = new VREvent_t();
            uint size = (uint)Marshal.SizeOf(typeof(VREvent_t));
            while (s_System != null && s_System.PollNextEvent(ref ev, size))
            {
                switch ((EVREventType)ev.eventType)
                {
                    case EVREventType.VREvent_Quit:
                        s_System.AcknowledgeQuit_Exiting();
                        VREditorLauncher.CancelAutoStart();
                        Stop("SteamVR is quitting");
                        return;
                }
            }
        }

        static void ReadDisplayTiming()
        {
            var perr = ETrackedPropertyError.TrackedProp_Success;
            float hz = s_System.GetFloatTrackedDeviceProperty(OpenVR.k_unTrackedDeviceIndex_Hmd, ETrackedDeviceProperty.Prop_DisplayFrequency_Float, ref perr);
            if (perr == ETrackedPropertyError.TrackedProp_Success && hz > 1f) s_DisplayFrequency = hz;
            else VRLog.Warn($"Could not read HMD display frequency ({perr}); assuming {s_DisplayFrequency} Hz");

            perr = ETrackedPropertyError.TrackedProp_Success;
            float v2p = s_System.GetFloatTrackedDeviceProperty(OpenVR.k_unTrackedDeviceIndex_Hmd, ETrackedDeviceProperty.Prop_SecondsFromVsyncToPhotons_Float, ref perr);
            s_VsyncToPhotons = perr == ETrackedPropertyError.TrackedProp_Success ? v2p : 0f;
        }

        static void ReportStats()
        {
            if (EditorApplication.timeSinceStartup < s_NextStatsTime) return;
            s_NextStatsTime = EditorApplication.timeSinceStartup + k_StatsIntervalSeconds;

            VREditorNative.VRE_GetStats(out var s);
            if (s.submitErrors > s_LastStats.submitErrors)
            {
                int n = s.submitErrors - s_LastStats.submitErrors;
                VRLog.Error($"IVRCompositor::Submit failed {n}x in the last {k_StatsIntervalSeconds:F0}s: {(EVRCompositorError)s.lastSubmitError}");
            }
            if (s.prepareFailures > s_LastStats.prepareFailures)
            {
                int n = s.prepareFailures - s_LastStats.prepareFailures;
                VRLog.Error($"Could not access eye {s.lastPrepareFailEye} VkImage {n}x (IUnityGraphicsVulkan::AccessTexture failed)");
            }
            if (s.waitErrors > s_LastStats.waitErrors)
            {
                int n = s.waitErrors - s_LastStats.waitErrors;
                VRLog.Error($"IVRCompositor::WaitGetPoses failed {n}x in the last {k_StatsIntervalSeconds:F0}s: {(EVRCompositorError)s.lastWaitError}");
            }
            if (s_LastStats.framesSubmitted == 0 && s.framesSubmitted > 0)
                VRLog.Info("First frame submitted to SteamVR");

            s_RateFrames += s.framesSubmitted - s_LastStats.framesSubmitted;
            s_RateMaxWaitMs = Mathf.Max(s_RateMaxWaitMs, s.maxWaitMs);
            double now = EditorApplication.timeSinceStartup;
            if (now - s_RateSince >= k_RateIntervalSeconds)
            {
                double secs = now - s_RateSince;
                int n = Math.Max(1, s_RateTicks);
                VRLog.Info($"{s_RateTicks / secs:F1} renders/s, {s_RateFrames / secs:F1} frames/s accepted by SteamVR (HMD {s_DisplayFrequency:F0} Hz), " +
                           $"gap between renders avg {s_RateGapSumMs / n:F1} / max {s_RateGapMaxMs:F1} ms, " +
                           $"our work per render avg {s_RateWorkSumMs / n:F1} / max {s_RateWorkMaxMs:F1} ms, " +
                           $"longest WaitGetPoses {s_RateMaxWaitMs:F1} ms, editor focused: {UnityEditorInternal.InternalEditorUtility.isApplicationActive}");
                s_RateSince = now;
                s_RateTicks = 0;
                s_RateGapSumMs = s_RateGapMaxMs = 0;
                s_RateWorkSumMs = s_RateWorkMaxMs = 0;
                s_RateFrames = 0;
                s_RateMaxWaitMs = 0f;
            }
            s_LastStats = s;
        }

        // --- Editor throttling: with the headset on, Unity is unfocused and idles between ticks.

        static void DisableThrottling()
        {
            if (!EditorPrefs.HasKey(k_PrefSavedMode))
            {
                EditorPrefs.SetInt(k_PrefSavedMode, EditorPrefs.GetInt(k_PrefInteractionMode, 0));
                EditorPrefs.SetInt(k_PrefSavedIdle, EditorPrefs.GetInt(k_PrefIdleTime, 4));
            }
            EditorPrefs.SetInt(k_PrefInteractionMode, k_InteractionModeNoThrottling);
            EditorPrefs.SetInt(k_PrefIdleTime, 0);
            if (!ApplyInteractionMode())
                VRLog.Warn("Could not apply 'No Throttling' automatically; set Preferences > General > Interaction Mode to No Throttling if the headset view stutters");
        }

        static void RestoreThrottling()
        {
            if (!EditorPrefs.HasKey(k_PrefSavedMode)) return;
            EditorPrefs.SetInt(k_PrefInteractionMode, EditorPrefs.GetInt(k_PrefSavedMode));
            EditorPrefs.SetInt(k_PrefIdleTime, EditorPrefs.GetInt(k_PrefSavedIdle));
            EditorPrefs.DeleteKey(k_PrefSavedMode);
            EditorPrefs.DeleteKey(k_PrefSavedIdle);
            ApplyInteractionMode();
        }

        static bool ApplyInteractionMode()
        {
            var m = typeof(EditorApplication).GetMethod("UpdateInteractionModeSettings",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (m == null || m.GetParameters().Length != 0) return false;
            m.Invoke(null, null);
            return true;
        }
    }
}
