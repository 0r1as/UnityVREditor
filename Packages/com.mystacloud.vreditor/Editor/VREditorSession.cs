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
        // Where texture rows start at the top (Vulkan, D3D), Unity stores render textures upside down
        // compared to what SteamVR expects; on OpenGL they already match.
        static bool FlipY => SystemInfo.graphicsUVStartsAtTop;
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
        static readonly Action s_RecenterMap = () => s_Map?.Recenter(s_Rig);
        static VRPanelManager s_Panels;
        static VRPlacer s_Placer;
        static VRScenePicker s_ScenePicker;
        static VRPortals s_Portals;
        static VRSceneBrush s_Brush;
        // Play Mode in a flat screen (see VRPlayMode): the Game view in a dark room, controllers as a gamepad.
        static bool s_Play;
        static VRGamepad s_Gamepad;
        static bool s_GameScreenOpen;
        // Play Mode, VR game whose own XR can't run here (VRGameXR): we render it and feed it the headset and controllers.
        static bool s_VRGame;
        static VRGameXR s_GameXR;
        static bool s_GameNoticeShown;
        static float s_StopHold;
        const float k_StopHoldSeconds = 1f;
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
        static double s_RateLogicMs, s_RateRenderMs, s_RateSubmitMs, s_RateNativeSubmitMs, s_RateNativeWaitMs;
        static int s_RateNativeTimings;
        static bool s_LoggedThread;
        static double s_LastRenderTickTime;
        static HmdMatrix34_t s_RenderPose;
        static bool s_HaveRenderPose;

        public static bool IsRunning => s_System != null;

        /// <summary>The camera rig's root (where you are), or null when not running.</summary>
        public static Transform RigRoot => s_Rig?.Root;

        static VREditorSession()
        {
            // Anything left from the previous domain (e.g. a failed Stop) is unreachable now: clean it up.
            VRCameraRig.DestroyOrphans();
            RestoreThrottling();

            AssemblyReloadEvents.beforeAssemblyReload += () =>
            {
                if (IsRunning && !EditorApplication.isPlayingOrWillChangePlaymode) VREditorLauncher.ResumeAfterReload();
                Stop("domain reload");
            };
            EditorApplication.quitting += () => Stop("editor quitting");
            EditorApplication.playModeStateChanged += s =>
            {
                if (s == PlayModeStateChange.ExitingEditMode) Stop("entering Play Mode");
            };
            // VR keeps running across scene changes (the rig and panels are HideAndDontSave, outside any scene).
            EditorSceneManager.sceneClosing += (scene, removing) => { s_Manipulator?.Release(); s_Placer?.Cancel(); s_ScenePicker?.Cancel(); s_Brush?.EndStroke(); }; // finish a grab's undo step first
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

        /// <summary>True if the last Start failed only because SteamVR has no headset connected (yet).</summary>
        public static bool LastStartWaitingForHeadset { get; private set; }

        static bool IsHeadsetNotReady(EVRInitError e) =>
            e == EVRInitError.Driver_WirelessHmdNotConnected || e == EVRInitError.Init_HmdNotFound ||
            e == EVRInitError.Init_HmdNotFoundPresenceFailed || e == EVRInitError.Driver_HmdDisplayNotFound ||
            e == EVRInitError.Driver_HmdUnknown;

        /// <param name="quietIfNoHeadset">Automatic start: if only the headset isn't connected yet, log
        /// nothing and set <see cref="LastStartWaitingForHeadset"/> so the caller can retry.</param>
        /// <param name="play">Play Mode, flat game: show the Game view instead of the editing tools.</param>
        /// <param name="vrGame">With <paramref name="play"/>: a VR game, shown through its own XR rig instead.</param>
        public static void Start(bool quietIfNoHeadset = false, bool play = false, bool vrGame = false)
        {
            LastStartWaitingForHeadset = false;
            if (IsRunning) { VRLog.Info("Already running"); return; }
            if (EditorApplication.isPlayingOrWillChangePlaymode && !play)
            {
                VRLog.Error("VR Editor only runs in Edit Mode; exit Play Mode first (or use Play in the VR menu)");
                return;
            }
            if (Application.platform != RuntimePlatform.LinuxEditor && Application.platform != RuntimePlatform.WindowsEditor)
            {
                VRLog.Error("VR Editor needs the Linux or Windows editor (SteamVR doesn't run on macOS)");
                return;
            }
            if (!VREditorNative.CheckLoadedPlugin(out string pluginProblem))
            {
                VRLog.Error(pluginProblem);
                return;
            }
            var api = SystemInfo.graphicsDeviceType;
            if (api != GraphicsDeviceType.Vulkan && api != GraphicsDeviceType.OpenGLCore
                && api != GraphicsDeviceType.Direct3D11 && api != GraphicsDeviceType.Direct3D12)
            {
                VRLog.Error($"Graphics API {api} isn't supported yet (Direct3D 11 and 12, Vulkan and OpenGL are)");
                return;
            }

            if (!OpenVR.IsRuntimeInstalled())
            {
                VRLog.Error("OpenVR runtime (SteamVR) is not installed");
                return;
            }
            if (!quietIfNoHeadset && !OpenVR.IsHmdPresent())
                VRLog.Warn("OpenVR reports no HMD present; trying to initialise anyway");

            var err = EVRInitError.None;
            // If this launches SteamVR, it must not inherit Unity's project lock file (see native side).
            VREditorNative.VRE_BeginChildLaunch();
            CVRSystem system;
            try { system = OpenVR.Init(ref err, EVRApplicationType.VRApplication_Scene); }
            finally { VREditorNative.VRE_EndChildLaunch(); }
            if (err != EVRInitError.None || system == null)
            {
                if (IsHeadsetNotReady(err))
                {
                    LastStartWaitingForHeadset = true;
                    if (quietIfNoHeadset) return;
                    VRLog.Error($"SteamVR is running but no headset is connected ({err}). Turn the headset on or reconnect it, then use VR Editor/Start.");
                    return;
                }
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
                VRLog.Error($"Native plugin not loaded ({e.Message}). Reimport the VR Scene Editor package and restart Unity.");
                OpenVR.Shutdown();
                return;
            }
            if (nativeResult == VREditorNative.Result.NoIntercept)
            {
                VRLog.Info("Native plugin wasn't loaded at startup yet, so no Vulkan extensions were added. Unity usually enables the ones SteamVR needs already; if the headset stays black, restart Unity once.");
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
            s_Placer = new VRPlacer(s_Picking);
            s_Panels.PlaceRequested += (asset, hand) =>
            {
                // While the prefab brush is on, a prefab picked in the Project panel becomes the brush's.
                if (VRToolSettings.Mode == VRToolMode.PrefabBrush)
                {
                    VRToolSettings.BrushPrefab = asset;
                    VRLog.Info($"Brush prefab: {asset.name}");
                    return;
                }
                s_ScenePicker?.Cancel();
                s_Placer?.Begin(asset, hand, s_Rig);
            };
            s_ScenePicker = new VRScenePicker(s_Picking);
            s_Panels.ScenePickRequested += (request, hand) => { s_Placer?.Cancel(); s_ScenePicker?.Begin(request, hand); };
            s_Portals = new VRPortals();
            VRToolSettings.Mode = VRToolMode.None;
            s_Brush = new VRSceneBrush(s_Picking);
            s_Brush.Message += text => s_Panels?.ShowMessage("Tools", text);
            s_Panels.PortalRequested += hand =>
            {
                if (s_Portals.Armed) { s_Portals.Disarm(); return; }
                if (!s_Portals.Supported) { s_Panels.ShowMessage("Passthrough portal", s_Portals.Problem); return; }
                s_Placer?.Cancel();
                s_ScenePicker?.Cancel();
                s_Portals.Arm(hand);
            };
            s_Panels.PlayRequested += VRPlayMode.Request;
            s_Visuals = new VRVisuals();
            s_Play = play;
            s_GameScreenOpen = false;
            s_StopHold = 0f;
            if (play)
            {
                s_Panels.PlayMode = true;
                s_Input.PlayMode = true;
                rig.SetVoid(true);
                s_VRGame = vrGame;
                s_GameNoticeShown = false;
                if (vrGame) s_GameXR = new VRGameXR();
                else s_Gamepad = new VRGamepad();
            }
            ReadDisplayTiming();
            VREditorNative.VRE_SetEyeTextures(rig.LeftTexture.GetNativeTexturePtr(), rig.RightTexture.GetNativeTexturePtr(), FlipY ? 1 : 0);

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
            s_RateLogicMs = s_RateRenderMs = s_RateSubmitMs = s_RateNativeSubmitMs = s_RateNativeWaitMs = 0;
            s_RateNativeTimings = 0;
            s_LoggedThread = false;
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

            // An object still being placed goes away; a grab in progress finishes, so its undo step is complete.
            try { s_Placer?.Dispose(); }
            catch (Exception e) { VRLog.Error($"Cancelling placement failed: {e.Message}"); }
            s_Placer = null;
            s_ScenePicker = null;
            try { s_Brush?.Dispose(); }
            catch (Exception e) { VRLog.Error($"Ending the brush stroke failed: {e.Message}"); }
            s_Brush = null;
            VRToolSettings.Mode = VRToolMode.None;
            // Before OpenVR goes: puts back the SteamVR chroma key settings portals changed.
            try { s_Portals?.Dispose(); }
            catch (Exception e) { VRLog.Error($"Closing passthrough portals failed: {e.Message}"); }
            s_Portals = null;
            try { s_Gamepad?.Dispose(); }
            catch (Exception e) { VRLog.Error($"Removing the virtual gamepad failed: {e.Message}"); }
            s_Gamepad = null;
            try { s_GameXR?.Dispose(); }
            catch (Exception e) { VRLog.Error($"Removing the game's XR devices failed: {e.Message}"); }
            s_GameXR = null;
            s_VRGame = false;
            s_Play = false;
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

            // Render at most once per HMD vsync. Pacing comes from WaitGetPoses on the render thread,
            // or on OpenGL (no render thread) on a native helper thread: skip until it has returned.
            if (VREditorNative.VRE_FrameReady() == 0) return;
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

            s_Input.Update(predict, s_Poses);
            if (s_Play)
            {
                TickPlay(dt);
                return;
            }
            // Input order: panels, map, locomotion, manipulator; each skips hands an earlier one is using.
            // A hand placing a new object (or drawing a portal) is busy with it for everything else.
            s_Placer.Update(s_Input, s_Rig);
            s_ScenePicker.Update(s_Input, s_Rig);
            s_Portals.UpdateDrawing(s_Input, s_Rig);
            bool leftPlacing = s_Placer.UsesHand(Hand.Left) || s_ScenePicker.UsesHand(Hand.Left) || s_Portals.Owns(Hand.Left);
            bool rightPlacing = s_Placer.UsesHand(Hand.Right) || s_ScenePicker.UsesHand(Hand.Right) || s_Portals.Owns(Hand.Right);
            s_HandFree[0] = !s_Manipulator.Holding && !s_Manipulator.Nudging && !leftPlacing;
            s_HandFree[1] = !s_Manipulator.Holding && !s_Manipulator.Nudging && !s_Locomotion.Aiming && !rightPlacing;
            s_Panels.PortalArmed = s_Portals.Armed;
            // Radial menu: left grip, unless that hand is on a panel or portal (grip moves those), or the right
            // hand holds something (both grips scale it).
            var leftHand = s_Input.Hands[(int)Hand.Left];
            if (!s_Panels.MenuOpen && leftHand.Grab.Pressed && leftHand.PoseValid && s_HandFree[0]
                && !s_Panels.UsesHand(Hand.Left) && !s_Portals.UsesHand(Hand.Left))
            {
                s_Panels.OpenMenu(s_Rig, s_Input);
                s_Input.Pulse(Hand.Left, 0.02f, 0.3f);
            }
            bool menu = s_Panels.MenuOpen;
            if (menu) s_HandFree[0] = false;
            s_Panels.Update(dt, s_Input, s_Rig, s_HandFree);
            if (!IsRunning) return; // a panel ended the session (e.g. Play)
            // Portals get the hands no panel is using (pointing at a portal, grip moves it).
            s_PortalHands[0] = s_HandFree[0] && !s_Panels.UsesHand(Hand.Left);
            s_PortalHands[1] = s_HandFree[1] && !s_Panels.UsesHand(Hand.Right);
            s_Portals.UpdateHands(s_Input, s_Rig, s_PortalHands);
            bool leftOnPanel = s_Panels.UsesHand(Hand.Left) || s_Portals.UsesHand(Hand.Left) || leftPlacing || menu || s_Panels.MenuOpen;
            bool rightOnPanel = s_Panels.UsesHand(Hand.Right) || s_Portals.UsesHand(Hand.Right) || rightPlacing;
            s_Map.Update(dt, s_Input, s_Rig, s_HandFree[1] && !rightOnPanel);   // may teleport
            s_Panels.SetMapButton(s_Map.RecenterButtonPose(s_Rig), s_RecenterMap);
            // A brush (Tools panel) has the right trigger and grip, not the stick (you can still teleport and turn).
            bool rightBrush = s_Brush.Update(dt, s_Input, s_Rig, s_HandFree[1] && !rightOnPanel && !s_Map.UsesRightHand);
            s_Locomotion.Update(dt, s_Input, s_Rig, s_Manipulator.StickBusy(s_Input, Hand.Left) || leftOnPanel,
                s_Manipulator.StickBusy(s_Input, Hand.Right) || s_Map.UsesRightHand || rightOnPanel);
            s_HandBusy[0] = leftOnPanel;
            s_HandBusy[1] = s_Locomotion.Aiming || s_Map.UsesRightHand || rightOnPanel || rightBrush;   // moves the rig
            s_Manipulator.Update(dt, s_Input, s_Rig, s_HandBusy);   // after, so held objects move with the user
            s_Rig.UpdateCameras(s_System);
            s_Visuals.Draw(s_Rig, s_Input, s_Locomotion, s_Manipulator, s_Picking, s_Map, s_Panels, s_Placer, s_ScenePicker, s_Portals, s_Brush);
            RenderAndSubmit(tickStart);
        }

        static readonly bool[] s_PortalHands = new bool[2], s_AllHands = { true, true };

        /// <summary>Play Mode, flat game: the Game view on a screen, the controllers as a gamepad.</summary>
        static void TickPlay(float dt)
        {
            double tickStart = EditorApplication.timeSinceStartup;
            var pad = s_Input.Pad;
            UpdateStopHold(pad, dt);
            if (s_VRGame)
            {
                TickVRGame(dt, tickStart);
                return;
            }
            s_Gamepad?.Set(pad);

            // Pointing still works on the screen's bar (Pause, Stop) and to move it with the grip.
            s_Panels.Update(dt, s_Input, s_Rig, s_AllHands);
            if (!IsRunning) return; // Stop on the screen's bar ends Play (and this session)
            // After the first update: the panels need the rig (and the head pose) to place the screen.
            if (!s_GameScreenOpen && s_Panels.OpenGameScreen())
            {
                s_GameScreenOpen = true;
                if (s_Gamepad != null && !s_Gamepad.Active) s_Panels.ShowMessage("Gamepad", s_Gamepad.Problem);
            }
            s_Rig.UpdateCameras(s_System);
            s_Visuals.DrawPlay(s_Rig, s_Input, s_Panels);
            RenderAndSubmit(tickStart);
        }

        // Hold both sticks pressed in to stop playing (every controller has stick clicks; View/Menu are Steam Frame only).
        static void UpdateStopHold(in VREditorNative.PadState pad, float dt)
        {
            var b = (VRGamepad.Button)pad.buttons;
            bool chord = (b & VRGamepad.Button.LS) != 0 && (b & VRGamepad.Button.RS) != 0;
            s_StopHold = chord ? s_StopHold + dt : 0f;
            if (s_StopHold >= k_StopHoldSeconds)
            {
                s_StopHold = float.NegativeInfinity; // once
                EditorApplication.isPlaying = false;
            }
        }

        /// <summary>
        /// Play Mode, VR game: the game's XR rig is the tracking space, our eyes render what its camera would,
        /// and the headset and controllers go to the game as XR devices (poses in that tracking space).
        /// </summary>
        static void TickVRGame(float dt, double tickStart)
        {
            if (!EditorApplication.isPlaying) return; // stopping
            s_GameXR.Update(tickStart);

            var headLocal = s_Rig.HeadLocal;
            var head = new VRGameXR.HeadFrame
            {
                Tracked = true,
                Position = headLocal.GetColumn(3),
                Rotation = VRCameraRig.RotationOf(headLocal),
                LeftEyePosition = (headLocal * VRCameraRig.ToUnity(s_System.GetEyeToHeadTransform(EVREye.Eye_Left))).GetColumn(3),
                RightEyePosition = (headLocal * VRCameraRig.ToUnity(s_System.GetEyeToHeadTransform(EVREye.Eye_Right))).GetColumn(3),
            };
            var pad = s_Input.Pad;
            var b = (VRGamepad.Button)pad.buttons;
            // The Frame's layout onto an OpenXR-style controller: stick, trigger, grip; right A/B and
            // left d-pad down/up as primary/secondary; View (left) and Menu (right) as each hand's menu button.
            var left = Controller(0, new Vector2(pad.lx, pad.ly) / 32767f, pad.lt / 255f, GripOf(0, (b & VRGamepad.Button.LB) != 0),
                pad.dpadY < 0 || (b & VRGamepad.Button.X) != 0, pad.dpadY > 0 || (b & VRGamepad.Button.Y) != 0,
                (b & VRGamepad.Button.Back) != 0, (b & VRGamepad.Button.LS) != 0);
            var right = Controller(1, new Vector2(pad.rx, pad.ry) / 32767f, pad.rt / 255f, GripOf(1, (b & VRGamepad.Button.RB) != 0),
                (b & VRGamepad.Button.A) != 0, (b & VRGamepad.Button.B) != 0,
                (b & VRGamepad.Button.Start) != 0, (b & VRGamepad.Button.RS) != 0);
            s_GameXR.Set(head, left, right);

            bool message = s_Panels.IsOpen(VRMessagePanel.Id);
            if (!s_GameNoticeShown && s_GameXR.Problem != null)
            {
                s_GameNoticeShown = true;
                s_Panels.ShowMessage("Play", s_GameXR.Problem);
            }
            // Only a message (if any) is ours to point at; everything else is the game's.
            s_Panels.Update(dt, s_Input, s_Rig, s_AllHands);
            if (!IsRunning) return;

            var cam = s_GameXR.Camera;
            if (cam != null)
            {
                s_Rig.SetTrackingSpace(s_GameXR.Space);
                s_Rig.MatchGameCamera(cam, message);
            }
            else s_Rig.SetVoid(true);
            s_Rig.UpdateCameras(s_System);
            if (message || cam == null) s_Visuals.DrawPlay(s_Rig, s_Input, s_Panels);
            RenderAndSubmit(tickStart);
        }

        // The controller's grip (analog); controllers without one in our bindings (Vive wands) use the bumper.
        static float GripOf(int h, bool bumper) => s_Input.Grip[h] >= 0f ? s_Input.Grip[h] : bumper ? 1f : 0f;

        static VRGameXR.ControllerFrame Controller(int h, Vector2 stick, float trigger, float grip, bool primary, bool secondary, bool menu, bool stickClick)
        {
            ref var hand = ref s_Input.Hands[h];
            var c = new VRGameXR.ControllerFrame
            {
                Stick = stick,
                Trigger = trigger,
                Grip = grip,
                Primary = primary,
                Secondary = secondary,
                Menu = menu,
                StickClick = stickClick,
            };
            // Grip pose: the OpenXR grip pose if SteamVR has one, else the controller itself, else the tip.
            Matrix4x4? gripPose = hand.GripValid ? hand.GripPose : hand.DevicePoseValid ? hand.DevicePose : hand.PoseValid ? hand.TrackingPose : (Matrix4x4?)null;
            Matrix4x4? aimPose = hand.AimValid ? hand.AimPose : hand.PoseValid ? hand.TrackingPose : gripPose;
            if (gripPose is Matrix4x4 g && aimPose is Matrix4x4 a)
            {
                c.Tracked = true;
                c.DevicePosition = g.GetColumn(3);
                c.DeviceRotation = VRCameraRig.RotationOf(g);
                c.PointerPosition = a.GetColumn(3);
                c.PointerRotation = VRCameraRig.RotationOf(a);
            }
            else
            {
                c.DeviceRotation = c.PointerRotation = Quaternion.identity;
            }
            return c;
        }

        static void RenderAndSubmit(double tickStart)
        {
            double tRender = EditorApplication.timeSinceStartup;
            s_Rig.Render();
            double tSubmit = EditorApplication.timeSinceStartup;
            // Exactly one pose per queued SUBMIT event, so the native side can pair them in order.
            VREditorNative.VRE_QueueFramePose(ref s_RenderPose);
            Graphics.ExecuteCommandBuffer(s_SubmitCmd);
            s_RateTicks++;
            double tEnd = EditorApplication.timeSinceStartup;
            s_RateLogicMs += (tRender - tickStart) * 1000.0;
            s_RateRenderMs += (tSubmit - tRender) * 1000.0;
            s_RateSubmitMs += (tEnd - tSubmit) * 1000.0;
            double workMs = (tEnd - tickStart) * 1000.0;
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
                VRLog.Error($"Could not access eye {s.lastPrepareFailEye} texture {n}x (IUnityGraphicsVulkan::AccessTexture failed)");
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
            s_RateNativeSubmitMs += s.submitMsSum;
            s_RateNativeWaitMs += s.waitMsSum;
            s_RateNativeTimings += s.submitTimings;
            if (!s_LoggedThread && s.eventsOnMainThread >= 0)
            {
                s_LoggedThread = true;
                VRLog.Info(s.eventsOnMainThread == 1
                    ? "Native render events run on the main thread (no render thread)"
                    : "Native render events run on Unity's render thread");
            }
            double now = EditorApplication.timeSinceStartup;
            if (now - s_RateSince >= k_RateIntervalSeconds)
            {
                double secs = now - s_RateSince;
                int n = Math.Max(1, s_RateTicks);
                VRLog.Info($"{s_RateTicks / secs:F1} renders/s, {s_RateFrames / secs:F1} frames/s accepted by SteamVR (HMD {s_DisplayFrequency:F0} Hz), " +
                           $"gap between renders avg {s_RateGapSumMs / n:F1} / max {s_RateGapMaxMs:F1} ms, " +
                           $"our work per render avg {s_RateWorkSumMs / n:F1} / max {s_RateWorkMaxMs:F1} ms, " +
                           $"longest WaitGetPoses {s_RateMaxWaitMs:F1} ms, editor focused: {UnityEditorInternal.InternalEditorUtility.isApplicationActive}");
                int nn = Math.Max(1, s_RateNativeTimings);
                VRLog.Info($"Per render avg: logic {s_RateLogicMs / n:F1}, camera render {s_RateRenderMs / n:F1}, submit call {s_RateSubmitMs / n:F1} ms; " +
                           $"native: SteamVR Submit {s_RateNativeSubmitMs / nn:F1}, WaitGetPoses {s_RateNativeWaitMs / nn:F1} ms");
                s_RateLogicMs = s_RateRenderMs = s_RateSubmitMs = s_RateNativeSubmitMs = s_RateNativeWaitMs = 0;
                s_RateNativeTimings = 0;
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
